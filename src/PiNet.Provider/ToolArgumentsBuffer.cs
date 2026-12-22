// ToolArgumentsBuffer accumulates a tool call's streamed JSON arguments. Both
// provider decoders stream tool input as text fragments ("{\"city\":", then
// " \"SF\"}"); the logic of turning them into a JsonElement is shared here.

using System.Text;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>
/// ToolArgumentsBuffer turns streamed argument fragments into a JsonElement.
/// Go keeps the raw, possibly incomplete JSON in a json.RawMessage; a
/// JsonElement can only hold valid JSON. So:
///   - empty input → {} (as in Go);
///   - not yet closed → the raw text as a JSON string, cheap and visible to a
///     UI, without parsing every fragment;
///   - closed → parsed once and cached. Input that still does not parse stays
///     a JSON string: the tool's object schema then rejects it and the tool is
///     not run, like invalid raw JSON in Go.
/// </summary>
internal sealed class ToolArgumentsBuffer
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly StringBuilder _text = new();
    private JsonElement? _parsed;

    /// <summary>Closed is set once the provider says the input is complete.</summary>
    public bool Closed { get; set; }

    public void Append(string? fragment)
    {
        _text.Append(fragment);
        _parsed = null;
    }

    public JsonElement ToElement()
    {
        var raw = _text.ToString().Trim();
        if (raw.Length == 0)
        {
            return EmptyObject;
        }
        if (!Closed)
        {
            return JsonSerializer.SerializeToElement(raw);
        }
        if (_parsed is { } cached)
        {
            return cached;
        }
        try
        {
            using var doc = JsonDocument.Parse(raw);
            _parsed = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            _parsed = JsonSerializer.SerializeToElement(raw);
        }
        return _parsed.Value;
    }
}

/// <summary>
/// ProviderStreamException is an error the provider reported inside a 200
/// stream: an Anthropic `error` event, or an inline `error` object from an
/// OpenAI-compatible gateway. ErrorType keeps the wire type (overloaded_error,
/// rate_limit_exceeded) so callers can tell retryable errors apart later.
/// </summary>
public sealed class ProviderStreamException(string provider, string errorType, string message) : Exception(message)
{
    public string Provider { get; } = provider;
    public string ErrorType { get; } = errorType;

    // Build formats "<provider> <type>: <message>" the way pigo does, falling
    // back to "<provider> stream error" when the payload carries no details.
    internal static ProviderStreamException Build(string provider, string? errorType, string? message)
    {
        var type = errorType ?? "";
        var text = type.Length > 0 ? provider + " " + type : provider + " stream error";
        if (message is { Length: > 0 })
        {
            text += ": " + message;
        }
        return new ProviderStreamException(provider, type, text);
    }
}
