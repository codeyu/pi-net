using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class OpenAIDecoderTests
{
    // A recorded OpenAI Chat Completions SSE stream covering a text delta
    // followed by a two-fragment tool call, ending with finish_reason=tool_calls
    // and a final usage-only chunk (same fixture as pigo).
    internal const string ToolCallSse = """
        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"role":"assistant"}}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"content":"Let me "}}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"content":"check."}}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":"}}]}}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":" \"SF\"}"}}]}}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{},"finish_reason":"tool_calls"}]}

        data: {"id":"chatcmpl-1","model":"gpt-4o","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":8}}

        data: [DONE]


        """;

    private static (List<AssistantMessageEvent> Events, AssistantMessage? Final) Feed(string body) =>
        SseFixtures.FeedSse(new OpenAIDecoder(), body);

    private static string Lines(params string[] payloads) => SseFixtures.Lines(payloads);

    private static string Text(string text) =>
        $$$"""{"id":"c","model":"m","choices":[{"delta":{"content":{{{JsonSerializer.Serialize(text)}}}}}]}""";

    private static string Finish(string reason) => $$"""{"id":"c","model":"m","choices":[{"delta":{},"finish_reason":"{{reason}}"}]}""";

    private static string ToolDelta(int? index, string arguments, string? id = null, string? name = null)
    {
        var idPart = id is null ? "" : $"\"id\":\"{id}\",\"type\":\"function\",";
        var indexPart = index is null ? "" : $"\"index\":{index},";
        var namePart = name is null ? "" : $"\"name\":\"{name}\",";
        return $$$"""{"choices":[{"delta":{"tool_calls":[{{{{indexPart}}}{{{idPart}}}"function":{{{{namePart}}}"arguments":{{{JsonSerializer.Serialize(arguments)}}}}}]}}]}""";
    }

    // --- ports of pigo openai_test.go ---------------------------------------------

    [Fact]
    public void ToolCallStream()
    {
        var (events, final) = Feed(ToolCallSse);

        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.NotNull(final);
        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(new Usage(11, 8), final.Usage);
        Assert.Equal("chatcmpl-1", final.ResponseId);
        Assert.Equal("gpt-4o", final.ResponseModel);

        // Content blocks: text first, then the tool call.
        Assert.Equal(2, final.Content.Count);
        Assert.Equal("Let me check.", Assert.IsType<TextContent>(final.Content[0]).Text);
        var tool = Assert.IsType<ToolCallContent>(final.Content[1]);
        Assert.Equal(("call_1", "get_weather"), (tool.Id, tool.Name));
        Assert.Equal("SF", tool.Arguments.GetProperty("city").GetString());
    }

    [Fact]
    public void TextOnlyStop()
    {
        var (_, final) = Feed(Lines(Text("Hello"), Text(" world"), Finish("stop"),
            """{"choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2}}""", "[DONE]"));

        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Equal("Hello world", Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public void LengthMapsToLength()
    {
        var (_, final) = Feed(Lines(Text("truncated"), Finish("length"), "[DONE]"));

        Assert.Equal(StopReasons.Length, final!.StopReason);
    }

    [Fact]
    public void InlineError()
    {
        var e = Assert.Throws<ProviderStreamException>(() =>
            new OpenAIDecoder().Decode("""{"error":{"type":"rate_limit_exceeded","message":"slow down"}}"""));

        Assert.Equal("openai rate_limit_exceeded: slow down", e.Message);
        Assert.Equal(("openai", "rate_limit_exceeded"), (e.Provider, e.ErrorType));
    }

    [Fact]
    public void MalformedPayload()
    {
        var e = Assert.Throws<JsonException>(() => new OpenAIDecoder().Decode("{not json"));

        Assert.StartsWith("openai: parse chunk: ", e.Message);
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
        // The transport, not the decoder, drops the trailing [DONE].
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(new OpenAIDecoder(), ToolCallSse));

        var kinds = new List<string>();
        await foreach (var ev in stream.Events())
        {
            kinds.Add(ev.EventKind);
        }
        var final = await stream.ResultAsync();

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(2, final.Content.Count);
        Assert.Equal(StreamEventKinds.Done, kinds[^1]);
    }

    // --- pi-net additions ---------------------------------------------------------

    [Fact]
    public void RealChunksCarryNulls()
    {
        // Real OpenAI chunks send explicit nulls. Go's unmarshal turns null into
        // ""; the C# wire records must accept null for every field.
        var body = Lines(
            """{"id":"c","object":"chat.completion.chunk","model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":null},"logprobs":null,"finish_reason":null}],"usage":null}""",
            """{"id":"c","model":"m","choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":null}]}""",
            """{"id":"c","model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""");

        var (_, final) = Feed(body);

        Assert.Equal("hi", Assert.IsType<TextContent>(Assert.Single(final!.Content)).Text);
        Assert.Null(final.Usage);
    }

    [Fact]
    public void ParallelToolCallsInterleave()
    {
        // Fragments of two calls may interleave; each is keyed by its index and
        // the message lists them in index order.
        var body = Lines(
            ToolDelta(1, "{\"path\":", id: "call_b", name: "read"),
            ToolDelta(0, "{\"path\":", id: "call_a", name: "read"),
            ToolDelta(1, "\"b.txt\"}"),
            ToolDelta(0, "\"a.txt\"}"),
            Finish("tool_calls"));

        var (_, final) = Feed(body);

        var calls = final!.Content.Cast<ToolCallContent>().ToList();
        Assert.Equal(["call_a", "call_b"], calls.Select(c => c.Id));
        Assert.Equal(["a.txt", "b.txt"], calls.Select(c => c.Arguments.GetProperty("path").GetString()));
    }

    [Fact]
    public void ArgumentsStayRawTextUntilTheStreamEnds()
    {
        // OpenAI never marks one call's arguments complete. Even JSON that
        // already parses stays the raw text until Finish.
        var decoder = new OpenAIDecoder();
        var midway = decoder.Decode(ToolDelta(0, "{\"path\":\"a.txt\"}", id: "call_a", name: "read"));
        decoder.Decode(Finish("tool_calls"));

        var open = ((StreamToolCallEvent)Assert.Single(midway)).Partial.Content.OfType<ToolCallContent>().Single();
        Assert.Equal(JsonValueKind.String, open.Arguments.ValueKind);
        var final = ((StreamDoneEvent)Assert.Single(decoder.Finish())).Message.Content.OfType<ToolCallContent>().Single();
        Assert.Equal("a.txt", final.Arguments.GetProperty("path").GetString());
    }

    [Fact]
    public void CutShortToolInputIsRejectedNotRun()
    {
        var (_, final) = Feed(Lines(ToolDelta(0, "{\"path\":\"a.txt\",\"content\":\"hal", id: "call_a", name: "write")));

        var call = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content));
        Assert.Equal(JsonValueKind.String, call.Arguments.ValueKind);
        var registry = new ToolRegistry();
        registry.Register(new SseFixtures.SchemaTool("write", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""));
        Assert.NotEmpty(registry.Validate("write", call.Arguments));
    }

    [Fact]
    public void ToolWithoutArgumentsGetsAnEmptyObject()
    {
        var (_, final) = Feed(Lines(ToolDelta(0, "", id: "call_a", name: "ls"), Finish("tool_calls")));

        var args = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content)).Arguments;
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
    }

    [Theory]
    [InlineData("stop", StopReasons.EndTurn)]
    [InlineData("length", StopReasons.Length)]
    [InlineData("tool_calls", StopReasons.ToolUse)]
    [InlineData("function_call", StopReasons.ToolUse)]
    [InlineData("content_filter", StopReasons.EndTurn)]
    [InlineData("some_future_reason", StopReasons.EndTurn)]
    public void FinishReasonMapping(string wire, string expected) =>
        Assert.Equal(expected, OpenAIDecoder.MapFinishReason(wire));

    [Fact]
    public void UsageOnlyChunkEmitsNothing()
    {
        Assert.Empty(new OpenAIDecoder().Decode("""{"choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1}}"""));
    }

    [Fact]
    public void UsageChunkWithoutChoices()
    {
        // Some gateways omit "choices" entirely on the usage chunk (the shape in
        // pigo's file comment); a missing list must not crash the decoder.
        var (_, final) = Feed(Lines(Text("hi"), """{"usage":{"prompt_tokens":4,"completion_tokens":2}}"""));

        Assert.Equal(new Usage(4, 2), final!.Usage);
    }

    [Fact]
    public void LaterChunksWithoutIdKeepTheId()
    {
        var (_, final) = Feed(Lines(Text("hi"), """{"choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1}}"""));

        Assert.Equal(("c", "m"), (final!.ResponseId, final.ResponseModel));
    }

    [Fact]
    public void InlineErrorWithoutDetails()
    {
        var e = Assert.Throws<ProviderStreamException>(() => new OpenAIDecoder().Decode("""{"error":{}}"""));

        Assert.Equal("openai stream error", e.Message);
    }

    [Fact]
    public void DoneIsEmittedOnce()
    {
        var decoder = new OpenAIDecoder();

        Assert.Single(decoder.Finish());
        Assert.Empty(decoder.Finish());
    }

    [Fact]
    public async Task InlineErrorBecomesATerminalErrorThroughTransport()
    {
        var body = Lines(Text("hal"), """{"error":{"type":"server_error","message":"upstream died"}}""");
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(new OpenAIDecoder(), body));

        var events = new List<AssistantMessageEvent>();
        await foreach (var ev in stream.Events())
        {
            events.Add(ev);
        }

        var error = Assert.IsType<StreamErrorEvent>(events[^1]);
        Assert.Contains("server_error", error.Message.ErrorMessage);
    }

    // --- fragments without an index (29.1): what the real gateway sends is in
    // GeminiLiveRecordingTests; these cover how such calls could be split up ------

    private static void AssertTwoReads(string idA, string idB, params string[] deltas)
    {
        var (_, final) = Feed(Lines([.. deltas, Finish("tool_calls")]));

        Assert.Equal([(idA, "a.txt"), (idB, "b.txt")], final!.Content.Cast<ToolCallContent>()
            .Select(c => (c.Id, c.Arguments.GetProperty("path").GetString()!)));
    }

    [Fact]
    public void WithoutAnIndexAFragmentWithoutIdAndNameContinuesTheLastCall() => AssertTwoReads("call_a", "call_b",
        ToolDelta(null, "{\"path\":", id: "call_a", name: "read"),
        ToolDelta(null, "\"a.txt\"}"),
        ToolDelta(null, "{\"path\":", id: "call_b", name: "read"),
        ToolDelta(null, "\"b.txt\"}"));

    [Fact]
    public void WithoutAnIndexARepeatedIdContinuesTheLastCall() => AssertTwoReads("call_a", "call_b",
        ToolDelta(null, "{\"path\":", id: "call_a", name: "read"),
        ToolDelta(null, "\"a.txt\"}", id: "call_a", name: "read"),
        ToolDelta(null, "{\"path\":\"b.txt\"}", id: "call_b", name: "read"));

    [Fact]
    public void WithoutAnIndexOrIdsANameStartsANewCall() => AssertTwoReads("", "",
        ToolDelta(null, "{\"path\":\"a.txt\"}", name: "read"),
        ToolDelta(null, "{\"path\":\"b.txt\"}", name: "read"));
}
