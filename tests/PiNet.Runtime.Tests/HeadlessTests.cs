// End-to-end tests for the headless / stdio run modes (US-020, #39). They
// drive Headless.RunAsync over the real faux provider seam (no loop-internal
// mocking) and assert the two output contracts — Print's final text and
// StreamJson's line-delimited JSON events — plus the success/failure signal
// the CLI maps to a process exit code.

using System.Text;
using System.Text.Json.Nodes;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public class HeadlessTests
{
    private static AgentContext Start(string text = "start") =>
        new() { Messages = [new UserMessage(text.Length == 0 ? [] : [new TextContent(text)])] };

    private static List<JsonObject> JsonLines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    // --- ports of pigo headless_test.go -------------------------------------------

    [Fact]
    public async Task PrintMode()
    {
        var provider = new FauxProvider(
            ToolCallTurn("call-1", "echo", """{"msg":"hi"}"""), // turn 1: tool call
            TextTurn("final answer"));                         // turn 2: final text
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Mode = HeadlessMode.Print, Out = output });

        Assert.Equal("final answer\n", output.ToString());
    }

    [Fact]
    public async Task StreamJson()
    {
        var provider = new FauxProvider(ToolCallTurn("call-1", "echo", """{"msg":"hi"}"""), TextTurn("done"));
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Mode = HeadlessMode.StreamJson, Out = output });

        var types = JsonLines(output.ToString()).Select(e => e["type"]!.GetValue<string>()).ToList();
        Assert.NotEmpty(types);
        Assert.All(types, t => Assert.False(string.IsNullOrEmpty(t)));
        Assert.Equal(EventTypes.AgentStart, types[0]);
        Assert.Equal(EventTypes.AgentEnd, types[^1]);
        Assert.Contains(EventTypes.ToolExecutionEnd, types);
    }

    [Fact]
    public void AWaitIsALineOfItsOwn() => Assert.Equal(
        """{"type":"wait","waitMs":36433,"reason":"upstream 429: limit"}""",
        Headless.EventEnvelope(new WaitEvent(TimeSpan.FromMilliseconds(36_433), "upstream 429: limit")).ToJsonString());

    [Fact]
    public async Task ReportsFailure()
    {
        var errorMessage = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "boom" };
        var provider = new FauxProvider([new StreamStartEvent(new AssistantMessage([])), new StreamDoneEvent(errorMessage)]);

        var e = await Assert.ThrowsAsync<RunFailedException>(() =>
            Headless.RunAsync(Start(""), new HeadlessConfig { Run = NewRunConfig(provider), Out = new StringWriter() }));

        Assert.Contains("boom", e.Message);
    }

    [Fact]
    public async Task AbortedReplyIsAFailure()
    {
        // The provider itself reports aborted (no cancellation on our side).
        var aborted = new AssistantMessage([new TextContent("half")]) { StopReason = StopReasons.Aborted };
        var provider = new FauxProvider([new StreamStartEvent(new AssistantMessage([])), new StreamDoneEvent(aborted)]);

        var e = await Assert.ThrowsAsync<RunFailedException>(() =>
            Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider), Out = new StringWriter() }));

        Assert.Equal("aborted", e.Reason);
    }

    [Fact]
    public async Task FailureAfterAGoodTurnIsStillAFailure()
    {
        // Seen live (24.1): turn 1 calls a tool fine, turn 2's request is
        // rejected. The error reply never enters the context (article 18.1), so
        // the run result's last assistant message is turn 1's — which must not
        // turn the run into a success.
        var provider = new FailSecondCall(new FauxProvider(ToolCallTurn("c1", "echo", "{}")));
        var output = new StringWriter();

        var e = await Assert.ThrowsAsync<RunFailedException>(() =>
            Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Out = output }));

        Assert.Contains("upstream 400", e.Message);
    }

    // FailSecondCall delegates the first call and refuses every later one at
    // stream-build time, like a server answering 400.
    private sealed class FailSecondCall(IProvider inner) : IProvider
    {
        private int _calls;

        public string Name => inner.Name;

        public IReadOnlyList<Model> Models => inner.Models;

        public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1
                ? inner.StreamCompletionAsync(request, cancellationToken)
                : throw new TransportException("transport: upstream 400: missing thought_signature");
    }

    [Fact]
    public async Task NilWriter()
    {
        var provider = new FauxProvider(TextTurn("x"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Headless.RunAsync(Start(""), new HeadlessConfig { Run = NewRunConfig(provider), Out = null }));
        Assert.Equal(0, provider.CallCount); // rejected before the loop starts
    }

    // --- pi-net additions -----------------------------------------------------------

    [Fact]
    public async Task StreamJsonEnvelopesCarryTheWhitelistedFields()
    {
        var provider = new FauxProvider(ToolCallTurn("call-1", "echo", """{"secret":"sk-should-not-leak"}"""), TextTurn("done"));
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Mode = HeadlessMode.StreamJson, Out = output });

        var lines = JsonLines(output.ToString());
        var start = lines.First(l => l["type"]!.GetValue<string>() == EventTypes.ToolExecutionStart);
        Assert.Equal(("call-1", "echo"), (start["toolCallId"]!.GetValue<string>(), start["toolName"]!.GetValue<string>()));
        var end = lines.First(l => l["type"]!.GetValue<string>() == EventTypes.ToolExecutionEnd);
        Assert.False(end["isError"]!.GetValue<bool>());
        var turnEnds = lines.Where(l => l["type"]!.GetValue<string>() == EventTypes.TurnEnd).ToList();
        Assert.Equal(["echo"], turnEnds[0]["toolCalls"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(("end_turn", "done"), (turnEnds[1]["stopReason"]!.GetValue<string>(), turnEnds[1]["text"]!.GetValue<string>()));
        // The messages this run added: assistant(tool) + toolResult + assistant(text).
        Assert.Equal(3, lines[^1]["messageCount"]!.GetValue<int>());
        // Tool arguments are not on the whitelist: they never reach the output.
        Assert.DoesNotContain("sk-should-not-leak", output.ToString());
    }

    [Fact]
    public async Task NonAsciiTextStaysReadable()
    {
        var provider = new FauxProvider(TextTurn("完成了 <ok>"));
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider), Mode = HeadlessMode.StreamJson, Out = output });

        Assert.Contains("完成了", output.ToString());
        Assert.Equal("完成了 <ok>", JsonLines(output.ToString()).Last(l => l.ContainsKey("text"))["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task PrintModeKeepsAnExistingTrailingNewline()
    {
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(new FauxProvider(TextTurn("line\n"))), Out = output });

        Assert.Equal("line\n", output.ToString());
    }

    [Fact]
    public async Task EmptyAnswerPrintsNothing()
    {
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(new FauxProvider(TextTurn(""))), Out = output });

        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task StreamJsonWritesNoFinalText()
    {
        var output = new StringWriter();

        await Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(new FauxProvider(TextTurn("hello"))), Mode = HeadlessMode.StreamJson, Out = output });

        Assert.All(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.StartsWith("{", line));
    }

    [Fact]
    public async Task CancelledRunIsNeverASuccess()
    {
        // Cancelled before any assistant message exists: the result is empty,
        // which must not read as "finished with nothing to say" (exit 0).
        var provider = new FauxProvider(TextTurn("slow")) { Delay = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var output = new StringWriter();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider), Out = output }, cts.Token))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task BrokenPipeStillDrainsTheRun()
    {
        // The first write fails. The run must still finish (the producer is not
        // left blocked) and the write failure is what gets reported.
        var provider = new FauxProvider(ToolCallTurn("c1", "echo", "{}"), TextTurn("done"));

        var e = await Assert.ThrowsAsync<IOException>(() =>
            Headless.RunAsync(Start(), new HeadlessConfig { Run = NewRunConfig(provider, EchoTool()), Mode = HeadlessMode.StreamJson, Out = new BrokenWriter() }))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("broken pipe", e.Message);
        Assert.Equal(2, provider.CallCount); // the loop ran to the end
    }

    private sealed class BrokenWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteAsync(string? value) => throw new IOException("broken pipe");
    }
}
