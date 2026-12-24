// This file implements the todo tool (US-011, #127; Go: todo_tool.go): a task list
// with which the model plans work of many steps and the user sees how far it is.
//
// pigo keeps the list in a store next to the conversation. After /tree, /fork or
// --resume the two no longer agree. Here the list is only in the conversation, as the
// result of the last call, so it goes wherever the conversation goes.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentTool;

/// <summary>TodoItem is one task. Status is one of TodoTool.Statuses.</summary>
public sealed record TodoItem(
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("status")] string Status)
{
    /// <summary>IsOpen says whether there is still something to do.</summary>
    [JsonIgnore]
    public bool IsOpen => Status != TodoTool.Completed;
}

/// <summary>TodoDetails is the structured Details of a todo call: the whole list.</summary>
public sealed record TodoDetails([property: JsonPropertyName("todos")] IReadOnlyList<TodoItem> Todos);

/// <summary>TodoTool checks the list the model sends and shows it.</summary>
public sealed class TodoTool : IAgentTool
{
    private const string Pending = "pending";
    private const string InProgress = "in_progress";
    internal const string Completed = "completed";

    private static readonly string[] Statuses = [Pending, InProgress, Completed];

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "todos": {
              "type": "array",
              "description": "The full task list, replacing any previous list.",
              "items": {
                "type": "object",
                "properties": {
                  "content": {"type": "string", "description": "Task description."},
                  "status":  {"type": "string", "enum": ["pending", "in_progress", "completed"], "description": "Task lifecycle state."}
                },
                "required": ["content", "status"],
                "additionalProperties": false
              }
            }
          },
          "required": ["todos"],
          "additionalProperties": false
        }
        """);

    /// <inheritdoc/>
    public string Name => "todo";

    /// <inheritdoc/>
    public string Description =>
        "Record and update a structured task list to plan and track multi-step work. " +
        "Submit the ENTIRE list every call; it replaces the previous list. " +
        "Keep exactly one item in_progress at a time and mark items completed as soon as they are done. " +
        "Not needed for a task of one or two steps.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>
    /// Parallel, because one sequential tool makes its whole batch sequential, and
    /// models like to update the list and start several sub-agents in one message. Of
    /// two lists in one batch the last one still counts: results keep their order.
    /// </summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    private sealed record TodoArgs([property: JsonPropertyName("todos")] IReadOnlyList<TodoItem?>? Todos);

    /// <summary>ExecuteAsync returns the list as text. It changes nothing.</summary>
    /// <exception cref="ArgumentException">The list is missing, or an item is not valid.</exception>
    public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        TodoArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<TodoArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        if (a?.Todos is not { } sent)
        {
            throw new ArgumentException("todos is required", nameof(args));
        }
        var items = new List<TodoItem>();
        foreach (var item in sent)
        {
            if (string.IsNullOrWhiteSpace(item?.Content))
            {
                throw new ArgumentException($"item {items.Count + 1} has empty content", nameof(args));
            }
            if (!Statuses.Contains(item.Status))
            {
                throw new ArgumentException($"item {items.Count + 1} has invalid status \"{item.Status}\" (want {string.Join('|', Statuses)})", nameof(args));
            }
            items.Add(item);
        }
        return Task.FromResult(new AgentToolResult([new TextContent(Render(items))]) { Details = new TodoDetails(items) });
    }

    /// <summary>Render is the list with a box for each task. The marks also tell the states apart without color.</summary>
    internal static string Render(IReadOnlyList<TodoItem> items)
    {
        if (items.Count == 0)
        {
            return "(no tasks)";
        }
        var b = new StringBuilder();
        foreach (var item in items)
        {
            b.Append(item.Status switch { Completed => "[x] ", InProgress => "[~] ", _ => "[ ] " })
                .Append(item.Content.Trim().ReplaceLineEndings(" ")).Append('\n');
        }
        return b.Append($"({items.Count(i => i.Status == Completed)}/{items.Count} completed)").ToString();
    }
}
