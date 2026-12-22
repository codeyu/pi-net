// This file implements the layered configuration system (US-023; Go:
// internal/agent/config.go). A resolved Config is produced by merging partial
// layers in precedence order:
//
//     default < global < project < environment/CLI
//
// Each field of a ConfigLayer is nullable, so "not set in this layer" (null) is
// distinct from "set to a value" — only set fields override lower layers
// (field-level replacement, no deep merge), except Credentials, which merges per
// provider. The result is validated: an empty model, an unknown thinking level
// or tool-execution mode, and a malformed layer file are hard errors.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Runtime;

/// <summary>
/// Config is the fully resolved configuration a run operates under. It is a
/// class, not a record, so it has no generated ToString that could print the
/// credentials.
/// </summary>
public sealed class Config
{
    /// <summary>The default model id.</summary>
    public required string Model { get; init; }

    /// <summary>The default provider name.</summary>
    public required string Provider { get; init; }

    /// <summary>Provider name → API key, merged per provider across layers. Secrets: never log.</summary>
    public required IReadOnlyDictionary<string, string> Credentials { get; init; }

    /// <summary>The default execution mode for tools that do not pin their own.</summary>
    public required ToolExecutionMode ToolExecutionMode { get; init; }

    /// <summary>The default reasoning-effort level.</summary>
    public required ThinkingLevel ThinkingLevel { get; init; }
}

/// <summary>
/// ConfigLayer is one partial layer, as read from a JSON file or built from the
/// environment or flags. Null means "not set here", so a higher layer only
/// overrides what it actually sets. The enum-like fields stay strings until
/// <see cref="Configuration.Resolve"/> validates the merged result, so a bad
/// value in a layer that is later overridden is not an error (as in pigo).
/// </summary>
public sealed class ConfigLayer
{
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    [JsonPropertyName("credentials")]
    public Dictionary<string, string>? Credentials { get; set; }

    [JsonPropertyName("toolExecutionMode")]
    public string? ToolExecutionMode { get; set; }

    [JsonPropertyName("thinkingLevel")]
    public string? ThinkingLevel { get; set; }
}

/// <summary>ConfigException reports an invalid resolved configuration.</summary>
public sealed class ConfigException(string message) : Exception(message);

/// <summary>Configuration loads and merges <see cref="ConfigLayer"/>s.</summary>
public static class Configuration
{
    // Go's encoding/json matches keys case-insensitively and ignores unknown
    // ones; System.Text.Json is case-sensitive unless told otherwise.
    private static readonly JsonSerializerOptions LayerOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// DefaultModel is the model used when nothing else is asked for: OpenRouter's
    /// router over the free models, so that a new key works without credits. The
    /// command line and <see cref="DefaultLayer"/> share it (pigo writes it twice).
    /// </summary>
    public const string DefaultModel = "openrouter/free";

    /// <summary>DefaultLayer is the base layer applied before all others: a usable configuration out of the box.</summary>
    public static ConfigLayer DefaultLayer() => new()
    {
        Model = DefaultModel,
        Provider = "openrouter",
        ToolExecutionMode = "parallel",
        ThinkingLevel = "medium",
    };

    /// <summary>
    /// LoadLayer reads one JSON layer. A missing file returns null — an absent
    /// layer is not a failure, and null layers are skipped by
    /// <see cref="Resolve"/>. A file that exists but cannot be read or parsed
    /// throws.
    /// </summary>
    /// <exception cref="IOException">"read config &lt;path&gt;: …"</exception>
    /// <exception cref="FormatException">"parse config &lt;path&gt;: …"</exception>
    public static ConfigLayer? LoadLayer(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"read config {path}: {e.Message}", e);
        }
        try
        {
            // The literal null decodes to no layer object; like Go's
            // Unmarshal into a struct, treat it as an empty layer.
            return JsonSerializer.Deserialize<ConfigLayer>(json, LayerOptions) ?? new ConfigLayer();
        }
        catch (JsonException e)
        {
            throw new FormatException($"parse config {path}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Resolve merges layers in ascending precedence (later overrides earlier)
    /// and validates the result. Null layers are skipped, so LoadLayer's output
    /// can be passed straight in. The credentials are copied: changing a layer
    /// afterwards does not change the Config.
    /// </summary>
    /// <exception cref="ConfigException">The merged configuration is invalid.</exception>
    public static Config Resolve(params ConfigLayer?[] layers)
    {
        string model = "", provider = "", mode = "", level = "";
        var credentials = new Dictionary<string, string>();
        foreach (var layer in layers)
        {
            if (layer is null)
            {
                continue;
            }
            model = layer.Model ?? model;
            provider = layer.Provider ?? provider;
            mode = layer.ToolExecutionMode ?? mode;
            level = layer.ThinkingLevel ?? level;
            foreach (var (name, key) in layer.Credentials ?? [])
            {
                credentials[name] = key;
            }
        }

        if (model.Length == 0)
        {
            throw new ConfigException("config: model must not be empty");
        }
        var toolMode = mode switch
        {
            "parallel" => ToolExecutionMode.Parallel,
            "sequential" => ToolExecutionMode.Sequential,
            _ => throw new ConfigException($"config: invalid toolExecutionMode \"{mode}\" (want parallel|sequential)"),
        };
        if (!TryParseThinkingLevel(level, out var thinking))
        {
            throw new ConfigException($"config: invalid thinkingLevel \"{level}\"");
        }
        return new Config
        {
            Model = model,
            Provider = provider,
            Credentials = credentials,
            ToolExecutionMode = toolMode,
            ThinkingLevel = thinking,
        };
    }

    /// <summary>
    /// EnvLayer builds a layer from PINET_MODEL, PINET_PROVIDER,
    /// PINET_TOOL_EXECUTION_MODE and PINET_THINKING_LEVEL (pigo: PIGO_*). Unset
    /// or empty variables leave the field null. Credential variables are
    /// deliberately not read: keys are resolved lazily by CredentialStore and
    /// never copied into a structure that might be logged (US-012).
    /// </summary>
    public static ConfigLayer EnvLayer(Func<string, string?>? getEnvironmentVariable = null)
    {
        var getenv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string? Read(string name) => getenv(name) is { Length: > 0 } value ? value : null;
        return new ConfigLayer
        {
            Model = Read("PINET_MODEL"),
            Provider = Read("PINET_PROVIDER"),
            ToolExecutionMode = Read("PINET_TOOL_EXECUTION_MODE"),
            ThinkingLevel = Read("PINET_THINKING_LEVEL"),
        };
    }

    // Exact lowercase names only, as Go's switch does. Enum.TryParse would also
    // accept "High", "4" or "999", none of which is a level.
    private static bool TryParseThinkingLevel(string text, out ThinkingLevel level)
    {
        foreach (var candidate in Enum.GetValues<ThinkingLevel>())
        {
            if (candidate.ToWire() == text)
            {
                level = candidate;
                return true;
            }
        }
        level = default;
        return false;
    }
}
