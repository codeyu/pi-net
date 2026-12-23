// The conversation behind the interactive UI, whichever it is: the model in use,
// the session and its file, the slash commands, what an input line means, and how
// a run starts and ends. The TUI and the REPL (Interactive.cs) both sit on it, so
// a feature added here is in both. In pigo each front end wires these up itself,
// and eleven commands exist in its REPL only.
//
// Nothing here may depend on a front end; a test checks that.

using PiNet.AgentCore;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>
/// ActiveModel is the model the next run uses, which /model can change (Go:
/// liveRunConfig). It has no lock: only the front end's thread uses it, where a run
/// takes its values as it starts and keeps them.
/// </summary>
internal sealed class ActiveModel
{
    /// <summary>Starts with a model id and the provider settings, both from <see cref="ModelChoice.For"/>.</summary>
    public ActiveModel(string model, IReadOnlyDictionary<string, ProviderSettings>? settings = null)
    {
        Settings = settings ?? new Dictionary<string, ProviderSettings>();
        Model = model;
        (Provider, ProviderName, WireId) = ModelChoice.Build(model, Settings);
    }

    /// <summary>For tests: starts with a given provider. Its credentials are looked up under providerName.</summary>
    internal ActiveModel(string model, string providerName, IProvider provider)
    {
        Settings = new Dictionary<string, ProviderSettings>();
        Model = model;
        (Provider, ProviderName, WireId) = (provider, providerName, model);
    }

    /// <summary>The model as the user names it.</summary>
    public string Model { get; private set; }

    /// <summary>The same model as the provider names it: without pinet's "ollama/" or "openai:".</summary>
    public string WireId { get; private set; }

    public string ProviderName { get; private set; }

    public IProvider Provider { get; private set; }

    /// <summary>The settings of each provider.</summary>
    public IReadOnlyDictionary<string, ProviderSettings> Settings { get; }

    /// <summary>Switch changes the model, and the provider with it when the id says so.</summary>
    public void Switch(string model)
    {
        Model = ModelChoice.Next(model, ProviderName, Settings);
        (Provider, ProviderName, WireId) = ModelChoice.Build(Model, Settings);
    }
}

/// <summary>InteractiveSetup is everything a front end needs, resolved by the CLI.</summary>
internal sealed record InteractiveSetup(
    ActiveModel Active, IReadOnlyList<IAgentTool> Tools,
    CredentialStore Credentials, InteractiveSession Session, SlashRegistry Slash, Approvals Approvals, IReadOnlyList<string> Notices,
    int ContextWindow = Configuration.DefaultContextWindow, string Cwd = "")
{
    /// <summary>Welcome is the first line a front end shows.</summary>
    public string Welcome => $"pinet {CliApp.Version} · session {Session.Header.Id}"
        + (Session.Context.Messages.Count is var count and > 0 ? $", resumed with {count} messages" : "") + " · /help lists the commands, /exit leaves";
}

/// <summary>
/// InteractiveSession is the conversation the user is having: one AgentContext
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
            // Thinking is only valid after the same tools, and those can be others
            // today: a newer pinet, other flags.
            Messages = [.. messages.Select(m => m is AssistantMessage { Api: Protocols.Anthropic } a ? a.WithoutSignatures() : m)],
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

/// <summary>What an input line asks for.</summary>
internal enum UserLineKind
{
    /// <summary>Nothing: a blank line.</summary>
    Blank,

    /// <summary>Leave pinet.</summary>
    Exit,

    /// <summary>A command was carried out, or failed; Text says so.</summary>
    Notice,

    /// <summary>Text is for the model.</summary>
    Prompt,

    /// <summary>Summarize the older messages: a run without a prompt.</summary>
    Compact,
}

/// <summary>UserLine is an input line understood: the same line does the same in every front end.</summary>
internal readonly record struct UserLine(UserLineKind Kind, string Text)
{
    internal static readonly string[] ExitCommands = ["exit", "quit"];

    /// <summary>
    /// Read expands a "/name" line, or carries it out when it is an action such as
    /// /model. An unknown command is a notice, so a typo is not sent to the model.
    /// Without slash, everything but /exit is a prompt.
    /// </summary>
    public static UserLine Read(string line, SlashRegistry? slash)
    {
        line = line.Trim();
        if (line.Length == 0)
        {
            return new(UserLineKind.Blank, "");
        }
        if (line[0] == '/' && ExitCommands.Contains(line[1..]))
        {
            return new(UserLineKind.Exit, "");
        }
        if (line == "/compact" && slash is not null)
        {
            return new(UserLineKind.Compact, "");
        }
        if (slash?.Resolve(line) is not { } resolved)
        {
            return new(UserLineKind.Prompt, line);
        }
        return (resolved.Error ?? resolved.Status) is { } notice
            ? new(UserLineKind.Notice, notice)
            : new(UserLineKind.Prompt, resolved.Prompt);
    }
}

