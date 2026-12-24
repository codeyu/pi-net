// How full the model's context is, for a status line (US-003, #386; Go:
// SetTelemetry in internal/cli/tui/statusbar.go).

using PiNet.AgentCore;

namespace PiNet.Runtime;

/// <summary>
/// ContextMeter keeps the number of tokens the next request takes, about. During a
/// run the loop's thread adds to the context, so the meter must not read it then:
/// it follows the events, and Refresh counts again when no run is in progress.
/// </summary>
public sealed class ContextMeter
{
    private readonly AgentContext _context;

    public ContextMeter(AgentContext context)
    {
        _context = context;
        Refresh();
    }

    /// <summary>About how many tokens are in use.</summary>
    public int Tokens { get; private set; }

    /// <summary>SummarizesAbove is the size at which the older messages are summarized; null when they never are.</summary>
    public static int? SummarizesAbove(int window) => window > 0 ? Compaction.Limit(window) : null;

    /// <summary>Refresh reads the context. Call it only while no run is using it.</summary>
    public void Refresh() => Tokens = Compaction.EstimateContext(_context);

    /// <summary>Apply follows a run by one event.</summary>
    public void Apply(AgentEvent ev)
    {
        switch (ev)
        {
            case TurnEndEvent { Message.StopReason: not (StopReasons.Error or StopReasons.Aborted) } turn:
                // The model's own count includes everything before; without one, add.
                var counted = turn.Message.Usage is { } usage ? usage.InputTokens + usage.OutputTokens : 0;
                Tokens = (counted > 0 ? counted : Tokens + Compaction.Estimate(turn.Message)) + turn.ToolResults.Sum(Compaction.Estimate);
                break;
            case CompactionEndEvent { Error: null } end:
                Tokens = end.TokensAfter;
                break;
        }
    }
}
