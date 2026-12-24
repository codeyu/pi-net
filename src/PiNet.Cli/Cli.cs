// This file holds the CLI's logic, kept out of Program.cs so tests can run it
// in-process with their own writers, working directory and credential store
// (Go: cmd/pigo/main.go, which is not unit tested).

using System.Globalization;
using System.Reflection;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>
/// CliOptions are the parsed command-line flags. Those that config.toml can also
/// set are null when they were not given, see <see cref="ToLayer"/>.
/// </summary>
internal sealed record CliOptions
{
    public string Prompt { get; init; } = "";
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public string BaseUrl { get; init; } = "";
    public string? Protocol { get; init; }
    public string? ApiKey { get; init; }
    public string OutputFormat { get; init; } = "text";
    public bool? NoTools { get; init; }
    public bool? NoTui { get; init; }
    public bool? NoSkills { get; init; }
    public bool? NoMemory { get; init; }
    public bool Approve { get; init; }
    public IReadOnlyList<string>? AllowedTools { get; init; }
    public IReadOnlyList<string>? DisallowedTools { get; init; }
    public bool ListSessions { get; init; }
    public string Resume { get; init; } = "";
    public bool Continue { get; init; }
    public bool NoSession { get; init; }
    public string Export { get; init; } = "";
    public string Output { get; init; } = "";
    public int? ContextWindow { get; init; }
    public string? ThinkingLevel { get; init; }
    public bool Help { get; init; }
    public bool Version { get; init; }

    /// <summary>ToLayer is the top layer of the configuration: what this command line sets.</summary>
    public ConfigLayer ToLayer() => new()
    {
        Model = Model,
        Provider = Provider,
        ContextWindow = ContextWindow,
        ThinkingLevel = ThinkingLevel is null ? null : Configuration.Thinking("--thinking-level", ThinkingLevel),
        NoTools = NoTools,
        NoTui = NoTui,
        NoSkills = NoSkills,
        NoMemory = NoMemory,
        AllowedTools = AllowedTools,
        DisallowedTools = DisallowedTools,
    };

    // A record prints all its properties, and one of them is a key.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(ToLayer());
        return true;
    }
}

