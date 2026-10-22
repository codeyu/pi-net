using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Agent;

/// <summary>Message roles, matching pi's wire format.</summary>
public static class Roles
{
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string ToolResult = "toolResult";
}

/// <summary>
/// Message is the sealed base implemented by the three message roles.
/// AgentMessage (the loop's message abstraction) is simply Message: a global
/// using alias declared in the .csproj (<c>&lt;Using Alias="AgentMessage" /&gt;</c>)
/// documents intent at call sites that deal with the loop rather than raw LLM
/// messages. This deliberately replaces pi's declaration merging, which has no
/// C# equivalent.
/// </summary>
[JsonConverter(typeof(MessageJsonConverter))]
public abstract record Message
{
    private protected Message() { }

    /// <summary>The discriminant ("user" | "assistant" | "toolResult").</summary>
    // Ignored here and re-declared on each override: System.Text.Json treats the
    // base declaration and the override as two separate properties.
    [JsonIgnore]
    public abstract string Role { get; }
}

/// <summary>Usage reports token accounting for an assistant response.</summary>
public sealed record Usage(
    [property: JsonPropertyName("inputTokens")] int InputTokens,
    [property: JsonPropertyName("outputTokens")] int OutputTokens);

/// <summary>
/// UserMessage is input from the user. Content is restricted at construction to
/// text/image blocks (runtime constraint, not a separate base type).
/// </summary>
public sealed record UserMessage([property: JsonPropertyName("content")] IReadOnlyList<Content> Content) : Message
{
    [JsonPropertyName("role"), JsonPropertyOrder(-1)]
    public override string Role => Roles.User;

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; init; }
}

/// <summary>
/// AssistantMessage is a model response. Content may hold text/thinking/toolCall
/// blocks. StopReason follows pi's set (end_turn/tool_use/length/error/aborted).
/// </summary>
public sealed record AssistantMessage([property: JsonPropertyName("content")] IReadOnlyList<Content> Content) : Message
{
    [JsonPropertyName("role"), JsonPropertyOrder(-1)]
    public override string Role => Roles.Assistant;

    [JsonPropertyName("api"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Api { get; init; }

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("usage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Usage? Usage { get; init; }

    [JsonPropertyName("stopReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StopReason { get; init; }

    [JsonPropertyName("errorMessage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; init; }

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; init; }

    // Optional diagnostics, kept for cross-provider replay/observability.

    [JsonPropertyName("responseModel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResponseModel { get; init; }

    [JsonPropertyName("responseId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResponseId { get; init; }

    /// <summary>ToolCalls returns the tool call blocks in this assistant message, in order.</summary>
    public IReadOnlyList<ToolCallContent> ToolCalls() => Content.OfType<ToolCallContent>().ToList();
}

/// <summary>
/// ToolResultMessage carries the outcome of executing a single tool call.
/// Content is restricted to text/image blocks at construction.
/// </summary>
public sealed record ToolResultMessage(
    [property: JsonPropertyName("toolCallId")] string ToolCallId,
    [property: JsonPropertyName("toolName")] string ToolName,
    [property: JsonPropertyName("content")] IReadOnlyList<Content> Content) : Message
{
    [JsonPropertyName("role"), JsonPropertyOrder(-1)]
    public override string Role => Roles.ToolResult;

    [JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; init; }

    [JsonPropertyName("isError")]
    public bool IsError { get; init; }

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; init; }
}

/// <summary>StopReason values, matching pi.</summary>
public static class StopReasons
{
    public const string EndTurn = "end_turn";
    public const string ToolUse = "tool_use";
    public const string Length = "length";
    public const string Error = "error";
    public const string Aborted = "aborted";
}

/// <summary>
/// MessageJsonConverter peeks at the "role" field and decodes into the matching
/// concrete message record. Used by AgentContext and session persistence.
/// </summary>
public sealed class MessageJsonConverter : JsonConverter<Message>
{
    public override Message Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"message: expected object, got {root.ValueKind}");
        }

        var role = root.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString()
            : null;

        return role switch
        {
            Roles.User => root.Deserialize<UserMessage>(options)!,
            Roles.Assistant => root.Deserialize<AssistantMessage>(options)!,
            Roles.ToolResult => root.Deserialize<ToolResultMessage>(options)!,
            null or "" => throw new JsonException("missing role discriminant"),
            _ => throw new JsonException($"unknown role \"{role}\""),
        };
    }

    public override void Write(Utf8JsonWriter writer, Message value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}
