using System.Text.Json.Serialization;

namespace PiNet.AgentCore;

/// <summary>Message roles, matching pi's wire format.</summary>
public static class Roles
{
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string ToolResult = "toolResult";
    public const string Compaction = "compaction";
    public const string Reminder = "reminder";
}

/// <summary>
/// Message is the sealed base implemented by the three message roles and by
/// CompactionMessage and ReminderMessage, which are not sent as such.
/// AgentMessage (the loop's message abstraction) is simply Message: a global
/// using alias declared in the .csproj (<c>&lt;Using Alias="AgentMessage" /&gt;</c>)
/// documents intent at call sites that deal with the loop rather than raw LLM
/// messages. This deliberately replaces pi's declaration merging, which has no
/// C# equivalent.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "role")]
[JsonDerivedType(typeof(UserMessage), Roles.User)]
[JsonDerivedType(typeof(AssistantMessage), Roles.Assistant)]
[JsonDerivedType(typeof(ToolResultMessage), Roles.ToolResult)]
[JsonDerivedType(typeof(CompactionMessage), Roles.Compaction)]
[JsonDerivedType(typeof(ReminderMessage), Roles.Reminder)]
public abstract record Message
{
    private protected Message() { }

    /// <summary>The discriminant ("user" | "assistant" | "toolResult").</summary>
    // Not serialized: the serializer writes the discriminant itself from the
    // [JsonDerivedType] attributes above. Each override must be [JsonIgnore]d too,
    // because System.Text.Json treats base declaration and override separately.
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
    [JsonIgnore]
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
    [JsonIgnore]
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

    /// <summary>
    /// ThinkingNeedsItsPast says whether the thinking is only accepted after exactly
    /// what came before it. Claude's models since Opus 5.5 check that, also when they
    /// are asked through OpenRouter, in whatever protocol (61.1).
    /// </summary>
    [JsonIgnore]
    public bool ThinkingNeedsItsPast =>
        Api == "anthropic" // Protocols.Anthropic, which is not known here
        || $"{Model} {ResponseModel}".Contains("claude", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// WithoutSignatures is this message with its thinking no longer fit to be sent
    /// back: the text stays for people to read, but a provider only takes thinking
    /// that it signed.
    /// </summary>
    public AssistantMessage WithoutSignatures() =>
        Content.Any(c => c is ThinkingContent { ThinkingSignature: not null })
            ? this with { Content = [.. Content.Select(c => c is ThinkingContent t ? t with { ThinkingSignature = null } : c)] }
            : this;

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
    [JsonIgnore]
    public override string Role => Roles.ToolResult;

    [JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; init; }

    [JsonPropertyName("isError")]
    public bool IsError { get; init; }

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; init; }
}

/// <summary>
/// CompactionMessage marks a place in the conversation: for the model, Summary
/// stands in for everything before it. The messages before it are still there, for
/// the user and in the session file.
/// </summary>
public sealed record CompactionMessage([property: JsonPropertyName("summary")] string Summary) : Message
{
    [JsonIgnore]
    public override string Role => Roles.Compaction;

    /// <summary>How many messages followed the mark when it was made. Their token usage is that of the longer context.</summary>
    [JsonPropertyName("keptCount")]
    public int KeptCount { get; init; }

    /// <summary>The size of the context before, in tokens.</summary>
    [JsonPropertyName("tokensBefore")]
    public int TokensBefore { get; init; }

    /// <summary>Files read, but not changed, up to here.</summary>
    [JsonPropertyName("readFiles")]
    public IReadOnlyList<string> ReadFiles { get; init; } = [];

    /// <summary>Files written or edited up to here.</summary>
    [JsonPropertyName("modifiedFiles")]
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];
}

/// <summary>
/// ReminderMessage is what the program itself tells the model. It has a role of its
/// own, so that nothing takes it for the user's words. About names what it is about.
/// </summary>
public sealed record ReminderMessage(
    [property: JsonPropertyName("about")] string About,
    [property: JsonPropertyName("text")] string Text) : Message
{
    [JsonIgnore]
    public override string Role => Roles.Reminder;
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
