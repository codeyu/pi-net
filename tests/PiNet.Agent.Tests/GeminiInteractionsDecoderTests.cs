using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

// The fixtures follow the shapes in the Interactions OpenAPI spec (v1beta);
// there is no recorded live stream (no real API key may be used here).
public class GeminiInteractionsDecoderTests
{
    // A thought step (summary + signature), a text step and a function call
    // whose arguments arrive whole, ending with requires_action.
    private const string ToolCallSse = """
        data: {"event_type":"interaction.created","interaction":{"id":"int_01","model":"gemini-3.5-flash","status":"in_progress"}}

        data: {"event_type":"step.start","index":0,"step":{"type":"thought"}}

        data: {"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Need the weather. "}}}

        data: {"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Call the tool."}}}

        data: {"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"c2lnQUJD"}}

        data: {"event_type":"step.stop","index":0}

        data: {"event_type":"step.start","index":1,"step":{"type":"model_output"}}

        data: {"event_type":"step.delta","index":1,"delta":{"type":"text","text":"I'll check "}}

        data: {"event_type":"step.delta","index":1,"delta":{"type":"text","text":"the weather."}}

        data: {"event_type":"step.stop","index":1}

        data: {"event_type":"step.start","index":2,"step":{"type":"function_call","id":"call_98231","name":"get_weather","arguments":{"city":"SF"}}}

        data: {"event_type":"step.stop","index":2,"usage":{"total_input_tokens":30,"total_output_tokens":12}}

        data: {"event_type":"interaction.completed","interaction":{"id":"int_01","status":"requires_action","usage":{"total_input_tokens":30,"total_output_tokens":15,"total_thought_tokens":40}}}

        data: [DONE]


        """;

    private static (List<AssistantMessageEvent> Events, AssistantMessage? Final) Feed(string body) =>
        SseFixtures.FeedSse(new GeminiInteractionsDecoder(), body);

    private static string Lines(params string[] payloads) => SseFixtures.Lines(payloads);

    private const string Created = """{"event_type":"interaction.created","interaction":{"id":"int_1","model":"m","status":"in_progress"}}""";
    private const string TextStart = """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""";

    private static string TextDelta(string text, int index = 0) =>
        $$$"""{"event_type":"step.delta","index":{{{index}}},"delta":{"type":"text","text":{{{JsonSerializer.Serialize(text)}}}}}""";

    private static string Completed(string status) =>
        $$$"""{"event_type":"interaction.completed","interaction":{"id":"int_1","status":"{{{status}}}"}}""";

    private static string CallStart(int index, string id, string name, string arguments = "{}") =>
        $$$"""{"event_type":"step.start","index":{{{index}}},"step":{"type":"function_call","id":"{{{id}}}","name":"{{{name}}}","arguments":{{{arguments}}}}}""";

    private static string ArgsDelta(int index, string fragment) =>
        $$$"""{"event_type":"step.delta","index":{{{index}}},"delta":{"type":"arguments_delta","arguments":{{{JsonSerializer.Serialize(fragment)}}}}}""";

    private static string Stop(int index) => $$"""{"event_type":"step.stop","index":{{index}}}""";

    [Fact]
    public void ToolCallStream()
    {
        var (events, final) = Feed(ToolCallSse);

        Assert.IsType<StreamStartEvent>(events[0]);
        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.NotNull(final);
        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(new Usage(30, 15), final.Usage);   // the final interaction's totals win
        Assert.Equal(("int_01", "gemini-3.5-flash"), (final.ResponseId, final.ResponseModel));

        Assert.Equal(3, final.Content.Count);
        var thinking = Assert.IsType<ThinkingContent>(final.Content[0]);
        Assert.Equal("Need the weather. Call the tool.", thinking.Thinking);
        Assert.Equal("c2lnQUJD", thinking.ThinkingSignature);
        Assert.Equal("I'll check the weather.", Assert.IsType<TextContent>(final.Content[1]).Text);
        var call = Assert.IsType<ToolCallContent>(final.Content[2]);
        // A real id, unlike generateContent's synthetic call_0.
        Assert.Equal(("call_98231", "get_weather"), (call.Id, call.Name));
        Assert.Equal("SF", call.Arguments.GetProperty("city").GetString());
    }

    [Fact]
    public async Task ThroughTransport()
    {
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(new GeminiInteractionsDecoder(), ToolCallSse));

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

