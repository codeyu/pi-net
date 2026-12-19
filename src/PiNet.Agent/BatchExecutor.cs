// This file implements batch tool execution (US-005): a batch of tool calls
// from one assistant message is run either sequentially or in parallel, mirroring
// pi's semantics.
//
//   - sequential mode runs each call prepare→execute→finalize in order and stops
//     early if the token is cancelled.
//   - parallel mode runs every call on the thread pool and awaits them together;
//     Task.WhenAll returns results in source order, so ordering is preserved
//     regardless of completion order.
//
// The whole batch signals termination only when every finalized result has
// terminate=true, matching pi.

namespace PiNet.Agent;

/// <summary>
/// BatchConfig holds the single-call executor configuration plus the global
/// sequential switch.
/// </summary>
public sealed class BatchConfig
{
    /// <summary>Executor is passed through to every single-call execution (registry + hooks).</summary>
    public required ToolExecutorConfig Executor { get; init; }

    /// <summary>
    /// ForceSequential, when true, makes the whole batch run serially regardless
    /// of per-tool ExecutionMode.
    /// </summary>
    public bool ForceSequential { get; set; }
}

internal static class BatchExecutor
{
    /// <summary>
    /// ExecuteToolCallsAsync runs a batch of tool calls belonging to one assistant
    /// message. It returns the tool-result messages in source order and whether
    /// the whole batch requests termination (only when every result terminates).
    /// In parallel mode emit is called concurrently and must be thread-safe.
    /// </summary>
    internal static async Task<(IReadOnlyList<ToolResultMessage> Results, bool Terminate)> ExecuteToolCallsAsync(
        BatchConfig config, IReadOnlyList<AgentToolCall> calls, EmitFunc? emit, CancellationToken cancellationToken)
    {
        if (calls.Count == 0)
        {
            return ([], false);
        }

        (ToolResultMessage Message, bool Terminate)[] outcomes;
        if (config.ForceSequential || BatchRequiresSequential(config.Executor.Registry, calls))
        {
            outcomes = new (ToolResultMessage, bool)[calls.Count];
            for (var i = 0; i < calls.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // Abort: fill the remaining calls with aborted error results so
                    // every tool call still gets a result message.
                    for (var j = i; j < calls.Count; j++)
                    {
                        outcomes[j] = (ToolExecutor.ErrorToolResult(calls[j], "tool call aborted"), false);
                    }
                    break;
                }
                outcomes[i] = await ToolExecutor.ExecuteToolCallAsync(config.Executor, calls[i], emit, cancellationToken);
            }
        }
        else
        {
            // Task.Run (Go: one goroutine per call) so a tool that blocks its
            // thread before its first await cannot hold up the others.
            outcomes = await Task.WhenAll(calls.Select(call => Task.Run(
                () => ToolExecutor.ExecuteToolCallAsync(config.Executor, call, emit, cancellationToken),
                CancellationToken.None)));
        }

        // Whole batch terminates only when every result terminates (pi semantics).
        return (outcomes.Select(o => o.Message).ToList(), outcomes.All(o => o.Terminate));
    }

    // BatchRequiresSequential reports whether any tool in the batch declares
    // ExecutionMode sequential, which forces the whole batch to run serially.
    private static bool BatchRequiresSequential(ToolRegistry registry, IReadOnlyList<AgentToolCall> calls) =>
        calls.Any(call => registry.TryGet(call.Name, out var tool) && tool.ExecutionMode == ToolExecutionMode.Sequential);
}
