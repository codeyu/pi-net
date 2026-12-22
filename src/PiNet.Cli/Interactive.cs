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

/// <summary>
/// ActiveModel is the model the next run uses, which /model can change (Go:
/// liveRunConfig). It has no lock: it is used on the UI thread only, where a run
/// takes its values as it starts and keeps them.
/// </summary>
internal sealed class ActiveModel
{
    private readonly string _baseUrl;
    private readonly string _baseUrlProvider;

    /// <summary>Starts with the model and base URL of the command line.</summary>
    public ActiveModel(string model, string baseUrl)
    {
        _baseUrl = BaseUrl = baseUrl;
        Model = model;
        (Provider, ProviderName, WireId) = CliApp.ResolveProvider(model, baseUrl);
        _baseUrlProvider = ProviderName;
    }

    /// <summary>For tests: starts with a given provider. Its credentials are looked up under providerName.</summary>
    internal ActiveModel(string model, string providerName, IProvider provider)
    {
        _baseUrl = BaseUrl = "";
        Model = model;
        (Provider, ProviderName, WireId) = (provider, providerName, model);
        _baseUrlProvider = ProviderName;
    }

    /// <summary>The model as the user names it.</summary>
    public string Model { get; private set; }

    /// <summary>The same model as the provider names it: without pinet's "ollama/" or "nvidia/".</summary>
    public string WireId { get; private set; }

    public string ProviderName { get; private set; }

    public IProvider Provider { get; private set; }

    /// <summary>The server in use; empty for the provider's default.</summary>
    public string BaseUrl { get; private set; }

    /// <summary>
    /// Switch changes the model. --base-url names a server of the provider pinet
    /// was started with; another provider gets its own default address. Otherwise
    /// its API key would be sent to that server, as pigo does.
    /// </summary>
    public void Switch(string model)
    {
        BaseUrl = CliApp.ResolveProvider(model, _baseUrl).Name == _baseUrlProvider ? _baseUrl : "";
        Model = model;
        (Provider, ProviderName, WireId) = CliApp.ResolveProvider(model, BaseUrl);
    }
}

