// This file implements the three-phase tool execution (US-004): prepare →
// execute → finalize, with the beforeToolCall / afterToolCall hooks. It mirrors
// pi's agent-loop tool handling: a tool call is looked up in the registry, its
// arguments are (optionally) prepared and schema-validated, the beforeToolCall
// hook may block it, the tool runs (streaming partial updates), and the
// afterToolCall hook may override the result field-by-field (no deep merge).
//
// Every failure mode (unknown tool, validation failure, block, abort, tool
// exception) is turned into an error tool result rather than an exception, so
// the loop always has a ToolResultMessage to feed back to the model.

using System.Diagnostics;
using System.Text.Json;

namespace PiNet.AgentTool;

/// <summary>
/// PrepareArgumentsFunc optionally rewrites a tool's raw arguments before schema
/// validation (e.g. injecting defaults). Throwing aborts the call with an error
/// result. Optional (null = identity).
/// </summary>
public delegate ValueTask<JsonElement> PrepareArgumentsFunc(
    string toolName, JsonElement args, CancellationToken cancellationToken);

/// <summary>
/// BeforeToolCallDecision is the optional result of the beforeToolCall hook. When
/// Block is true the tool is not executed and an error result is produced;
/// Content/Details override the default block message when set.
/// </summary>
public sealed record BeforeToolCallDecision
{
    public bool Block { get; init; }

    public IReadOnlyList<Content>? Content { get; init; }

    public Optional<object?> Details { get; init; }
}

/// <summary>
/// BeforeToolCallFunc runs after validation and may block the call (permission /
/// sandbox checks, FR-4/FR-26). Returning null allows the call. Optional.
/// </summary>
public delegate ValueTask<BeforeToolCallDecision?> BeforeToolCallFunc(
    AgentToolCall call, CancellationToken cancellationToken);

/// <summary>
/// AfterToolCallFunc runs after execution and may override the result
/// field-by-field via AfterToolCallResult (FR-5, no deep merge). Optional.
/// </summary>
public delegate ValueTask<AfterToolCallResult?> AfterToolCallFunc(
    AgentToolCall call, AgentToolResult result, bool isError, CancellationToken cancellationToken);

/// <summary>
/// ToolExecutorConfig holds the registry and the optional per-phase hooks. Every
/// hook is optional (null = default behavior).
/// </summary>
public sealed class ToolExecutorConfig
{
    public required ToolRegistry Registry { get; init; }

    public PrepareArgumentsFunc? PrepareArguments { get; set; }

    public BeforeToolCallFunc? BeforeToolCall { get; set; }

    public AfterToolCallFunc? AfterToolCall { get; set; }

    /// <summary>
    /// MaxResult is how many characters of text a result has at most, whatever tool it
    /// is from. Most tools have a lower limit of their own.
    /// </summary>
    public int MaxResult { get; set; } = 100_000;

    /// <summary>
    /// RetryDelays is how long to wait before each new try of a call that failed with a
    /// <see cref="TransientException"/>; empty tries once. (pigo waits 20 and 40 ms, in
    /// which hardly any server recovers.)
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)];
}

internal static class ToolExecutor
{
    /// <summary>
    /// ExecuteToolCallAsync runs one tool call through prepare → execute → finalize
    /// and returns the resulting ToolResultMessage plus whether the batch should
    /// terminate. emit may be null (no events). Tool and prepare failures never
    /// throw: they are encoded into the returned message with IsError=true.
    /// </summary>
    internal static async Task<(ToolResultMessage Message, bool Terminate)> ExecuteToolCallAsync(
        ToolExecutorConfig config, AgentToolCall call, EmitFunc? emit, CancellationToken cancellationToken)
    {
        // 1. prepare: lookup, prepareArguments, validate, beforeToolCall.
        var (tool, args, shortCircuit) = await PrepareToolCallAsync(config, call, cancellationToken);
        if (shortCircuit is not null)
        {
            // Prepare short-circuited (unknown tool / prepare error / validation /
            // block / abort): finalize the error result without executing.
            return await FinalizeToolCallAsync(config, call, shortCircuit, isError: true, null, emit, cancellationToken);
        }

        // 2. execute.
        if (emit is not null)
        {
            try
            {
                await emit(new ToolExecutionStartEvent(call.Id, call.Name, args), cancellationToken);
            }
            catch (Exception e)
            {
                return (ErrorToolResult(call, "aborted before execution: " + e.Message), false);
            }
        }
        var started = Stopwatch.GetTimestamp();
        var (result, failed) = await RunToolAsync(config, tool!, call, args, emit, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started);

        // 3. finalize: afterToolCall overrides.
        return await FinalizeToolCallAsync(config, call, result, failed, elapsed, emit, cancellationToken);
    }

    // PrepareToolCallAsync performs the prepare phase. On success it returns the
    // tool and the (possibly rewritten) arguments with a null ShortCircuit. On any
    // short-circuit it returns the error result to finalize (always isError).
    private static async Task<(IAgentTool? Tool, JsonElement Args, AgentToolResult? ShortCircuit)> PrepareToolCallAsync(
        ToolExecutorConfig config, AgentToolCall call, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return (null, default, ErrorResult($"tool \"{call.Name}\" aborted before execution"));
        }

        // Registry lookup.
        if (!config.Registry.TryGet(call.Name, out var tool))
        {
            return (null, default, ErrorResult($"unknown tool \"{call.Name}\""));
        }

