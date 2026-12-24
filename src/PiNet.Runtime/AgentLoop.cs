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

namespace PiNet.Runtime;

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

    /// <summary>
    /// BeforeFirstRequest runs when the run has begun, and returns messages to add to the
    /// conversation. When it throws, the run ends with that error and no request is made.
    /// </summary>
    public Func<AgentContext, EmitFunc, CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? BeforeFirstRequest { get; init; }

    /// <summary>
    /// OnStop runs when the model has nothing more to do or its tools have ended the run, and returns a message with which
    /// it has to go on, or null. It must not do so for ever.
    /// </summary>
    public Func<AgentContext, EmitFunc, CancellationToken, ValueTask<AgentMessage?>>? OnStop { get; init; }

    /// <summary>Reminders are asked before every request whether the model should know something.</summary>
    public IReadOnlyList<ReminderSource> Reminders { get; init; } = [];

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

/// <summary>
/// AgentRunner is the public entry point for drivers outside this assembly (the
/// interactive TUI; Go: agent.StartRun / agent.ContinueRun). It is a thin
/// wrapper, so the loop internals stay internal.
/// </summary>
public static class AgentRunner
{
    /// <summary>
    /// StartRun begins a fresh run over agentContext (the caller has appended the
    /// initiating message) and returns its event stream at once.
    /// </summary>
    public static LoopEventStream StartRun(AgentContext agentContext, RunConfig config, CancellationToken cancellationToken = default) =>
        AgentLoop.Start(agentContext, config, cancellationToken);

    /// <summary>
    /// ContinueRun resumes an existing context (session continuation). When the
    /// last message is an assistant message the stream ends at once with
    /// <see cref="ContinueFromAssistantException"/>.
    /// </summary>
    public static LoopEventStream ContinueRun(AgentContext agentContext, RunConfig config, CancellationToken cancellationToken = default) =>
        AgentLoop.Continue(agentContext, config, cancellationToken);

