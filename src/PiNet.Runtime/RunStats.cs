// What runs have used, in numbers (Go: internal/runtime/telemetry.go and
// internal/cli/telemetry.go). pigo calls it telemetry; nothing here is sent
// anywhere. The loop does not know about it: whoever reads the events counts.

using PiNet.AgentCore;

namespace PiNet.Runtime;

/// <summary>ToolStats is what one tool has done. Parallel calls count their time each.</summary>
public sealed record ToolStats(int Calls, int Failed, TimeSpan Time);

/// <summary>RunStats adds up the events of one or more runs. It has no lock: read it while no run is in progress.</summary>
public sealed class RunStats
{
    private readonly SortedDictionary<string, ToolStats> _tools = new(StringComparer.Ordinal);

    /// <summary>Requests to the model, those for summaries too.</summary>
    public int Requests { get; private set; }

    /// <summary>Requests of which the provider said how many tokens they took. Failed ones mostly do not.</summary>
    public int Counted { get; private set; }

    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    /// <summary>Replies that ended at the output limit.</summary>
    public int CutOff { get; private set; }

    /// <summary>Times the older messages were summarized.</summary>
    public int Summaries { get; private set; }

    /// <summary>The tools that ran, by name. A call that was refused did not run.</summary>
    public IReadOnlyDictionary<string, ToolStats> Tools => _tools;

    public void Apply(AgentEvent ev)
    {
        switch (ev)
        {
            case ToolExecutionUpdateEvent { PartialResult.Details: SubAgentProgress of }:
                Apply(of.Event); // sub-agents cost as much as the main one
                break;
            case TurnStartEvent or CompactionStartEvent:
                Requests++;
                break;
            case TurnEndEvent turn:
                Add(turn.Message.Usage);
                CutOff += turn.Message.StopReason == StopReasons.Length ? 1 : 0;
                break;
            case CompactionEndEvent end:
                Add(end.Usage);
                Summaries += end.Summarized > 0 ? 1 : 0;
                break;
            case ToolExecutionEndEvent { Elapsed: { } elapsed } end:
                var tool = _tools.GetValueOrDefault(end.ToolName) ?? new ToolStats(0, 0, TimeSpan.Zero);
                _tools[end.ToolName] = new(tool.Calls + 1, tool.Failed + (end.IsError ? 1 : 0), tool.Time + elapsed);
                break;
        }
    }

    private void Add(Usage? usage)
    {
        if (usage is null or { InputTokens: 0, OutputTokens: 0 })
        {
            return;
        }
        Counted++;
        InputTokens += usage.InputTokens;
        OutputTokens += usage.OutputTokens;
    }
}
