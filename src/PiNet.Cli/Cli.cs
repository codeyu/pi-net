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
    public string? ApiKey { get; init; }
    public string OutputFormat { get; init; } = "text";
    public bool? NoTools { get; init; }
    public bool? NoTui { get; init; }
    public bool? NoSkills { get; init; }
    public bool Approve { get; init; }
    public IReadOnlyList<string>? AllowedTools { get; init; }
    public IReadOnlyList<string>? DisallowedTools { get; init; }
    public bool ListSessions { get; init; }
    public string Resume { get; init; } = "";
    public bool Continue { get; init; }
    public int? ContextWindow { get; init; }
    public bool Help { get; init; }
    public bool Version { get; init; }

    /// <summary>ToLayer is the top layer of the configuration: what this command line sets.</summary>
    public ConfigLayer ToLayer() => new()
    {
        Model = Model,
        Provider = Provider,
        ContextWindow = ContextWindow,
        NoTools = NoTools,
        NoTui = NoTui,
        NoSkills = NoSkills,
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
              --base-url string        OpenAI-compatible endpoint to use instead of the provider's own
              --context-window int     how many tokens the model can take; older messages are summarized
                                       before that, 0 = never (default 128000)
              --continue               resume the most recent interactive session
          -h, --help                   show this help and exit
              --disallowed-tools list  all tools but these; wins over --allowed-tools
              --list-sessions          list stored interactive sessions and exit
              --model string           model id to run against (default "{Configuration.DefaultModel}")
              --no-skills              do not load skills
              --no-tools               disable the built-in file/shell tools
              --no-tui                 use the line-based REPL instead of the full-screen TUI
              --output-format string   output format: text | stream-json (default "text")
          -p, --print string           prompt to run in headless print mode
              --provider string        who runs the model: openrouter | nvidia | ollama (default: decided by the
                                       model id)
              --resume string          resume the interactive session with this id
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
        if (options.Prompt.Length > 0 && (options.Continue || options.Resume.Length > 0))
        {
            // pigo ignores the flag here and answers without the history.
            await stderr.WriteLineAsync("pinet: --resume and --continue open the interactive UI and cannot be combined with a prompt");
            return ExitUsage;
        }
        IReadOnlyList<IAgentTool> tools;
        Config settings;
        IProvider provider;
        string model, providerName, wireId;
        try
        {
            settings = Configuration.Resolve(
                Configuration.DefaultLayer(), Configuration.LoadFile(Path.Combine(home, "config.toml")),
                Configuration.EnvLayer(getEnv), options.ToLayer());
            model = QualifyModel(settings, options.BaseUrl);
            (provider, providerName, wireId) = ResolveProvider(model, options.BaseUrl, settings.Providers);
            UseKeys(credentials, settings.Providers, options.ApiKey, providerName);
            if (options.NoTools == true && (options.AllowedTools ?? options.DisallowedTools) is not null)
            {
                throw new ArgumentException("--no-tools leaves nothing for --allowed-tools and --disallowed-tools to choose from");
            }
            // /model can change the provider later, so an interactive session keeps the
            // keys of all of them from commands, not only the one in use now.
            tools = ToolPolicy.Apply(
                BuiltinTools(cwd, settings.NoTools,
                    [.. (options.Prompt.Length == 0 ? ProviderNames : [providerName]).SelectMany(credentials.VariablesFor)]),
                settings.NoTools ? null : settings.AllowedTools, settings.NoTools ? null : settings.DisallowedTools);
        }
        catch (Exception e) when (e is ArgumentException or ConfigException)
        {
            await stderr.WriteLineAsync("pinet: " + e.Message);
            return ExitUsage;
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
            var active = new ActiveModel(model, options.BaseUrl, settings.Providers);
            var approvals = new Approvals(new TrustStore(Path.Combine(home, "trust.json")), cwd, options.Approve);
            InteractiveSession session;
            try
            {
                var store = new SessionStore(sessionDir);
                var resumeId = options.Resume;
                if (resumeId.Length == 0 && options.Continue)
                {
                    // --continue is --resume with the most recently updated id.
                    resumeId = store.List() is [var latest, ..] ? latest.Id : throw new SessionException("no sessions to continue");
                }
                session = resumeId.Length > 0
                    ? InteractiveSession.Resume(store, resumeId, interactivePrompt, tools)
                    : InteractiveSession.Create(store, model, active.ProviderName, interactivePrompt, tools);
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
            var (slash, notices) = SessionCommands.Load(
                Path.Combine(home, "commands"), settings.NoSkills ? null : skills ?? SkillsDirectory(getEnv), active, approvals);
            if (tools.Count > 0 && approvals.StartNotice is { } asks)
            {
                notices = [asks, .. notices];
            }
            return await frontEnd(new InteractiveSetup(active, tools, credentials, session, slash, approvals, notices, settings.ContextWindow, cwd));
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

        var agentContext = new AgentContext
        {
            SystemPrompt = systemPrompt,
            Messages = [new UserMessage([new TextContent(options.Prompt)])],
            Tools = [.. tools],
        };
        var config = new HeadlessConfig
        {
            Mode = mode,
            Out = stdout,
            Run = new RunConfig
            {
                Loop = new LoopConfig
                {
                    Model = wireId,
                    Provider = providerName,
                    Stream = NewStreamFn(provider, providerName, credentials),
                    GetApiKey = credentials.GetApiKeyAsync,
                    ContextWindow = settings.ContextWindow,
                },
                Batch = NewBatch(tools, credentials),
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
            await stdout.WriteLineAsync($"{h.Id}\t{updated}\t{h.Model}");
        }
    }

    /// <summary>
    /// BuildSystemPrompt is the CLI's prompt: Root = WorkingDir = cwd, as pigo
    /// does, so only the working directory's own AGENTS.md is read, never one in
    /// a parent such as the home folder.
    /// </summary>
    internal static string BuildSystemPrompt(string cwd) =>
        SystemPrompt.Build(new PromptConfig { WorkingDir = cwd, Root = cwd });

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
            if (name is "no-tools" or "no-tui" or "no-skills" or "approve" or "list-sessions" or "continue")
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
                    "approve" => options with { Approve = on },
                    "no-tui" => options with { NoTui = on },
                    "list-sessions" => options with { ListSessions = on },
                    _ => options with { Continue = on },
                };
                continue;
            }
            if (name is not ("print" or "model" or "provider" or "api-key" or "base-url" or "output-format" or "resume" or "allowed-tools" or "disallowed-tools" or "context-window"))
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
                "print" => options with { Prompt = value },
                "model" => options with { Model = value },
                "provider" => options with { Provider = value },
                "api-key" => options with { ApiKey = value },
                "base-url" => options with { BaseUrl = value.TrimEnd('/') },
                "resume" => options with { Resume = value },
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

    /// <summary>ProviderNames are the providers ResolveProvider can choose.</summary>
    internal static readonly string[] ProviderNames = ["openrouter", "nvidia", "ollama"];

    /// <summary>
    /// ResolveProvider maps a model id to the provider that serves it, and to the
    /// id that provider knows the model by (WireId):
    /// <list type="number">
    /// <item>"ollama/NAME" is NAME on the local Ollama gateway;</item>
    /// <item>"nvidia/ORG/NAME" is ORG/NAME on NVIDIA. With one slash, as in
    /// "nvidia/nemotron-3-super-120b-a12b", nvidia is the maker of a model on
    /// OpenRouter (pigo sends these to NVIDIA too);</item>
    /// <item>any id, when the base URL has Ollama's port, is a model there;</item>
    /// <item>everything else is on OpenRouter.</item>
    /// </list>
    /// baseUrl is --base-url. Without it the provider's own base_url from
    /// config.toml is used, which has no part in the choice of the provider.
    /// </summary>
    internal static (IProvider Provider, string Name, string WireId) ResolveProvider(
        string model, string baseUrl, IReadOnlyDictionary<string, ProviderSettings>? settings = null)
    {
        const string ollama = "ollama/", nvidia = "nvidia/";
        if (model.StartsWith(ollama, StringComparison.Ordinal))
        {
            return Ollama(model[ollama.Length..]);
        }
        if (model.StartsWith(nvidia, StringComparison.Ordinal) && model.IndexOf('/', nvidia.Length) > 0)
        {
            var id = model[nvidia.Length..];
            return (Providers.Nvidia(AddressOf("nvidia", baseUrl, settings), [new Model { Provider = "nvidia", Id = id }]), "nvidia", id);
        }
        if (baseUrl.Contains("11434", StringComparison.Ordinal))
        {
            return Ollama(model);
        }
        return (Providers.OpenRouter(AddressOf("openrouter", baseUrl, settings), [new Model { Provider = "openrouter", Id = model }]), "openrouter", model);

        (IProvider, string, string) Ollama(string id) =>
            (Providers.Ollama(AddressOf("ollama", baseUrl, settings), [new Model { Provider = "ollama", Id = id }]), "ollama", id);
    }

    /// <summary>AddressOf is the server to use for a provider; empty means its default.</summary>
    internal static string AddressOf(string provider, string baseUrl, IReadOnlyDictionary<string, ProviderSettings>? settings) =>
        baseUrl.Length > 0 ? baseUrl : settings?.GetValueOrDefault(provider)?.BaseUrl ?? "";

    /// <summary>
    /// QualifyModel is the model id with the chosen provider written into it, in
    /// the notation of <see cref="ResolveProvider"/>: --provider nvidia --model
    /// z-ai/glm-5.3-flash is nvidia/z-ai/glm-5.3-flash. So the rest of pinet, the
    /// session file and /model have one way to say which model it is.
    /// </summary>
    /// <exception cref="ConfigException">The provider is unknown or cannot run the model.</exception>
    internal static string QualifyModel(Config config, string baseUrl)
    {
        foreach (var name in config.Providers.Keys)
        {
            RequireKnown(name);
        }
        var (model, provider) = (config.Model, config.Provider);
        if (provider.Length == 0)
        {
            return model;
        }
        RequireKnown(provider);
        if (model == Configuration.DefaultModel && provider != "openrouter")
        {
            throw new ConfigException($"provider {provider} needs a model: add --model, or model = \"...\" to config.toml");
        }
        if (ResolveProvider(model, baseUrl).Name == provider)
        {
            return model;
        }
        var qualified = provider + "/" + model;
        return provider != "openrouter" && ResolveProvider(qualified, baseUrl).Name == provider
            ? qualified
            : throw new ConfigException($"\"{model}\" is not a model id of provider {provider}"
                + (provider == "nvidia" ? ": they look like maker/name" : baseUrl.Length > 0 ? $" at {baseUrl}" : ""));

        static void RequireKnown(string name)
        {
            if (!ProviderNames.Contains(name))
            {
                throw new ConfigException($"unknown provider \"{name}\" (there are: {string.Join(", ", ProviderNames)})");
            }
        }
    }

    // UseKeys tells the store about --api-key, which is for the provider pinet
    // starts with, and about the variables named in config.toml.
    private static void UseKeys(
        CredentialStore credentials, IReadOnlyDictionary<string, ProviderSettings> settings, string? apiKey, string providerName)
    {
        foreach (var (name, provider) in settings)
        {
            if (provider.ApiKeyEnv is { } variable)
            {
                RequireKeys(name, "api_key_env");
                credentials.UseVariable(name, variable);
            }
        }
        if (apiKey is not null)
        {
            RequireKeys(providerName, "--api-key");
            credentials.UseKey(providerName, apiKey.Trim());
        }

        static void RequireKeys(string name, string setting)
        {
            if (name == "ollama")
            {
                throw new ConfigException($"{setting} has no effect with ollama: pinet sends it no key");
            }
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
    internal static BatchConfig NewBatch(IReadOnlyList<IAgentTool> tools, CredentialStore credentials, BeforeToolCallFunc? approve = null)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        var secrets = new SecretRegistry();
        foreach (var (name, value) in credentials.KnownSecrets())
        {
            secrets.Register(name, value);
        }
        var gate = new SandboxGate { Secrets = secrets };
        return new BatchConfig
        {
            Executor = new ToolExecutorConfig
            {
                Registry = registry,
                // The gate first: there is no point in asking about a call it blocks.
                BeforeToolCall = approve is null ? gate.BeforeToolCallAsync
                    : async (call, ct) => await gate.BeforeToolCallAsync(call, ct) ?? await approve(call, ct),
                AfterToolCall = gate.AfterToolCallAsync,
            },
        };
    }

    /// <summary>
    /// BuiltinTools returns the default file/shell tool set rooted at cwd, or
    /// none when tools are disabled. Commands do not inherit hiddenVariables, which
    /// hold API keys.
    /// </summary>
    internal static IReadOnlyList<IAgentTool> BuiltinTools(string cwd, bool disabled, params string[] hiddenVariables) =>
        disabled
            ? []
            :
            [
                new ReadTool { Root = cwd },
                new WriteTool { Root = cwd },
                new EditTool { Root = cwd },
                new GrepTool { Root = cwd },
                new FindTool { Root = cwd },
                new BashTool { Dir = cwd, HiddenEnvironment = [.. hiddenVariables] },
            ];
}
