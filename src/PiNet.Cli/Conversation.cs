// The conversation behind the interactive UI, whichever it is: the model in use,
// the session and its file, the slash commands, what an input line means, and how
// a run starts and ends. The TUI and the REPL (Interactive.cs) both sit on it, so
// a feature added here is in both. In pigo each front end wires these up itself,
// and eleven commands exist in its REPL only.
//
// Nothing here may depend on a front end; a test checks that.

using PiNet.AgentCore;
using PiNet.AgentTool;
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

    /// <summary>How the provider is reached.</summary>
    public (string Protocol, string BaseUrl) Address =>
        Providers.Address(ProviderName, Settings.GetValueOrDefault(ProviderName)?.Protocol, Settings.GetValueOrDefault(ProviderName)?.BaseUrl);

    /// <summary>What the providers say about their models; null knows nothing.</summary>
    public ModelDirectory? Directory { get; init; }

    /// <summary>The context window the user chose, for all models; 0 = never summarize.</summary>
    public int? FixedWindow { get; init; }

    /// <summary>The thinking level the user chose; null leaves it to the model.</summary>
    public ThinkingLevel? Thinking { get; set; }

    /// <summary>What the provider says about the model, once it has.</summary>
    public Model? Info => Directory?.Find(ProviderName, WireId);

    /// <summary>The level the model gets: the chosen one, or the closest it has.</summary>
    public ThinkingLevel? EffectiveThinking => Thinking is { } level ? PiNet.Provider.Thinking.Fit(Info?.ThinkingLevels, level) : null;

    /// <summary>How many tokens to use at most, as far as is known now.</summary>
    public int ContextWindow => WindowFor(ProviderName, WireId);

    private int WindowFor(string provider, string id) => FixedWindow
        ?? (Directory?.Find(provider, id)?.ContextWindow is > 0 and var tokens
            ? Math.Min(tokens, Configuration.LargestDefaultWindow)
            : Configuration.DefaultContextWindow);

    /// <summary>LoadAsync gets the provider's list of models, if it can be had.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default) => Directory?.LoadAsync(ProviderName, cancellationToken) ?? Task.CompletedTask;

    /// <summary>NewLoop is a run's configuration for the model as it is now; a later switch does not change it.</summary>
    public LoopConfig NewLoop(CredentialStore credentials)
    {
        var (provider, id) = (ProviderName, WireId);
        return new LoopConfig
        {
            Model = id,
            Provider = provider,
            Stream = WithoutUnseenImages(CliApp.NewStreamFn(Provider, provider, credentials), () => Directory?.Find(provider, id)),
            GetApiKey = credentials.GetApiKeyAsync,
            ThinkingLevel = EffectiveThinking,
            GetContextWindow = async cancellationToken =>
            {
                if (FixedWindow is null && Directory is not null)
                {
                    await Directory.LoadAsync(provider, cancellationToken);
                }
                return WindowFor(provider, id);
            },
        };
    }

    /// <summary>Why the model cannot take an image; null when it can, or when its provider does not say.</summary>
    public string? ImageObjection => Info?.SupportsImages == false ? $"{Model} cannot see images; /model or --model chooses one that can" : null;

    // An earlier image stays in the conversation when the user goes on with a model
    // that cannot see. The provider would refuse every request from then on, as pigo
    // does itself.
    private static StreamFn WithoutUnseenImages(StreamFn stream, Func<Model?> info) => (model, context, config, cancellationToken) =>
        stream(model, info()?.SupportsImages != false ? context : context with
        {
            Messages = [.. context.Messages.Select(m => m is UserMessage user && user.Content.Any(c => c is ImageContent)
                ? user with { Content = [.. user.Content.Select(c => c is ImageContent ? new TextContent("[an image that you cannot see]") : c)] }
                : m)],
        }, config, cancellationToken);

    /// <summary>The settings of each provider.</summary>
    public IReadOnlyDictionary<string, ProviderSettings> Settings { get; }

    /// <summary>Later shows a text that a command could not return at once, from any thread. Null when the front end waits.</summary>
    public Action<string>? Later { get; set; }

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
    string Cwd = "")
{
    /// <summary>Welcome is the first line a front end shows.</summary>
    public string Welcome => $"pinet {CliApp.Version} · session {Session.Header.Id}"
        + (Session.Context.Messages.Count is var count and > 0 ? $", resumed with {count} messages" : "") + " · /help lists the commands, /exit leaves";

    /// <summary>What runs in the background, which the model hears about when it ends.</summary>
    public BashJobs Jobs { get; init; } = new();

    /// <summary>What the runs have used, for /status.</summary>
    public Counts Counts { get; init; } = new();

    /// <summary>The user's commands around tool calls.</summary>
    public UserHooks? Hooks { get; init; }

    /// <summary>What the user has set with /goal.</summary>
    public Goals Goals { get; init; } = new();

    /// <summary>The questions on the side.</summary>
    public Asides Asides { get; init; } = new();

    /// <summary>What the model has set itself for later. The front end starts a run when something is due.</summary>
    public Schedule Schedule { get; init; } = new();

    /// <summary>Images loads the images in what the user types.</summary>
    public PromptImages Images => new(Cwd, () => Active.ImageObjection, () => Clipboard.For(_ => false).ReadImage?.Invoke());
}

