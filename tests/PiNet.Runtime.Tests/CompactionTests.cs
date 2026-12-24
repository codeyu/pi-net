// Tests for context compaction (Go: internal/compaction/*_test.go and
// internal/runtime/compaction_test.go).

using System.Text.Json;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class CompactionTests
{
    // With this window the limit is 6000 tokens, and 2000 are kept.
    private const int Window = 8000;

    private static UserMessage User(int tokens, string start = "") => new([new TextContent(start.PadRight(tokens * 4, 'u'))]);

    private static AssistantMessage Reply(int tokens, string start = "") =>
        new([new TextContent(start.PadRight(tokens * 4, 'a'))]) { StopReason = StopReasons.EndTurn };

    private static AssistantMessage Call(string id, string tool, string path) =>
        new([new ToolCallContent(id, tool, JsonSerializer.SerializeToElement(new { path }))]) { StopReason = StopReasons.ToolUse };

    private static ToolResultMessage Result(string id, int tokens, bool isError = false) =>
        new(id, "tool", [new TextContent(new string('r', tokens * 4))]) { IsError = isError };

    private static AgentContext Context(params Message[] messages) => new() { SystemPrompt = "system", Messages = [.. messages] };

    private static LoopConfig Config(FauxProvider provider, int window = Window) =>
        new() { Model = "faux", Stream = provider.AsStreamFn(), ContextWindow = window };

    private static async Task<List<AgentEvent>> Collect(LoopEventStream stream)
    {
        var events = new List<AgentEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var ev in stream.Events(timeout.Token))
        {
            events.Add(ev);
        }
        await stream.ResultAsync(timeout.Token);
        return events;
    }

    private static string Text(Message message) => ((UserMessage)message).Content.ContentToText();

    [Theory]
    [InlineData("", 0)]
    [InlineData("abcde", 2)]
    [InlineData("你好世界", 3)] // 12 bytes; by chars it would be 1
    public void TokensAreEstimatedFromBytes(string text, int tokens) => Assert.Equal(tokens, Compaction.EstimateText(text));

    [Fact]
    public void AMeasuredReplyCountsMoreThanAnEstimate()
    {
        var measured = Reply(5) with { Usage = new Usage(700, 50) };

        Assert.Equal(760, Compaction.EstimateContext(Context(User(3000), measured, User(10))));
        Assert.Equal(2 + 3000 + 5 + 10, Compaction.EstimateContext(Context(
            User(3000), measured with { StopReason = StopReasons.Aborted }, User(10))));
    }

    [Theory]
    [InlineData(0, "U10 A10 U10")] // everything is recent
    [InlineData(2, "U900 A900 U90 A90")]
    [InlineData(1, "U900 A90 U10")] // in the middle of a turn, before a reply
    [InlineData(4, "U10 A10 R90 R90 A10")] // not between a call and its results
    [InlineData(1, "U900 A10 R900")] // the last result alone is too large: with its call
    [InlineData(1, "U900 A10 R10 R900")]
    [InlineData(0, "A10 R900")]
    public void TheCutKeepsResultsWithTheirCall(int expected, string conversation)
    {
        Message[] messages = [.. conversation.Split(' ').Select(m => (Message)(m[0] switch
        {
            'U' => User(int.Parse(m[1..])),
            'A' => Reply(int.Parse(m[1..])),
            _ => Result("1", int.Parse(m[1..])),
        }))];

        Assert.Equal(expected, Compaction.CutPoint(messages, 0, 100));
    }

    [Fact]
    public async Task ASummaryThatHasToWaitSaysSoToo()
    {
        var provider = new FauxProvider(TextTurn("SUMMARY"));
        var config = Config(provider);
        var answer = config.Stream!;
        config.Stream = async (model, llm, request, ct) =>
        {
            await request.OnWait!(TimeSpan.FromSeconds(9), "limit", ct);
            return await answer(model, llm, request, ct);
        };
        var events = new List<AgentEvent>();

        await Compaction.CompactAsync(Context(User(3000), Reply(3000), User(1500), Reply(500), User(10)), config, (ev, _) =>
        {
            events.Add(ev);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal([typeof(CompactionStartEvent), typeof(WaitEvent), typeof(CompactionEndEvent)], events.Select(e => e.GetType()));
    }

    [Fact]
    public async Task OldMessagesAreSummarizedForTheModelAndStayInTheConversation()
    {
        var provider = new FauxProvider(TextTurn("SUMMARY"), TextTurn("answer"));
        var context = Context(User(3000, "first question"), Reply(3000), User(1500, "second question"), Reply(500), User(10, "now"));
        Message[] original = [.. context.Messages];
        var config = NewRunConfig(provider, EchoTool());
        config.Loop.ContextWindow = Window;
        context.Tools = [EchoTool()];

        var events = await Collect(AgentLoop.Start(context, config));

        var summarize = provider.RequestAt(0).Context;
        Assert.Equal(Compaction.SystemPrompt, summarize.SystemPrompt);
        Assert.Empty(summarize.Tools);
        var prompt = Text(Assert.Single(summarize.Messages));
        Assert.Contains("[User]: first question", prompt);
        Assert.DoesNotContain("second question", prompt);

        var request = provider.RequestAt(1).Context.Messages;
        Assert.Equal(4, request.Count);
        Assert.Contains("<summary>\nSUMMARY\n</summary>", Text(request[0]));
        Assert.Equal(original[2..], request.Skip(1));

        Assert.Equal(original, context.Messages.Where(m => m is not CompactionMessage).Take(5));
        Assert.IsType<CompactionMessage>(context.Messages[2]);
        var end = Assert.Single(events.OfType<CompactionEndEvent>());
        Assert.Equal((2, 3, null), (end.Summarized, end.Kept, end.Error));
        Assert.InRange(end.TokensAfter, 2000, 2200);
        Assert.Equal(8012, Assert.Single(events.OfType<CompactionStartEvent>()).Tokens);
        Assert.Equal(2, provider.CallCount);
    }

    [Theory]
    [InlineData(500, 0)]   // no window is that small: not worth a request
    [InlineData(3000, 1)]
    public async Task TheWindowIsAskedForOnceItMatters(int tokens, int expected)
    {
        var provider = new FauxProvider(expected > 0 ? [TextTurn("SUMMARY"), TextTurn("answer")] : [TextTurn("answer")]);
        var context = Context(User(tokens), Reply(tokens), User(tokens / 2), Reply(tokens / 6), User(10, "now"));
        var config = NewRunConfig(provider);
        var asked = 0;
        config.Loop.GetContextWindow = _ => ValueTask.FromResult(asked++ is 0 ? Window : 0);

        var events = await Collect(AgentLoop.Start(context, config));

        Assert.Equal(expected, asked);
        Assert.Equal(expected, events.OfType<CompactionEndEvent>().Count(e => e.Summarized > 0));
        Assert.Equal(0, config.Loop.ContextWindow); // the caller's own is not touched
    }

    [Fact]
    public async Task ACompactionByHandAsksForTheWindow()
    {
        var context = Context(User(3000), Reply(3000), User(1500), Reply(500));
        var config = Config(new FauxProvider(TextTurn("SUMMARY")), 0);
        config.GetContextWindow = _ => ValueTask.FromResult(Window);
        await Collect(AgentLoop.Compact(context, config, default));
        Assert.Equal(2, context.Messages.OfType<CompactionMessage>().Single().KeptCount); // without: nothing to do
    }

    [Fact]
    public async Task ASecondCompactionBuildsOnTheFirst()
    {
        var provider = new FauxProvider(TextTurn("SUMMARY ONE"), TextTurn("SUMMARY TWO"));
        var context = Context(User(3000, "oldest"), Call("1", "read", "a.txt"), Result("1", 10), Call("1", "read", "b.txt"), Result("1", 10), Reply(2000));
        await Collect(AgentLoop.Compact(context, Config(provider), default));
        context.Messages.AddRange([User(3000, "newer"), Call("1", "edit", "a.txt"), Result("1", 10), Reply(2000)]);

        await Collect(AgentLoop.Compact(context, Config(provider), default));

        var prompt = Text(provider.RequestAt(1).Context.Messages[0]);
        Assert.Contains("<previous-summary>\nSUMMARY ONE\n</previous-summary>", prompt);
        Assert.Contains("[User]: newer", prompt);
        Assert.DoesNotContain("oldest", prompt);
        var sent = ContextRepair.ForRequest(context.Messages);
        Assert.Equal(2, sent.Count);
        Assert.EndsWith("SUMMARY TWO\n</summary>\n\n<read-files>\nb.txt\n</read-files>\n\n<modified-files>\na.txt\n</modified-files>", Text(sent[0]));
        Assert.Equal(2, context.Messages.Count(m => m is CompactionMessage));
    }

    [Fact]
    public async Task ACallThatFailedDidNotChangeAFile()
    {
        var context = Context(User(3000), Call("1", "write", "refused.txt"), Result("1", 10, isError: true), Reply(2000));

        await Collect(AgentLoop.Compact(context, Config(new FauxProvider(TextTurn("S"))), default));

        Assert.Empty(context.Messages.OfType<CompactionMessage>().Single().ModifiedFiles);
    }

    [Fact]
    public async Task UsageFromBeforeTheCompactionDoesNotCountAfterIt()
    {
        var context = Context(User(3000), Reply(2000) with { Usage = new Usage(7000, 100) });
        await Collect(AgentLoop.Compact(context, Config(new FauxProvider(TextTurn("S"))), default));

        Assert.InRange(Compaction.EstimateContext(context), 2000, 2100); // pigo: 7100

        context.Messages.AddRange([User(10), Reply(1) with { Usage = new Usage(2500, 1) }]);
        Assert.Equal(2501, Compaction.EstimateContext(context));
    }

    [Theory]
    [InlineData(0)] // unknown
    [InlineData(8100)] // the limit is 6075
    public async Task NothingIsSummarizedWithoutNeed(int window)
    {
        var provider = new FauxProvider(TextTurn("answer"));
        var config = NewRunConfig(provider);
        config.Loop.ContextWindow = window;

        var events = await Collect(AgentLoop.Start(Context(User(3000), Reply(3000), User(10)), config));

        Assert.Equal(1, provider.CallCount);
        Assert.DoesNotContain(events, e => e is CompactionStartEvent);
    }

    public static TheoryData<string, string> BadSummaries => new()
    {
        { "error", "server is down" }, { "length", "cut off" }, { "empty", "empty summary" }, { "long", "as long as" },
    };

    [Theory]
    [MemberData(nameof(BadSummaries))]
    public async Task AFailedSummaryChangesNothingAndIsNotTriedAgainInTheRun(string kind, string message)
    {
        var bad = new AssistantMessage([new TextContent("half a summ")]) { StopReason = StopReasons.Length };
        AssistantMessageEvent[] summary = kind switch
        {
            "error" => [new StreamErrorEvent(new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "server is down" })],
            "length" => [new StreamDoneEvent(bad)],
            "empty" => TextTurn(" "),
            _ => TextTurn(new string('s', 40000)),
        };
        var provider = new FauxProvider(summary, ToolCallTurn("1", "echo", "{}"), TextTurn("answer"));
        var context = Context(User(3000), Reply(4000), User(10));
        var config = NewRunConfig(provider, EchoTool());
        config.Loop.ContextWindow = Window;

        var events = await Collect(AgentLoop.Start(context, config));

        Assert.Contains(message, Assert.Single(events.OfType<CompactionEndEvent>()).Error);
        Assert.DoesNotContain(context.Messages, m => m is CompactionMessage);
        Assert.Equal(3, provider.CallCount); // the run went on
    }

    [Fact]
    public async Task CancellingChangesNothing()
    {
        var provider = new FauxProvider(TextTurn("S")) { Delay = TimeSpan.FromSeconds(30) };
        var context = Context(User(3000), Reply(3000));
        using var cancel = new CancellationTokenSource();

        var stream = AgentLoop.Compact(context, Config(provider), cancel.Token);
        await foreach (var ev in stream.Events(CancellationToken.None))
        {
            Assert.IsType<CompactionStartEvent>(ev);
            cancel.Cancel();
        }

        Assert.Empty(await stream.ResultAsync(CancellationToken.None));
        Assert.Equal(2, context.Messages.Count);
    }

    [Fact]
    public async Task AskedForWithNothingOldItSaysSoWithoutARequest()
    {
        var provider = new FauxProvider();

        var events = await Collect(AgentLoop.Compact(Context(User(10), Reply(10)), Config(provider), default));

        Assert.Equal(new CompactionEndEvent(22, 22, 0, 2), Assert.Single(events));
        Assert.Equal(0, provider.CallCount);
    }

    [Fact]
    public void LongResultsAreCutInTheTranscriptNotInsideACharacter()
    {
        var text = Compaction.Transcript([new ToolResultMessage("1", "read", [new TextContent(new string('x', 1999) + "😀 and more")])]);

        Assert.Equal($"[Tool result]: {new string('x', 1999)}\n[... 11 more characters]", text);
    }
}
