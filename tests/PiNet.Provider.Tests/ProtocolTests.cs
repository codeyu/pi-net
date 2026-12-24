// Tests for the registry and for what each protocol needs beyond text: reasoning
// that goes back to where it came from, and only there (article 60).

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Provider.Tests;

public class ProtocolTests
{
    private static readonly JsonElement Args = JsonDocument.Parse("""{"path":"a.txt"}""").RootElement.Clone();

    private static string Sse(params string[] events) => string.Concat(events.Select(e => $"data: {e}\n\n"));

    private static JsonNode Encode(string protocol, IReadOnlyList<Message> messages, string provider = "p", string model = "m",
        IReadOnlyList<IAgentTool>? tools = null, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var request = new CompletionRequest(model, new LlmContext("sys", messages, tools ?? []), new StreamConfig { Extra = extra });
        return JsonNode.Parse(protocol switch
        {
            Protocols.Anthropic => AnthropicCompatDriver.EncodeRequest(request, provider),
            Protocols.OpenAIResponses => ResponsesDriver.EncodeRequest(request, provider),
            Protocols.GeminiInteractions => GeminiInteractionsDriver.EncodeRequest(request, provider),
            _ => OpenAICompatDriver.EncodeRequest(request, provider),
        })!;
    }

    private static string Types(JsonNode blocks) => string.Join(' ', blocks.AsArray().Select(b => (string?)b!["type"] ?? (string?)b["role"]));

    // --- images -----------------------------------------------------------------

    [Theory]
    [InlineData("openai", "messages/1/content", """[{"type":"text","text":"see"},{"type":"image_url","image_url":{"url":"data:image/png;base64,QUJD"}},{"type":"text","text":"now"}]""")]
    [InlineData("anthropic", "messages/0/content", """[{"type":"text","text":"see"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"QUJD"}},{"type":"text","text":"now"}]""")]
    [InlineData("openai-responses", "input/0/content", """[{"type":"input_text","text":"see"},{"type":"input_image","image_url":"data:image/png;base64,QUJD"},{"type":"input_text","text":"now"}]""")]
    [InlineData("gemini-interactions", "input/0/content", """[{"type":"text","text":"see"},{"type":"image","data":"QUJD","mime_type":"image/png"},{"type":"text","text":"now"}]""")]
    public void EachProtocolHasItsOwnFormForAnImage(string protocol, string path, string expected)
    {
        var message = new UserMessage([new TextContent("see"), new ImageContent("QUJD", "image/png"), new TextContent(" "), new TextContent("now")]);
        JsonNode node = Encode(protocol, [message]);
        foreach (var step in path.Split('/'))
        {
            node = int.TryParse(step, out var index) ? node[index]! : node[step]!;
        }
        Assert.Equal(expected, node.ToJsonString().Replace("\\u002B", "+")); // blank text is refused by some, so it is not sent
    }

    // --- the registry -----------------------------------------------------------

    [Fact]
    public void EveryRowIsUsable()
    {
        Assert.Distinct(ProviderRegistry.All.Select(p => p.Name));
        Assert.All(ProviderRegistry.All, p =>
        {
            Assert.NotEmpty(p.Addresses);
            Assert.Distinct(p.Addresses.Select(a => a.Protocol));
            Assert.All(p.Addresses, a =>
            {
                Assert.Contains(a.Protocol, Protocols.All);
                Assert.False(a.BaseUrl.EndsWith('/'));
                Assert.Equal(p.Name, Providers.Create(p.Name, a.Protocol).Name);
                Assert.True(p.Name == "ollama" || a.BaseUrl.StartsWith("https://", StringComparison.Ordinal)); // a key is sent there
            });
        });
        Assert.Equal(["ollama"], ProviderRegistry.All.Where(p => !p.NeedsKey).Select(p => p.Name));
    }

    [Theory]
    [InlineData("claude-opus-5-6", "anthropic")]
    [InlineData("GPT-6", "openai")]
    [InlineData("o3-pro", "openai")]
    [InlineData("anthropic/claude-opus", null)] // how OpenRouter names it
    [InlineData("deepseek-r1:8b", null)]        // how Ollama names it
    [InlineData("llama3", null)]
    public void ABareNameCanTellItsMaker(string model, string? provider) => Assert.Equal(provider, ProviderRegistry.InferFrom(model));

