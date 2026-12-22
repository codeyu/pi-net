// This file wires the interactive TUI (US-022; Go: cmd/pigo/interactive.go)
// and session persistence (US-024) into the pinet command. When pinet runs
// without a prompt and stdout is a terminal, it starts the Tuinet loop instead
// of the headless print path; the conversation is saved to a local JSONL session
// after every run, so it can be listed and resumed later.

using PiNet.AgentCore;
using PiNet.Cli.Tui;
using PiNet.Provider;
using PiNet.Runtime;
using Tuinet;

namespace PiNet.Cli;

/// <summary>InteractiveSetup is everything the TUI needs, resolved by the CLI.</summary>
internal sealed record InteractiveSetup(
    string Model, string ProviderName, IProvider Provider, IReadOnlyList<IAgentTool> Tools,
    CredentialStore Credentials, InteractiveSession Session, SlashRegistry Slash, IReadOnlyList<string> Notices);

/// <summary>
/// InteractiveSession is the conversation the TUI is having: one AgentContext
/// that grows across prompts, and the session file it is saved to.
/// </summary>
internal sealed class InteractiveSession
{
    private readonly SessionStore _store;

    private InteractiveSession(SessionStore store, SessionHeader header, AgentContext context)
    {
        _store = store;
        Header = header;
        Context = context;
    }

    public SessionHeader Header { get; private set; }

    public AgentContext Context { get; }

    /// <summary>Create starts a new session. Nothing is written until the first Save.</summary>
    public static InteractiveSession Create(
        SessionStore store, string model, string provider, string systemPrompt, IReadOnlyList<IAgentTool> tools)
    {
        var now = DateTime.UtcNow;
        var header = new SessionHeader
        {
            Id = SessionStore.NewId(now),
            CreatedAt = now,
            UpdatedAt = now,
            Model = model,
            Provider = provider,
            SystemPrompt = systemPrompt,
        };
        return new(store, header, new AgentContext { SystemPrompt = systemPrompt, Tools = [.. tools] });
    }

    /// <summary>
    /// Resume loads an existing session. It uses Load, not SessionStore.Resume:
    /// the user types a new prompt before the loop runs, so a session that ended
    /// normally, with an assistant reply, is the usual case here. The system
    /// prompt is the one the session was created with.
    /// </summary>
    public static InteractiveSession Resume(SessionStore store, string id, string systemPrompt, IReadOnlyList<IAgentTool> tools)
    {
        var (header, messages) = store.Load(id);
        return new(store, header, new AgentContext
        {
            SystemPrompt = header.SystemPrompt is { Length: > 0 } saved ? saved : systemPrompt,
            Messages = messages,
            Tools = [.. tools],
        });
    }

    /// <summary>Save writes the whole conversation. Call it only while no run is using Context.</summary>
    public void Save()
    {
        Header = Header with { UpdatedAt = DateTime.UtcNow };
        _store.Save(Header, Context.Messages);
    }
}

internal static class Interactive
{
    /// <summary>
    /// TerminalOptions are the options the TUI runs with. Without BracketedPaste a
    /// pasted line break would arrive as Enter and send a half-pasted prompt.
    /// </summary>
    internal static readonly TerminalOptions TerminalOptions = new() { BracketedPaste = true };

    /// <summary>
    /// Run opens the terminal and runs the TUI until the user quits. Tuinet
    /// restores the terminal on exit, on an unhandled exception and on signals.
    /// </summary>
    public static int Run(InteractiveSetup setup)
    {
        using var terminal = Terminal.Open(TerminalOptions);
        terminal.Run(NewApp(setup, terminal.Post), Terminal.DefaultFrameMs);
        return CliApp.ExitOk;
    }

    /// <summary>NewApp builds the UI: the resumed conversation, then any startup notices.</summary>
    internal static TuiApp NewApp(InteractiveSetup setup, Action<object> post)
    {
        var app = new TuiApp(NewRunFn(setup), post, setup.Slash).WithHistory(setup.Session.Context.Messages);
        foreach (var notice in setup.Notices)
        {
            app.State.AddNotice(notice);
        }
        return app;
    }

    /// <summary>
    /// LoadSlashCommands builds the slash registry: built-ins plus the user's
    /// templates in directory. A problem is not fatal, it becomes a notice shown in
    /// the UI (pigo writes to stderr, where the full-screen UI covers it).
    /// </summary>
    internal static (SlashRegistry Registry, IReadOnlyList<string> Notices) LoadSlashCommands(string directory)
    {
        var registry = new SlashRegistry();
        try
        {
            foreach (var command in SlashCommand.LoadUserDirectory(directory))
            {
                registry.AddUser(command);
            }
        }
        catch (Exception e) when (e is IOException or FormatException)
        {
            return (registry, [$"slash commands not loaded: {e.Message}"]);
        }
        return (registry, registry.Shadowed is { Count: > 0 } shadowed
            ? [$"user commands hidden by built-ins (rename to use): {string.Join(", ", shadowed)}"]
            : []);
    }

    /// <summary>
    /// NewRunFn builds the function that starts one run per submitted prompt.
    /// Every run appends its prompt to the session's one context and the loop
    /// appends the replies to it, so the next prompt continues the conversation.
    /// Queued steering is injected between turns through the loop's
    /// GetSteeringMessages hook.
    /// </summary>
    internal static RunFn NewRunFn(InteractiveSetup setup)
    {
        var batch = CliApp.NewBatch(setup.Tools, setup.Credentials);
        return (prompt, steering) =>
        {
            var cancel = new CancellationTokenSource();
            var agentContext = setup.Session.Context;
            agentContext.Messages.Add(new UserMessage([new TextContent(prompt)]));
            var config = new RunConfig
            {
                Loop = new LoopConfig
                {
                    Model = setup.Model,
                    Provider = setup.ProviderName,
                    Stream = setup.Provider.AsStreamFn(),
                    GetApiKey = setup.Credentials.GetApiKeyAsync,
                },
                Batch = batch,
                // Bridge the TUI's steering queue into the loop's per-turn hook.
                GetSteeringMessages = _ => ValueTask.FromResult<IReadOnlyList<Message>>(
                    [.. steering().Select(text => new UserMessage([new TextContent(text)]))]),
            };
            return new StartedRun(AgentRunner.StartRun(agentContext, config, cancel.Token), cancel, setup.Session.Save);
        };
    }
}
