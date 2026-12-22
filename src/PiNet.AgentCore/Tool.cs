using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentCore;

/// <summary>
/// AgentContext is the input state for a loop run: system prompt, conversation
/// messages, and the tools available to the model.
/// </summary>
public sealed class AgentContext
{
    [JsonPropertyName("systemPrompt")]
    public string SystemPrompt { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<Message> Messages { get; set; } = [];

    [JsonIgnore]
    public List<IAgentTool> Tools { get; set; } = [];
}

/// <summary>ToolExecutionMode selects how a tool is executed relative to others in a batch.</summary>
public enum ToolExecutionMode
{
    /// <summary>Parallel allows the tool to run concurrently with others.</summary>
    Parallel,

    /// <summary>Sequential forces the whole batch to run serially.</summary>
    Sequential,
}

/// <summary>
/// ToolUpdateCallback receives a partial result during tool execution; the loop
/// turns each call into a tool_execution_update event.
/// </summary>
public delegate void ToolUpdateCallback(AgentToolResult partial);

/// <summary>
/// IAgentTool is a tool the model can invoke. Schema is the JSON Schema used to
/// validate arguments before execution (US-014).
/// </summary>
public interface IAgentTool
{
    string Name { get; }

    string Description { get; }

    /// <summary>Schema returns the JSON Schema (as raw JSON) for the tool's arguments.</summary>
    JsonElement Schema { get; }

    /// <summary>ExecutionMode reports whether this tool forces sequential execution.</summary>
    ToolExecutionMode ExecutionMode { get; }

    /// <summary>ExecuteAsync runs the tool. onUpdate may be null.</summary>
    Task<AgentToolResult> ExecuteAsync(
        string id,
        JsonElement args,
        ToolUpdateCallback? onUpdate,
        CancellationToken cancellationToken);
}

/// <summary>
/// AgentToolCall is a decoded request to invoke a tool (the loop-level view of a
/// ToolCallContent block).
/// </summary>
public sealed record AgentToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] JsonElement Arguments);

/// <summary>
/// AgentToolResult is the outcome of executing a tool.
///
/// Details uses object in the first version (matching pi's internal
/// AgentToolResult&lt;any&gt;); a generic form can be added later. Terminate is a
/// bool? so "not set" is distinguishable from an explicit false — the loop only
/// signals early termination when every result in a batch has Terminate=true.
/// </summary>
public sealed record AgentToolResult([property: JsonPropertyName("content")] IReadOnlyList<Content> Content)
{
    [JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; init; }

    [JsonPropertyName("terminate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Terminate { get; init; }
}
