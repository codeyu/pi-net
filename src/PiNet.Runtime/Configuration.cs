// This file implements the layered configuration (US-023). A resolved Config is
// produced by merging partial layers in precedence order:
//
//     default < config.toml < environment < command line
//
// Each field of a ConfigLayer is nullable, so "not set in this layer" (null) is
// distinct from "set to a value": only set fields override lower layers.
//
// pigo has two of these: internal/agent/config.go merges JSON layers and is
// never used, and internal/cli/config reads config.toml. pi-net has one.
//
// There is no project layer on purpose. A file in a cloned repository could name
// another server, and the API key would be sent there.

using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace PiNet.Runtime;

/// <summary>Config is the fully resolved configuration a run operates under. It holds no secrets.</summary>
public sealed record Config
{
    /// <summary>The model id.</summary>
    public required string Model { get; init; }

    /// <summary>The provider asked for by name; empty means the model id decides.</summary>
    public required string Provider { get; init; }

    /// <summary>How many tokens to use at most; 0 = never summarize, null = what the model can take.</summary>
    public required int? ContextWindow { get; init; }

    /// <summary>How much the model should think; null leaves it to the model.</summary>
    public required ThinkingLevel? ThinkingLevel { get; init; }

    public required bool NoTools { get; init; }

    public required bool NoSkills { get; init; }

    public required bool NoMemory { get; init; }

    public required bool NoTui { get; init; }

    public required IReadOnlyList<string>? AllowedTools { get; init; }

    public required IReadOnlyList<string>? DisallowedTools { get; init; }

    /// <summary>Provider name → its settings.</summary>
    public required IReadOnlyDictionary<string, ProviderSettings> Providers { get; init; }

    /// <summary>The user's own hooks, not those of a project.</summary>
    public required IReadOnlyList<Hook> Hooks { get; init; }

    /// <summary>The programs whose tools the agent can use.</summary>
    public required IReadOnlyList<McpServer> McpServers { get; init; }
}

/// <summary>ProviderSettings is one [providers.NAME] table.</summary>
/// <param name="BaseUrl">The server to use instead of the provider's own.</param>
/// <param name="ApiKeyEnv">The name of the environment variable that holds the key, never the key.</param>
/// <param name="Protocol">One of <see cref="Protocols"/>, to use instead of the provider's usual one.</param>
public sealed record ProviderSettings(string? BaseUrl = null, string? ApiKeyEnv = null, string? Protocol = null);

/// <summary>ConfigLayer is one partial layer. Null means "not set here".</summary>
public sealed record ConfigLayer
{
    public string? Model { get; init; }

    public string? Provider { get; init; }

    public int? ContextWindow { get; init; }

    public ThinkingLevel? ThinkingLevel { get; init; }

    public bool? NoTools { get; init; }

    public bool? NoSkills { get; init; }

    public bool? NoMemory { get; init; }

    public bool? NoTui { get; init; }

    public IReadOnlyList<string>? AllowedTools { get; init; }

    public IReadOnlyList<string>? DisallowedTools { get; init; }

    public IReadOnlyDictionary<string, ProviderSettings>? Providers { get; init; }

    public IReadOnlyList<Hook>? Hooks { get; init; }

    public IReadOnlyList<McpServer>? McpServers { get; init; }
}

/// <summary>ConfigException reports an invalid configuration.</summary>
public sealed class ConfigException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Configuration loads and merges <see cref="ConfigLayer"/>s.</summary>
public static partial class Configuration
{
    /// <summary>
    /// DefaultModel is the model used when nothing else is asked for: OpenRouter's
    /// router over the free models, so that a new key works without credits.
    /// </summary>
    public const string DefaultModel = "openrouter/free";

    /// <summary>What most hosted models can take at least: used when the provider does not say.</summary>
    public const int DefaultContextWindow = 128000;

    /// <summary>
    /// The most that is used without being asked for. Many models take a million
    /// tokens now, but every request sends the whole conversation again, and
    /// some cost double beyond a point (GPT: 272k).
    /// </summary>
    public const int LargestDefaultWindow = 200000;

    /// <summary>DefaultLayer is the base layer applied before all others: a usable configuration out of the box.</summary>
    public static ConfigLayer DefaultLayer() => new()
    {
        Model = DefaultModel,
    };