/// <summary>
/// InteractiveSession is the conversation the user is having: one AgentContext
/// that grows across prompts, the tree of all it went through, and the session file
/// both are saved to. The user can go to another place in the tree or on to another
/// session; Context stays the same object, with other messages in it.
/// </summary>
internal sealed class InteractiveSession
{
    private readonly SessionStore _store;

    // What a new session gets today; a resumed one can have another.
    private readonly string _systemPrompt;

    private string? _project;

    private InteractiveSession(SessionStore store, SessionHeader header, SessionTree tree, AgentContext context, string systemPrompt)
    {
        _store = store;
        _systemPrompt = systemPrompt;
        Tree = tree;
        Header = header;
        Context = context;
    }

    public SessionHeader Header { get; private set; }

    public AgentContext Context { get; }

    /// <summary>All messages of the session, as of the end of the last run.</summary>
    public SessionTree Tree { get; private set; }

    /// <summary>The session's file.</summary>
    public string File => _store.FileOf(Header.Id);

    /// <summary>What the tools changed since pinet started, for /rewind.</summary>
    public FileHistory Files { get; set; } = new();

    /// <summary>Moved is called when other messages came into Context, for a front end that shows them.</summary>
    public Action? Moved { get; set; }

    /// <summary>Clipboard copies a text; false when that failed. The front end knows how.</summary>
    public Func<string, bool>? Clipboard { get; set; }