/// <summary>
/// RunFn starts an agent run for prompt, or, when that is null, only summarizes the
/// older messages (/compact). steering is consulted by the loop between
/// turns and returns (and clears) the queued steering text. Injected so a front
/// end is testable without a real provider.
/// </summary>
internal delegate StartedRun RunFn(string? prompt, Func<IReadOnlyList<string>> steering);

/// <summary>
/// StartedRun is one run in flight. Settled is called once the stream has ended
/// and before DrainAsync returns, so whatever it does (saving the session)
/// finishes before the user can submit again or quit.
/// </summary>
internal sealed record StartedRun(
    EventStream<AgentEvent, IReadOnlyList<Message>> Stream, CancellationTokenSource Cancel, Action Settled)
{
    /// <summary>
    /// DrainAsync passes every event to onEvent, settles the run, and returns the
    /// error it ended with, if any. The stream is unbuffered, so it must be read to
    /// the end, or the loop would block forever. When onEvent fails (a closed
    /// output) the run is cancelled and the rest is read without it.
    /// </summary>
    public async Task<Exception?> DrainAsync(Action<AgentEvent> onEvent)
    {
        Exception? error = null;
        try
        {
            await foreach (var ev in Stream.Events(CancellationToken.None))
            {
                if (error is not null)
                {
                    continue;
                }
                try
                {
                    onEvent(ev);
                }
                catch (Exception e)
                {
                    error = e;
                    Cancel.Cancel();
                }
            }
            await Stream.ResultAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            error ??= e;
        }
        try
        {
            Settled();
        }
        catch (Exception e)
        {
            error ??= e;
        }
        return error;
    }
}

/// <summary>Conversation starts runs on a session.</summary>
internal static class Conversation
{
    /// <summary>
    /// NewRunFn builds the function that starts one run per submitted prompt.
    /// Every run appends its prompt to the session's one context and the loop
    /// appends the replies to it, so the next prompt continues the conversation.
    /// Queued steering is injected between turns through the loop's
    /// GetSteeringMessages hook.
    /// </summary>
    internal static RunFn NewRunFn(InteractiveSetup setup)
    {
        return (prompt, steering) =>
        {
            // A question goes out on the run's own stream, which exists only after
            // the run was started with this very hook.
            var events = new TaskCompletionSource<EventStream<AgentEvent, IReadOnlyList<Message>>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = CliApp.NewBatch(setup.Tools, setup.Credentials, (call, ct) => setup.Approvals.CheckAsync(call,
                async question => await (await events.Task).EmitAsync(question, ct), ct));
            // Taken now: /model during this run is for the next one.
            var (model, providerName) = (setup.Active.Model, setup.Active.ProviderName);
            var cancel = new CancellationTokenSource();
            var agentContext = setup.Session.Context;
            var loop = new LoopConfig
            {
                Model = setup.Active.WireId,
                Provider = providerName,
                Stream = CliApp.NewStreamFn(setup.Active.Provider, providerName, setup.Credentials),
                GetApiKey = setup.Credentials.GetApiKeyAsync,
                ContextWindow = setup.ContextWindow,
            };
            if (prompt is null)
            {
                return new StartedRun(AgentRunner.Compact(agentContext, loop, cancel.Token), cancel, () =>
                {
                    if (agentContext.Messages.Count > 0)
                    {
                        setup.Session.Save(model, providerName);
                    }
                });
            }
            agentContext.Messages.Add(new UserMessage([new TextContent(prompt)]));
            var config = new RunConfig
            {
                Loop = loop,
                Batch = batch,
                // Bridge the front end's steering queue into the loop's per-turn hook.
                GetSteeringMessages = _ => ValueTask.FromResult<IReadOnlyList<Message>>(
                    [.. steering().Select(text => new UserMessage([new TextContent(text)]))]),
            };
            var stream = AgentRunner.StartRun(agentContext, config, cancel.Token);
            events.SetResult(stream);
            return new StartedRun(stream, cancel,
                () => setup.Session.Save(model, providerName));
        };
    }
}

/// <summary>SessionCommands are the slash commands of a session, the same in every front end.</summary>
internal static class SessionCommands
{
    private const int MaxNoticeItems = 5;

    private const int MaxDescription = 80;

