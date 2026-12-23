// Tests for ContextRepair (pi-net 28.1, no pigo counterpart): what an
// interrupted or failed run leaves in the context must not reach a provider.

using System.Text.Json;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public class ContextRepairTests
{
    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static TextContent Text(string text) => new(text);

    private static ToolCallContent Call(string id, string args = "{}") => new(id, "write", JsonDocument.Parse(args).RootElement.Clone());

    private static AssistantMessage Reply(string? stopReason, params Content[] content) => new(content) { StopReason = stopReason };

    private static ToolResultMessage Result(string id) => new(id, "write", [new TextContent("ok " + id)]);

    // Shape renders a message list compactly: roles, text, call ids, "!" for errors.
    private static string Shape(IEnumerable<Message> messages) => string.Join(" ", messages.Select(m => m switch
    {
        UserMessage => "user",
        AssistantMessage a => "assistant(" + string.Join(",", a.Content.Select(c => c switch
        {
            TextContent t => t.Text,
            ToolCallContent call => call.Id,
            _ => c.Type,
        })) + ")",
        ToolResultMessage r => (r.IsError ? "!" : "") + "result(" + r.ToolCallId + ")",
        _ => "?",
    }));

    private static string Repair(params Message[] messages) => Shape(ContextRepair.ForRequest(messages));

    [Fact]
    public void AHealthyConversationIsUnchanged()
    {
        Message[] messages =
        [
            User("go"),
            Reply(StopReasons.ToolUse, Text("ok"), Call("a"), Call("b")), Result("a"), Result("b"),
            Reply(StopReasons.EndTurn, Text("done")),
            User("next"),
        ];

        Assert.Equal(messages, ContextRepair.ForRequest(messages));
    }

    [Theory]
    [InlineData("openai", "end_turn", true)]
    [InlineData("openai", "end_turn", false, "anthropic/claude-opus-5.6")] // Claude through OpenRouter
    [InlineData("openai-responses", "end_turn", false, "x", "Claude-Opus-5.6")] // a router chose Claude
    [InlineData("anthropic", "end_turn", false)] // what came before is gone, and the provider checks that
    [InlineData("openai-responses", "end_turn", true)]
    [InlineData("openai-responses", "aborted", false)] // may lack the item it belongs to
    public void ThinkingThatWouldBeRefusedIsNotSentSigned(string api, string stopReason, bool signed, string model = "x", string? answeredBy = null)
    {
        static bool Signed(Message m) => ((AssistantMessage)m).Content.OfType<ThinkingContent>().Single().ThinkingSignature is not null;
        var reply = Reply(stopReason, new ThinkingContent("t") { ThinkingSignature = "S" }, Text("ok")) with { Api = api, Model = model, ResponseModel = answeredBy };

        // The first reply was kept by the compaction, the second came after it.
        var sent = ContextRepair.ForRequest([User("old"), new CompactionMessage("sum") { KeptCount = 2 }, reply, User("q"), reply]);

        Assert.Equal(signed, Signed(sent[1]));
        Assert.Equal(stopReason == "end_turn", Signed(sent[3]));
        Assert.True(Signed(reply)); // the conversation itself is unchanged
    }

    [Theory]
    [InlineData(null)] // cancelled while streaming: the partial has no stop reason
    [InlineData("error")]
    [InlineData("aborted")]
    public void ToolCallsOfACutOffReplyAreRemoved(string? stopReason)
    {
        Assert.Equal("user assistant(Let me) user", Repair(User("go"), Reply(stopReason, Text("Let me"), Call("a", "\"{\\\"pa\"")), User("next")));
        Assert.Equal("user user", Repair(User("go"), Reply(stopReason, Call("a")), User("next")));
    }

    [Fact]
    public void MissingResultsOfACompleteReplyAreFilledIn()
    {
        // The tools may have run, so the model must know the calls were made.
        var repaired = ContextRepair.ForRequest([User("go"), Reply(StopReasons.ToolUse, Call("a"), Call("b")), Result("a"), User("next")]);

        Assert.Equal("user assistant(a,b) result(a) !result(b) user", Shape(repaired));
        Assert.Contains("may or may not", ((TextContent)((ToolResultMessage)repaired[3]).Content[0]).Text);
        Assert.Equal("write", ((ToolResultMessage)repaired[3]).ToolName);
    }

    [Fact]
    public void RepliesWithNothingToSendAreLeftOut()
    {
        Assert.Equal("user user user", Repair(
            User("a"), Reply(StopReasons.Error), User("b"), Reply(null, new ThinkingContent("hmm"), Text(" ")), User("c")));
    }

    [Fact]
    public void AReusedIdInALaterTurnDoesNotCountAsAnAnswer()
    {
        Assert.Equal("user assistant(x) !result(x) user assistant(x) result(x)", Repair(
            User("a"), Reply(StopReasons.ToolUse, Call("x")), User("b"), Reply(StopReasons.ToolUse, Call("x")), Result("x")));
    }

    // The loop's stream is unbuffered, so it only advances while someone reads it.
    private static async Task Run(AgentContext context, IProvider provider)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var _ in AgentRunner.StartRun(context, NewRunConfig(provider)).Events(timeout.Token))
        {
        }
    }

    [Fact]
    public async Task ADroppedConnectionDoesNotPoisonTheNextRun()
    {
        // The provider closes the stream right after a tool call delta.
        var provider = new FauxProvider(ToolCallTurn("c1", "write", "{}")[..2], TextTurn("ok"));
        var context = new AgentContext { Messages = [User("go")] };
        await Run(context, provider);
        Assert.Equal("user assistant(c1)", Shape(context.Messages)); // the history keeps it

        context.Messages.Add(User("again"));
        await Run(context, provider);

        Assert.Equal("user user", Shape(provider.RequestAt(1).Context.Messages));
    }
}