    /// <summary>Create starts a new session. Nothing is written until the first Save.</summary>
    public static InteractiveSession Create(
        SessionStore store, string model, string provider, string systemPrompt, IReadOnlyList<IAgentTool> tools, string? project = null)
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
            Project = project,
        };
        return new(store, header, new SessionTree(), new AgentContext { SystemPrompt = systemPrompt, Tools = [.. tools] }, systemPrompt) { _project = project };
    }

    /// <summary>
    /// Resume loads an existing session. It uses Load, not SessionStore.Resume:
    /// the user types a new prompt before the loop runs, so a session that ended
    /// normally, with an assistant reply, is the usual case here. The system
    /// prompt is the one the session was created with.
    /// </summary>
    public static InteractiveSession Resume(SessionStore store, string id, string systemPrompt, IReadOnlyList<IAgentTool> tools, string? project = null)
    {
        var (header, saved) = store.LoadTree(id);
        var tree = Unsigned(saved);
        return new(store, header, tree, new AgentContext
        {
            SystemPrompt = header.SystemPrompt is { Length: > 0 } its ? its : systemPrompt,
            Messages = MessagesOf(tree),
            Tools = [.. tools],
        }, systemPrompt) { _project = project };
    }

    // Thinking is only valid after the same system prompt and tools, and those can be
    // others today: a newer pinet, other flags. On all branches: the user can go there.
    private static SessionTree Unsigned(SessionTree saved) => new(saved.Entries.Select(e =>
        e.Message is AssistantMessage { ThinkingNeedsItsPast: true } a ? e with { Message = a.WithoutSignatures() } : e), saved.Leaf);

    /// <summary>
    /// Save writes the whole session and the model that answered last. Call
    /// it only while no run is using Context.
    /// </summary>
    public void Save(string model, string provider)
    {
        Header = Header with { UpdatedAt = DateTime.UtcNow, Model = model, Provider = provider, Title = TitleOf(Context.Messages) };
        Tree.Record(Context.Messages, Header.UpdatedAt);
        _store.Save(Header, Tree);
    }

    /// <summary>
    /// GoTo makes the entry id the end of the conversation ("" for its beginning).
    /// Nothing is deleted: the next message starts a branch there. It returns what went
    /// wrong, or null. Call it only while no run is using Context, as Fork.
    /// </summary>
    public string? GoTo(string id)
    {
        Tree.GoTo(id);
        Show();
        try
        {
            // So that --resume comes back to here.
            Header = Header with { UpdatedAt = DateTime.UtcNow };
            _store.Save(Header, Tree);
            return null;
        }
        catch (SessionException e)
        {
            return "moved, but it could not be saved: " + e.Message;
        }
    }

    /// <summary>
    /// Fork goes on in a new session with the conversation up to the entry id ("" for
    /// none of it), and says so. The old session's file is complete already and is not
    /// written again.
    /// </summary>
    public string Fork(string id)
    {
        var now = DateTime.UtcNow;
        var tree = new SessionTree(Tree.PathTo(id), null);
        var header = Header with
        {
            Id = SessionStore.NewId(now), CreatedAt = now, UpdatedAt = now, ParentSession = Header.Id, Title = TitleOf(MessagesOf(tree)),
        };
        if (tree.Entries.Count > 0) // as in Create, an empty one is not written
        {
            try
            {
                _store.Save(header, tree);
            }
            catch (SessionException e)
            {
                return "still in the old session: " + e.Message;
            }
        }
        (Header, Tree) = (header, tree);
        Show();
        return $"new session {header.Id}, with {tree.Entries.Count} messages of {header.ParentSession}";
    }

    /// <summary>
    /// Import goes on in a new session with all that is in the file path, and says so.
    /// Its system prompt is not taken over: it names folders of another computer, and
    /// whoever made the file could have written anything there. (pigo takes it.)
    /// </summary>
    /// <exception cref="SessionException">Nothing has changed.</exception>
    public string Import(string path)
    {
        var (source, read) = SessionStore.ReadFile(path);
        if (read.Entries.Count == 0)
        {
            throw new SessionException("no messages in " + path);
        }
        var now = DateTime.UtcNow;
        var tree = Unsigned(read);
        var header = source with
        {
            Id = SessionStore.NewId(now), CreatedAt = now, UpdatedAt = now, ParentSession = source.Id, SystemPrompt = _systemPrompt, Project = _project,
            Title = TitleOf(MessagesOf(tree)),
        };
        _store.Save(header, tree);
        (Header, Tree) = (header, tree);
        Context.SystemPrompt = _systemPrompt;
        Show();
        return $"new session {header.Id}, with {tree.Path.Count} messages from {path}";
    }

    private static string? TitleOf(IEnumerable<Message> messages) => messages.OfType<UserMessage>()
        .Select(m => RunReader.OneLine(RunReader.ContentText(m.Content))).FirstOrDefault(t => t.Length > 0);

    private void Show()
    {
        Context.Messages = MessagesOf(Tree);
        Moved?.Invoke();
    }

    private static List<Message> MessagesOf(SessionTree tree) => [.. tree.Path.Select(e => e.Message)];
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

    /// <summary>A question on the side: not part of the conversation, and possible during a run.</summary>
    Aside,
}

