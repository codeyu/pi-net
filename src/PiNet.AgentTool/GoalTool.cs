// The tool with which the model says that a goal is reached, or that it cannot be (pi's
// goal mode, #278; Go: goal_tool.go). It is only a message to whoever runs the goal; see
// Goals in PiNet.Cli.
//
// pigo has two tools, and refuses a summary with words such as "failed to" or "unable
// to": also "fixed the code that failed to compile". What the model says of its work is no
// proof either way; the user's Stop hook can check the work itself.

using System.Text.Json;

namespace PiNet.AgentTool;

/// <summary>GoalTool ends a run on a goal. report gets what the model says, and returns why that is not possible, or null.</summary>
public sealed class GoalTool(Func<bool, string, string?> report) : IAgentTool
{
    public const string ToolName = "goal";

    private const string Complete = "complete";
    private const string Blocked = "blocked";

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "status": {"type": "string", "enum": ["complete", "blocked"], "description": "complete: everything the goal asks for is done and checked. blocked: only the user can remove what is in the way."},
            "summary": {"type": "string", "description": "complete: what was done, and how it was checked. blocked: what is missing, and what was tried."}
          },
          "required": ["status", "summary"],
          "additionalProperties": false
        }
        """);

    /// <inheritdoc/>
    public string Name => ToolName;

    /// <inheritdoc/>
    public string Description =>
        "End the work on the goal that the user has set. " +
        "Use \"complete\" only after checking every requirement against the files, the tests and what the program really does, not from memory. " +
        "Use \"blocked\" only when you have tried other ways and cannot go on without the user. " +
        "Call it alone, as the last thing you do.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <inheritdoc/>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    /// <inheritdoc/>
    public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var (status, summary) = (args.GetProperty("status").GetString(), args.GetProperty("summary").GetString()!.Trim());
        if (status is not (Complete or Blocked))
        {
            throw new ArgumentException($"status must be \"{Complete}\" or \"{Blocked}\"");
        }
        if (summary.Length == 0)
        {
            throw new ArgumentException("the summary is empty");
        }
        if (report(status == Complete, summary) is { } why)
        {
            throw new ArgumentException(why);
        }
        return Task.FromResult(new AgentToolResult([new TextContent("the user is told")]) { Terminate = true });
    }
}
