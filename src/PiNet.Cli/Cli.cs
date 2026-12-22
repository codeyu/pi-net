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
    public bool ListSessions { get; init; }
    public string Resume { get; init; } = "";
    public bool Continue { get; init; }
}

/// <summary>CliApp runs the pinet command.</summary>
internal static class CliApp
{
    internal const int ExitOk = 0;
    internal const int ExitFailure = 1;
    internal const int ExitUsage = 2;

    /// <summary>
    /// RunAsync runs the command and returns the process exit code. The API key
    /// is resolved by provider name through credentials (never logged).
    /// </summary>
    internal static async Task<int> RunAsync(
        string[] args, TextWriter stdout, TextWriter stderr, string cwd, CredentialStore credentials,
        CancellationToken cancellationToken = default, Func<InteractiveSetup, int>? interactive = null, string? home = null)
    {
        if (!TryParse(args, out var options, out var usageError))
        {
            await stderr.WriteLineAsync("pinet: " + usageError);
            return ExitUsage;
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
            // in CI there is nothing to run and nothing to interact with.
            if (interactive is null)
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
            var (tuiProvider, tuiProviderName) = ResolveProvider(options.Model, options.BaseUrl);
            var tuiTools = BuiltinTools(cwd, options.NoTools, tuiProviderName);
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
                    : InteractiveSession.Create(store, options.Model, tuiProviderName, interactivePrompt, tuiTools);
            }
            catch (SessionException e)
            {
                await stderr.WriteLineAsync("pinet: " + e.Message);
                return ExitFailure;
            }
            var (slash, notices) = Interactive.LoadSlashCommands(Path.Combine(home, "commands"));
            return interactive(new InteractiveSetup(
                options.Model, tuiProviderName, tuiProvider, tuiTools, credentials, session, slash, notices));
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

        var (provider, providerName) = ResolveProvider(options.Model, options.BaseUrl);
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
                    Model = options.Model,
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
    /// TryParse reads the flags with Go's flag-package rules: -name and --name
    /// are the same flag, values come as "-name value" or "-name=value", boolean
    /// flags take no value, parsing stops at the first non-flag argument or at
    /// "--", and the remaining arguments are joined into the prompt when -p is
    /// not given.
    /// </summary>
    internal static bool TryParse(string[] args, out CliOptions options, out string error)
    {
        options = new CliOptions();
        error = "";
        var i = 0;
        for (; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                i++;
                break;
            }
            if (arg.Length < 2 || arg[0] != '-')
            {
                break; // first positional argument
            }
            var name = arg.TrimStart('-');
            string? value = null;
            if (name.IndexOf('=') is var eq and >= 0)
            {
                value = name[(eq + 1)..];
                name = name[..eq];
            }
            if (name is "no-tools" or "list-sessions" or "continue")
            {
                var on = true;
                if (value is not null && !bool.TryParse(value, out on))
                {
                    error = $"invalid boolean value \"{value}\" for -{name}";
                    return false;
                }
                options = name switch
                {
                    "no-tools" => options with { NoTools = on },
                    "list-sessions" => options with { ListSessions = on },
                    _ => options with { Continue = on },
                };
                continue;
            }
            if (name is not ("p" or "print" or "model" or "base-url" or "output-format" or "resume"))
            {
                error = $"flag provided but not defined: -{name}";
                return false;
            }
            if (value is null)
            {
                if (i + 1 >= args.Length)
                {
                    error = $"flag needs an argument: -{name}";
                    return false;
                }
                value = args[++i];
            }
            options = name switch
            {
                "p" or "print" => options with { Prompt = value },
                "model" => options with { Model = value },
                "base-url" => options with { BaseUrl = value },
                "resume" => options with { Resume = value },
                _ => options with { OutputFormat = value },
            };
        }
        // A prompt may also be supplied as positional args.
        if (options.Prompt.Length == 0)
        {
            options = options with { Prompt = string.Join(" ", args[i..]).Trim() };
        }
        return true;
    }

    /// <summary>
    /// ResolveProvider maps a model id to a built-in provider. A model id
    /// prefixed with "ollama/" (or a base URL on Ollama's port) uses the local
    /// Ollama gateway; everything else defaults to OpenRouter, the reference
    /// OpenAI-compatible layer.
    /// </summary>
    internal static (IProvider Provider, string Name) ResolveProvider(string model, string baseUrl)
    {
        if (model.StartsWith("ollama/", StringComparison.Ordinal) || baseUrl.Contains("11434", StringComparison.Ordinal))
        {
            var id = model.StartsWith("ollama/", StringComparison.Ordinal) ? model["ollama/".Length..] : model;
            return (Providers.Ollama(baseUrl, [new Model { Provider = "ollama", Id = id }]), "ollama");
        }
        return (Providers.OpenRouter(baseUrl, [new Model { Provider = "openrouter", Id = model }]), "openrouter");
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
    internal static IReadOnlyList<IAgentTool> BuiltinTools(string cwd, bool disabled, string providerName) =>
        disabled
            ? []
            :
            [
                new ReadTool { Root = cwd },
                new WriteTool { Root = cwd },
                new EditTool { Root = cwd },
                new GrepTool { Root = cwd },
                new FindTool { Root = cwd },
                new BashTool { Dir = cwd, HiddenEnvironment = CredentialStore.EnvironmentVariablesFor(providerName) },
            ];
}
