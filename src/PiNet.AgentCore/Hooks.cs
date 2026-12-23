namespace PiNet.AgentCore;

/// <summary>
/// ThinkingLevel is how much a model should think before it answers. Where one can
/// be chosen, null means that nothing is asked for and the model does as it likes.
/// Members are declared from lowest to highest effort and the order is load-
/// bearing: Thinking.Fit compares levels with &lt;. Do not reorder.
/// </summary>
public enum ThinkingLevel
{
    Off,
    Minimal,
    Low,
    Medium,
    High,
    XHigh,
    Max,
}

/// <summary>
/// Optional distinguishes "not provided" from "provided, possibly null". Go
/// expresses this with a pointer (*any); for reference types C#'s nullable
/// annotations cannot, because null already means "provided as null".
/// </summary>
public readonly record struct Optional<T>(T Value)
{
    public bool HasValue { get; } = true;

    public static implicit operator Optional<T>(T value) => new(value);
}

/// <summary>
/// AfterToolCallResult is the optional override returned by the afterToolCall
/// hook. Every member is nullable/optional so the loop can distinguish "not
/// provided" from "provided, possibly default" — pi expresses this with `??`.
/// Fields are applied with field-level replacement, no deep merge (FR-5).
/// </summary>
public sealed record AfterToolCallResult
{
    public IReadOnlyList<Content>? Content { get; init; }
    public Optional<object?> Details { get; init; }
    public bool? Terminate { get; init; }
    public bool? IsError { get; init; }
}

/// <summary>
/// AgentLoopTurnUpdate is the optional result of the prepareNextTurn hook: it can
/// swap the context, model, or thinking level for the next turn. Nullable members
/// distinguish "not provided" from an explicit value; ThinkingLevel is
/// three-state (null = keep, Off = disable, level = set).
/// </summary>
public sealed record AgentLoopTurnUpdate
{
    public AgentContext? Context { get; init; }
    public string? Model { get; init; }
    public ThinkingLevel? ThinkingLevel { get; init; }
}