    [Fact]
    public void TextOnlyCompleted()
    {
        var (_, final) = Feed(Lines(Created, TextStart, TextDelta("Hello"), TextDelta(" world"), Stop(0), Completed("completed")));

        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Equal("Hello world", Assert.IsType<TextContent>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public void StreamedArgumentsAreRawTextUntilTheStepStops()
    {
        // With stream_function_call_arguments the step's own arguments object is
        // a placeholder and the input arrives as arguments_delta strings.
        var decoder = new GeminiInteractionsDecoder();
        decoder.Decode(CallStart(0, "call_1", "read"));
        var midway = decoder.Decode(ArgsDelta(0, "{\"path\":\"a.txt\"}"));
        var open = ((StreamToolCallEvent)Assert.Single(midway)).Partial.Content.OfType<ToolCallContent>().Single();
        Assert.Equal(JsonValueKind.String, open.Arguments.ValueKind);

        decoder.Decode(Stop(0));
        // After step.stop, before the interaction completes, later snapshots
        // already carry the parsed object.
        var next = ((StreamTextEvent)Assert.Single(decoder.Decode(TextStart.Replace("\"index\":0", "\"index\":1")))).Partial;
        Assert.Equal("a.txt", next.Content.OfType<ToolCallContent>().Single().Arguments.GetProperty("path").GetString());
        var final = ((StreamDoneEvent)Assert.Single(decoder.Decode(Completed("requires_action")))).Message;

        Assert.Equal("a.txt", final.Content.OfType<ToolCallContent>().Single().Arguments.GetProperty("path").GetString());
    }

    [Fact]
    public void CutShortStreamedArgumentsAreRejectedNotRun()
    {
        var (_, final) = Feed(Lines(CallStart(0, "call_1", "write"), ArgsDelta(0, "{\"path\":\"a.txt\",\"content\":\"hal")));

        var call = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content));
        Assert.Equal(JsonValueKind.String, call.Arguments.ValueKind);
        var registry = new ToolRegistry();
        registry.Register(new SseFixtures.SchemaTool("write", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""));
        Assert.NotEmpty(registry.Validate("write", call.Arguments));
    }

