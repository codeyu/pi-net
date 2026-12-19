using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class GeminiDecoderTests
{
    // A recorded Gemini streamGenerateContent SSE stream (alt=sse) covering a
    // thinking part, a text part and a functionCall part, ending with
    // finishReason=STOP and usageMetadata (same fixture as pigo).
    private const string ToolCallSse = """
        data: {"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"content":{"parts":[{"thought":true,"text":"Let me think."}],"role":"model"}}]}

        data: {"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"content":{"parts":[{"text":"I'll check "}],"role":"model"}}]}

        data: {"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"content":{"parts":[{"text":"the weather."}],"role":"model"}}]}

        data: {"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"content":{"parts":[{"functionCall":{"name":"get_weather","args":{"city":"SF"}}}],"role":"model"}}]}

        data: {"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":21,"candidatesTokenCount":14}}


        """;

    private static (List<AssistantMessageEvent> Events, AssistantMessage? Final) Feed(string body) =>
        SseFixtures.FeedSse(new GeminiDecoder(), body);

    private static string Lines(params string[] payloads) => SseFixtures.Lines(payloads);

    private static string Text(string text) =>
        $$$"""{"candidates":[{"content":{"parts":[{"text":{{{JsonSerializer.Serialize(text)}}}}],"role":"model"}}]}""";

    private static string Call(string name, string args) =>
        $$$"""{"candidates":[{"content":{"parts":[{"functionCall":{"name":"{{{name}}}","args":{{{args}}}}}],"role":"model"}}]}""";

    private static string Finish(string reason) => $$"""{"candidates":[{"finishReason":"{{reason}}"}]}""";

    // --- ports of pigo gemini_test.go ---------------------------------------------

    [Fact]
    public void ToolCallStream()
    {
        var (events, final) = Feed(ToolCallSse);

        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.NotNull(final);
        // A functionCall present → tool_use even though Gemini reports STOP.
        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(new Usage(21, 14), final.Usage);
        Assert.Equal(("resp-1", "gemini-2.0-flash"), (final.ResponseId, final.ResponseModel));

        Assert.Equal(3, final.Content.Count);
        Assert.Equal("Let me think.", Assert.IsType<ThinkingContent>(final.Content[0]).Thinking);
        Assert.Equal("I'll check the weather.", Assert.IsType<TextContent>(final.Content[1]).Text);
        var tool = Assert.IsType<ToolCallContent>(final.Content[2]);
        Assert.Equal("get_weather", tool.Name);
        Assert.NotEmpty(tool.Id);
        Assert.Equal("SF", tool.Arguments.GetProperty("city").GetString());
    }

    [Fact]
    public void TextOnlyStop()
    {
        var (_, final) = Feed(Lines(Text("Hello"), Text(" world"),
            """{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":2}}"""));

        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Equal("Hello world", Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public void MaxTokensMapsToLength()
    {
        var (_, final) = Feed(Lines(Text("truncated"), Finish("MAX_TOKENS")));

        Assert.Equal(StopReasons.Length, final!.StopReason);
    }

    [Fact]
    public void ErrorPayload()
    {
        var e = Assert.Throws<ProviderStreamException>(() =>
            new GeminiDecoder().Decode("""{"error":{"code":429,"status":"RESOURCE_EXHAUSTED","message":"quota"}}"""));

        Assert.Equal("gemini RESOURCE_EXHAUSTED: quota", e.Message);
        Assert.Equal(("gemini", "RESOURCE_EXHAUSTED"), (e.Provider, e.ErrorType));
    }

    [Fact]
    public void MalformedPayload()
    {
        var e = Assert.Throws<JsonException>(() => new GeminiDecoder().Decode("{not json"));

        Assert.StartsWith("gemini: parse response: ", e.Message);
    }

    [Fact]
    public void FinishFlushesPartial()
    {
        var (events, final) = Feed(Lines(Text("partial")));

        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Single(final.Content);
    }

    [Fact]
    public async Task ThroughTransport()
    {
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(new GeminiDecoder(), ToolCallSse));

        var kinds = new List<string>();
        await foreach (var ev in stream.Events())
        {
            kinds.Add(ev.EventKind);
        }
        var final = await stream.ResultAsync();

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(3, final.Content.Count);
        Assert.Equal(StreamEventKinds.Done, kinds[^1]);
    }

    // --- pi-net additions ---------------------------------------------------------

    [Fact]
    public void ArgumentsAreAnObjectRightAway()
    {
        // No fragments to accumulate: the call's first snapshot is already final.
        var events = new GeminiDecoder().Decode(Call("read", """{"path":"a.txt"}"""));

        var call = ((StreamToolCallEvent)Assert.Single(events)).Partial.Content.OfType<ToolCallContent>().Single();
        Assert.Equal("a.txt", call.Arguments.GetProperty("path").GetString());
    }

    [Fact]
    public void CallsGetDistinctSyntheticIdsInArrivalOrder()
    {
        var (_, final) = Feed(Lines(Call("read", """{"path":"a"}"""), Call("read", """{"path":"b"}"""), Finish("STOP")));

        var calls = final!.Content.Cast<ToolCallContent>().ToList();
        Assert.Equal(["call_0", "call_1"], calls.Select(c => c.Id));
        Assert.Equal(["a", "b"], calls.Select(c => c.Arguments.GetProperty("path").GetString()));
    }

    [Fact]
    public void MissingArgsBecomeAnEmptyObject()
    {
        var (_, final) = Feed(Lines("""{"candidates":[{"content":{"parts":[{"functionCall":{"name":"ls"}}]}}]}"""));

        var args = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content)).Arguments;
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
        Assert.Empty(args.EnumerateObject());
    }

    [Fact]
    public void CutShortCallStillMeansToolUse()
    {
        // No finishReason arrived, but a call did: done says tool_use.
        var (_, final) = Feed(Lines(Call("ls", "{}")));

        Assert.Equal(StopReasons.ToolUse, final!.StopReason);
    }

    [Fact]
    public void ArgsSurviveTheParse()
    {
        // JsonElement properties are cloned by the serializer: the arguments stay
        // readable after Decode returns and its JSON buffers are gone.
        var decoder = new GeminiDecoder();
        decoder.Decode(Call("write", """{"path":"a.txt","content":"x"}"""));
        for (var i = 0; i < 50; i++)
        {
            decoder.Decode(Text(new string('y', 1000)));
        }

        var final = ((StreamDoneEvent)Assert.Single(decoder.Finish())).Message;
        Assert.Equal("a.txt", final.Content.OfType<ToolCallContent>().Single().Arguments.GetProperty("path").GetString());
    }

    [Theory]
    [InlineData("STOP", false, StopReasons.EndTurn)]
    [InlineData("MAX_TOKENS", false, StopReasons.Length)]
    [InlineData("SAFETY", false, StopReasons.EndTurn)]
    [InlineData("SOME_FUTURE_REASON", false, StopReasons.EndTurn)]
    [InlineData("STOP", true, StopReasons.ToolUse)]
    [InlineData("MAX_TOKENS", true, StopReasons.ToolUse)]
    public void FinishReasonMapping(string wire, bool hasToolCall, string expected) =>
        Assert.Equal(expected, GeminiDecoder.MapFinishReason(wire, hasToolCall));

    [Fact]
    public void ThinkingComesBeforeTextWhateverTheArrivalOrder()
    {
        var (_, final) = Feed(Lines(Text("answer"), """{"candidates":[{"content":{"parts":[{"thought":true,"text":"hmm"}]}}]}"""));

        Assert.IsType<ThinkingContent>(final!.Content[0]);
        Assert.IsType<TextContent>(final.Content[1]);
    }

    [Fact]
    public void UsageOnlyPayloadEmitsNothing()
    {
        Assert.Empty(new GeminiDecoder().Decode("""{"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1}}"""));
    }

    [Fact]
    public void ErrorWithoutDetails()
    {
        var e = Assert.Throws<ProviderStreamException>(() => new GeminiDecoder().Decode("""{"error":{"code":500}}"""));

        Assert.Equal("gemini stream error", e.Message);
    }

    [Fact]
    public void DoneIsEmittedOnce()
    {
        var decoder = new GeminiDecoder();

        Assert.Single(decoder.Finish());
        Assert.Empty(decoder.Finish());
    }

    // --- 21.2: thoughtSignature ---------------------------------------------------

    [Fact]
    public void FunctionCallKeepsItsThoughtSignature()
    {
        // Gemini 3+ answers 400 on the next request unless this comes back.
        var (_, final) = Feed(Lines(
            """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_weather","args":{"city":"SF"}},"thoughtSignature":"c2lnLTE="}]}}]}""",
            Finish("STOP")));

        Assert.Equal("c2lnLTE=", Assert.IsType<ToolCallContent>(Assert.Single(final!.Content)).ThoughtSignature);
    }

    [Fact]
    public void OnlyTheFirstParallelCallCarriesTheSignature()
    {
        // Gemini puts the signature on the first functionCall part only; each
        // call keeps exactly what its own part had.
        var (_, final) = Feed(Lines(
            """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"a","args":{}},"thoughtSignature":"sig-a"},{"functionCall":{"name":"b","args":{}}}]}}]}""",
            Finish("STOP")));

        var calls = final!.Content.Cast<ToolCallContent>().ToList();
        Assert.Equal(["sig-a", null], calls.Select(c => c.ThoughtSignature));
    }

    [Fact]
    public void SignatureInAnEmptyTextPartIsKept()
    {
        // Streaming a text answer, the signature may arrive in a part whose
        // text is empty. Skipping empty text parts would drop it.
        var (events, final) = Feed(Lines(Text("Hello"),
            """{"candidates":[{"content":{"parts":[{"text":"","thoughtSignature":"sig-t"}]}}]}""",
            Finish("STOP")));

        var text = Assert.IsType<TextContent>(Assert.Single(final!.Content));
        Assert.Equal(("Hello", "sig-t"), (text.Text, text.TextSignature));
        Assert.Equal(2, events.OfType<StreamTextEvent>().Count());
    }

    [Fact]
    public void LaterTextWithoutSignatureKeepsTheSignature()
    {
        // All text parts are merged into one TextContent, so a signature seen
        // once must stay on it even if more text follows.
        var (_, final) = Feed(Lines(
            """{"candidates":[{"content":{"parts":[{"text":"Hel","thoughtSignature":"sig-t"}]}}]}""",
            Text("lo"), Finish("STOP")));

        Assert.Equal("sig-t", Assert.IsType<TextContent>(Assert.Single(final!.Content)).TextSignature);
    }

    [Fact]
    public void EmptyTextWithoutSignatureStillEmitsNothing()
    {
        Assert.Empty(new GeminiDecoder().Decode("""{"candidates":[{"content":{"parts":[{"text":""}]}}]}"""));
    }

    [Fact]
    public void NoSignatureMeansNull()
    {
        var (_, final) = Feed(ToolCallSse);

        Assert.Null(final!.Content.OfType<ToolCallContent>().Single().ThoughtSignature);
        Assert.Null(final.Content.OfType<TextContent>().Single().TextSignature);
    }

    [Fact]
    public void SignatureSurvivesASessionRoundTrip()
    {
        // Sessions are stored as JSON; the signature must still be there when
        // the history is loaded and sent back.
        var (_, final) = Feed(Lines(
            """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"ls","args":{}},"thoughtSignature":"c2ln"}]}}]}"""));

        var json = JsonSerializer.Serialize<Content>(final!.Content[0]);
        var back = Assert.IsType<ToolCallContent>(JsonSerializer.Deserialize<Content>(json));

        Assert.Contains("\"thoughtSignature\":\"c2ln\"", json);
        Assert.Equal("c2ln", back.ThoughtSignature);
    }
}
