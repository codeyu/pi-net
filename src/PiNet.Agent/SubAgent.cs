// This file implements single-process sub-agent orchestration (US-027; Go:
// internal/agent/subagent.go).
//
// A sub-agent is a full agent loop with its own AgentContext (system prompt,
// history, tools), started by the parent through a normal tool call. It runs to
// completion and its final text becomes the tool result, so to the parent's loop
// a sub-agent is just another tool. Every call starts an independent run, and
// the batch executor already runs parallel tool calls concurrently, so several
// sub-agents can work at the same time with no extra orchestration code.

using System.Text.Json;

namespace PiNet.Agent;

/// <summary>SubAgentSpec declares a sub-agent the parent's model can start.</summary>
public sealed class SubAgentSpec
{
    /// <summary>The tool name the parent calls to start this sub-agent.</summary>
    public required string Name { get; init; }

    /// <summary>Tells the parent's model what the sub-agent does and when to delegate to it.</summary>
    public required string Description { get; init; }

    /// <summary>The child's system prompt; empty means none.</summary>
    public string SystemPrompt { get; init; } = "";

    /// <summary>The child's own tools. They may differ from the parent's, or be empty.</summary>
    public IReadOnlyList<IAgentTool> Tools { get; init; } = [];

    /// <summary>
    /// Builds the loop configuration for one child run. It is called once per
    /// call of the tool, and its registry must contain Tools.
    /// </summary>
    public required Func<RunConfig> NewRunConfig { get; init; }
}

/// <summary>SubAgentException reports a delegation that did not succeed; the parent's model sees it as a tool error.</summary>
public sealed class SubAgentException(string name, string message, Exception? inner = null)
    : Exception($"sub-agent \"{name}\" {message}", inner);

/// <summary>
/// SubAgentTool turns a SubAgentSpec into a tool. Executing it runs a child agent
/// loop to the end and returns the child's final text.
/// </summary>
public sealed class SubAgentTool(SubAgentSpec spec) : IAgentTool
{
    private static readonly JsonElement ArgsSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "prompt": {
              "type": "string",
              "description": "The task for the sub-agent to perform, described in full since the sub-agent runs with a fresh context."
            }
          },
          "required": ["prompt"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    public string Name => spec.Name;

    public string Description => spec.Description;

    public JsonElement Schema => ArgsSchema;

    /// <summary>Parallel: each call has its own context and run, with no shared mutable state.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    /// <summary>
    /// ExecuteAsync runs the child until it settles. The parent's token governs
    /// the child, so cancelling the parent's run cancels its sub-agents.
    /// </summary>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var prompt = args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("prompt", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : "";
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new SubAgentException(Name, "was called with an empty prompt");
        }

        var context = new AgentContext
        {
            SystemPrompt = spec.SystemPrompt,
            Messages = [new UserMessage([new TextContent(prompt)])],
            Tools = [.. spec.Tools],
        };
        var stream = AgentLoop.Start(context, spec.NewRunConfig(), cancellationToken);

        // The stream is unbuffered, so it is read to the end, whatever happens:
        // the token stops the child, which then closes the stream. The last
        // turn_end is the outcome. It is not taken from the run's messages: a
        // request that never started (a missing API key, say) is not among them
        // (24.1), and pigo reports that delegation as a success.
        AssistantMessage? last = null;
        await foreach (var ev in stream.Events(CancellationToken.None))
        {
            switch (ev)
            {
                case TurnEndEvent turnEnd:
                    last = turnEnd.Message;
                    break;
                case MessageUpdateEvent { Message: AssistantMessage partial } when TextOf(partial) is { Length: > 0 } text:
                    onUpdate?.Invoke(new AgentToolResult([new TextContent(text)]));
                    break;
            }
        }
        try
        {
            await stream.ResultAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            throw new SubAgentException(Name, "failed: " + e.Message, e);
        }
        cancellationToken.ThrowIfCancellationRequested();

        var final = last is null ? "" : TextOf(last);
        if (last is { StopReason: StopReasons.Error or StopReasons.Aborted })
        {
            // Failures are terminal messages, not exceptions (FR-13). Without this
            // the parent would take the delegation for a success. The reason is in
            // ErrorMessage; Content is normally empty then.
            var reason = last.ErrorMessage is { Length: > 0 } error ? error : final;
            throw new SubAgentException(Name, $"failed ({last.StopReason}): {reason}");
        }
        return new AgentToolResult([new TextContent(final.Length > 0 ? final : $"(sub-agent \"{Name}\" produced no text output)")]);
    }

    private static string TextOf(AssistantMessage message) => Providers.ContentToText(message.Content);
}