/// <summary>UserLine is an input line understood: the same line does the same in every front end.</summary>
internal readonly record struct UserLine(UserLineKind Kind, string Text)
{
    /// <summary>What a prompt sends: Text and its images.</summary>
    public Prompt? Prompt { get; init; }

    internal static readonly string[] ExitCommands = ["exit", "quit"];

    /// <summary>
    /// Read expands a "/name" line, or carries it out when it is an action such as
    /// /model. An unknown command is a notice, so a typo is not sent to the model.
    /// Without slash, everything but /exit is a prompt, and without images a reference
    /// to one is only text. An image that cannot be sent is a notice too.
    /// </summary>
    public static UserLine Read(string line, SlashRegistry? slash, PromptImages? images = null)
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
        if (slash is not null && line.StartsWith("/btw", StringComparison.Ordinal) && line.Length > 4 && char.IsWhiteSpace(line[4]))
        {
            var aside = Ask(line[4..].Trim(), line, images);
            return aside.Kind == UserLineKind.Prompt ? aside with { Kind = UserLineKind.Aside } : aside;
        }
        if (slash?.Resolve(line) is not { } resolved)
        {
            return Ask(line, line, images);
        }
        return (resolved.Error ?? resolved.Status) is { } notice
            ? new(UserLineKind.Notice, notice)
            : Ask(resolved.Prompt, line, images);
    }

    private static UserLine Ask(string text, string typed, PromptImages? images)
    {
        try
        {
            return new(UserLineKind.Prompt, text) { Prompt = images?.Load(text, typed) ?? text };
        }
        catch (ArgumentException e)
        {
            return new(UserLineKind.Notice, "not sent: " + e.Message);
        }
    }
}

/// <summary>
/// RunFn starts an agent run for prompt, or, when that is null, only summarizes the
/// older messages (/compact). steering is consulted by the loop between
/// turns and returns (and clears) the queued steering. Injected so a front
/// end is testable without a real provider.
/// </summary>
internal delegate StartedRun RunFn(Prompt? prompt, Func<IReadOnlyList<Prompt>> steering);