/// <summary>InteractiveSetup is everything the TUI needs, resolved by the CLI.</summary>
internal sealed record InteractiveSetup(
    ActiveModel Active, IReadOnlyList<IAgentTool> Tools,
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

    /// <summary>
    /// Save writes the whole conversation and the model that answered last. Call
    /// it only while no run is using Context.
    /// </summary>
    public void Save(string model, string provider)
    {
        Header = Header with { UpdatedAt = DateTime.UtcNow, Model = model, Provider = provider };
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

    private const int MaxNoticeItems = 5;

    private const int MaxDescription = 80;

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
        var app = new TuiApp(NewRunFn(setup), post, setup.Slash, picker: NewModelPicker(setup.Active)).WithHistory(setup.Session.Context.Messages);
        foreach (var notice in setup.Notices)
        {
            app.State.AddNotice(notice);
        }
        return app;
    }

    /// <summary>
    /// LoadSlashCommands builds the slash registry: built-ins, including those that
    /// work on active, the skills in skills, and the user's templates in commands.
    /// The skills directory is shared with other tools, so a command the user wrote
    /// for pinet wins over a skill of the same name (pigo: the skill wins). A
    /// problem is not fatal, it becomes a notice shown in the UI (pigo writes to
    /// stderr, where the full-screen UI covers it).
    /// </summary>
    internal static (SlashRegistry Registry, IReadOnlyList<string> Notices) LoadSlashCommands(
        string commands, string skills, ActiveModel active)
    {
        var registry = new SlashRegistry();
        AddSessionCommands(registry, active);
        var notices = new List<string>();
        void Notice(string text, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                notices.Add(text + string.Concat(items.Take(MaxNoticeItems).Select(i => "\n  " + i))
                    + (items.Count > MaxNoticeItems ? $"\n  … and {items.Count - MaxNoticeItems} more" : ""));
            }
        }

        var loadedSkills = Skill.LoadDirectory(skills);
        var loadedCommands = SlashCommand.LoadUserDirectory(commands);
        foreach (var command in loadedSkills.Items.Select(s => s.ToSlashCommand()).Concat(loadedCommands.Items))
        {
            registry.AddUser(command);
        }
        Notice("skills not loaded:", loadedSkills.Errors);
        Notice("commands not loaded:", loadedCommands.Errors);
        Notice("skills hidden by your own commands:",
            [.. loadedSkills.Items.Select(s => s.Name).Intersect(loadedCommands.Items.Select(c => c.Name))]);
        Notice("commands and skills hidden by built-ins (rename to use):", registry.Shadowed);
        return (registry, notices);
    }

    /// <summary>AddSessionCommands adds /model, /models and /help (Go: registerLiveCommands).</summary>
    internal static void AddSessionCommands(SlashRegistry registry, ActiveModel active)
    {
        registry.AddBuiltin(new SlashCommand("model", "show the model, or switch: /model <model-id>", SlashCommandSource.Builtin, args =>
        {
            if (args.Length == 0)
            {
                return $"model: {active.Model} (provider: {active.ProviderName})\n/models lists some to switch to";
            }
            if (args.Any(char.IsWhiteSpace))
            {
                return $"model not switched: \"{args}\" is not a model id";
            }
            return SwitchModel(active, args);
        }, IsAction: true));
        registry.AddBuiltin(new SlashCommand("models", "choose a model; /models <provider> lists one provider's", SlashCommandSource.Builtin,
            ListPresets, IsAction: true));
        registry.AddBuiltin(new SlashCommand("help", "list the commands", SlashCommandSource.Builtin, _ =>
            "commands:" + string.Concat(registry.List().Select(c => $"\n/{c.Name}" + (c.Description.Length > 0 ? " — " + Brief(c.Description) : ""))),
            IsAction: true));
    }

    private static string SwitchModel(ActiveModel active, string model)
    {
        active.Switch(model);
        // Whether the id exists shows only when it is used.
        return $"model: {active.Model} (provider: {active.ProviderName}) from your next message";
    }

    /// <summary>NewModelPicker offers the catalog for /models (Go: presetPickerItems and SetModelPicker).</summary>
    internal static ModelPicker NewModelPicker(ActiveModel active) => new(
        () => [.. Presets.All.Select(p => new PickerItem(p.Id, $"{p.Provider} · {p.Id} — {p.DisplayName}"))],
        () => active.Model,
        model => SwitchModel(active, model));

    // Brief keeps /help readable: a skill's description is written for a model and
    // can be a whole paragraph.
    private static string Brief(string description)
    {
        var line = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxDescription ? line : line[..MaxDescription] + "…";
    }

    // ListPresets is the text of /models: the catalog by provider, each with the
    // name of the variable its API key is read from, never the value.
    internal static string ListPresets(string filter)
    {
        var providers = filter.Length == 0
            ? CliApp.ProviderNames
            : [.. CliApp.ProviderNames.Where(name => name.Equals(filter, StringComparison.OrdinalIgnoreCase))];
        if (providers.Length == 0)
        {
            return $"no provider \"{filter}\" (there are: {string.Join(", ", CliApp.ProviderNames)})";
        }
        var lines = new List<string> { "some models; /model <model-id> switches, other ids work too" };
        foreach (var name in providers)
        {
            var key = name == "ollama" ? "local, no API key" : "API key: " + CredentialStore.EnvironmentVariablesFor(name)[0];
            lines.Add($"{name} ({key})");
            lines.AddRange(Presets.All.Where(p => p.Provider == name).Select(p => $"  {p.Id} — {p.DisplayName}"));
        }
        return string.Join('\n', lines);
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
            // Taken now: /model during this run is for the next one.
            var (model, providerName) = (setup.Active.Model, setup.Active.ProviderName);
            var cancel = new CancellationTokenSource();
            var agentContext = setup.Session.Context;
            agentContext.Messages.Add(new UserMessage([new TextContent(prompt)]));
            var config = new RunConfig
            {
                Loop = new LoopConfig
                {
                    Model = setup.Active.WireId,
                    Provider = providerName,
                    Stream = setup.Active.Provider.AsStreamFn(),
                    GetApiKey = setup.Credentials.GetApiKeyAsync,
                },
                Batch = batch,
                // Bridge the TUI's steering queue into the loop's per-turn hook.
                GetSteeringMessages = _ => ValueTask.FromResult<IReadOnlyList<Message>>(
                    [.. steering().Select(text => new UserMessage([new TextContent(text)]))]),
            };
            return new StartedRun(AgentRunner.StartRun(agentContext, config, cancel.Token), cancel,
                () => setup.Session.Save(model, providerName));
        };
    }
}