    [Fact]
    public void AProtocolWithoutAnAddressIsAnError()
    {
        Assert.Contains("only openai, gemini-interactions;", Assert.Throws<ProviderConfigException>(() => Providers.Create("google", Protocols.Anthropic)).Message);
        Assert.Throws<ProviderConfigException>(() => Providers.Create("nobody"));
        Assert.Equal("google", Providers.Create("google", Protocols.Anthropic, "http://x").Name);
    }

    [Theory]
    [InlineData("openai", "/chat/completions")]
    [InlineData("openai-responses", "/responses")]
    [InlineData("anthropic", "/messages")]
    [InlineData("gemini-interactions", "/interactions")]
    public async Task EachProtocolHasItsPathAndSendsTheKeyIfThereIsOne(string protocol, string path)
    {
        foreach (var key in new[] { "fake", "" })
        {
            var capture = new ProvidersTests.CaptureHandler("");
            var provider = Providers.Create("mygw", protocol, "http://capture.test/v1", null, new HttpClient(capture));

            await provider.StreamCompletionAsync(
                new CompletionRequest("m", new LlmContext("", [new UserMessage([new TextContent("hi")])], []), new StreamConfig { ApiKey = key }), default);

            Assert.Equal("/v1" + path, capture.Uri.AbsolutePath);
            var google = protocol == "gemini-interactions"; // refuses a Bearer token
            Assert.Equal(key.Length > 0 && !google ? "Bearer fake" : null, capture.Headers.GetValueOrDefault("Authorization"));
            Assert.Equal(key.Length > 0 && google ? "fake" : null, capture.Headers.GetValueOrDefault("x-goog-api-key"));
            Assert.Equal(protocol == "anthropic" ? "2023-06-01" : null, capture.Headers.GetValueOrDefault("anthropic-version"));
        }
    }

    // --- Anthropic --------------------------------------------------------------

