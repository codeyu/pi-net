// PiNet.Agent defines the core data types and control flow for the pi-net
// agent harness, a C# reimplementation of the pi agent loop.
//
// This file defines the Content model: a sealed hierarchy implemented by the
// four content block kinds (text, thinking, toolCall, image). System.Text.Json
// cannot dispatch to an abstract type unless told how, so ContentJsonConverter
// peeks at the "type" field and decodes into the concrete record. Mirrors pi's
// discriminated union (packages/ai/src/types.ts) as abstract record + switch.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Agent;

/// <summary>
/// Content is the sealed base implemented by every content block kind.
/// Consumers dispatch with a type switch (<c>switch (c) { case TextContent t: ... }</c>).
/// The hierarchy is sealed via the private protected constructor, so no type
/// outside this assembly can derive from it.
/// </summary>
[JsonConverter(typeof(ContentJsonConverter))]
public abstract record Content
{
    private protected Content() { }

    /// <summary>The "type" discriminant, matching pi's wire format.</summary>
    // Ignored here and re-declared on each override: System.Text.Json treats the
    // base declaration and the override as two separate properties.
    [JsonIgnore]
    public abstract string Type { get; }
}

/// <summary>Content type discriminants, matching pi's wire format.</summary>
public static class ContentTypes
{
    public const string Text = "text";
    public const string Thinking = "thinking";
    public const string ToolCall = "toolCall";
    public const string Image = "image";
}

/// <summary>TextContent is a plain text block.</summary>
public sealed record TextContent([property: JsonPropertyName("text")] string Text) : Content
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public override string Type => ContentTypes.Text;

    [JsonPropertyName("textSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextSignature { get; init; }
}

/// <summary>ThinkingContent is a reasoning/thinking block. Never folded into text.</summary>
public sealed record ThinkingContent([property: JsonPropertyName("thinking")] string Thinking) : Content
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public override string Type => ContentTypes.Thinking;

    [JsonPropertyName("thinkingSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingSignature { get; init; }

    [JsonPropertyName("redacted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Redacted { get; init; }
}

/// <summary>
/// ToolCallContent is a request from the model to invoke a tool. Arguments are
/// kept as raw JSON so validation (JSON Schema) and shaping happen downstream.
/// </summary>
public sealed record ToolCallContent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] JsonElement Arguments) : Content
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public override string Type => ContentTypes.ToolCall;

    [JsonPropertyName("thoughtSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThoughtSignature { get; init; }
}

/// <summary>ImageContent is an image block (base64 data + mime type).</summary>
public sealed record ImageContent(
    [property: JsonPropertyName("data")] string Data,
    [property: JsonPropertyName("mimeType")] string MimeType) : Content
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public override string Type => ContentTypes.Image;
}

/// <summary>
/// ContentJsonConverter peeks at the "type" field of a JSON object and decodes
/// it into the matching concrete Content record. This is the single dispatch
/// point used by every container that holds Content (messages, tool results,
/// session entries, provider parsing). Because the converter is attached to
/// the Content base type, any List&lt;Content&gt; decodes correctly without a
/// dedicated list type (Go needs ContentList for that).
/// </summary>
public sealed class ContentJsonConverter : JsonConverter<Content>
{
    public override Content Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"content: expected object, got {root.ValueKind}");
        }

        var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()
            : null;

        return type switch
        {
            ContentTypes.Text => root.Deserialize<TextContent>(options)!,
            ContentTypes.Thinking => root.Deserialize<ThinkingContent>(options)!,
            ContentTypes.ToolCall => root.Deserialize<ToolCallContent>(options)!,
            ContentTypes.Image => root.Deserialize<ImageContent>(options)!,
            null or "" => throw new JsonException("content: missing type discriminant"),
            _ => throw new JsonException($"content: unknown type \"{type}\""),
        };
    }

    public override void Write(Utf8JsonWriter writer, Content value, JsonSerializerOptions options)
    {
        // Serialize as the runtime type so the derived fields are written.
        JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}