/// <summary>CliApp runs the pinet command.</summary>
internal static class CliApp
{
    /// <summary>The version of this build, without the commit the SDK adds to it.</summary>
    internal static string Version =>
        (typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?").Split('+')[0];

    internal const int ExitOk = 0;
    internal const int ExitFailure = 1;
    internal const int ExitUsage = 2;

    internal const string Usage = $"""
        Usage: pinet [flags] [prompt]

        Without a prompt, pinet starts the interactive UI. The settings you always use
        can be kept in ~/.pinet/config.toml; flags win over it.

        Flags:
              --allowed-tools list     only these tools, separated by commas; can be repeated
              --api-key string         API key for this run; an environment variable is safer, because
                                       the shell keeps the command line in its history
          -a, --approve                run tools without asking, for this session (a prompt with -p never asks)
              --base-url string        address to use instead of the provider's own
              --context-window int     how many tokens the model can take; older messages are summarized
                                       before that, 0 = never (default: what the provider says, up to
                                       200000; 128000 when it does not say)
              --continue               resume the most recent session
          -h, --help                   show this help and exit
              --disallowed-tools list  all tools but these; wins over --allowed-tools
              --export string          write the session with this id as Markdown and exit; secrets are hidden
              --list-sessions          list the stored sessions and exit
              --model string           model id to run against (default "{Configuration.DefaultModel}")
              --no-memory              do not use what was remembered or said before, and
                                       remember nothing
              --no-session             do not save this run (with a prompt)
              --no-skills              do not load skills
              --no-tools               disable the built-in file/shell tools
              --no-tui                 use the line-based REPL instead of the full-screen TUI
              --output string          the file for --export; its ending says what: .md, .html, or .jsonl, which
                                       is complete, with nothing hidden
              --output-format string   output format: text | stream-json (default "text")
          -p, --print string           prompt to run in headless print mode
              --protocol string        how to talk to it: openai | openai-responses | anthropic |
                                       gemini-interactions (default: what the provider is known to speak)
              --provider string        who runs the model: openrouter, anthropic, openai, google, ollama, ...; /models
                                       lists all (default: decided by the model id). --model PROVIDER:ID is the same
              --resume string          resume the session with this id
              --thinking-level string  how much the model thinks: off | minimal | low | medium | high | xhigh | max;
                                       a level it does not have becomes the next lower one (default: the
                                       model's own)
              --version                show the version and exit
        """;

    /// <summary>
    /// RunAsync runs the command and returns the process exit code. The API key
    /// is resolved by provider name through credentials (never logged).
    /// </summary>
    internal static async Task<int> RunAsync(
        string[] args, TextWriter stdout, TextWriter stderr, string cwd, CredentialStore credentials,
        CancellationToken cancellationToken = default, Func<InteractiveSetup, int>? interactive = null, string? home = null,
        string? skills = null, Func<InteractiveSetup, Task<int>>? repl = null, Func<string, string?>? getEnv = null)
    {
        if (!TryParse(args, out var options, out var usageError))
        {
            await stderr.WriteLineAsync("pinet: " + usageError);
            await stderr.WriteLineAsync("Run 'pinet --help' for usage.");
            return ExitUsage;
        }
        if (options.Help)
        {
            await stdout.WriteLineAsync(Usage);
            return ExitOk;
        }
        if (options.Version)
        {
            await stdout.WriteLineAsync("pinet " + Version);
            return ExitOk;
        }
        getEnv ??= Environment.GetEnvironmentVariable;
        home ??= HomeDirectory(getEnv);
        var sessionDir = Path.Combine(home, "sessions");
        if (options.ListSessions)
        {
            // A standalone action: print and exit.
            try
            {
                await PrintSessionsAsync(new SessionStore(sessionDir), stdout);
                return ExitOk;
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
        }
        if (options switch
            {
                { Export.Length: > 0, Prompt.Length: > 0 } => "--export cannot be combined with a prompt",
                { Export.Length: 0, Output.Length: > 0 } => "--output is for --export",
                { NoSession: true, Prompt.Length: 0 } => "--no-session needs a prompt",
                _ => null,
            } is { } wrong)
        {
            await stderr.WriteLineAsync("pinet: " + wrong);
            return ExitUsage;
        }
        IReadOnlyList<IAgentTool> tools;
        var files = new FileHistory();
        var schedule = new Schedule();
        var projectId = MemoryStore.ProjectOf(cwd);
        var memories = new MemoryStore(Path.Combine(home, "memory"), projectId);
        var history = new SessionHistory(sessionDir, projectId);
        using var jobs = new BashJobs(); // however this ends, no command is left running
        await using var servers = new McpServers();
        Config settings;
        ModelChoice choice;
        ActiveModel active;
        LoadedFiles<Skill> loadedSkills;
        UserHooks hooks;
        var approvals = new Approvals(new TrustStore(Path.Combine(home, "trust.json")), cwd, options.Approve);
        try
        {
            settings = Configuration.Resolve(
                Configuration.DefaultLayer(), Configuration.LoadFile(Path.Combine(home, "config.toml")),
                Configuration.EnvLayer(getEnv), options.ToLayer());
            choice = ModelChoice.For(settings, options.BaseUrl,
                options.Protocol is { } protocol ? Configuration.Protocol("--protocol", protocol) : null);
            active = new ActiveModel(choice.Model, choice.Settings)
            {
                Directory = new ModelDirectory(credentials, choice.Settings),
                FixedWindow = settings.ContextWindow,
                Thinking = settings.ThinkingLevel,
            };
            UseKeys(credentials, choice.Settings, options.ApiKey, active.ProviderName);
            if (options.NoTools == true && (options.AllowedTools ?? options.DisallowedTools) is not null)
            {
                throw new ArgumentException("--no-tools leaves nothing for --allowed-tools and --disallowed-tools to choose from");
            }
            loadedSkills = settings.NoSkills ? new([], []) : Skill.LoadDirectory(skills ?? SkillsDirectory(getEnv));
            if (!settings.NoTools && options.Export.Length == 0 && (options.Prompt.Length > 0 || (settings.NoTui ? repl is not null : interactive is not null)))
            {
                await servers.StartAsync(
                    settings.McpServers.Where(s => ToolPolicy.MayUse(s.Name, settings.AllowedTools, settings.DisallowedTools))
                        .Select(s => new McpClient(s, Directory.Exists(home) ? home : cwd, cwd, Version, credentials.VariablesInUse)),
                    text => stderr.WriteLine("pinet: " + text), cancellationToken);
            }
            tools = ToolPolicy.Apply(
                [
                    .. BuiltinTools(cwd, settings.NoTools, credentials.VariablesInUse, options.Prompt.Length == 0 ? files : null, jobs, credentials.GetApiKeyAsync, loadedSkills.Items, SubAgentsAtOnce(getEnv)),
                    .. settings.NoTools ? [] : schedule.Tools(),
                    .. settings.NoTools ? [] : MemoryTool.For(memories, text => SecretRedactor.Scrub(text, SecretsOf(credentials))),
                    .. settings.NoTools ? [] : new[] { new SessionSearchTool(history) },
                    .. servers.Tools,
                ],
                settings.NoTools ? null : settings.AllowedTools, settings.NoTools ? null : settings.DisallowedTools,
                [.. settings.McpServers.Select(s => s.Name).Where(n => servers.Tools.All(t => !t.Name.StartsWith(McpTool.PrefixFor(n), StringComparison.Ordinal)))]);
            approvals.AlsoFree = [.. servers.Tools.Where(t => t.IsFree).Select(t => t.Name)];
            // Only now, so that a list of tools can name what is not there: the skill tool
            // before there is a skill, reminders with -p, which ends with the answer. With -p
            // nobody would see either what is remembered, and a page or file could have asked for it.
            tools = [.. tools.Where(t => t is not SkillTool { Offered.Count: 0 } && (options.Prompt.Length == 0 || t is not ScheduleTool)
                && (t is not MemoryTool || !settings.NoMemory && (options.Prompt.Length == 0 || t is MemorySearchTool && memories.Load().Items.Count > 0
                    || t is SessionSearchTool && history.Sessions().Count > 0)))];
            IReadOnlyList<Hook> project = [];
            string? unusable = null;
            try
            {
                project = Configuration.LoadProjectHooks(UserHooks.ProjectFile(cwd));
            }
            catch (ConfigException e) when (!approvals.IsTrusted)
            {
                // In a trusted folder pinet ends here: a hook may forbid what is about to
                // happen. Elsewhere they would not run in any case.
                unusable = e.Message;
            }
            hooks = new UserHooks(settings.Hooks, project, approvals, cwd, credentials.VariablesInUse) { Unusable = unusable };
        }
        catch (Exception e) when (e is ArgumentException or ConfigException)
        {
            foreach (var notice in servers.Notices) // it can be why there is no such tool
            {
                await stderr.WriteLineAsync("pinet: " + notice);
            }
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitUsage;
        }
        catch (OperationCanceledException)
        {
            return ExitFailure; // Ctrl+C while it waited for a server
        }
        if (options.Export.Length > 0)
        {
            // Not earlier: config.toml can name variables that hold keys to hide.
            return await ExportAsync(options, sessionDir, cwd, credentials, stdout, stderr);
        }
        if (options.Prompt.Length == 0)
        {
            // No prompt + an interactive terminal → the TUI (US-022). Program
            // passes `interactive` only when stdout is a terminal; with a pipe or
            // in CI there is nothing to run and nothing to interact with. The REPL
            // needs no terminal, but only runs when asked for.
            Func<InteractiveSetup, Task<int>>? frontEnd = settings.NoTui ? repl
                : interactive is null ? null
                : setup => Task.FromResult(interactive(setup));
            if (frontEnd is null)
            {
                await stderr.WriteLineAsync("pinet: no prompt (use -p \"...\" or positional args)");
                return ExitUsage;
            }
            string interactivePrompt;
            try
            {
                interactivePrompt = BuildSystemPrompt(cwd);
            }
            catch (IOException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
            InteractiveSession session;
            try
            {
                session = OpenSession(options, sessionDir, active, interactivePrompt, tools, projectId);
                history.Current = () => session.Header.Id;
                session.Files = files;
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
            var counts = new Counts();
            var (slash, notices) = SessionCommands.Load(
                Path.Combine(home, "commands"), loadedSkills, active, approvals, session,
                () => SessionExport.For(credentials), cwd, jobs, credentials, counts);
            hooks.SessionId = () => session.Header.Id;
            hooks.Resumed = session.Context.Messages.Count > 0;
            hooks.Add(slash);
            var goals = new Goals();
            goals.Add(slash, tools.Count > 0);
            var asides = new Asides();
            asides.Add(slash, () => session.Header.Id);
            RemindersCommand.Add(slash, schedule);
            MemoryCommand.Add(slash, memories);
            HistoryCommand.Add(slash, history, active);
            servers.Add(slash, [.. tools.Select(t => t.Name)]);
            notices = [.. notices, .. servers.Notices, .. hooks.Notices([.. tools.Select(t => t.Name)])];
            if (tools.Count > 0 && approvals.StartNotice is { } asks)
            {
                notices = [asks, .. notices];
            }
            var exit = await frontEnd(new InteractiveSetup(active, tools, credentials, session, slash, approvals, notices, cwd) { Jobs = jobs, Counts = counts, Hooks = hooks, Goals = goals, Asides = asides, Schedule = schedule });
            await hooks.EndAsync(SecretsOf(credentials), hook => stderr.WriteLine("pinet: " + RunReader.HookLine(hook)));
            return exit;
        }

        HeadlessMode mode;
        switch (options.OutputFormat)
        {
            case "text" or "":
                mode = HeadlessMode.Print;
                break;
            case "stream-json":
                mode = HeadlessMode.StreamJson;
                break;
            default:
                await stderr.WriteLineAsync($"pinet: unknown --output-format \"{options.OutputFormat}\" (want text|stream-json)");
                return ExitUsage;
        }

        string systemPrompt;
        try
        {
            systemPrompt = BuildSystemPrompt(cwd);
        }
        catch (IOException e)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitFailure;
        }

        InteractiveSession? saved = null;
        try
        {
            if (!options.NoSession || options.Continue || options.Resume.Length > 0)
            {
                saved = OpenSession(options, sessionDir, active, systemPrompt, tools, projectId);
                history.Current = () => saved?.Header.Id;
            }
        }
        catch (SessionException e)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            if (options.Continue || options.Resume.Length > 0)
            {
                return ExitFailure;
            }
            // Where nothing can be written, as in some containers, it still answers.
        }
        hooks.Resumed = saved?.Context.Messages.Count > 0;
        UserMessage question;
        var agentContext = saved?.Context ?? new AgentContext { SystemPrompt = systemPrompt, Tools = [.. tools] };
        try
        {
            if (options.Prompt.Contains("@image:", StringComparison.Ordinal) || options.Prompt.Contains("![", StringComparison.Ordinal))
            {
                await active.LoadAsync(cancellationToken); // whether the model can see
            }
            agentContext.Messages.Add(question = new PromptImages(cwd, () => active.ImageObjection, () => Clipboard.For(_ => false).ReadImage?.Invoke())
                .Load(options.Prompt, options.Prompt).ToMessage());
        }
        catch (ArgumentException e)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitFailure;
        }
        if (options.NoSession)
        {
            saved = null;
        }
        if (settings.ThinkingLevel is not null)
        {
            await active.LoadAsync(cancellationToken); // which levels the model has
        }
        var loop = active.NewLoop(credentials);
        hooks.SessionId = () => saved?.Header.Id;
        foreach (var notice in servers.Notices.Concat(hooks.Notices([.. tools.Select(t => t.Name)])))
        {
            await stderr.WriteLineAsync("pinet: " + notice);
        }
        var config = new HeadlessConfig
        {
            Observe = ev =>
            {
                if ((ev is ToolExecutionUpdateEvent { PartialResult.Details: SubAgentProgress of } ? of.Event : ev) is HookEvent hook)
                {
                    stderr.WriteLine("pinet: " + RunReader.HookLine(hook));
                }
            },
            Mode = mode,
            Out = stdout,
            SessionId = saved?.Header.Id,
            Run = new RunConfig
            {
                Loop = loop,
                Batch = NewBatch(WithSubAgents(tools, credentials, loop, cwd, hooks: hooks), credentials, hooks: hooks),
                Reminders = NewReminders(jobs, tools),
                BeforeFirstRequest = hooks.Before(SecretsOf(credentials), question),
                OnStop = hooks.Stop(SecretsOf(credentials), HookEvents.Stop),
            },
        };

        try
        {
            await Headless.RunAsync(agentContext, config, cancellationToken);
            return ExitOk;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitFailure;
        }
        finally
        {
            // A failed run too, as in the UI: --continue can go on from it. The exit
            // code is that of the answer.
            try
            {
                if (agentContext.Messages.Count > 0) // a hook can refuse the first prompt
                {
                    saved?.Save(active.Model, active.ProviderName);
                }
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
            }
            await hooks.EndAsync(SecretsOf(credentials), hook => stderr.WriteLine("pinet: " + RunReader.HookLine(hook)));
        }
    }

    // OpenSession is the session of --resume or --continue, or else a new one.
    private static InteractiveSession OpenSession(
        CliOptions options, string directory, ActiveModel active, string systemPrompt, IReadOnlyList<IAgentTool> tools, string project)
    {
        var store = new SessionStore(directory);
        var id = options.Resume;
        if (id.Length == 0 && options.Continue)
        {
            // --continue is --resume with the most recently updated id.
            id = store.List() is [var latest, ..] ? latest.Id : throw new SessionException("no sessions to continue");
        }
        return id.Length > 0
            ? InteractiveSession.Resume(store, id, systemPrompt, tools, project)
            : InteractiveSession.Create(store, active.Model, active.ProviderName, systemPrompt, tools, project);
    }

    private static async Task<int> ExportAsync(
        CliOptions options, string sessions, string cwd, CredentialStore credentials, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            var (header, tree) = new SessionStore(sessions).LoadTree(options.Export);
            var export = SessionExport.For(credentials);
            if (options.Output.Length == 0)
            {
                await stdout.WriteAsync(export.Markdown(header, tree));
            }
            else
            {
                // On stderr, as every word that is not the document.
                await stderr.WriteLineAsync(export.ToFile(Path.GetFullPath(options.Output, Path.GetFullPath(cwd)), header, tree));
            }
            return ExitOk;
        }
        catch (Exception e) when (e is SessionException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitFailure;
        }
    }

