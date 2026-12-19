// This file implements pi's two-layer agent loop (US-006, FR-1). It strings
// together streaming assistant responses, batch tool execution, and the loop's
// hooks with control flow kept faithful to pi's runLoop:
//
//   - Inner loop: one turn = stream an assistant response → execute its tool
//     calls → feed the results back, repeating until an assistant message has no
//     tool calls (a natural turn end).
//   - Outer loop: after the inner loop settles, pull GetFollowUpMessages; if any
//     are returned they become the next pending input and the inner loop runs
//     again, otherwise the run ends.
//
// Per-turn hooks after each turn_end: GetSteeringMessages (pulled after tool
// execution and injected before the next turn), PrepareNextTurn (may swap
// context / model / thinking level), ShouldStopAfterTurn (true ⇒ agent_end +
// exit). Two stop reasons are handled specially: length (the response was
// truncated by the token cap) fails every tool call so the model resends;
// error / aborted end the run immediately.
//
// Start begins a fresh run from a prompt already appended to the context;
// Continue resumes an existing context and refuses when the last message is an
// assistant message (there is nothing to respond to).

namespace PiNet.Agent;

/// <summary>
/// TurnUpdate is the optional result of PrepareNextTurn: any non-null property
/// replaces the corresponding piece of loop state before the next turn. Go uses
/// pointer fields to mean "not set"; here reference types are simply nullable
/// and ThinkingLevel is a nullable value type.
/// </summary>
public sealed class TurnUpdate
{
    public List<AgentMessage>? Messages { get; init; }
    public string? SystemPrompt { get; init; }
    public List<IAgentTool>? Tools { get; init; }
    public string? Model { get; init; }
    public ThinkingLevel? ThinkingLevel { get; init; }
}

/// <summary>
/// RunConfig is the full configuration for a loop run: the per-turn streaming
/// config, the batch tool-execution config, and the four loop-level hooks. Every
/// hook is optional (null = default behavior). The hooks are asynchronous like
/// pi's (Go's are synchronous: blocking a goroutine costs nothing, blocking a
/// thread-pool thread does).
/// </summary>
public sealed class RunConfig
{
    /// <summary>Loop is the per-turn streaming config (Go embeds LoopConfig).</summary>
    public required LoopConfig Loop { get; init; }

    /// <summary>Batch holds the tool registry and the tool-level hooks.</summary>
    public required BatchConfig Batch { get; init; }

    /// <summary>
    /// GetFollowUpMessages is consulted after the inner loop settles. Returning
    /// messages continues the outer loop with them as the next input; returning
    /// none ends the run.
    /// </summary>
    public Func<AgentContext, CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? GetFollowUpMessages { get; init; }

    /// <summary>GetSteeringMessages is pulled after each turn's tool execution and injected before the next turn.</summary>
    public Func<CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? GetSteeringMessages { get; init; }

    /// <summary>PrepareNextTurn runs after each turn_end and may swap context / model / thinking level.</summary>
    public Func<AgentContext, CancellationToken, ValueTask<TurnUpdate?>>? PrepareNextTurn { get; init; }

    /// <summary>ShouldStopAfterTurn runs after each turn_end; true ends the run with agent_end.</summary>
    public Func<AgentContext, CancellationToken, ValueTask<bool>>? ShouldStopAfterTurn { get; init; }

    /// <summary>EventBuffer is the buffer size of the returned stream. 0 = synchronous back-pressure.</summary>
    public int EventBuffer { get; init; }
}

/// <summary>
/// ContinueFromAssistantException is the stream's error when Continue is called
/// on a context whose last message is an assistant message (Go: the sentinel
/// ErrContinueLastAssistant).
/// </summary>
public sealed class ContinueFromAssistantException()
    : InvalidOperationException("agent: cannot continue loop, last message is an assistant message");

internal static class AgentLoop
{
    internal const string TruncatedToolCallMessage =
        "The previous response was truncated because it hit the output token limit, " +
        "so this tool call was not executed. Please send a shorter response and retry.";

    /// <summary>
    /// Start begins a fresh run. The caller has already appended the initiating
    /// message(s) to agentContext.Messages. It returns at once; a producer task
    /// drives the loop and closes the stream when the run ends.
    /// </summary>
    internal static LoopEventStream Start(AgentContext agentContext, RunConfig config, CancellationToken cancellationToken = default)
    {
        var stream = new LoopEventStream(config.EventBuffer);
        _ = Task.Run(() => RunLoopAsync(agentContext, config, stream, cancellationToken), CancellationToken.None);
        return stream;
    }

    /// <summary>
    /// Continue resumes an existing context. When the last message is an
    /// assistant message it returns a closed stream with no events whose result
    /// is ContinueFromAssistantException.
    /// </summary>
    internal static LoopEventStream Continue(AgentContext agentContext, RunConfig config, CancellationToken cancellationToken = default)
    {
        if (agentContext.Messages is [.., AssistantMessage])
        {
            var stream = new LoopEventStream(config.EventBuffer);
            stream.SetError(new ContinueFromAssistantException());
            stream.Close();
            return stream;
        }
        return Start(agentContext, config, cancellationToken);
    }