    /// <summary>
    /// LoadFile reads config.toml. A missing file returns null, which
    /// <see cref="Resolve"/> skips. Anything pinet does not understand is an
    /// error: pigo ignores a misspelled setting and, when the file cannot be
    /// parsed, runs with the defaults, so that a tool the user had forbidden is
    /// available again.
    /// </summary>
    /// <exception cref="ConfigException">The file cannot be read, is not TOML, or has a wrong setting.</exception>
    public static ConfigLayer? LoadFile(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ConfigException($"{path}: {e.Message}", e);
        }
        try
        {
            return Parse(text);
        }
        catch (ConfigException e)
        {
            throw new ConfigException($"{path}: {e.Message}", e.InnerException);
        }
    }

    /// <summary>Parse reads the text of a config.toml.</summary>
    /// <exception cref="ConfigException">The text is not TOML or has a wrong setting.</exception>
    public static ConfigLayer Parse(string toml)
    {
        TomlTable table;
        try
        {
            table = TomlSerializer.Deserialize<TomlTable>(toml) ?? [];
        }
        catch (TomlException e)
        {
            // Tomlyn's message quotes the text it stumbled on, and that may be a
            // key somebody pasted without quotes. The position is enough.
            var at = e.Line is null ? "" : $"line {e.Line}, column {e.Column}: ";
            throw new ConfigException(at + "not valid TOML (text needs quotes, as in model = \"openrouter/free\", and a name can be set only once)");
        }

        var layer = new ConfigLayer();
        foreach (var (name, value) in table)
        {
            layer = name switch
            {
                "model" => layer with { Model = Text(name, value) },
                "provider" => layer with { Provider = Text(name, value) },
                "context_window" => layer with { ContextWindow = Tokens(name, value) },
                "thinking_level" => layer with { ThinkingLevel = Thinking(name, Text(name, value)) },
                "no_tools" => layer with { NoTools = Flag(name, value) },
                "no_skills" => layer with { NoSkills = Flag(name, value) },
                "no_memory" => layer with { NoMemory = Flag(name, value) },
                "no_tui" => layer with { NoTui = Flag(name, value) },
                "allowed_tools" => layer with { AllowedTools = List(name, value) },
                "disallowed_tools" => layer with { DisallowedTools = List(name, value) },
                "mcp_servers" => layer with { McpServers = ReadMcpServers(value) },
                "hooks" => layer with { Hooks = ReadHooks(value) },
                "providers" => layer with { Providers = ReadProviders(value) },
                "api_key" => throw new ConfigException("api_key does not belong in this file: set an environment variable, and name it with api_key_env under [providers.NAME] if it is not the usual one"),
                "approve" => throw new ConfigException("approve cannot be set for every directory: use /trust on in the directories you trust, or --approve for one session"),
                _ => throw new ConfigException($"unknown setting \"{name}\""),
            };
        }
        return layer;
    }

    /// <summary>
    /// Resolve merges layers in ascending precedence (later overrides earlier).
    /// Null layers are skipped, so LoadFile's output can be passed straight in.
    /// Settings that belong together are replaced together:
    /// <list type="bullet">
    /// <item>a layer that sets the model also decides the provider, so that
    /// --model ollama/x is not sent to the provider of the file's model;</item>
    /// <item>a layer that lists allowed tools turns off a lower no_tools.</item>
    /// </list>
    /// </summary>
    /// <exception cref="ConfigException">The merged configuration is invalid.</exception>
    public static Config Resolve(params ConfigLayer?[] layers)
    {
        var merged = new ConfigLayer();
        var providers = new Dictionary<string, ProviderSettings>();
        foreach (var layer in layers)
        {
            if (layer is null)
            {
                continue;
            }
            merged = new ConfigLayer
            {
                Model = layer.Model ?? merged.Model,
                Provider = layer.Provider ?? (layer.Model is null ? merged.Provider : null),
                ContextWindow = layer.ContextWindow ?? merged.ContextWindow,
                ThinkingLevel = layer.ThinkingLevel ?? merged.ThinkingLevel,
                NoTools = layer.NoTools ?? (layer.AllowedTools is null ? merged.NoTools : null),
                NoSkills = layer.NoSkills ?? merged.NoSkills,
                NoMemory = layer.NoMemory ?? merged.NoMemory,
                NoTui = layer.NoTui ?? merged.NoTui,
                AllowedTools = layer.AllowedTools ?? merged.AllowedTools,
                DisallowedTools = layer.DisallowedTools ?? merged.DisallowedTools,
                Hooks = layer.Hooks ?? merged.Hooks,
                McpServers = layer.McpServers ?? merged.McpServers,
            };
            foreach (var (name, settings) in layer.Providers ?? new Dictionary<string, ProviderSettings>())
            {
                providers[name] = settings;
            }
        }
        if (string.IsNullOrWhiteSpace(merged.Model))
        {
            throw new ConfigException("the model must not be empty");
        }
        return new Config
        {
            Model = merged.Model,
            Provider = merged.Provider ?? "",
            ContextWindow = merged.ContextWindow,
            ThinkingLevel = merged.ThinkingLevel,
            NoTools = merged.NoTools ?? false,
            NoSkills = merged.NoSkills ?? false,
            NoMemory = merged.NoMemory ?? false,
            NoTui = merged.NoTui ?? false,
            AllowedTools = merged.AllowedTools,
            DisallowedTools = merged.DisallowedTools,
            Providers = providers,
            Hooks = merged.Hooks ?? [],
            McpServers = merged.McpServers ?? [],
        };
    }

    /// <summary>
    /// EnvLayer builds a layer from PINET_MODEL, PINET_PROVIDER and PINET_THINKING_LEVEL (pigo: PIGO_*).
    /// Unset or empty variables leave the field null. API keys are not read here:
    /// CredentialStore looks them up when they are needed (US-012).
    /// </summary>
    /// <exception cref="ConfigException">There is no such thinking level.</exception>
    public static ConfigLayer EnvLayer(Func<string, string?> getEnvironmentVariable)
    {
        string? Read(string name) => getEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        const string thinking = "PINET_THINKING_LEVEL";
        return new ConfigLayer
        {
            Model = Read("PINET_MODEL"),
            Provider = Read("PINET_PROVIDER"),
            ThinkingLevel = Read(thinking) is { } level ? Thinking(thinking, level) : null,
        };
    }

    private static Dictionary<string, ProviderSettings> ReadProviders(object value)
    {
        var providers = new Dictionary<string, ProviderSettings>();
        foreach (var (name, entry) in Table("providers", value))
        {
            var where = "providers." + name;
            var settings = new ProviderSettings();
            foreach (var (key, setting) in Table(where, entry))
            {
                var field = $"{where}.{key}";
                settings = key switch
                {
                    "base_url" => settings with { BaseUrl = Url(field, setting) },
                    "api_key_env" => settings with { ApiKeyEnv = Variable(field, setting) },
                    "protocol" => settings with { Protocol = Protocol(field, Text(field, setting)) },
                    "api_key" => throw new ConfigException($"{field} is not supported: put the key in an environment variable, and its name in api_key_env"),
                    _ => throw new ConfigException($"unknown setting \"{field}\""),
                };
            }
            providers[name] = settings;
        }
        return providers;
    }

    private static List<McpServer> ReadMcpServers(object value)
    {
        var servers = new List<McpServer>();
        foreach (var (name, entry) in Table("mcp_servers", value, "[mcp_servers.docs]"))
        {
            var where = "mcp_servers." + name;
            if (!ServerName().IsMatch(name) || name.Contains("__"))
            {
                throw new ConfigException($"{where}: the name may have up to 30 letters, digits, - and single _, as it becomes a part of the names of the tools");
            }
            var server = new McpServer(name);
            foreach (var (key, setting) in Table(where, entry, "[mcp_servers.docs]"))
            {
                var field = $"{where}.{key}";
                server = key switch
                {
                    "command" => server with { Command = Text(field, setting) },
                    "args" => server with { Args = List(field, setting) },
                    "env" => server with { Env = Table(field, setting, $"{{ LOG_LEVEL = \"debug\" }}").ToDictionary(v => v.Key, v => Plain($"{field}.{v.Key}", v.Key, v.Value)) },
                    "env_vars" => server with { EnvVars = [.. List(field, setting).Select(v => Variable(field, v))] },
                    "cwd" => server with { Cwd = Text(field, setting) },
                    "timeout" => server with { Timeout = Seconds(field, setting) },
                    "start_timeout" => server with { StartTimeout = Seconds(field, setting) },
                    "tools" => server with { Tools = List(field, setting) },
                    "free_tools" => server with { FreeTools = List(field, setting) },
                    "url" => throw new ConfigException($"{field}: pinet can use only servers that are programs on this computer, with a command"),
                    _ => throw new ConfigException($"unknown setting \"{field}\""),
                };
            }
            servers.Add(string.IsNullOrWhiteSpace(server.Command) ? throw new ConfigException($"{where} needs a command") : server);
        }
        return servers;
    }

    private static string Plain(string field, string name, object value) =>
        ChildEnvironment.IsSecret(name, Text(field, value))
            ? throw new ConfigException($"{field} looks like a secret, which does not belong in this file: set it as an environment variable, and put its name in env_vars")
            : (string)value;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,30}\z")]
    private static partial Regex ServerName();

    /// <summary>
    /// LoadProjectHooks reads the hooks that came with a folder, from its
    /// .pinet/hooks.toml. It is written as in config.toml, and has nothing else: see the
    /// top of this file for why.
    /// </summary>
    /// <exception cref="ConfigException">As LoadFile.</exception>
    public static IReadOnlyList<Hook> LoadProjectHooks(string path)
    {
        if (LoadFile(path) is not { } layer)
        {
            return [];
        }
        return layer with { Hooks = null } == new ConfigLayer()
            ? [.. (layer.Hooks ?? []).Select(h => h with { OfProject = true })]
            : throw new ConfigException($"{path}: only hooks belong in this file; the other settings are in your own config.toml");
    }

    private static List<Hook> ReadHooks(object value)
    {
        var hooks = new List<Hook>();
        foreach (var (name, entries) in Table("hooks", value, "[[hooks.PreToolUse]]"))
        {
            if (!HookEvents.All.Contains(name))
            {
                throw new ConfigException($"hooks.{name}: there is no such event, only {string.Join(", ", HookEvents.All)}");
            }
            var where = "hooks." + name;
            foreach (var entry in entries as TomlTableArray ?? throw new ConfigException($"{where} needs two brackets: [[{where}]]"))
            {
                // Whoever leaves pinet does not want to wait for a minute.
                var hook = name == HookEvents.SessionEnd ? new Hook(name, "") { Timeout = TimeSpan.FromSeconds(10) } : new Hook(name, "");
                foreach (var (key, setting) in entry)
                {
                    var field = $"{where}.{key}";
                    hook = key switch
                    {
                        "command" => hook with { Command = Text(field, setting).Replace("\r\n", "\n") },
                        "matcher" when !HookEvents.HasTool(name) => throw new ConfigException($"{field}: a matcher chooses tools, and {name} has none"),
                        "matcher" => hook with { Matcher = Text(field, setting) },
                        "timeout" => hook with { Timeout = Seconds(field, setting) },
                        _ => throw new ConfigException($"unknown setting \"{field}\""),
                    };
                }
                if (string.IsNullOrWhiteSpace(hook.Command))
                {
                    throw new ConfigException($"{where} needs a command");
                }
                try
                {
                    hook.Matches("");
                }
                catch (ArgumentException e)
                {
                    throw new ConfigException($"{where}.matcher cannot be used: {e.Message}", e);
                }
                hooks.Add(hook);
            }
        }
        return hooks;
    }

    /// <summary>Protocol checks the name of a protocol; name says where it was given.</summary>
    /// <exception cref="ConfigException">There is no such protocol.</exception>
    public static string Protocol(string name, string value) =>
        Protocols.All.Contains(value)
            ? value
            : throw new ConfigException($"{name} must be one of: {string.Join(", ", Protocols.All)}");

    /// <summary>Thinking reads the name of a thinking level; name says where it was given.</summary>
    /// <exception cref="ConfigException">There is no such level.</exception>
    public static ThinkingLevel Thinking(string name, string value) =>
        Provider.Thinking.Parse(value) ?? throw new ConfigException($"{name} must be one of: {string.Join(", ", Provider.Thinking.Names)}");

    // The errors below never show the value: it may be a key in the wrong place.

    private static TomlTable Table(string name, object value, string example = "[providers.openrouter]") =>
        value as TomlTable ?? throw new ConfigException($"{name} must be a table, as in {example}");

    private static string Text(string name, object value) =>
        value as string ?? throw new ConfigException($"{name} must be text in quotes");

    private static bool Flag(string name, object value) =>
        value is bool on ? on : throw new ConfigException($"{name} must be true or false, without quotes");

    private static TimeSpan Seconds(string name, object value) =>
        value is long and > 0 and <= 3600 and var seconds
            ? TimeSpan.FromSeconds(seconds)
            : throw new ConfigException($"{name} must be a number of seconds from 1 to 3600");

    private static int Tokens(string name, object value) =>
        value is long and >= 0 and <= int.MaxValue and var tokens
            ? (int)tokens
            : throw new ConfigException($"{name} must be a number of tokens, such as 32000");

    private static List<string> List(string name, object value) =>
        value is TomlArray array && array.All(item => item is string)
            ? [.. array.Cast<string>()]
            : throw new ConfigException($"{name} must be a list of names, as in [\"read\", \"grep\"]");

    private static string Url(string name, object value) =>
        Uri.TryCreate(Text(name, value), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? ((string)value).TrimEnd('/')
            : throw new ConfigException($"{name} must be an address that starts with https:// or http://");

    // Keys have lowercase letters or hyphens in them, names of variables by
    // convention do not. So a key given instead of a name is caught here, before
    // it can end up in a message such as "the variable … is not set".
    private static string Variable(string name, object value) =>
        VariableName().IsMatch(Text(name, value))
            ? (string)value
            : throw new ConfigException($"{name} must be the name of an environment variable in capitals, such as OPENROUTER_API_KEY, not the key itself");

    [GeneratedRegex(@"\A[A-Z_][A-Z0-9_]*\z")]
    private static partial Regex VariableName();
}
