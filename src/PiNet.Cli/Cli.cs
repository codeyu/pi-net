// This file holds the CLI's logic, kept out of Program.cs so tests can run it
// in-process with their own writers, working directory and credential store
// (Go: cmd/pigo/main.go, which is not unit tested).

using System.Globalization;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>CliOptions are the parsed command-line flags.</summary>
internal sealed record CliOptions
{
    public string Prompt { get; init; } = "";
    public string Model { get; init; } = Configuration.DefaultModel;
    public string BaseUrl { get; init; } = "";
    public string OutputFormat { get; init; } = "text";
    public bool NoTools { get; init; }
    public bool NoTui { get; init; }
    public bool ListSessions { get; init; }
    public string Resume { get; init; } = "";
    public bool Continue { get; init; }
    public bool Help { get; init; }
}

/// <summary>CliApp runs the pinet command.</summary>
internal static class CliApp
{
    internal const int ExitOk = 0;
    internal const int ExitFailure = 1;
    internal const int ExitUsage = 2;

    internal const string Usage = $"""
        Usage: pinet [flags] [prompt]

        Without a prompt, pinet starts the interactive UI.

        Flags:
              --base-url string        OpenAI-compatible endpoint to use instead of the provider's own
              --continue               resume the most recent interactive session
          -h, --help                   show this help and exit
              --list-sessions          list stored interactive sessions and exit
              --model string           model id to run against (default "{Configuration.DefaultModel}")
              --no-tools               disable the built-in file/shell tools
              --no-tui                 use the line-based REPL instead of the full-screen TUI
              --output-format string   output format: text | stream-json (default "text")
          -p, --print string           prompt to run in headless print mode
              --resume string          resume the interactive session with this id
        """;

    /// <summary>
    /// RunAsync runs the command and returns the process exit code. The API key
    /// is resolved by provider name through credentials (never logged).
    /// </summary>
    internal static async Task<int> RunAsync(
        string[] args, TextWriter stdout, TextWriter stderr, string cwd, CredentialStore credentials,
        CancellationToken cancellationToken = default, Func<InteractiveSetup, int>? interactive = null, string? home = null,
        string? skills = null, Func<InteractiveSetup, Task<int>>? repl = null)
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
        home ??= HomeDirectory(Environment.GetEnvironmentVariable);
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
        if (options.Prompt.Length == 0)
        {
            // No prompt + an interactive terminal → the TUI (US-022). Program
            // passes `interactive` only when stdout is a terminal; with a pipe or
            // in CI there is nothing to run and nothing to interact with. The REPL
            // needs no terminal, but only runs when asked for.
            Func<InteractiveSetup, Task<int>>? frontEnd = options.NoTui ? repl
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
            var active = new ActiveModel(options.Model, options.BaseUrl);
            // /model can change the provider later, so the keys of all of them are
            // kept from commands, not only the one in use now.
            var tuiTools = BuiltinTools(cwd, options.NoTools, ProviderNames);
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
                    ? InteractiveSession.Resume(store, resumeId, interactivePrompt, tuiTools)
                    : InteractiveSession.Create(store, options.Model, active.ProviderName, interactivePrompt, tuiTools);
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
            var (slash, notices) = SessionCommands.Load(
                Path.Combine(home, "commands"), skills ?? SkillsDirectory(Environment.GetEnvironmentVariable), active);
            return await frontEnd(new InteractiveSetup(active, tuiTools, credentials, session, slash, notices));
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

        var (provider, providerName, wireId) = ResolveProvider(options.Model, options.BaseUrl);
        var tools = BuiltinTools(cwd, options.NoTools, providerName);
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
                    Stream = provider.AsStreamFn(),
                    GetApiKey = credentials.GetApiKeyAsync,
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
            else if (arg[1] is 'p' or 'h')
            {
                name = arg[1] == 'p' ? "print" : "help";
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
            if (name is "no-tools" or "no-tui" or "list-sessions" or "continue")
            {
                if (ParseBool(value ?? "true") is not { } on)
                {
                    error = $"invalid argument \"{value}\" for \"{label}\" flag: not a boolean";
                    return false;
                }
                options = name switch
                {
                    "no-tools" => options with { NoTools = on },
                    "no-tui" => options with { NoTui = on },
                    "list-sessions" => options with { ListSessions = on },
                    _ => options with { Continue = on },
                };
                continue;
            }
            if (name is not ("print" or "model" or "base-url" or "output-format" or "resume"))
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
            options = name switch
            {
                "print" => options with { Prompt = value },
                "model" => options with { Model = value },
                "base-url" => options with { BaseUrl = value },
                "resume" => options with { Resume = value },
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
    /// </summary>
    internal static (IProvider Provider, string Name, string WireId) ResolveProvider(string model, string baseUrl)
    {
        const string ollama = "ollama/", nvidia = "nvidia/";
        if (model.StartsWith(ollama, StringComparison.Ordinal))
        {
            return Ollama(model[ollama.Length..]);
        }
        if (model.StartsWith(nvidia, StringComparison.Ordinal) && model.IndexOf('/', nvidia.Length) > 0)
        {
            var id = model[nvidia.Length..];
            return (Providers.Nvidia(baseUrl, [new Model { Provider = "nvidia", Id = id }]), "nvidia", id);
        }
        if (baseUrl.Contains("11434", StringComparison.Ordinal))
        {
            return Ollama(model);
        }
        return (Providers.OpenRouter(baseUrl, [new Model { Provider = "openrouter", Id = model }]), "openrouter", model);

        (IProvider, string, string) Ollama(string id) =>
            (Providers.Ollama(baseUrl, [new Model { Provider = "ollama", Id = id }]), "ollama", id);
    }

    /// <summary>
    /// NewBatch is the tool setup both modes share: the registry, and a gate that
    /// scrubs secrets from every result, so that a key a tool comes across is
    /// neither sent to the model nor saved in the session (33.1; pigo has the
    /// gate but never connects it). There is no permission policy yet.
    /// </summary>
    internal static BatchConfig NewBatch(IReadOnlyList<IAgentTool> tools, CredentialStore credentials)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        var secrets = new SecretRegistry();
        foreach (var (name, value) in credentials.EnvironmentSecrets())
        {
            secrets.Register(name, value);
        }
        var gate = new SandboxGate { Secrets = secrets };
        return new BatchConfig
        {
            Executor = new ToolExecutorConfig
            {
                Registry = registry,
                BeforeToolCall = gate.BeforeToolCallAsync,
                AfterToolCall = gate.AfterToolCallAsync,
            },
        };
    }

    /// <summary>
    /// BuiltinTools returns the default file/shell tool set rooted at cwd, or
    /// none when tools are disabled. Commands do not inherit the API key of
    /// providerName, the provider in use.
    /// </summary>
    internal static IReadOnlyList<IAgentTool> BuiltinTools(string cwd, bool disabled, params string[] providerNames) =>
        disabled
            ? []
            :
            [
                new ReadTool { Root = cwd },
                new WriteTool { Root = cwd },
                new EditTool { Root = cwd },
                new GrepTool { Root = cwd },
                new FindTool { Root = cwd },
                new BashTool { Dir = cwd, HiddenEnvironment = [.. providerNames.SelectMany(CredentialStore.EnvironmentVariablesFor)] },
            ];
}
