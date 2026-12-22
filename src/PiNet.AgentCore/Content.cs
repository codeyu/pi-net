// PiNet.AgentCore defines the core data types and control flow for the pi-net
// agent harness, a C# reimplementation of the pi agent loop.
//
// This file defines the Content model: a sealed hierarchy implemented by the
// four content block kinds (text, thinking, toolCall, image). System.Text.Json's
// built-in polymorphism ([JsonPolymorphic] + [JsonDerivedType]) dispatches on the
// "type" field; deserialize with AgentJson.Options so the field may appear at any
// position. Mirrors pi's discriminated union (packages/ai/src/types.ts) as
// abstract record + switch.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentCore;

/// <summary>
/// Content is the sealed base implemented by every content block kind.
/// Consumers dispatch with a type switch (<c>switch (c) { case TextContent t: ... }</c>).
/// The hierarchy is sealed via the private protected constructor, so no type
/// outside this assembly can derive from it.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextContent), ContentTypes.Text)]
[JsonDerivedType(typeof(ThinkingContent), ContentTypes.Thinking)]
[JsonDerivedType(typeof(ToolCallContent), ContentTypes.ToolCall)]
[JsonDerivedType(typeof(ImageContent), ContentTypes.Image)]
public abstract record Content
{
    private protected Content() { }

    /// <summary>The "type" discriminant, matching pi's wire format.</summary>
    // Not serialized: the serializer writes the discriminant itself from the
    // [JsonDerivedType] attributes above. Each override must be [JsonIgnore]d too,
    // because System.Text.Json treats base declaration and override separately.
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
    [JsonIgnore]
    public override string Type => ContentTypes.Text;

    [JsonPropertyName("textSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextSignature { get; init; }
}

/// <summary>ThinkingContent is a reasoning/thinking block. Never folded into text.</summary>
public sealed record ThinkingContent([property: JsonPropertyName("thinking")] string Thinking) : Content
{
    [JsonIgnore]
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
    [JsonIgnore]
    public override string Type => ContentTypes.ToolCall;

    [JsonPropertyName("thoughtSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThoughtSignature { get; init; }
}

/// <summary>ImageContent is an image block (base64 data + mime type).</summary>
public sealed record ImageContent(
    [property: JsonPropertyName("data")] string Data,
    [property: JsonPropertyName("mimeType")] string MimeType) : Content
{
    [JsonIgnore]
    public override string Type => ContentTypes.Image;
}

/// <summary>Helpers over content lists that more than one layer needs.</summary>
public static class ContentExtensions
{
    /// <summary>
    /// ContentToText flattens the text blocks of a content list into a single
    /// string, the lowest-common-denominator representation accepted by every
    /// OpenAI-compatible gateway. Non-text blocks (thinking, tool calls) are
    /// surfaced through their own fields, so they are skipped here.
    /// </summary>
    public static string ContentToText(this IReadOnlyList<Content> list) =>
        string.Concat(list.OfType<TextContent>().Select(text => text.Text));
}
