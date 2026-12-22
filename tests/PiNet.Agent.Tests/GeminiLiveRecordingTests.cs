// Replays streams recorded from the live Gemini APIs (2026-12-19, model
// gemini-3.5-flash-lite; no keys inside) through the real transport and the
// decoders. Unlike the hand-written fixtures, these are what the servers
// actually send, so they pin down behaviour the specs leave open.

using System.Text.Json;
using System.Text.Json.Nodes;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class GeminiLiveRecordingTests
{
    private static string Recording(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-live", name));

    private static async Task<AssistantMessage> Decode(IDecoder decoder, string recording)
    {
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(decoder, Recording(recording)));
        await foreach (var _ in stream.Events())
        {
        }
        return await stream.ResultAsync();
    }

    // --- OpenAI-compatible endpoint (/v1beta/openai/chat/completions) -------------

    [Fact]
    public async Task OpenAICompatToolCallKeepsTheThoughtSignature()
    {
        // The signature rides in tool_calls[].extra_content.google.thought_signature.
        // Without it the next request fails with 400 (seen live).
        var final = await Decode(new OpenAIDecoder(), "openai-tool.sse");

        var call = Assert.IsType<ToolCallContent>(Assert.Single(final.Content));
        Assert.Equal("get_weather", call.Name);
        Assert.StartsWith("EqQBCqEB", call.ThoughtSignature);
    }

    [Fact]
    public async Task OpenAICompatStopWithToolCallsIsToolUse()
    {
        // Gemini answers finish_reason "stop" even when it called a tool.
        var final = await Decode(new OpenAIDecoder(), "openai-tool.sse");

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
    }

    [Fact]
    public async Task OpenAICompatParallelCallsWithoutAnIndexStaySeparate()
    {
        // Gemini leaves "index" out and tells the calls apart by id only.
        // Recorded 2026-12-22; before 29.1 this gave one call with the arguments
        // {"path":"a.txt"}{"path":"b.txt"}.
        var final = await Decode(new OpenAIDecoder(), "openai-parallel.sse");

        var calls = final.Content.Cast<ToolCallContent>().ToList();
        Assert.Equal(
            [("call_3528864960790276061", "a.txt"), ("call_3528864960790277636", "b.txt")],
            calls.Select(c => (c.Id, c.Arguments.GetProperty("path").GetString()!)));
        // The signature belongs to the call it came with.
        Assert.StartsWith("EqQBCqEB", calls[0].ThoughtSignature);
        Assert.Null(calls[1].ThoughtSignature);
    }

    // --- native streamGenerateContent --------------------------------------------

    [Fact]
    public async Task NativeToolCallUsesTheRealId()
    {
        // functionCall carries an id now; pigo assumed it never does.
        var final = await Decode(new GeminiDecoder(), "native-tool.sse");

        var call = Assert.IsType<ToolCallContent>(Assert.Single(final.Content));
        Assert.Equal("call_7981679231055554654", call.Id);
        Assert.NotNull(call.ThoughtSignature);
        Assert.Equal(StopReasons.ToolUse, final.StopReason);
    }

    [Fact]
    public async Task NativeTextKeepsTheSignatureFromTheEmptyFinalPart()
    {
        // Confirms article 21.2 against real traffic: the last part is
        // {"text":"","thoughtSignature":...}.
        var final = await Decode(new GeminiDecoder(), "native-text.sse");

        var text = Assert.IsType<TextContent>(Assert.Single(final.Content));
        Assert.Contains("blue", text.Text);
        Assert.NotNull(text.TextSignature);
        Assert.Equal(new Usage(11, 76), final.Usage);
    }

    // --- Interactions API -------------------------------------------------------------

    [Fact]
    public async Task InteractionsToolCallTakesItsArgumentsFromTheDelta()
    {
        // Confirms article 21.1's guesses: events are bare (no {"data":...}
        // wrapper), step.start carries a placeholder {} even without argument
        // streaming, the arguments come as arguments_delta, and the status is
        // requires_action.
        var final = await Decode(new GeminiInteractionsDecoder(), "inter-tool.sse");

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.NotNull(Assert.IsType<ThinkingContent>(final.Content[0]).ThinkingSignature);
        var call = Assert.IsType<ToolCallContent>(final.Content[1]);
        Assert.Equal(("call_11875212540676564302", "get_weather"), (call.Id, call.Name));
        Assert.Equal("Paris", call.Arguments.GetProperty("city").GetString());
        Assert.Equal(new Usage(55, 16), final.Usage);
    }

    [Fact]
    public async Task InteractionsText()
    {
        var final = await Decode(new GeminiInteractionsDecoder(), "inter-text.sse");

        Assert.Equal(StopReasons.EndTurn, final.StopReason);
        Assert.Contains("Rayleigh", Assert.IsType<TextContent>(final.Content[1]).Text);
    }

    // --- sending the signature back (OpenAI-compatible request) --------------------

    [Fact]
    public void OpenAICompatRequestSendsTheSignatureBack()
    {
        var call = new ToolCallContent("c1", "read", JsonSerializer.SerializeToElement(new { path = "a" })) { ThoughtSignature = "sig-1" };
        var request = new CompletionRequest("m",
            new LlmContext("", [new AssistantMessage([call]), new ToolResultMessage("c1", "read", [new TextContent("x")])], []),
            new StreamConfig());

        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(request))!;

        var sent = body["messages"]![0]!["tool_calls"]![0]!;
        Assert.Equal("sig-1", sent["extra_content"]!["google"]!["thought_signature"]!.GetValue<string>());
    }

    [Fact]
    public void NoSignatureMeansNoExtraContent()
    {
        // Plain OpenAI histories never carry a signature: the request stays
        // exactly what OpenAI expects.
        var call = new ToolCallContent("c1", "read", JsonSerializer.SerializeToElement(new { }));
        var request = new CompletionRequest("m", new LlmContext("", [new AssistantMessage([call])], []), new StreamConfig());

        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(request))!;

        Assert.False(body["messages"]![0]!["tool_calls"]![0]!.AsObject().ContainsKey("extra_content"));
    }
}