    [Fact]
    public void CallWithoutArgumentsGetsAnEmptyObject()
    {
        var (_, final) = Feed(Lines("""{"event_type":"step.start","index":0,"step":{"type":"function_call","id":"c","name":"ls"}}""", Stop(0)));

        var args = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content)).Arguments;
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
        Assert.Empty(args.EnumerateObject());
    }

    [Theory]
    [InlineData("completed", false, StopReasons.EndTurn)]
    [InlineData("completed", true, StopReasons.ToolUse)]
    [InlineData("requires_action", false, StopReasons.ToolUse)]
    [InlineData("incomplete", false, StopReasons.Length)]
    [InlineData("incomplete", true, StopReasons.Length)]
    [InlineData("budget_exceeded", false, StopReasons.Length)]
    [InlineData("cancelled", false, StopReasons.Aborted)]
    [InlineData(null, false, StopReasons.EndTurn)]
    [InlineData(null, true, StopReasons.ToolUse)]
    [InlineData("some_future_status", false, StopReasons.EndTurn)]
    public void StatusMapping(string? status, bool hasToolCall, string expected) =>
        Assert.Equal(expected, GeminiInteractionsDecoder.MapStatus(status, hasToolCall));

    [Fact]
    public void IncompleteMeansLength()
    {
        // Hitting max_output_tokens: status incomplete. With streamed arguments
        // cut off, the loop must not run the call (article 18 fails it instead).
        var (_, final) = Feed(Lines(Created, CallStart(0, "c", "write"), ArgsDelta(0, "{\"path\":"), Completed("incomplete")));

        Assert.Equal(StopReasons.Length, final!.StopReason);
    }

    [Fact]
    public void FailedInteractionBecomesAnError()
    {
        var decoder = new GeminiInteractionsDecoder();
        decoder.Decode(Created);

        var e = Assert.Throws<ProviderStreamException>(() => decoder.Decode(
            """{"event_type":"interaction.completed","interaction":{"id":"int_1","status":"failed","errors":[{"code":"https://google.rpc/INTERNAL","message":"backend died"}]}}"""));

        Assert.Equal("gemini https://google.rpc/INTERNAL: backend died", e.Message);
    }

    [Fact]
    public void ErrorEvent()
    {
        var e = Assert.Throws<ProviderStreamException>(() => new GeminiInteractionsDecoder().Decode(
            """{"event_type":"error","error":{"code":"https://google.rpc/RESOURCE_EXHAUSTED","message":"quota"}}"""));

        Assert.Equal(("gemini", "https://google.rpc/RESOURCE_EXHAUSTED"), (e.Provider, e.ErrorType));
        Assert.EndsWith(": quota", e.Message);
    }

    [Fact]
    public async Task ErrorEventBecomesATerminalErrorThroughTransport()
    {
        var body = Lines(Created, TextStart, TextDelta("hal"), """{"event_type":"error","error":{"code":"x","message":"overloaded"}}""");
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(new GeminiInteractionsDecoder(), body));

        var events = new List<AssistantMessageEvent>();
        await foreach (var ev in stream.Events())
        {
            events.Add(ev);
        }

        var error = Assert.IsType<StreamErrorEvent>(events[^1]);
        Assert.Contains("overloaded", error.Message.ErrorMessage);
    }

    [Fact]
    public void RequiresContinuationFailsLoudly()
    {
        // The server stopped early and wants the request resumed with a token.
        // Delivering what we have as a normal end would hide the truncation.
        var decoder = new GeminiInteractionsDecoder();
        decoder.Decode(TextStart);
        decoder.Decode(TextDelta("part one"));

        var e = Assert.Throws<ProviderStreamException>(() => decoder.Decode(Completed("requires_continuation")));

        Assert.Equal("requires_continuation", e.ErrorType);
    }

    [Fact]
    public void MalformedPayload()
    {
        var e = Assert.Throws<JsonException>(() => new GeminiInteractionsDecoder().Decode("{not json"));

        Assert.StartsWith("gemini interactions: parse event: ", e.Message);
    }

    [Fact]
    public void UnusedVariantsNeverFailTheStream()
    {
        // Built-in tool steps and deltas reuse field names with other shapes
        // (an object "arguments", an array "content"). They are skipped, and a
        // typed envelope that expected strings would have thrown here.
        var body = Lines(Created,
            """{"event_type":"step.start","index":0,"step":{"type":"google_search_call","id":"s1","arguments":{"queries":["weather"]}}}""",
            """{"event_type":"step.delta","index":0,"delta":{"type":"google_search_result","result":[{"url":"https://example.com"}]}}""",
            TextStart.Replace("\"index\":0", "\"index\":1"),
            """{"event_type":"step.delta","index":1,"delta":{"type":"code_execution_call","arguments":{"code":"print(1)"},"content":[1,2]}}""",
            TextDelta("answer", index: 1),
            """{"event_type":"step.delta","index":1,"delta":{"type":"text_annotation_delta","annotations":[{"start":0}]}}""",
            """{"event_type":"something.new","whatever":true}""",
            Completed("completed"));

        var (_, final) = Feed(body);

        Assert.Equal("answer", Assert.IsType<TextContent>(Assert.Single(final!.Content)).Text);
    }

    [Fact]
    public void WrappedEventsAreAccepted()
    {
        // The spec's stream schema puts each event under "data"; its examples
        // show the bare event. Both shapes decode the same way.
        var (_, final) = Feed(Lines(
            "{\"data\":" + TextStart + "}",
            "{\"data\":" + TextDelta("hi") + "}",
            "{\"data\":" + Completed("completed") + "}"));

        Assert.Equal("hi", Assert.IsType<TextContent>(Assert.Single(final!.Content)).Text);
    }

    [Fact]
    public void UsageArrivesFromSeveralPlaces()
    {
        var decoder = new GeminiInteractionsDecoder();
        decoder.Decode(TextStart);
        decoder.Decode("""{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"x"},"metadata":{"total_usage":{"total_input_tokens":5,"total_output_tokens":1}}}""");
        decoder.Decode("""{"event_type":"interaction.status_update","interaction_id":"int_1","status":"in_progress","usage":{"total_input_tokens":5,"total_output_tokens":3}}""");

        var final = ((StreamDoneEvent)Assert.Single(decoder.Finish())).Message;

        Assert.Equal(new Usage(5, 3), final.Usage);
    }

    [Fact]
    public void StepsAreOrderedByIndex()
    {
        var (_, final) = Feed(Lines(
            """{"event_type":"step.start","index":1,"step":{"type":"model_output","content":[{"type":"text","text":"second"}]}}""",
            """{"event_type":"step.start","index":0,"step":{"type":"model_output","content":[{"type":"text","text":"first"}]}}""",
            Completed("completed")));

        Assert.Equal(["first", "second"], final!.Content.Cast<TextContent>().Select(t => t.Text));
    }

    [Fact]
    public void FinishFlushesPartial()
    {
        var (events, final) = Feed(Lines(TextStart, TextDelta("partial")));

        Assert.IsType<StreamDoneEvent>(events[^1]);
        Assert.Equal(StopReasons.EndTurn, final!.StopReason);
        Assert.Single(final.Content);
    }

    [Fact]
    public void DoneIsEmittedOnce()
    {
        var decoder = new GeminiInteractionsDecoder();

        Assert.Single(decoder.Decode(Completed("completed")));
        Assert.Empty(decoder.Finish());
    }
}
