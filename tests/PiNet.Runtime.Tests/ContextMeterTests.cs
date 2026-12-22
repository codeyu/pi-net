// pi-net tests for ContextMeter: it follows a run by its events and agrees with
// the count of the context itself when the run is over.

namespace PiNet.Runtime.Tests;

public class ContextMeterTests
{
    private static AssistantMessage Reply(string text, Usage? usage = null, string stop = StopReasons.EndTurn) =>
        new([new TextContent(text)]) { Usage = usage, StopReason = stop };

    private static ToolResultMessage Result(string text) => new("1", "read", [new TextContent(text)]);

    [Fact]
    public void TheModelsCountIsUsedAndResultsAreAdded()
    {
        var context = new AgentContext { SystemPrompt = new string('x', 400) };
        var meter = new ContextMeter(context);
        Assert.Equal(100, meter.Tokens);

        var turn = new TurnEndEvent(Reply("ok", new Usage(1000, 50)), [Result(new string('y', 80))]);
        meter.Apply(turn);
        Assert.Equal(1070, meter.Tokens);

        context.Messages.AddRange([turn.Message, .. turn.ToolResults]);
        meter.Refresh();
        Assert.Equal(1070, meter.Tokens);
    }

    [Fact]
    public void WithoutACountTheTurnIsEstimated()
    {
        var meter = new ContextMeter(new AgentContext { SystemPrompt = new string('x', 400) });

        meter.Apply(new TurnEndEvent(Reply(new string('y', 40)), []));

        Assert.Equal(110, meter.Tokens);
    }

    [Fact]
    public void AFailedTurnChangesNothingAndACompactionSetsTheCount()
    {
        var meter = new ContextMeter(new AgentContext { SystemPrompt = new string('x', 400) });

        meter.Apply(new TurnEndEvent(Reply("", new Usage(9, 9), StopReasons.Error), []));
        meter.Apply(new CompactionEndEvent(100, 7, 0, 0, "failed"));
        Assert.Equal(100, meter.Tokens);

        meter.Apply(new CompactionEndEvent(100, 7, 3, 2));
        Assert.Equal(7, meter.Tokens);
    }
}
