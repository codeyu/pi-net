// Tests for the numbers of a run (Go: telemetry_test.go).

using System.Text.Json.Nodes;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class RunStatsTests
{
    private static TurnEndEvent Turn(string stop, Usage? usage) => new(new AssistantMessage([]) { StopReason = stop, Usage = usage }, []);

    private static ToolExecutionEndEvent Tool(string name, double? ms, bool isError = false) =>
        new("1", name, new([]), isError) { Elapsed = ms is { } time ? TimeSpan.FromMilliseconds(time) : null };

    [Fact]
    public void EventsAreAddedUp()
    {
        var stats = new RunStats();
        AgentEvent[] events =
        [
            new TurnStartEvent(), Turn(StopReasons.ToolUse, new Usage(100, 20)),
            Tool("read", 5), Tool("bash", 1000), Tool("bash", 500, isError: true), Tool("bash", null, isError: true),
            new CompactionStartEvent(9), new CompactionEndEvent(9, 5, 3, 1) { Usage = new Usage(50, 7) },
            new CompactionEndEvent(5, 5, 0, 4), // nothing to summarize, no request
            new CompactionStartEvent(9), new CompactionEndEvent(9, 9, 0, 1, "cut off") { Usage = new Usage(1, 1) },
            new TurnStartEvent(), Turn(StopReasons.Length, new Usage(0, 0)),
            new TurnStartEvent(), Turn(StopReasons.Error, null),
            new TurnStartEvent(), Turn(StopReasons.Error, null),
        ];
        foreach (var ev in events)
        {
            stats.Apply(ev);
        }

        Assert.Equal((6, 3, 151L, 28L), (stats.Requests, stats.Counted, stats.InputTokens, stats.OutputTokens));
        Assert.Equal((1, 1), (stats.CutOff, stats.Summaries));
        Assert.Equal(["bash", "read"], stats.Tools.Keys);
        Assert.Equal(new ToolStats(2, 1, TimeSpan.FromSeconds(1.5)), stats.Tools["bash"]);
    }

    [Fact]
    public async Task TheRequestForASummaryCounts()
    {
        var context = new AgentContext { Messages = [.. Enumerable.Range(0, 6).Select(i => (Message)new UserMessage([new TextContent(new string('x', 4000) + i)]))] };
        var usage = new Usage(77, 5);
        var loop = new LoopConfig
        {
            Model = "m",
            ContextWindow = 4000,
            Stream = (_, _, _, _) =>
            {
                var stream = new AssistantMessageEventStream(1);
                stream.SetResult(new AssistantMessage([new TextContent("short")]) { StopReason = StopReasons.EndTurn, Usage = usage });
                stream.Close();
                return Task.FromResult(stream);
            },
        };
        var stats = new RunStats();
        await foreach (var ev in AgentRunner.Compact(context, loop).Events(default))
        {
            stats.Apply(ev);
        }
        Assert.Equal((1, 1, 77L, 5L), (stats.Requests, stats.Summaries, stats.InputTokens, stats.OutputTokens));
    }

    [Fact]
    public async Task TheLastLineOfStreamJsonHasTheNumbers()
    {
        var provider = new FauxProvider(ToolCallTurn("c1", "echo", "{}"), TextTurn("done"));
        var output = new StringWriter();

        await Headless.RunAsync(new AgentContext { Messages = [new UserMessage([new TextContent("go")])] }, new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Mode = HeadlessMode.StreamJson, Out = output });

        var lines = output.ToString().Trim().Split('\n').Select(l => JsonNode.Parse(l)!).ToList();
        var stats = lines[^1]["stats"]!;
        Assert.Equal("agent_end", (string)lines[^1]["type"]!);
        Assert.Equal(["requests", "requestsCounted", "inputTokens", "outputTokens", "cutOff", "summaries", "tools"], stats.AsObject().Select(p => p.Key));
        Assert.Equal(2, (int)stats["requests"]!);
        Assert.Equal(["calls", "failed", "elapsedMs"], stats["tools"]!["echo"]!.AsObject().Select(p => p.Key));
        Assert.Equal((1, 0), ((int)stats["tools"]!["echo"]!["calls"]!, (int)stats["tools"]!["echo"]!["failed"]!));
        Assert.NotNull(lines.Single(l => (string)l["type"]! == "tool_execution_end")["elapsedMs"]);
        Assert.All(lines[..^1], l => Assert.Null(l["stats"]));
    }
}
