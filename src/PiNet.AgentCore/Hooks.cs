namespace PiNet.AgentCore;

/// <summary>
/// ThinkingLevel is the unified reasoning-effort enum (agent layer). It keeps
/// pi's full 6 levels; providers map it to their own wire format via a
/// per-model ThinkingLevelMap (decision #10).
/// Members are declared from lowest to highest effort and the order is load-
/// bearing: Thinking.TryClamp compares levels with &lt;=. Do not reorder.
/// </summary>
public enum ThinkingLevel
{
    Off,
    Minimal,
    Low,
    Medium,
    High,
    XHigh,
}

/// <summary>
/// ThinkingLevelMap maps a unified level to a provider-specific wire value.
/// A null value means "supported but disabled at this level"; an absent key means
/// "this level is not supported by the model". Dictionary already distinguishes
/// those two cases (ContainsKey vs null value), so no pointer is needed.
/// </summary>
public sealed class ThinkingLevelMap : Dictionary<ThinkingLevel, string?>;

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