    /// <summary>
    /// HomeDirectory holds pinet's own files (sessions/, commands/): $PINET_HOME,
    /// or ~/.pinet when it is not set.
    /// </summary>
    internal static string HomeDirectory(Func<string, string?> getEnv) =>
        getEnv("PINET_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pinet");

    /// <summary>
    /// SkillsDirectory holds the skills, a place shared with other agents:
    /// $PINET_SKILLS_DIR, or ~/.agents/skills when it is not set.
    /// </summary>
    internal static string SkillsDirectory(Func<string, string?> getEnv) =>
        getEnv("PINET_SKILLS_DIR") is { Length: > 0 } skills
            ? skills
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "skills");

    // PrintSessionsAsync lists the stored sessions, most recent first.
    private static async Task PrintSessionsAsync(SessionStore store, TextWriter stdout)
    {
        var headers = store.List();
        if (headers.Count == 0)
        {
            await stdout.WriteLineAsync("no sessions");
        }
        foreach (var h in headers)
        {
            var updated = h.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            await stdout.WriteLineAsync($"{h.Id}\t{updated}\t{h.Model}\t{Approvals.Visible(h.Title ?? "")}");
        }
    }

    /// <summary>
    /// BuildSystemPrompt is the CLI's prompt: Root = WorkingDir = cwd, as pigo
    /// does, so only the working directory's own AGENTS.md is read, never one in
    /// a parent such as the home folder.
    /// </summary>
    internal static string BuildSystemPrompt(string cwd, string baseInstruction = "") =>
        SystemPrompt.Build(new PromptConfig { WorkingDir = cwd, Root = cwd, BaseInstruction = baseInstruction });

    /// <summary>SubAgentsAtOnce is $PINET_MAX_SUBAGENTS, for providers that allow few requests at a time.</summary>
    /// <exception cref="ArgumentException">It is not a number from 1 to 16. (pigo takes 4 then, and says nothing.)</exception>
    internal static int SubAgentsAtOnce(Func<string, string?> getEnv) =>
        getEnv("PINET_MAX_SUBAGENTS") is not { Length: > 0 } value ? TaskTool.DefaultAtOnce
            : int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 16 ? number
            : throw new ArgumentException($"PINET_MAX_SUBAGENTS: \"{value}\" is not a number from 1 to 16");

    /// <summary>
    /// TryParse reads the flags with the rules of Go's spf13/pflag (POSIX/GNU
    /// style, article 38): long flags take two dashes, as "--name value" or
    /// "--name=value"; -p is short for --print and may touch its value, as in
    /// "-phi"; boolean flags take a value only after "="; flags may come before
    /// or after the prompt, and everything after "--" is prompt. The arguments
    /// that are not flags are joined into the prompt when -p is not given.
    /// </summary>
    internal static bool TryParse(string[] args, out CliOptions options, out string error)
    {
        options = new CliOptions();
        error = "";
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                positional.AddRange(args[(i + 1)..]);
                break;
            }
            if (arg == "-approve" || arg.StartsWith("-approve=", StringComparison.Ordinal))
            {
                // By the rules this is -a and -p with the prompt "prove".
                error = "-approve is not a flag: write --approve or -a";
                return false;
            }
            if (arg.Length > 2 && arg[..2] == "-a" && arg[2] != '=')
            {
                // Short flags can be joined: "-ap hi" is "-a -p hi".
                options = options with { Approve = true };
                args = [.. args[..i], "-" + arg[2..], .. args[(i + 1)..]];
                arg = args[i];
            }
            if (arg.Length < 2 || arg[0] != '-')
            {
                positional.Add(arg);
                continue;
            }

            string name;
            string? value;
            string label; // how an error names the flag
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = arg.IndexOf('=');
                name = eq < 0 ? arg[2..] : arg[2..eq];
                value = eq < 0 ? null : arg[(eq + 1)..];
                label = "--" + name;
                if (name.Length == 0 || name[0] == '-')
                {
                    error = "bad flag syntax: " + arg;
                    return false;
                }
            }
            else if (arg == "-print" || arg.StartsWith("-print=", StringComparison.Ordinal))
            {
                // By the rules this is -p with the value "rint". It is also how
                // --print could be written before article 38, and running a
                // wrong prompt without a word is worse than an error.
                error = "-print is not a flag: write --print or -p";
                return false;
            }
            else if (arg[1] is 'p' or 'h' or 'a')
            {
                name = arg[1] switch { 'p' => "print", 'h' => "help", _ => "approve" };
                // "-p=x" is x, but "-p=" is the value "=", as in pflag.
                value = arg.Length == 2 ? null : arg.Length > 3 && arg[2] == '=' ? arg[3..] : arg[2..];
                label = $"'{arg[1]}' in {arg}";
            }
            else
            {
                error = $"unknown shorthand flag: '{arg[1]}' in {arg}";
                return false;
            }

            if (name == "help")
            {
                options = options with { Help = true };
                return true; // nothing after it matters
            }
            if (name == "version")
            {
                options = options with { Version = true };
                return true;
            }
            if (name is "no-tools" or "no-tui" or "no-skills" or "no-memory" or "approve" or "list-sessions" or "continue" or "no-session")
            {
                if (ParseBool(value ?? "true") is not { } on)
                {
                    error = $"invalid argument \"{value}\" for \"{label}\" flag: not a boolean";
                    return false;
                }
                options = name switch
                {
                    "no-tools" => options with { NoTools = on },
                    "no-skills" => options with { NoSkills = on },
                    "no-memory" => options with { NoMemory = on },
                    "approve" => options with { Approve = on },
                    "no-tui" => options with { NoTui = on },
                    "no-session" => options with { NoSession = on },
                    "list-sessions" => options with { ListSessions = on },
                    _ => options with { Continue = on },
                };
                continue;
            }
            if (name is not ("print" or "model" or "provider" or "api-key" or "base-url" or "protocol" or "output-format" or "resume" or "export" or "output" or "allowed-tools" or "disallowed-tools" or "context-window" or "thinking-level"))
            {
                error = "unknown flag: " + label;
                return false;
            }
            if (value is null)
            {
                if (i + 1 >= args.Length)
                {
                    error = "flag needs an argument: " + label;
                    return false;
                }
                value = args[++i];
            }
            if (name == "api-key" && string.IsNullOrWhiteSpace(value))
            {
                // Mostly --api-key "$KEY" with a variable that is not set.
                error = "the value of --api-key is empty";
                return false;
            }
            var window = 0;
            if (name == "context-window" && !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out window))
            {
                error = $"invalid argument \"{value}\" for \"{label}\" flag: not a number of tokens";
                return false;
            }
            options = name switch
            {
                "context-window" => options with { ContextWindow = window },
                "thinking-level" => options with { ThinkingLevel = value },
                "print" => options with { Prompt = value },
                "model" => options with { Model = value },
                "provider" => options with { Provider = value },
                "protocol" => options with { Protocol = value },
                "api-key" => options with { ApiKey = value },
                "base-url" => options with { BaseUrl = value.TrimEnd('/') },
                "resume" => options with { Resume = value },
                "export" => options with { Export = value },
                "output" => options with { Output = value },
                "allowed-tools" => options with { AllowedTools = [.. options.AllowedTools ?? [], value] },
                "disallowed-tools" => options with { DisallowedTools = [.. options.DisallowedTools ?? [], value] },
                _ => options with { OutputFormat = value },
            };
        }
        // A prompt may also be supplied as positional args.
        if (options.Prompt.Length == 0)
        {
            options = options with { Prompt = string.Join(" ", positional).Trim() };
        }
        return true;
    }

    // ParseBool accepts what Go's strconv.ParseBool does.
    private static bool? ParseBool(string text) => text switch
    {
        "1" or "t" or "T" or "true" or "TRUE" or "True" => true,
        "0" or "f" or "F" or "false" or "FALSE" or "False" => false,
        _ => null,
    };

    // UseKeys tells the store about --api-key, which is for the provider pinet
    // starts with, and about the providers and variables named in config.toml.
    private static void UseKeys(
        CredentialStore credentials, IReadOnlyDictionary<string, ProviderSettings> settings, string? apiKey, string providerName)
    {
        foreach (var (name, provider) in settings)
        {
            credentials.Use(name);
            if (provider.ApiKeyEnv is { } variable)
            {
                credentials.UseVariable(name, variable);
            }
        }
        credentials.Use(providerName);
        credentials.Use("tavily"); // for websearch
        credentials.Use("brave");
        if (apiKey is not null)
        {
            credentials.UseKey(providerName, apiKey.Trim());
        }
    }

    /// <summary>
    /// NewStreamFn is the provider's stream, with an error of its own when the
    /// variable named in config.toml is not set: the provider only knows the usual
    /// names and would tell the user to set the wrong one.
    /// </summary>
    internal static StreamFn NewStreamFn(IProvider provider, string providerName, CredentialStore credentials)
    {
        var stream = provider.AsStreamFn();
        return (model, context, config, cancellationToken) =>
            config.ApiKey.Length == 0 && credentials.ChosenVariable(providerName) is { } variable
                ? throw Providers.MissingApiKey(providerName, variable)
                : stream(model, context, config, cancellationToken);
    }

    /// <summary>
    /// NewBatch is the tool setup both modes share: the registry, and a gate that
    /// scrubs secrets from every result, so that a key a tool comes across is
    /// neither sent to the model nor saved in the session (33.1; pigo has the
    /// gate but never connects it). approve, when given, has the last word on
    /// whether a call may run; without it, as in headless mode, nobody is asked.
    /// </summary>
    internal static BatchConfig NewBatch(IReadOnlyList<IAgentTool> tools, CredentialStore credentials, BeforeToolCallFunc? approve = null, UserHooks? hooks = null)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        var gate = new SandboxGate { Secrets = SecretsOf(credentials) };
        var user = hooks?.For(gate.Secrets);
        return new BatchConfig
        {
            Executor = new ToolExecutorConfig
            {
                Registry = registry,
                // The gate first: there is no point in asking about a call it blocks.
                BeforeToolCall = approve is null ? gate.BeforeToolCallAsync
                    : async (call, ct) => await gate.BeforeToolCallAsync(call, ct) ?? await approve(call, ct),
                AfterToolCall = gate.AfterToolCallAsync,
                PreToolUse = user is null ? null : user.BeforeAsync,
                PostToolUse = user is null ? null : user.AfterAsync,
            },
        };
    }

    /// <summary>
    /// WithSubAgents is tools for one run, with a task tool that works. A sub-agent
    /// has the model and the tools of the run, without the task tool, so it cannot
    /// start others. approve makes the check for its calls; the questions go out on
    /// the sub-agent's own stream and from there to the run's.
    /// </summary>
    internal static IReadOnlyList<IAgentTool> WithSubAgents(
        IReadOnlyList<IAgentTool> tools, CredentialStore credentials, LoopConfig loop, string cwd, Func<EmitFunc, BeforeToolCallFunc>? approve = null, UserHooks? hooks = null)
    {
        IReadOnlyList<IAgentTool> childTools = [.. tools.Where(t => t is not (TaskTool or BashOutputTool or KillBashTool or ScheduleTool or MemoryTool)).Select(t => t is BashTool bash ? bash.WithoutJobs() : t)];
        return [.. tools.Select(t => t is not TaskTool task ? t : task.For(() => new SubAgentSpec
        {
            Name = task.Name,
            Description = task.Description,
            SystemPrompt = BuildSystemPrompt(cwd, TaskTool.BaseInstruction),
            Tools = childTools,
            NewRunConfig = emit => new RunConfig
            {
                Loop = loop,
                Batch = NewBatch(childTools, credentials, approve?.Invoke(emit), hooks),
                Reminders = NewReminders(null, childTools),
                OnStop = hooks?.Stop(SecretsOf(credentials), HookEvents.SubagentStop),
            },
        }))];
    }

    /// <summary>NewReminders is what both modes tell the model by themselves. A sub-agent has no jobs.</summary>
    internal static IReadOnlyList<ReminderSource> NewReminders(BashJobs? jobs, IReadOnlyList<IAgentTool> tools) =>
        [.. tools.OfType<SkillTool>().Select(Reminders.Skills), .. tools.OfType<MemorySearchTool>().Select(t => Reminders.Memories(t.Store)), .. jobs is null ? Array.Empty<ReminderSource>() : [Reminders.Jobs(jobs)], Reminders.Todo];

    /// <summary>SecretsOf are the keys in credentials, to be hidden wherever they turn up.</summary>
    internal static SecretRegistry SecretsOf(CredentialStore credentials)
    {
        var secrets = new SecretRegistry();
        foreach (var (name, value) in credentials.KnownSecrets())
        {
            secrets.Register(name, value);
        }
        return secrets;
    }

    /// <summary>
    /// BuiltinTools returns the default file/shell tool set rooted at cwd, or
    /// none when tools are disabled. Commands do not inherit hiddenVariables, which
    /// hold API keys; the list is read before every command.
    /// </summary>
    internal static IReadOnlyList<IAgentTool> BuiltinTools(string cwd, bool disabled, IReadOnlyCollection<string>? hiddenVariables = null, FileHistory? history = null, BashJobs? jobs = null,
        Func<string, CancellationToken, ValueTask<string>>? getKey = null, IReadOnlyList<Skill>? skills = null, int subAgentsAtOnce = TaskTool.DefaultAtOnce) =>
        disabled
            ? []
            :
            [
                new ReadTool { Root = cwd, AlsoReadable = [.. (skills ?? []).Select(s => s.Folder).OfType<string>()] },
                new WriteTool { Root = cwd, History = history },
                new EditTool { Root = cwd, History = history },
                new GrepTool { Root = cwd },
                new FindTool { Root = cwd },
                new BashTool { Dir = cwd, HiddenEnvironment = hiddenVariables ?? [], Jobs = jobs ??= new() },
                new BashOutputTool(jobs),
                new KillBashTool(jobs),
                new WebFetchTool(),
                new WebSearchTool(getKey ?? ((_, _) => ValueTask.FromResult(""))),
                new TodoTool(),
                new SkillTool(skills ?? []),
                new TaskTool(subAgentsAtOnce),
            ];
}