    // RunLoopAsync is the producer: it drives the two-layer loop, emitting
    // events onto stream and setting the stream result to the messages produced
    // during the run. It never throws: the stream is always closed.
    private static async Task RunLoopAsync(AgentContext agentContext, RunConfig config, LoopEventStream stream, CancellationToken ct)
    {
        var startIdx = agentContext.Messages.Count;
        // Go copies the RunConfig struct; PrepareNextTurn must not change the
        // caller's LoopConfig object.
        var loop = config.Loop.Clone();
        EmitFunc emit = (ev, c) => stream.EmitAsync(ev, c);

        // NewMessages returns a copy of the messages appended since the run began.
        List<AgentMessage> NewMessages() =>
            agentContext.Messages.Count <= startIdx ? [] : agentContext.Messages[startIdx..];

        try
        {
            await RunTurnsAsync(agentContext, config, loop, emit, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled mid-run (Go: emit returned an error): end with what we have.
        }
        catch (Exception e)
        {
            // A hook or tool executor threw. In Go a panic would crash the
            // process; here an unobserved task exception would leave the stream
            // open forever, so report it as the run's error instead.
            stream.SetError(e);
            stream.Close();
            return;
        }

        // finish: agent_end (dropped if the token is cancelled), result, close.
        var messages = NewMessages();
        try
        {
            await stream.EmitAsync(new AgentEndEvent(messages), ct);
        }
        catch (OperationCanceledException)
        {
        }
        stream.SetResult(messages);
        stream.Close();
    }

    // RunTurnsAsync is the body of runLoop between agent_start and finish. A
    // plain return means "finish now".
    private static async Task RunTurnsAsync(AgentContext agentContext, RunConfig config, LoopConfig loop, EmitFunc emit, CancellationToken ct)
    {
        await emit(new AgentStartEvent(), ct);

        while (true) // outer loop: pending / follow-up messages
        {
            while (true) // inner loop: turns until no tool calls
            {
                await emit(new TurnStartEvent(), ct);

                var assistant = await StreamResponse.StreamAssistantResponseAsync(agentContext, loop, emit, ct);

                if (assistant.StopReason == StopReasons.Length)
                {
                    // Truncated by the token cap: fail every tool call so the
                    // model resends, then continue feeding back.
                    var failed = FailToolCallsFromTruncatedMessage(agentContext, assistant);
                    await emit(new TurnEndEvent(assistant, failed), ct);
                    if (await AfterTurnAsync(agentContext, config, loop, hadToolExecution: true, ct))
                    {
                        return;
                    }
                    continue;
                }
                if (assistant.StopReason is StopReasons.Error or StopReasons.Aborted)
                {
                    // Terminal failure: emit the turn end and stop.
                    await emit(new TurnEndEvent(assistant, []), ct);
                    return;
                }

                var calls = assistant.ToolCalls().Select(c => new AgentToolCall(c.Id, c.Name, c.Arguments)).ToList();
                if (calls.Count == 0)
                {
                    // Natural turn end: no tools to run.
                    await emit(new TurnEndEvent(assistant, []), ct);
                    if (await AfterTurnAsync(agentContext, config, loop, hadToolExecution: false, ct))
                    {
                        return;
                    }
                    break; // exit inner loop → consult follow-up messages
                }

                var (results, allTerminate) = await BatchExecutor.ExecuteToolCallsAsync(config.Batch, calls, emit, ct);
                agentContext.Messages.AddRange(results);
                await emit(new TurnEndEvent(assistant, results), ct);
                if (allTerminate)
                {
                    // Every tool asked to terminate the run.
                    return;
                }
                if (await AfterTurnAsync(agentContext, config, loop, hadToolExecution: true, ct))
                {
                    return;
                }
                // Feed the tool results back into the next turn.
            }

            // Inner loop settled: consult follow-up messages.
            if (config.GetFollowUpMessages is not null
                && await config.GetFollowUpMessages(agentContext, ct) is { Count: > 0 } followUps)
            {
                agentContext.Messages.AddRange(followUps);
                continue; // outer loop with the follow-ups as new input
            }
            return;
        }
    }

    // AfterTurnAsync runs the per-turn hooks after a turn_end: steering (only
    // after tool execution), then PrepareNextTurn, then ShouldStopAfterTurn.
    // It returns true when the run should end.
    private static async Task<bool> AfterTurnAsync(
        AgentContext agentContext, RunConfig config, LoopConfig loop, bool hadToolExecution, CancellationToken ct)
    {
        if (hadToolExecution && config.GetSteeringMessages is not null
            && await config.GetSteeringMessages(ct) is { Count: > 0 } steering)
        {
            agentContext.Messages.AddRange(steering);
        }
        if (config.PrepareNextTurn is not null && await config.PrepareNextTurn(agentContext, ct) is { } update)
        {
            ApplyTurnUpdate(agentContext, loop, update);
        }
        return config.ShouldStopAfterTurn is not null && await config.ShouldStopAfterTurn(agentContext, ct);
    }

    // ApplyTurnUpdate applies every non-null property: context pieces go to
    // agentContext, model and thinking level to this run's LoopConfig copy.
    private static void ApplyTurnUpdate(AgentContext agentContext, LoopConfig loop, TurnUpdate update)
    {
        if (update.Messages is not null)
        {
            agentContext.Messages = update.Messages;
        }
        if (update.SystemPrompt is not null)
        {
            agentContext.SystemPrompt = update.SystemPrompt;
        }
        if (update.Tools is not null)
        {
            agentContext.Tools = update.Tools;
        }
        if (update.Model is not null)
        {
            loop.Model = update.Model;
        }
        if (update.ThinkingLevel is { } level)
        {
            loop.ThinkingLevel = level;
        }
    }

    // FailToolCallsFromTruncatedMessage produces an error tool result for every
    // tool call of a truncated (stopReason=length) assistant message, appends
    // them to the context and returns them. Mirrors pi.
    internal static IReadOnlyList<ToolResultMessage> FailToolCallsFromTruncatedMessage(AgentContext agentContext, AssistantMessage assistant)
    {
        var results = assistant.ToolCalls()
            .Select(c => new ToolResultMessage(c.Id, c.Name, [new TextContent(TruncatedToolCallMessage)]) { IsError = true })
            .ToList();
        agentContext.Messages.AddRange(results);
        return results;
    }
}
