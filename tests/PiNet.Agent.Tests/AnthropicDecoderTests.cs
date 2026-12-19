using System.Net;
using System.Text;
using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class AnthropicDecoderTests
{
    // A recorded Anthropic Messages API SSE stream covering a thinking block
    // (with signature), a text block and a tool_use block, ending with a
    // tool_use stop reason and output-token usage. Trimmed but structurally
    // faithful to the real wire format (same fixture as pigo).
    private const string ToolUseSse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_01ABC","model":"claude-opus-4-8","usage":{"input_tokens":42,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Let me think. "}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Use the tool."}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sigABC"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"I'll check "}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"the weather."}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: content_block_start
        data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_01","name":"get_weather"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"city\":"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":" \"SF\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":2}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":57}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    // FeedSse splits a recorded SSE body into events (blank-line separated),
    // extracts each data: payload, and drives the decoder as the transport pump
    // would, returning every emitted event plus the final message.
    private static (List<AssistantMessageEvent> Events, AssistantMessage? Final) FeedSse(IDecoder decoder, string body)
    {
        var events = new List<AssistantMessageEvent>();
        foreach (var block in body.Replace("\r\n", "\n").Split("\n\n"))
        {
            var payload = new StringBuilder();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    payload.Append(line["data:".Length..].Trim());
                }
            }
            if (payload.Length > 0)
            {
                events.AddRange(decoder.Decode(payload.ToString()));
            }
        }
        events.AddRange(decoder.Finish());
        return (events, events.OfType<StreamDoneEvent>().LastOrDefault()?.Message);
    }

    private static string Lines(params string[] payloads) => string.Concat(payloads.Select(p => "data: " + p + "\n\n"));

    private const string Start = """{"type":"message_start","message":{"id":"m","model":"c","usage":{"input_tokens":5,"output_tokens":0}}}""";
    private const string TextStart = """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""";

    private static string TextDelta(string text, int index = 0) =>
        $$$"""{"type":"content_block_delta","index":{{{index}}},"delta":{"type":"text_delta","text":{{{JsonSerializer.Serialize(text)}}}}}""";

    private static string MessageDelta(string stopReason, int outputTokens = 3) =>
        $$$"""{"type":"message_delta","delta":{"stop_reason":"{{{stopReason}}}"},"usage":{"output_tokens":{{{outputTokens}}}}}""";

    private const string Stop = """{"type":"message_stop"}""";

    // --- ports of pigo anthropic_test.go ---------------------------------------

    [Fact]
    public void ToolUseStream()
    {
        var (events, final) = FeedSse(new AnthropicDecoder(), ToolUseSse);

        Assert.IsType<StreamStartEvent>(events[0]);
        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.NotNull(final);
        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        // Usage: input from message_start, output from message_delta.
        Assert.Equal(new Usage(42, 57), final.Usage);
        Assert.Equal("msg_01ABC", final.ResponseId);
        Assert.Equal("claude-opus-4-8", final.ResponseModel);

        // Content blocks in index order: thinking, text, tool_use.
        Assert.Equal(3, final.Content.Count);
        var thinking = Assert.IsType<ThinkingContent>(final.Content[0]);
        Assert.Equal("Let me think. Use the tool.", thinking.Thinking);
        Assert.Equal("sigABC", thinking.ThinkingSignature);
        Assert.Equal("I'll check the weather.", Assert.IsType<TextContent>(final.Content[1]).Text);
        var tool = Assert.IsType<ToolCallContent>(final.Content[2]);
        Assert.Equal(("toolu_01", "get_weather"), (tool.Id, tool.Name));
        // tool_use JSON accumulated into valid arguments.
        Assert.Equal(JsonValueKind.Object, tool.Arguments.ValueKind);
        Assert.Equal("SF", tool.Arguments.GetProperty("city").GetString());
    }

    [Fact]
    public void TextOnlyEndTurn()
    {
        var body = Lines(Start, TextStart, TextDelta("Hello"), TextDelta(" world"),
            """{"type":"content_block_stop","index":0}""", MessageDelta("end_turn"), Stop);

        var (_, final) = FeedSse(new AnthropicDecoder(), body);

        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Equal("Hello world", Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public void MaxTokensMapsToLength()
    {
        var (_, final) = FeedSse(new AnthropicDecoder(), Lines(Start, TextStart, TextDelta("truncated"), MessageDelta("max_tokens", 100), Stop));

        Assert.Equal(StopReasons.Length, final!.StopReason);
    }

    [Fact]
    public void ErrorEvent()
    {
        var e = Assert.Throws<AnthropicStreamException>(() =>
            new AnthropicDecoder().Decode("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""));

        Assert.Contains("overloaded_error", e.Message);
        Assert.Equal("anthropic overloaded_error: Overloaded", e.Message);
        Assert.Equal("overloaded_error", e.ErrorType);
    }

    [Fact]
    public void MalformedPayload()
    {
        var e = Assert.Throws<JsonException>(() => new AnthropicDecoder().Decode("{not json"));

        Assert.StartsWith("anthropic: parse event: ", e.Message);
    }

    [Fact]
    public void FinishFlushesPartial()
    {
        var (events, final) = FeedSse(new AnthropicDecoder(), Lines(Start, TextStart, TextDelta("partial")));

        Assert.IsType<StreamDoneEvent>(events[^1]);
        // No message_delta arrived → default end_turn.
        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Single(final.Content);
    }

    [Fact]
    public async Task ThroughTransport()
    {
        var stream = await Transport.StreamRequestAsync(TransportFor(ToolUseSse));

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
    public void PartialToolArgumentsAreTheRawText()
    {
        // A JsonElement cannot hold "{\"city\":". While the block streams, the
        // arguments are the raw text as a JSON string; once it closes they are
        // parsed into an object.
        var decoder = new AnthropicDecoder();
        decoder.Decode(Start);
        decoder.Decode("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"read"}}""");

        var open = decoder.Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}""");
        var args = Assert.IsType<ToolCallContent>(((StreamToolCallEvent)Assert.Single(open)).Partial.Content[0]).Arguments;
        Assert.Equal(JsonValueKind.String, args.ValueKind);
        Assert.Equal("{\"path\":", args.GetString());

        decoder.Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":" \"a.txt\"}"}}""");
        decoder.Decode("""{"type":"content_block_stop","index":0}""");
        var final = ((StreamDoneEvent)Assert.Single(decoder.Decode(Stop))).Message;
        var closed = Assert.IsType<ToolCallContent>(final.Content[0]).Arguments;
        Assert.Equal("a.txt", closed.GetProperty("path").GetString());
    }

    [Fact]
    public void ArgumentsBecomeAnObjectWhenTheBlockCloses()
    {
        // Only content_block_stop says the input is complete: JSON that happens
        // to parse mid-stream ({"a":1} could still grow to {"a":1,"b":2}) stays
        // the raw text. After the stop, later snapshots (here, while the next
        // block streams) carry the parsed object, before message_stop arrives.
        var decoder = new AnthropicDecoder();
        decoder.Decode(Start);
        decoder.Decode("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"read"}}""");
        var midway = decoder.Decode("""{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a.txt\"}"}}""");
        Assert.Equal(JsonValueKind.String, ArgsOf(((StreamToolCallEvent)midway[0]).Partial).ValueKind);

        decoder.Decode("""{"type":"content_block_stop","index":0}""");
        var next = decoder.Decode("""{"type":"content_block_start","index":1,"content_block":{"type":"text","text":"done"}}""");

        Assert.Equal("a.txt", ArgsOf(((StreamTextEvent)next[0]).Partial).GetProperty("path").GetString());
    }

    private static JsonElement ArgsOf(AssistantMessage message) => message.Content.OfType<ToolCallContent>().Single().Arguments;

    [Fact]
    public void ToolWithoutInputGetsAnEmptyObject()
    {
        var body = Lines(Start, """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"ls"}}""",
            """{"type":"content_block_stop","index":0}""", MessageDelta("tool_use"), Stop);

        var (_, final) = FeedSse(new AnthropicDecoder(), body);

        var args = Assert.IsType<ToolCallContent>(final!.Content[0]).Arguments;
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
        Assert.Empty(args.EnumerateObject());
    }

    [Fact]
    public void CutShortToolInputIsRejectedNotRun()
    {
        // The stream ends mid-arguments. The JSON never closes; it must not turn
        // into an object the tool would accept. As a string, an object schema
        // rejects it, so the tool is not executed (Go: invalid raw JSON).
        var body = Lines(Start, """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"write"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a.txt\",\"content\":\"hal"}}""");

        var (_, final) = FeedSse(new AnthropicDecoder(), body);

        var call = Assert.IsType<ToolCallContent>(final!.Content[0]);
        Assert.Equal(JsonValueKind.String, call.Arguments.ValueKind);
        var registry = new ToolRegistry();
        registry.Register(new SchemaTool("write", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""));
        Assert.NotEmpty(registry.Validate("write", call.Arguments));
    }

    [Fact]
    public void SnapshotsDoNotChangeLater()
    {
        var decoder = new AnthropicDecoder();
        decoder.Decode(Start);
        decoder.Decode(TextStart);
        var first = ((StreamTextEvent)decoder.Decode(TextDelta("one"))[0]).Partial;
        decoder.Decode(TextDelta(" two"));

        Assert.Equal("one", Assert.IsType<TextContent>(first.Content[0]).Text);
    }

    [Fact]
    public void BlocksAreOrderedByIndexNotArrival()
    {
        var body = Lines(Start,
            """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":"second"}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"first"}}""",
            Stop);

        var (_, final) = FeedSse(new AnthropicDecoder(), body);

        Assert.Equal(["first", "second"], final!.Content.Cast<TextContent>().Select(t => t.Text));
    }

    [Fact]
    public void DeltaForUnseenIndexIsKept()
    {
        var (_, final) = FeedSse(new AnthropicDecoder(), Lines(Start, TextDelta("orphan", index: 3), Stop));

        Assert.Equal("orphan", Assert.IsType<TextContent>(Assert.Single(final!.Content)).Text);
    }

    [Theory]
    [InlineData("end_turn", StopReasons.EndTurn)]
    [InlineData("stop_sequence", StopReasons.EndTurn)]
    [InlineData("tool_use", StopReasons.ToolUse)]
    [InlineData("max_tokens", StopReasons.Length)]
    [InlineData("some_future_reason", StopReasons.EndTurn)]
    public void StopReasonMapping(string wire, string expected) =>
        Assert.Equal(expected, AnthropicDecoder.MapStopReason(wire));

    [Fact]
    public void PingAndUnknownEventsAreIgnored()
    {
        var decoder = new AnthropicDecoder();

        Assert.Empty(decoder.Decode("""{"type":"ping"}"""));
        Assert.Empty(decoder.Decode("""{"type":"something_new","index":0}"""));
    }

    [Fact]
    public void ErrorEventWithoutDetails()
    {
        var e = Assert.Throws<AnthropicStreamException>(() => new AnthropicDecoder().Decode("""{"type":"error"}"""));

        Assert.Equal("anthropic stream error", e.Message);
    }

    [Fact]
    public void UsageIsAbsentWhenNothingWasReported()
    {
        var (_, final) = FeedSse(new AnthropicDecoder(), Lines("""{"type":"message_start","message":{"id":"m","model":"c"}}""", Stop));

        Assert.Null(final!.Usage);
    }

    [Fact]
    public void ZeroUsageInMessageDeltaKeepsEarlierValues()
    {
        var (_, final) = FeedSse(new AnthropicDecoder(), Lines(Start, MessageDelta("end_turn", outputTokens: 0), Stop));

        Assert.Equal(new Usage(5, 0), final!.Usage);
    }

    [Fact]
    public void DoneIsEmittedOnce()
    {
        var decoder = new AnthropicDecoder();
        decoder.Decode(Start);

        Assert.Single(decoder.Decode(Stop));
        Assert.Empty(decoder.Decode(Stop));
        Assert.Empty(decoder.Finish());
    }

    [Fact]
    public async Task ErrorEventBecomesATerminalErrorThroughTransport()
    {
        var body = Lines(Start, TextStart, TextDelta("hal"),
            """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""");
        var stream = await Transport.StreamRequestAsync(TransportFor(body));

        var events = new List<AssistantMessageEvent>();
        await foreach (var ev in stream.Events())
        {
            events.Add(ev);
        }

        var error = Assert.IsType<StreamErrorEvent>(events[^1]);
        Assert.Equal(StopReasons.Error, error.Message.StopReason);
        Assert.Contains("overloaded_error", error.Message.ErrorMessage);
    }

    // SchemaTool is a tool with a schema and no behaviour, for validation.
    private sealed class SchemaTool(string name, string schema) : IAgentTool
    {
        public string Name => name;
        public string Description => "schema only";
        public JsonElement Schema { get; } = JsonDocument.Parse(schema).RootElement.Clone();
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("must not run");
    }

    // StubHandler answers every request with the recorded body (Go: httptest.Server).
    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
    }

    private static TransportConfig TransportFor(string body) => new()
    {
        Client = new HttpClient(new StubHandler(body)),
        NewRequest = () => new HttpRequestMessage(HttpMethod.Post, "http://stub.test/v1/messages") { Content = new StringContent("{}") },
        Decoder = new AnthropicDecoder(),
        IdleTimeout = TimeSpan.FromSeconds(5),
    };
}