    /// <summary>
    /// Load builds the slash registry: built-ins, including those that
    /// work on active and approvals, the skills in skills (null for none), and the user's templates in commands.
    /// The skills directory is shared with other tools, so a command the user wrote
    /// for pinet wins over a skill of the same name (pigo: the skill wins). A
    /// problem is not fatal, it becomes a notice shown in the UI (pigo writes to
    /// stderr, where the full-screen UI covers it).
    /// </summary>
    internal static (SlashRegistry Registry, IReadOnlyList<string> Notices) Load(
        string commands, string? skills, ActiveModel active, Approvals approvals)
    {
        var registry = new SlashRegistry();
        Add(registry, active, approvals);
        var notices = new List<string>();
        void Notice(string text, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                notices.Add(text + string.Concat(items.Take(MaxNoticeItems).Select(i => "\n  " + i))
                    + (items.Count > MaxNoticeItems ? $"\n  … and {items.Count - MaxNoticeItems} more" : ""));
            }
        }

        var loadedSkills = skills is null ? new LoadedFiles<Skill>([], []) : Skill.LoadDirectory(skills);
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

    /// <summary>Add adds /model, /models and /help (Go: registerLiveCommands).</summary>
    internal static void Add(SlashRegistry registry, ActiveModel active, Approvals approvals)
    {
        registry.AddBuiltin(new SlashCommand("trust", "show whether pinet asks before it acts here, or change it: /trust [on|once|off]", SlashCommandSource.Builtin,
            approvals.Command, IsAction: true));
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
            filter => ListPresets(filter, active.Settings), IsAction: true));
        registry.AddBuiltin(new SlashCommand("help", "list the commands", SlashCommandSource.Builtin, _ =>
            "commands:" + string.Concat(registry.List().Select(c => $"\n/{c.Name}" + (c.Description.Length > 0 ? " — " + Brief(c.Description) : ""))),
            IsAction: true));
        registry.AddBuiltin(new SlashCommand("compact", "summarize the older messages, to make room for more", SlashCommandSource.Builtin,
            _ => "usage: /compact", IsAction: true)); // reached only with arguments, see UserLine.Read
        // UserLine.Read acts on these. They are here for /help, for the menu, and so
        // that a user command cannot take the name.
        foreach (var name in UserLine.ExitCommands)
        {
            registry.AddBuiltin(new SlashCommand(name, "leave pinet", SlashCommandSource.Builtin, _ => "", IsAction: true));
        }
    }

    internal static string SwitchModel(ActiveModel active, string model)
    {
        if (ProviderRegistry.Find(model) is not null || active.Settings.ContainsKey(model))
        {
            return $"\"{model}\" is a provider, not a model: write /model {model}:MODEL-ID";
        }
        active.Switch(model);
        // Whether the id exists shows only when it is used.
        return $"model: {active.Model} (provider: {active.ProviderName}) from your next message";
    }

    // Brief keeps /help readable: a skill's description is written for a model and
    // can be a whole paragraph.
    private static string Brief(string description)
    {
        var line = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxDescription ? line : line[..MaxDescription] + "…";
    }

    // ListPresets is the text of /models: the catalog by provider, each with the
    // name of the variable its API key is read from, never the value.
    internal static string ListPresets(string filter, IReadOnlyDictionary<string, ProviderSettings>? settings = null)
    {
        settings ??= new Dictionary<string, ProviderSettings>();
        var names = ProviderRegistry.All.Select(spec => spec.Name).Union(settings.Keys).ToList();
        if (filter.Length > 0)
        {
            names = names.FindAll(name => name.Equals(filter, StringComparison.OrdinalIgnoreCase));
            if (names.Count == 0)
            {
                return $"no provider \"{filter}\"; /models lists them";
            }
        }
        var lines = new List<string> { "some models; /model <model-id> switches, other ids work too" };
        var others = new List<string>();
        foreach (var name in names)
        {
            var models = Presets.All.Where(p => p.Provider == name).Select(p => $"  {p.Id} — {p.DisplayName}").ToList();
            var variable = settings.GetValueOrDefault(name)?.ApiKeyEnv
                ?? (ProviderRegistry.Find(name) is { NeedsKey: true } spec ? spec.KeyVariables[0] : null);
            var line = $"{name} ({(variable is not null ? "API key: " + variable : name == "ollama" ? "local, no API key" : "no API key")})";
            if (models.Count == 0)
            {
                others.Add("  " + line);
                continue;
            }
            lines.Add(line);
            lines.AddRange(models);
        }
        if (others.Count > 0)
        {
            lines.Add("no list for these, take the id from the provider: /model PROVIDER:MODEL-ID");
            lines.AddRange(others);
        }
        return string.Join('\n', lines);
    }
}