        // prepareArguments (optional).
        var args = call.Arguments;
        if (config.PrepareArguments is not null)
        {
            try
            {
                args = await config.PrepareArguments(call.Name, args, cancellationToken);
            }
            catch (Exception e)
            {
                return (null, default, ErrorResult($"prepareArguments for \"{call.Name}\" failed: {e.Message}"));
            }
        }

        // JSON Schema validation.
        if (config.Registry.Validate(call.Name, args) is { Count: > 0 } errors)
        {
            return (null, default, ToolRegistry.ValidationErrorResult(call.Name, errors));
        }

        // beforeToolCall hook (may block).
        if (config.BeforeToolCall is not null)
        {
            var decision = await config.BeforeToolCall(call with { Arguments = args }, cancellationToken);
            if (decision is { Block: true })
            {
                var blocked = ErrorResult($"tool \"{call.Name}\" blocked by beforeToolCall");
                if (decision.Content is not null)
                {
                    blocked = blocked with { Content = decision.Content };
                }
                if (decision.Details.HasValue)
                {
                    blocked = blocked with { Details = decision.Details.Value };
                }
                return (null, default, blocked);
            }
        }

        return (tool, args, null);
    }

    // RunToolAsync executes the tool, converting any exception — a faulted task
    // or one thrown synchronously before the task exists — into an error result
    // instead of propagating it (Go: returned error + recovered panic). A call that
    // changed nothing and may work in a moment is made again.
    private static async Task<(AgentToolResult Result, bool IsError)> RunToolAsync(
        ToolExecutorConfig config, IAgentTool tool, AgentToolCall call, JsonElement args, EmitFunc? emit, CancellationToken cancellationToken)
    {
        void OnUpdate(AgentToolResult partial)
        {
            if (emit is null)
            {
                return;
            }
            // The callback is synchronous (Go: blocking emit inside the tool's
            // goroutine), so wait here; emit errors are ignored as in pigo.
            try
            {
                var pending = emit(new ToolExecutionUpdateEvent(call.Id, call.Name, partial), cancellationToken);
                if (!pending.IsCompletedSuccessfully)
                {
                    pending.AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception)
            {
            }
        }

        for (var tries = 1; ; tries++)
        {
            try
            {
                return (await tool.ExecuteAsync(call.Id, args, OnUpdate, cancellationToken), false);
            }
            catch (TransientException e) when (tries <= config.RetryDelays.Count)
            {
                var wait = e.Wait ?? config.RetryDelays[tries - 1];
                OnUpdate(ErrorResult($"{e.Message}; trying again")); // for the user: it can take a while
                await Task.Delay(wait, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (cancellationToken.IsCancellationRequested)
                {
                    return (ErrorResult($"tool \"{call.Name}\" failed: {e.Message}"), true);
                }
            }
            catch (Exception e)
            {
                // So that the model does not start over with the same call at once.
                return (ErrorResult($"tool \"{call.Name}\" failed{(tries > 1 ? $" {tries} times" : "")}: {e.Message}"), true);
            }
        }
    }

    // FinalizeToolCallAsync applies the afterToolCall hook (field-level override,
    // no deep merge), emits the tool_execution_end event, and builds the
    // ToolResultMessage. It returns the message and whether this result requests
    // termination.
    private static async Task<(ToolResultMessage Message, bool Terminate)> FinalizeToolCallAsync(
        ToolExecutorConfig config, AgentToolCall call, AgentToolResult result, bool isError, TimeSpan? elapsed,
        EmitFunc? emit, CancellationToken cancellationToken)
    {
        if (config.AfterToolCall is not null
            && await config.AfterToolCall(call, result, isError, cancellationToken) is { } overrides)
        {
            if (overrides.Content is not null)
            {
                result = result with { Content = overrides.Content };
            }
            if (overrides.Details.HasValue)
            {
                result = result with { Details = overrides.Details.Value };
            }
            if (overrides.Terminate is not null)
            {
                result = result with { Terminate = overrides.Terminate };
            }
            if (overrides.IsError is { } overriddenIsError)
            {
                isError = overriddenIsError;
            }
        }

        // After the hook, which hides secrets: a cut could leave half of one.
        if (result.Content.OfType<TextContent>().Sum(t => (long)t.Text.Length) > config.MaxResult)
        {
            var text = string.Concat(result.Content.OfType<TextContent>().Select(t => t.Text));
            result = result with { Content = [new TextContent(TextCut.Middle(text, config.MaxResult)), .. result.Content.Where(c => c is not TextContent)] };
        }

        if (emit is not null)
        {
            try
            {
                await emit(new ToolExecutionEndEvent(call.Id, call.Name, result, isError) { Elapsed = elapsed }, cancellationToken);
            }
            catch (Exception)
            {
                // Ignored as in pigo: the result must still reach the model.
            }
        }

        var message = new ToolResultMessage(call.Id, call.Name, result.Content)
        {
            Details = result.Details,
            IsError = isError,
        };
        return (message, result.Terminate == true);
    }

    // ErrorResult builds an error AgentToolResult carrying a single text block.
    private static AgentToolResult ErrorResult(string message) => new([new TextContent(message)]);

    // ErrorToolResult builds an error ToolResultMessage directly (used when a call
    // is aborted outside the normal finalize path).
    internal static ToolResultMessage ErrorToolResult(AgentToolCall call, string message) =>
        new(call.Id, call.Name, [new TextContent(message)]) { IsError = true };
}