    private static AssistantMessage AnthropicTurn() => SseFixtures.FeedSse(new AnthropicDecoder { Provider = "p", Model = "m" }, Sse(
        """{"type":"message_start","message":{"id":"x","model":"m-1","usage":{"input_tokens":10,"cache_read_input_tokens":200,"cache_creation_input_tokens":30,"output_tokens":1}}}""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG"}}""",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"SECRET"}}""",
        """{"type":"content_block_stop","index":1}""",
        """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"c1","name":"read"}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a.txt\"}"}}""",
        """{"type":"content_block_stop","index":2}""",
        """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}""",
        """{"type":"message_stop"}""")).Final!;

    [Fact]
    public void SignedThinkingGoesBackUnchanged()
    {
        var content = Encode(Protocols.Anthropic, [AnthropicTurn()])["messages"]![0]!["content"]!;

        Assert.Equal("thinking redacted_thinking tool_use", Types(content));
        Assert.Equal(("", "SIG"), ((string?)content[0]!["thinking"], (string?)content[0]!["signature"]));
        Assert.Equal("SECRET", (string?)content[1]!["data"]);
    }

    [Fact]
    public void WhatTheCacheHoldsCountsAsInput() => Assert.Equal(new Usage(240, 7), AnthropicTurn().Usage);

    [Theory]
    [InlineData("other", "m")]
    [InlineData("p", "other")]
    public void ThinkingGoesToNobodyElse(string provider, string model)
    {
        Assert.Equal("tool_use", Types(Encode(Protocols.Anthropic, [AnthropicTurn()], provider, model)["messages"]![0]!["content"]!));
        Assert.Equal("user function_call", Types(Encode(Protocols.OpenAIResponses,
            [new UserMessage([new TextContent("hi")]), AnthropicTurn()])["input"]!));
    }

    [Fact]
    public void ResultsOfOneTurnAreOneMessage()
    {
        var messages = Encode(Protocols.Anthropic,
        [
            new UserMessage([new TextContent("go")]),
            new AssistantMessage([new ToolCallContent("functions.read:0", "read", Args), new ToolCallContent("c2", "read", Args)]),
            new ToolResultMessage("functions.read:0", "read", [new TextContent("one")]),
            new ToolResultMessage("c2", "read", [new TextContent("two")]),
            new UserMessage([new TextContent("and hurry")]),
        ])["messages"]!.AsArray();

        Assert.Equal("user assistant user", string.Join(' ', messages.Select(m => (string?)m!["role"])));
        Assert.Equal("tool_result tool_result text", Types(messages[2]!["content"]!));
        // Anthropic takes no "." or ":" in an id; call and result must still match.
        Assert.Equal("functions_read_0", (string?)messages[1]!["content"]![0]!["id"]);
        Assert.Equal("functions_read_0", (string?)messages[2]!["content"]![0]!["tool_use_id"]);
    }

    [Fact]
    public void OnlyThoseWhoKnowItAreAskedToCache()
    {
        Assert.Equal("ephemeral", (string?)Encode(Protocols.Anthropic, [], "anthropic")["cache_control"]!["type"]);
        Assert.Null(Encode(Protocols.Anthropic, [], "minimax")["cache_control"]);
    }

    [Fact]
    public void ARefusalIsAnError()
    {
        var e = Assert.Throws<ProviderStreamException>(() =>
            new AnthropicDecoder().Decode("""{"type":"message_delta","delta":{"stop_reason":"refusal"}}"""));

        Assert.Equal("anthropic: the model declined to answer (stop reason: refusal)", e.Message);
        Assert.Equal(StopReasons.Length, AnthropicDecoder.MapStopReason("model_context_window_exceeded"));
    }

    // --- Chat Completions -------------------------------------------------------

    [Fact]
    public void ReasoningContentGoesBackToTheOneWhoSentIt()
    {
        var (_, reply) = SseFixtures.FeedSse(new OpenAIDecoder { Provider = "p", Model = "m" }, Sse(
            """{"choices":[{"delta":{"reasoning_content":"let me "}}]}""",
            """{"choices":[{"delta":{"reasoning_content":"see"}}]}""",
            """{"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}"""));

        Assert.Equal("let me see", Assert.IsType<ThinkingContent>(reply!.Content[0]).Thinking);
        Assert.Equal("ok", reply.Content.ContentToText());
        Assert.Equal("let me see", (string?)Encode(Protocols.OpenAI, [reply])["messages"]![1]!["reasoning_content"]);
        Assert.False(Encode(Protocols.OpenAI, [reply], "other")["messages"]![1]!.AsObject().ContainsKey("reasoning_content"));
    }

    private static AssistantMessage OpenRouterTurn(string model, params string[] deltas)
    {
        var (_, reply) = SseFixtures.FeedSse(new OpenAIDecoder { Provider = "openrouter", Model = model },
            Sse([.. deltas.Select(d => $$"""{"choices":[{"delta":{{d}}}]}""")]));
        return reply!;
    }

    private static JsonNode? Details(AssistantMessage reply, string provider = "openrouter", string model = "m") =>
        Encode(Protocols.OpenAI, [reply], provider, model)["messages"]![1]!["reasoning_details"];

    [Fact]
    public void OpenRoutersReasoningIsPutTogetherAndGoesBack()
    {
        var reply = OpenRouterTurn("m",
            """{"content":"","reasoning":"The ","reasoning_details":[{"type":"reasoning.text","text":"The ","format":"f","index":0}]}""",
            """{"reasoning":"file","reasoning_details":[{"type":"reasoning.text","text":"file","format":"f","index":0}]}""",
            """{"reasoning_details":[{"type":"reasoning.text","signature":"SIG","index":0}]}""",
            """{"reasoning":"B","reasoning_details":[{"type":"reasoning.text","text":"B","index":0}]}""", // signed: a new block, whatever the index
            """{"reasoning":"C","reasoning_details":[{"type":"reasoning.summary","summary":"C","index":0},{"type":"reasoning.summary","summary":"D","index":2}]}""",
            """{"reasoning_details":[{"type":"reasoning.encrypted","data":"X","id":"call_1","index":3},{"type":"reasoning.encrypted","data":"Y","index":3}]}""",
            """{"reasoning":null,"content":"ok"}""");

        Assert.Equal(["thinking", "text"], reply.Content.Select(c => c.Type));
        Assert.Equal("The fileBC", ((ThinkingContent)reply.Content[0]).Thinking);
        var expected = JsonNode.Parse("""
            [{"type":"reasoning.text","text":"The file","format":"f","index":0,"signature":"SIG"},
             {"type":"reasoning.text","text":"B","index":0},
             {"type":"reasoning.summary","summary":"C","index":0},
             {"type":"reasoning.summary","summary":"D","index":2},
             {"type":"reasoning.encrypted","data":"X","id":"call_1","index":3},
             {"type":"reasoning.encrypted","data":"Y","index":3}]
            """);
        Assert.True(JsonNode.DeepEquals(expected, Details(reply)), Details(reply)?.ToJsonString());
        Assert.Null(Encode(Protocols.OpenAI, [reply], "openrouter")["messages"]![1]!["reasoning_content"]);
        Assert.Null(Details(reply, model: "other"));
        Assert.Null(Details(reply, "other"));
        // What is left of a reply that was cut off is for people only.
        Assert.False(Encode(Protocols.OpenAI, [reply.WithoutSignatures()], "openrouter")["messages"]![1]!.AsObject().ContainsKey("reasoning_content"));
    }

    [Fact]
    public void EncryptedReasoningHasNoWordsButGoesBack()
    {
        var reply = OpenRouterTurn("m", """{"reasoning_details":[{"type":"reasoning.encrypted","data":"X","index":0}]}""", """{"content":"ok"}""");

        Assert.Equal("", ((ThinkingContent)reply.Content[0]).Thinking);
        Assert.Equal("X", (string?)Details(reply)![0]!["data"]);
    }

    [Theory] // openrouter/free: the next request may go to another model
    [InlineData("""{"type":"reasoning.text","text":"hm","signature":null}""", true)]
    [InlineData("""{"type":"reasoning.summary","summary":"hm"}""", true)]
    [InlineData("""{"type":"reasoning.text","text":"hm","signature":"SIG"}""", false)]
    [InlineData("""{"type":"reasoning.encrypted","data":"X"}""", false)]
    public void ARouterGetsOnlyWhatAnyModelCanRead(string block, bool sent)
    {
        var reply = OpenRouterTurn("openrouter/free", $$"""{"reasoning":"hm","reasoning_details":[{{block}}]}""", """{"content":"ok"}""");

        Assert.Equal("hm", ((ThinkingContent)reply.Content[0]).Thinking);
        Assert.Equal(sent, Details(reply, model: "openrouter/free") is not null);
    }

    [Fact]
    public void TheReasoningOfOthersIsLeftOutAsBefore()
    {
        var reply = OpenRouterTurn("m", """{"reasoning":"hm"}""", """{"reasoning_details":null,"content":"ok"}""", """{"reasoning_details":"?"}""");

        Assert.IsType<TextContent>(Assert.Single(reply.Content));
    }

    // --- Gemini Interactions ----------------------------------------------------

    private static AssistantMessage GeminiTurn() => SseFixtures.FeedSse(new GeminiInteractionsDecoder { Provider = "p", Model = "m" }, Sse(
        """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
        """{"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Look."}}}""",
        """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"SIG"}}""",
        """{"event_type":"step.start","index":1,"step":{"type":"thought","signature":"SIG2"}}""",
        """{"event_type":"step.start","index":2,"step":{"type":"model_output","content":[{"type":"text","text":" "}]}}""",
        """{"event_type":"step.start","index":3,"step":{"type":"model_output","content":[{"type":"text","text":"Reading."}]}}""",
        """{"event_type":"step.start","index":4,"step":{"type":"function_call","id":"c1","name":"read","arguments":{"path":"a.txt"}}}""",
        """{"event_type":"interaction.completed","interaction":{"status":"requires_action","usage":{"total_input_tokens":50,"total_output_tokens":9,"total_thought_tokens":30}}}""")).Final!;

    [Fact]
    public void AGeminiConversationGoesBackAsSteps()
    {
        var turn = GeminiTurn();
        Assert.Equal(new Usage(50, 39), turn.Usage); // thinking is output

        var body = Encode(Protocols.GeminiInteractions,
        [
            new UserMessage([new TextContent("go")]), turn,
            new ToolResultMessage("c1", "read", [new TextContent("no such file")]) { IsError = true },
            new ToolResultMessage("c2", "read", []),
        ], tools: [new SseFixtures.SchemaTool("read", """{"type":"object"}""")]);

        var expected = JsonNode.Parse("""
            [{"type":"user_input","content":[{"type":"text","text":"go"}]},
             {"type":"thought","signature":"SIG","summary":[{"type":"text","text":"Look."}]},
             {"type":"thought","signature":"SIG2"},
             {"type":"model_output","content":[{"type":"text","text":"Reading."}]},
             {"type":"function_call","id":"c1","name":"read","arguments":{"path":"a.txt"}},
             {"type":"function_result","call_id":"c1","name":"read","result":"no such file","is_error":true},
             {"type":"function_result","call_id":"c2","name":"read","result":""}]
            """);
        Assert.True(JsonNode.DeepEquals(expected, body["input"]), body["input"]!.ToJsonString());
        Assert.Equal(("sys", false, true), ((string?)body["system_instruction"], (bool)body["store"]!, (bool)body["stream"]!));
        Assert.Equal("""{"thinking_summaries":"auto"}""", body["generation_config"]!.ToJsonString());
        var tool = body["tools"]![0]!;
        Assert.Equal(("function", "read", "object"), ((string?)tool["type"], (string?)tool["name"], (string?)tool["parameters"]!["type"]));
    }

    [Fact]
    public void GeminiIsToldTheLimitOfTheAnswer() =>
        Assert.Equal(7, (int)Encode(Protocols.GeminiInteractions, [], extra: new Dictionary<string, object?> { ["max_tokens"] = 7 })["generation_config"]!["max_output_tokens"]!);

    [Theory]
    [InlineData("other", "m")]
    [InlineData("p", "other")]
    public void GeminisThoughtsGoToNobodyElse(string provider, string model) =>
        Assert.Equal("model_output function_call", Types(Encode(Protocols.GeminiInteractions, [GeminiTurn()], provider, model)["input"]!));

    [Fact]
    public void ACallThatNeverParsedStillHasAnObjectForArguments()
    {
        var broken = new AssistantMessage([new ToolCallContent("c", "read", JsonDocument.Parse("\"{oops\"").RootElement)]);

        Assert.Equal("{}", Encode(Protocols.GeminiInteractions, [broken])["input"]![0]!["arguments"]!.ToJsonString());
    }

    [Theory] // Gemini through Chat Completions signs the call itself
    [InlineData("google", true)]
    [InlineData("groq", false)]
    public void ACallsSignatureGoesOnlyToWhoeverSignedIt(string provider, bool sent)
    {
        var turn = new AssistantMessage([new ToolCallContent("c", "read", Args) { ThoughtSignature = "SIG" }]) { Provider = "google" };

        var call = Encode(Protocols.OpenAI, [turn], provider)["messages"]![1]!["tool_calls"]![0]!.AsObject();
        Assert.Equal(sent, call.ContainsKey("extra_content"));
    }

    // --- Responses --------------------------------------------------------------

    private const string Created = """{"type":"response.created","response":{"id":"r1","model":"m-1"}}""";

    private static readonly string[] ToolTurn =
    [
        Created,
        """{"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}""",
        """{"type":"response.reasoning_summary_text.delta","output_index":0,"delta":"Look first."}""",
        """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","status":null,"content":null,"summary":[{"type":"summary_text","text":"Look first."}],"encrypted_content":"ENC"}}""",
        """{"type":"response.output_item.added","output_index":1,"item":{"type":"message","role":"assistant","phase":"commentary","content":[]}}""",
        """{"type":"response.output_text.delta","output_index":1,"delta":"Reading"}""",
        """{"type":"response.output_text.delta","output_index":1,"delta":" it."}""",
        """{"type":"response.output_item.added","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"read","arguments":""}}""",
        """{"type":"response.function_call_arguments.delta","output_index":2,"delta":"{\"path\":"}""",
        """{"type":"response.function_call_arguments.delta","output_index":2,"delta":"\"a.txt\"}"}""",
        """{"type":"response.output_item.done","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"read","arguments":"{\"path\":\"a.txt\"}"}}""",
        """{"type":"response.completed","response":{"id":"r1","model":"m-1","usage":{"input_tokens":50,"output_tokens":9}}}""",
    ];

    private static ResponsesDecoder Decoder() => new() { Provider = "p", Model = "m" };

    [Fact]
    public void AResponsesTurnIsDecoded()
    {
        var (events, reply) = SseFixtures.FeedSse(Decoder(), Sse(ToolTurn));

        Assert.Equal(StreamEventKinds.Start, events[0].EventKind);
        Assert.Equal(StreamEventKinds.Done, events[^1].EventKind);
        Assert.Equal(["thinking", "text", "toolCall"], reply!.Content.Select(c => c.Type));
        Assert.Equal("Look first.", ((ThinkingContent)reply.Content[0]).Thinking);
        Assert.Equal("Reading it.", reply.Content.ContentToText());
        var call = Assert.Single(reply.ToolCalls());
        Assert.Equal(("call_1", "read", "a.txt"), (call.Id, call.Name, call.Arguments.GetProperty("path").GetString()));
        Assert.Equal((StopReasons.ToolUse, new Usage(50, 9), "r1", "m-1"), (reply.StopReason, reply.Usage, reply.ResponseId, reply.ResponseModel));
    }

    [Fact]
    public void AResponsesTurnGoesBackAsItems()
    {
        var (_, reply) = SseFixtures.FeedSse(Decoder(), Sse(ToolTurn));
        var tool = new SseFixtures.SchemaTool("read", """{"type":"object"}""");

        var body = Encode(Protocols.OpenAIResponses,
            [new UserMessage([new TextContent("go")]), reply!, new ToolResultMessage("call_1", "read", [new TextContent("hello")])],
            tools: [tool], extra: new Dictionary<string, object?> { ["max_tokens"] = 99 });

        var input = body["input"]!;
        Assert.Equal("user reasoning assistant function_call function_call_output", Types(input));
        // As it came, without what the server sends but does not accept.
        Assert.Equal("""{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"Look first."}],"encrypted_content":"ENC"}""", input[1]!.ToJsonString());
        Assert.Equal("commentary", (string?)input[2]!["phase"]);
        Assert.Equal(("call_1", """{"path":"a.txt"}"""), ((string?)input[3]!["call_id"], (string?)input[3]!["arguments"]));
        Assert.Equal(("call_1", "hello"), ((string?)input[4]!["call_id"], (string?)input[4]!["output"]));
        Assert.Equal(("sys", false, 99), ((string?)body["instructions"], (bool)body["store"]!, (int)body["max_output_tokens"]!));
        Assert.Equal(("function", "read", false), ((string?)body["tools"]![0]!["type"], (string?)body["tools"]![0]!["name"], (bool)body["tools"]![0]!["strict"]!));
        Assert.Null(body["include"]);
        Assert.NotNull(Encode(Protocols.OpenAIResponses, [], "xai")["include"]);

        var elsewhere = Encode(Protocols.OpenAIResponses, [reply!], model: "other")["input"]!;
        Assert.Equal("assistant function_call", Types(elsewhere));
        Assert.Null(elsewhere[0]!["phase"]);
    }

    [Fact]
    public void AReasoningThatIsOnlyAnIdIsNotSentBack()
    {
        var (_, reply) = SseFixtures.FeedSse(Decoder(), Sse(Created,
            """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"Hm."}]}}""",
            """{"type":"response.output_item.done","output_index":1,"item":{"type":"message","content":[{"type":"output_text","text":"Hi"}]}}""",
            """{"type":"response.completed","response":{}}"""));

        Assert.Equal(("Hm.", null), (((ThinkingContent)reply!.Content[0]).Thinking, ((ThinkingContent)reply.Content[0]).ThinkingSignature));
        Assert.Equal("Hi", reply.Content.ContentToText()); // no delta came, only the whole item
        Assert.Equal(StopReasons.EndTurn, reply.StopReason);
        Assert.Equal("assistant", Types(Encode(Protocols.OpenAIResponses, [reply])["input"]!));
    }

    [Fact]
    public void AnAnswerThatReachedTheLimitSaysSo()
    {
        var (_, reply) = SseFixtures.FeedSse(Decoder(), Sse(Created,
            """{"type":"response.output_text.delta","output_index":0,"delta":"Once"}""",
            """{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"}}}"""));

        Assert.Equal((StopReasons.Length, "Once"), (reply!.StopReason, reply.Content.ContentToText()));
    }

    [Theory]
    [InlineData("""{"type":"response.failed","response":{"error":{"code":"server_error","message":"oops"}}}""", "p server_error: oops")]
    [InlineData("""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"content_filter"}}}""", "p incomplete: content_filter")]
    [InlineData("""{"type":"error","code":"rate_limit","message":"slow"}""", "p rate_limit: slow")]
    [InlineData("""{"type":"error","error":{"code":502,"message":"bad"}}""", "p 502: bad")]
    public void AFailureInTheStreamIsAnError(string payload, string expected) =>
        Assert.Equal(expected, Assert.Throws<ProviderStreamException>(() => Decoder().Decode(payload)).Message);

    [Fact]
    public async Task AStreamThatStopsHalfwayIsAnErrorNotAnAnswer()
    {
        var stream = await Transport.StreamRequestAsync(SseFixtures.TransportFor(Decoder(), Sse(ToolTurn[..9])));

        await foreach (var _ in stream.Events())
        {
            // The stream goes on only while somebody reads it.
        }
        var reply = await stream.ResultAsync();

        Assert.Equal(StopReasons.Error, reply.StopReason);
        Assert.Contains("the answer was cut off", reply.ErrorMessage);
    }
}