    /// <summary>
    /// Compact summarizes the older messages now, whatever their size. The stream
    /// has the compaction events only, and no messages as its result.
    /// </summary>
    public static LoopEventStream Compact(AgentContext agentContext, LoopConfig config, CancellationToken cancellationToken = default) =>
        AgentLoop.Compact(agentContext, config, cancellationToken);
}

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

    internal static LoopEventStream Compact(AgentContext agentContext, LoopConfig config, CancellationToken cancellationToken)
    {
        var stream = new LoopEventStream(0);
        _ = Task.Run(async () =>
        {
            try
            {
                if (config.GetContextWindow is not null)
                {
                    config.ContextWindow = await config.GetContextWindow(cancellationToken);
                }
                await Compaction.CompactAsync(agentContext, config, stream.EmitAsync, cancellationToken);
                stream.SetResult([]);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                stream.SetResult([]);
            }
            catch (Exception e)
            {
                stream.SetError(e);
            }
            stream.Close();
        }, CancellationToken.None);
        return stream;
    }

    // RunLoopAsync is the producer: it drives the two-layer loop, emitting
    // events onto stream and setting the stream result to the messages produced
    // during the run. It never throws: the stream is always closed.
    private static async Task RunLoopAsync(AgentContext agentContext, RunConfig config, LoopEventStream stream, CancellationToken ct)
    {
        var run = new RunMessages(agentContext);
        // Go copies the RunConfig struct; PrepareNextTurn must not change the
        // caller's LoopConfig object.
        var loop = config.Loop.Clone();
        EmitFunc emit = (ev, c) => stream.EmitAsync(ev, c);

        try
        {
            await RunTurnsAsync(run, config, loop, emit, ct);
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
        var messages = run.Snapshot();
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
    private static async Task RunTurnsAsync(RunMessages run, RunConfig config, LoopConfig loop, EmitFunc emit, CancellationToken ct)
    {
        var agentContext = run.Context;
        await emit(new AgentStartEvent(), ct);
        var mayCompact = true;
        if (config.BeforeFirstRequest is not null)
        {
            await AddAsync(await config.BeforeFirstRequest(agentContext, emit, ct));
        }

        while (true) // outer loop: pending / follow-up messages
        {
            var ended = false; // by the tools, so nothing follows but what OnStop wants
            while (true) // inner loop: turns until no tool calls
            {
                // Before the request, not after the turn as in pigo: so a resumed long
                // session is covered too, and nobody waits for a summary after the
                // last reply.
                mayCompact = mayCompact && await Compaction.CompactIfNeededAsync(agentContext, loop, emit, ct);
                // After it, because a summary can hide what a reminder repeats.
                foreach (var source in config.Reminders)
                {
                    if (source(agentContext) is { } reminder)
                    {
                        run.AddRange([reminder]);
                        await emit(new ReminderEvent(reminder), ct);
                    }
                }
                await emit(new TurnStartEvent(), ct);

                run.BeginStreaming();
                var assistant = await StreamResponse.StreamAssistantResponseAsync(agentContext, loop, emit, ct);
                run.EndStreaming(assistant);

                if (assistant.StopReason == StopReasons.Length)
                {
                    // Truncated by the token cap: fail every tool call so the
                    // model resends, then continue feeding back.
                    var failed = FailToolCallsFromTruncatedMessage(assistant);
                    run.AddRange(failed);
                    await emit(new TurnEndEvent(assistant, failed), ct);
                    if (await AfterTurnAsync(run, config, loop, hadToolExecution: true, ct))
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
                    if (await AfterTurnAsync(run, config, loop, hadToolExecution: false, ct))
                    {
                        return;
                    }
                    break; // exit inner loop → consult follow-up messages
                }

                var (results, allTerminate) = await BatchExecutor.ExecuteToolCallsAsync(config.Batch, calls, emit, ct);
                results = await ToolResultBudget.FitAsync(results, loop, ct);
                run.AddRange(results);
                await emit(new TurnEndEvent(assistant, results), ct);
                if (allTerminate)
                {
                    // Every tool asked to terminate the run.
                    ended = true;
                    break;
                }
                if (await AfterTurnAsync(run, config, loop, hadToolExecution: true, ct))
                {
                    return;
                }
                // Feed the tool results back into the next turn.
            }

            // Inner loop settled: consult follow-up messages.
            if (!ended && config.GetFollowUpMessages is not null
                && await config.GetFollowUpMessages(agentContext, ct) is { Count: > 0 } followUps)
            {
                run.AddRange(followUps);
                continue; // outer loop with the follow-ups as new input
            }
            if (config.OnStop is not null && await config.OnStop(agentContext, emit, ct) is { } goOn)
            {
                await AddAsync([goOn]);
                continue;
            }
            return;
        }

        async ValueTask AddAsync(IReadOnlyList<AgentMessage> messages)
        {
            run.AddRange(messages);
            foreach (var reminder in messages.OfType<ReminderMessage>())
            {
                await emit(new ReminderEvent(reminder), ct);
            }
        }
    }

    // AfterTurnAsync runs the per-turn hooks after a turn_end: steering (only
    // after tool execution), then PrepareNextTurn, then ShouldStopAfterTurn.
    // It returns true when the run should end.
    private static async Task<bool> AfterTurnAsync(
        RunMessages run, RunConfig config, LoopConfig loop, bool hadToolExecution, CancellationToken ct)
    {
        var agentContext = run.Context;
        if (hadToolExecution && config.GetSteeringMessages is not null
            && await config.GetSteeringMessages(ct) is { Count: > 0 } steering)
        {
            run.AddRange(steering);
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
    // tool call of a truncated (stopReason=length) assistant message. Mirrors pi.
    internal static IReadOnlyList<ToolResultMessage> FailToolCallsFromTruncatedMessage(AssistantMessage assistant) =>
        assistant.ToolCalls()
            .Select(c => new ToolResultMessage(c.Id, c.Name, [new TextContent(TruncatedToolCallMessage)]) { IsError = true })
            .ToList();

    /// <summary>
    /// RunMessages appends to the context and, at the same time, records what
    /// this run produced. pigo computes the result as Messages[startIdx..], which
    /// breaks as soon as PrepareNextTurn replaces the list: a trimmed list gives
    /// an empty result, a grown one a shifted result (pi-net 18.1). pi keeps a
    /// separate newMessages array; so does this.
    /// </summary>
    private sealed class RunMessages(AgentContext context)
    {
        private readonly List<AgentMessage> _produced = [];

        // The context's length when the current reply started streaming, or -1.
        // StreamAssistantResponseAsync appends the partial reply itself, and no
        // hook runs while it streams, so the index stays valid until it returns.
        private int _streamingFrom = -1;

        public AgentContext Context => context;

        public void AddRange(IEnumerable<AgentMessage> messages)
        {
            foreach (var message in messages)
            {
                context.Messages.Add(message);
                _produced.Add(message);
            }
        }

        public void BeginStreaming() => _streamingFrom = context.Messages.Count;

        // The reply is normally already in the context (back-filled), so only
        // record it. A request that failed before streaming returns an error
        // message that was never appended; the result then leaves it out too,
        // so the result is always what the run added to the context.
        public void EndStreaming(AssistantMessage reply)
        {
            if (context.Messages.Count > _streamingFrom && ReferenceEquals(context.Messages[^1], reply))
            {
                _produced.Add(reply);
            }
            _streamingFrom = -1;
        }

        // Snapshot returns a copy of the run's messages, including a partial
        // reply when the run was cancelled mid-stream.
        public List<AgentMessage> Snapshot()
        {
            List<AgentMessage> messages = [.. _produced];
            if (_streamingFrom >= 0 && context.Messages.Count > _streamingFrom)
            {
                messages.Add(context.Messages[^1]);
            }
            return messages;
        }
    }
}
