// This file holds the CLI's logic, kept out of Program.cs so tests can run it
// in-process with their own writers, working directory and credential store
// (Go: cmd/pigo/main.go, which is not unit tested).

using PiNet.Agent;

namespace PiNet.Cli;

/// <summary>CliOptions are the parsed command-line flags.</summary>
internal sealed record CliOptions
{
    public string Prompt { get; init; } = "";
    public string Model { get; init; } = "openai/gpt-4o";
    public string BaseUrl { get; init; } = "";
    public string OutputFormat { get; init; } = "text";
    public bool NoTools { get; init; }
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
        CancellationToken cancellationToken = default, Func<InteractiveSetup, int>? interactive = null)
    {
        if (!TryParse(args, out var options, out var usageError))
        {
            await stderr.WriteLineAsync("pinet: " + usageError);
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
            return interactive(new InteractiveSetup(
                options.Model, tuiProviderName, tuiProvider, BuiltinTools(cwd, options.NoTools), interactivePrompt, credentials));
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
        var tools = BuiltinTools(cwd, options.NoTools);
        var agentContext = new AgentContext
        {
            SystemPrompt = systemPrompt,
            Messages = [new UserMessage([new TextContent(options.Prompt)])],
            Tools = [.. tools],
        };
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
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
                Batch = new BatchConfig { Executor = new ToolExecutorConfig { Registry = registry } },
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
            if (name == "no-tools")
            {
                if (value is not null && !bool.TryParse(value, out var b))
                {
                    error = $"invalid boolean value \"{value}\" for -no-tools";
                    return false;
                }
                options = options with { NoTools = value is null || bool.Parse(value) };
                continue;
            }
            if (name is not ("p" or "print" or "model" or "base-url" or "output-format"))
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
    /// BuiltinTools returns the default file/shell tool set rooted at cwd, or
    /// none when tools are disabled.
    /// </summary>
    internal static IReadOnlyList<IAgentTool> BuiltinTools(string cwd, bool disabled) =>
        disabled
            ? []
            :
            [
                new ReadTool { Root = cwd },
                new WriteTool { Root = cwd },
                new EditTool { Root = cwd },
                new GrepTool { Root = cwd },
                new FindTool { Root = cwd },
                new BashTool { Dir = cwd },
            ];
}
