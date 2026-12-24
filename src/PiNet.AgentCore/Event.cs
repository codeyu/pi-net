namespace PiNet.AgentCore;

/// <summary>
/// AgentEvent is the sealed base implemented by every event the loop emits.
/// Consumers dispatch with a type switch, consistent with Content. pi-net covers
/// all 10 of pi's event types (PRD FR-24).
/// </summary>
public abstract record AgentEvent
{
    private protected AgentEvent() { }

    /// <summary>
    /// EventType returns the discriminant string, useful for logging and for
    /// serialising events to the stream-json/stdio protocol (US-020).
    /// </summary>
    public abstract string EventType { get; }
}

/// <summary>Event type discriminants.</summary>
public static class EventTypes
{
    public const string AgentStart = "agent_start";
    public const string AgentEnd = "agent_end";
    public const string TurnStart = "turn_start";
    public const string TurnEnd = "turn_end";
    public const string MessageStart = "message_start";
    public const string MessageUpdate = "message_update";
    public const string MessageEnd = "message_end";
    public const string ToolExecutionStart = "tool_execution_start";
    public const string ToolExecutionUpdate = "tool_execution_update";
    public const string ToolExecutionEnd = "tool_execution_end";
    public const string ToolApproval = "tool_approval";
    public const string CompactionStart = "compaction_start";
    public const string CompactionEnd = "compaction_end";
    public const string Reminder = "reminder";
    public const string Wait = "wait";
    public const string Hook = "hook";
    public const string Goal = "goal";
}

/// <summary>AgentStartEvent is emitted once when a loop run begins.</summary>
public sealed record AgentStartEvent : AgentEvent
{
    public override string EventType => EventTypes.AgentStart;
}

/// <summary>
/// AgentEndEvent is emitted once when a loop run ends, carrying the messages
/// newly produced during this run (the EventStream result).
/// </summary>
public sealed record AgentEndEvent(IReadOnlyList<AgentMessage> Messages) : AgentEvent
{
    public override string EventType => EventTypes.AgentEnd;
}

/// <summary>TurnStartEvent marks the start of a turn (a single assistant response cycle).</summary>
public sealed record TurnStartEvent : AgentEvent
{
    public override string EventType => EventTypes.TurnStart;
}

/// <summary>
/// TurnEndEvent marks the end of a turn, with the assistant message and any tool
/// results produced during it.
/// </summary>
public sealed record TurnEndEvent(AssistantMessage Message, IReadOnlyList<ToolResultMessage> ToolResults) : AgentEvent
{
    public override string EventType => EventTypes.TurnEnd;
}

/// <summary>MessageStartEvent is emitted when a message begins streaming.</summary>
public sealed record MessageStartEvent(AgentMessage? Message) : AgentEvent
{
    public override string EventType => EventTypes.MessageStart;
}

/// <summary>
/// MessageUpdateEvent is emitted for each streaming delta, carrying the current
/// partial message and the raw provider-level event that produced it.
/// </summary>
public sealed record MessageUpdateEvent(AgentMessage? Message, object? AssistantMessageEvent) : AgentEvent
{
    public override string EventType => EventTypes.MessageUpdate;
}

/// <summary>MessageEndEvent is emitted when a message finishes streaming.</summary>
public sealed record MessageEndEvent(AgentMessage? Message) : AgentEvent
{
    public override string EventType => EventTypes.MessageEnd;
}

/// <summary>ToolExecutionStartEvent is emitted before a tool runs.</summary>
public sealed record ToolExecutionStartEvent(string ToolCallId, string ToolName, object? Args) : AgentEvent
{
    public override string EventType => EventTypes.ToolExecutionStart;
}

/// <summary>ToolExecutionUpdateEvent carries a partial result during tool execution.</summary>
public sealed record ToolExecutionUpdateEvent(string ToolCallId, string ToolName, AgentToolResult PartialResult) : AgentEvent
{
    public override string EventType => EventTypes.ToolExecutionUpdate;
}

/// <summary>ToolExecutionEndEvent is emitted when a tool finishes.</summary>
public sealed record ToolExecutionEndEvent(string ToolCallId, string ToolName, AgentToolResult Result, bool IsError) : AgentEvent
{
    /// <summary>How long the tool worked, without the time the user took to allow it. Null when it did not run.</summary>
    public TimeSpan? Elapsed { get; init; }

    public override string EventType => EventTypes.ToolExecutionEnd;
}

/// <summary>CompactionStartEvent is emitted before older messages are summarized, which takes a model request.</summary>
public sealed record CompactionStartEvent(int Tokens) : AgentEvent
{
    public override string EventType => EventTypes.CompactionStart;
}

/// <summary>
/// CompactionEndEvent follows every CompactionStartEvent, unless the run was
/// cancelled. With Error, or with Summarized 0 (all messages are recent), nothing
/// was changed. Token numbers are estimates.
/// </summary>
public sealed record CompactionEndEvent(int TokensBefore, int TokensAfter, int Summarized, int Kept, string? Error = null) : AgentEvent
{
    /// <summary>What the request for the summary took, if there was one and the provider said.</summary>
    public Usage? Usage { get; init; }

    public override string EventType => EventTypes.CompactionEnd;
}

/// <summary>HookEvent is emitted when a hook of the user has something to say, or failed. Hook is when it ran, Command what it is.</summary>
public sealed record HookEvent(string Hook, string Command, string Text) : AgentEvent
{
    public override string EventType => EventTypes.Hook;
}

/// <summary>GoalEvent is emitted when the work on a goal ends. Status is complete, blocked or paused; Text says what was done, or why.</summary>
public sealed record GoalEvent(string Status, string Text) : AgentEvent
{
    public override string EventType => EventTypes.Goal;
}

/// <summary>WaitEvent is emitted when the provider is busy or a limit is reached, and the request is sent again after Wait.</summary>
public sealed record WaitEvent(TimeSpan Wait, string Reason) : AgentEvent
{
    public override string EventType => EventTypes.Wait;
}

/// <summary>ReminderEvent is emitted when the program tells the model something, before the request that has it.</summary>
public sealed record ReminderEvent(ReminderMessage Message) : AgentEvent
{
    public override string EventType => EventTypes.Reminder;
}

/// <summary>
/// EmitFunc emits a loop-level AgentEvent honoring cancellation. A failure
/// (e.g. OperationCanceledException) aborts the caller.
/// </summary>
public delegate ValueTask EmitFunc(AgentEvent @event, CancellationToken cancellationToken);

/// <summary>ToolApproval is the user's answer to a <see cref="ToolApprovalEvent"/>. No is 0, the default value.</summary>
public enum ToolApproval
{
    No = 0,

    /// <summary>This call may run.</summary>
    Once,

    /// <summary>This call and all later ones of this session may run.</summary>
    Session,
}

/// <summary>
/// ToolApprovalEvent asks the user whether a tool call may run; the call waits
/// until Answer is set. pi has no such event, and it is not one of its ten: it is
/// emitted only when the host of the loop has somebody to ask.
/// </summary>
public sealed record ToolApprovalEvent(
    string ToolCallId, string ToolName, System.Text.Json.JsonElement Args, TaskCompletionSource<ToolApproval> Answer) : AgentEvent
{
    public override string EventType => EventTypes.ToolApproval;
}