/// <summary>
/// StartedRun is one run in flight. Settled is called once the stream has ended
/// and before DrainAsync returns, so whatever it does (saving the session)
/// finishes before the user can submit again or quit.
/// </summary>
internal sealed record StartedRun(
    EventStream<AgentEvent, IReadOnlyList<Message>> Stream, CancellationTokenSource Cancel, Action Settled)
{
    /// <summary>Observe sees every event first, also those the front end does not get to see.</summary>
    public Action<AgentEvent>? Observe { get; init; }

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
                Observe?.Invoke(ev);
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
            var secrets = CliApp.SecretsOf(setup.Credentials);
            BeforeToolCallFunc Approve(EmitFunc emit) => (call, ct) => setup.Approvals.CheckAsync(call, question =>
            {
                setup.Hooks?.Asks(secrets, call.Name, emit, ct);
                return emit(question, ct);
            }, ct);
            EmitFunc late = async (ev, ct) => await (await events.Task).EmitAsync(ev, ct);
            // Taken now: /model during this run is for the next one.
            var (model, providerName) = (setup.Active.Model, setup.Active.ProviderName);
            var cancel = new CancellationTokenSource();
            var agentContext = setup.Session.Context;
            var loop = setup.Active.NewLoop(setup.Credentials);
            var goals = setup.Goals;
            agentContext.Tools = [.. goals.ToolsWith(setup.Tools)];
            var batch = CliApp.NewBatch(
                goals.ToolsWith(CliApp.WithSubAgents(setup.Tools, setup.Credentials, loop, setup.Cwd, Approve, setup.Hooks)), setup.Credentials,
                Approve(late), setup.Hooks);
            if (prompt is null)
            {
                return new StartedRun(AgentRunner.Compact(agentContext, loop, cancel.Token), cancel, () =>
                {
                    if (agentContext.Messages.Count > 0)
                    {
                        setup.Session.Save(model, providerName);
                    }
                })
                { Observe = setup.Counts.Apply };
            }
            Message question = prompt.Reminder is { } due ? due : prompt.ToMessage();
            agentContext.Messages.Add(question);
            var typed = question as UserMessage;
            if (typed is not null)
            {
                setup.Schedule.UserWrote();
            }
            var onGoal = typed is not null && goals.Begin(typed);
            var before = typed is null ? null : setup.Hooks?.Before(secrets, typed);
            setup.Asides.RunBegins(agentContext);
            var stop = setup.Hooks?.Stop(secrets, HookEvents.Stop);
            var config = new RunConfig
            {
                Loop = loop,
                Batch = batch,
                Reminders = [.. CliApp.NewReminders(setup.Jobs, setup.Tools), goals.Remind, setup.Asides.Watch],
                // Bridge the front end's steering queue into the loop's per-turn hook.
                GetSteeringMessages = async ct =>
                {
                    IReadOnlyList<UserMessage> messages = [.. steering().Select(p => p.ToMessage())];
                    return setup.Hooks is null ? messages : await setup.Hooks.SteeringAsync(secrets, messages, late, ct);
                },
                BeforeFirstRequest = prompt.Reminder is { } reminder ? async (_, emit, ct) =>
                {
                    await emit(new ReminderEvent(reminder), ct);
                    return [];
                } : !onGoal ? before : async (context, emit, ct) =>
                {
                    await emit(new GoalEvent("started", goals.Started(!setup.Approvals.IsTrusted)), ct);
                    return before is null ? [] : await before(context, emit, ct);
                },
                ShouldStopAfterTurn = onGoal ? (context, ct) => goals.AfterTurnAsync(context, late, ct) : null,
                OnStop = onGoal ? goals.OnStop(stop) : stop,
            };
            var stream = AgentRunner.StartRun(agentContext, config, cancel.Token);
            events.SetResult(stream);
            return new StartedRun(stream, cancel, () =>
            {
                setup.Asides.RunEnds();
                goals.Settle();
                setup.Session.Files.End(question); // first: saving can fail
                if (agentContext.Messages.Count > 0) // a hook can refuse the first prompt
                {
                    setup.Session.Save(model, providerName);
                }
            })
            {
                Observe = ev =>
                {
                    setup.Counts.Apply(ev);
                    if (onGoal)
                    {
                        goals.Observe(ev);
                    }
                },
            };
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
    /// work on active and approvals, the skills, and the user's templates in commands.
    /// The skills directory is shared with other tools, so a command the user wrote
    /// for pinet wins over a skill of the same name (pigo: the skill wins). Commands
    /// that came with the folder, in .pinet/commands, never take a name that is in use:
    /// /commit must not become something else because of a git pull (pigo: they win). A
    /// problem is not fatal, it becomes a notice shown in the UI (pigo writes to
    /// stderr, where the full-screen UI covers it).
    /// </summary>
    internal static (SlashRegistry Registry, IReadOnlyList<string> Notices) Load(
        string commands, LoadedFiles<Skill> skills, ActiveModel active, Approvals approvals, InteractiveSession session,
        Func<SessionExport> export, string cwd, BashJobs jobs, CredentialStore credentials, Counts counts)
    {
        var registry = new SlashRegistry();
        Add(registry, active, approvals);
        BranchCommands.Add(registry, active, session);
        JobsCommand.Add(registry, jobs);
        StatusCommand.Add(registry, active, credentials, approvals, session, jobs, counts);
        SessionExport.Add(registry, session, export, cwd);
        var notices = new List<string>();
        void Notice(string text, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                notices.Add(text + string.Concat(items.Take(MaxNoticeItems).Select(i => "\n  " + i))
                    + (items.Count > MaxNoticeItems ? $"\n  … and {items.Count - MaxNoticeItems} more" : ""));
            }
        }

        var loadedCommands = SlashCommand.LoadUserDirectory(commands);
        var ownNames = skills.Items.Select(s => s.Name).Concat(loadedCommands.Items.Select(c => c.Name)).ToHashSet();
        var folder = Path.Combine(cwd, ".pinet", "commands");
        // In the home folder both are the same.
        var project = Path.GetFullPath(folder).Equals(Path.GetFullPath(commands), StringComparison.OrdinalIgnoreCase)
            ? new LoadedFiles<SlashCommand>([], []) : SlashCommand.LoadUserDirectory(folder);
        // A later one takes the name of an earlier one.
        foreach (var command in project.Items.Select(c => OfProject(c, folder, approvals))
            .Concat(skills.Items.Select(s => s.ToSlashCommand())).Concat(loadedCommands.Items))
        {
            registry.AddUser(command);
        }
        Notice("skills not loaded:", skills.Errors);
        Notice("commands not loaded:", loadedCommands.Errors);
        Notice("skills hidden by your own commands:",
            [.. skills.Items.Select(s => s.Name).Intersect(loadedCommands.Items.Select(c => c.Name))]);
        Notice("commands of this folder not loaded:", [.. project.Errors.Select(Approvals.Visible)]);
        Notice("commands of this folder hidden by your own commands and skills:", [.. project.Items.Select(c => Approvals.Visible(c.Name)).Where(ownNames.Contains)]);
        Notice("commands and skills hidden by built-ins (rename to use):", registry.Shadowed);
        return (registry, notices);
    }

    // OfProject is a command that somebody else wrote, perhaps. What it sends goes out as
    // the user's own words, so the folder must be trusted; asked when it runs, so /trust
    // works at once. What the menu shows of it cannot change the screen.
    private static SlashCommand OfProject(SlashCommand command, string folder, Approvals approvals) => command with
    {
        Name = Approvals.Visible(command.Name),
        Description = Approvals.Visible(command.Description),
        ArgumentHint = Approvals.Visible(command.ArgumentHint),
        Source = SlashCommandSource.Project,
        Refusal = () => approvals.IsTrusted ? null
            : $"/{Approvals.Visible(command.Name)} came with this folder, which you have not trusted. Look at the files in {folder}; then /trust on, or /trust once for this session",
    };

    /// <summary>Add adds /model, /models and /help (Go: registerLiveCommands).</summary>
    internal static void Add(SlashRegistry registry, ActiveModel active, Approvals approvals)
    {
        registry.AddBuiltin(new SlashCommand("trust", "show whether pinet asks before it acts here, or change it: /trust [on|once|off]", SlashCommandSource.Builtin,
            approvals.Command, IsAction: true));
        registry.AddBuiltin(new SlashCommand("model", "show the model, or switch: /model <model-id>", SlashCommandSource.Builtin, args =>
        {
            if (args.Length == 0)
            {
                return $"model: {active.Model} (provider: {active.ProviderName})" + Describe(active) + "\n/models lists some to switch to";
            }
            if (args.Any(char.IsWhiteSpace))
            {
                return $"model not switched: \"{args}\" is not a model id";
            }
            return SwitchModel(active, args);
        }, IsAction: true));
        registry.AddBuiltin(new SlashCommand("models", "choose a model; /models <provider> [words] asks the provider for its list", SlashCommandSource.Builtin,
            filter => ListModels(filter, active), IsAction: true));
        registry.AddBuiltin(new SlashCommand("think", "show how much the model thinks, or change it: /think <level>", SlashCommandSource.Builtin,
            level => Think(level, active), IsAction: true));
        registry.AddBuiltin(new SlashCommand("help", "list the commands", SlashCommandSource.Builtin, _ =>
            "commands:" + string.Concat(registry.List().Select(c => $"\n{c.Label}" + (c.Description.Length > 0 ? " — " + Brief(c.Description) : ""))),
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
        _ = active.LoadAsync();
        return $"model: {active.Model} (provider: {active.ProviderName}) from your next message"
            // Only a hint: a list can leave out models that work.
            + (active.Directory?.Known(active.ProviderName) is not null && active.Info is null ? $"\n{active.ProviderName} does not list this model, check the name" : "");
    }

    private static string Describe(ActiveModel active)
    {
        var text = $"\ncontext: {active.ContextWindow} tokens" + (active.FixedWindow is not null ? ", as you set it"
            : active.Info?.ContextWindow is > 0 and var window ? window > active.ContextWindow ? $"; the model can take {window}, set context_window to use more" : ""
            : ", a guess: the provider has not said");
        return text + "\nthinking: " + ThinkingText(active);
    }

    internal static string ThinkingText(ActiveModel active)
    {
        var levels = active.Info?.ThinkingLevels;
        var has = levels is null ? "" : levels.Count == 0 ? "; the model has no levels" : $"; the model has: {string.Join(", ", levels.Order().Select(l => l.ToWire()))}";
        return active.Thinking is not { } wanted ? "up to the model" + has
            : active.EffectiveThinking is not { } level ? $"up to the model, not {wanted.ToWire()}" + has
            : level == wanted ? level.ToWire() + has
            : $"{level.ToWire()}, the closest to {wanted.ToWire()}" + has;
    }

    // Think is /think (pigo: also /effect, a slip for effort).
    private static string Think(string name, ActiveModel active)
    {
        name = name.ToLowerInvariant();
        var names = string.Join("|", Thinking.Names) + "|default";
        if (name.Length == 0)
        {
            return $"thinking: {ThinkingText(active)}\nchange it with /think <{names}>";
        }
        var level = Thinking.Parse(name);
        if (level is null && name != "default")
        {
            return $"thinking not changed: \"{name}\" is not one of {names}";
        }
        active.Thinking = level;
        return $"thinking: {ThinkingText(active)}, from your next message";
    }

    private const int MaxListed = 40;

    // ListModels is /models with arguments: a provider, then words to look for.
    // The provider is asked in the background if there is somebody to tell later;
    // pigo stops the whole screen for up to ten seconds.
    private static string ListModels(string args, ActiveModel active)
    {
        var words = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var presets = ListPresets(words.FirstOrDefault() ?? "", active.Settings);
        if (words.Length == 0 || active.Directory is null
            || (ProviderRegistry.Find(words[0].ToLowerInvariant())?.Name ?? active.Settings.Keys.FirstOrDefault(n => n.Equals(words[0], StringComparison.OrdinalIgnoreCase))) is not { } provider)
        {
            return presets;
        }
        var list = active.Directory.ListAsync(provider, retry: true);
        if (active.Later is { } later && !list.IsCompleted)
        {
            list.ContinueWith(_ => later(Text()), TaskScheduler.Default);
            return $"asking {provider} for its models…";
        }
        return Text();

        string Text()
        {
            IReadOnlyList<Model> all;
            try
            {
                all = list.GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                return $"{e.Message}\n{presets}";
            }
            var found = all.Where(m => m.SupportsTools && words.Skip(1).All(w => $"{m.Id} {m.DisplayName}".Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
            return $"{provider}: {found.Count} models; /model <model-id> switches"
                + string.Concat(found.Take(MaxListed).Select(m => $"\n  {Row(m, active.Settings)}"))
                + (found.Count > MaxListed ? $"\n  … and {found.Count - MaxListed} more; add a word to search, as in /models {provider} {found[^1].Id.Split('/')[^1].Split('-')[0]}" : "");
        }
    }

    /// <summary>IdOf is what the user writes to get a model from a list.</summary>
    internal static string IdOf(Model model, IReadOnlyDictionary<string, ProviderSettings> settings) => ModelChoice.With(model.Provider, model.Id, settings);

    /// <summary>Row is a model in a list: its id, its name, and how much it can take.</summary>
    internal static string Row(Model model, IReadOnlyDictionary<string, ProviderSettings> settings) =>
        IdOf(model, settings) + (model.DisplayName is { Length: > 0 } name ? $" — {name}" : "") + (model.ContextWindow > 0 ? $" · {model.ContextWindow / 1000}k" : "");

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
