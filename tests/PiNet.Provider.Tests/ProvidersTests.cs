using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Provider.Tests;

public class ProvidersTests
{
    // CaptureHandler records every request's URI, headers and decoded JSON body,
    // then replays a canned SSE stream (Go: captureServer on httptest). It lets
    // the tests assert the wire shape a driver produced, without sockets or a
    // live upstream. failFirst answers the first attempts with 503 instead.
    private sealed class CaptureHandler(string sseBody, int failFirst = 0) : HttpMessageHandler
    {
        public List<(Uri Uri, Dictionary<string, string> Headers, JsonNode? Body)> Requests { get; } = [];

        public Uri Uri => Requests[^1].Uri;

        public Dictionary<string, string> Headers => Requests[^1].Headers;

        public JsonObject Body => Requests[^1].Body!.AsObject();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var raw = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!, headers, raw.Length > 0 ? JsonNode.Parse(raw) : null));
            if (Requests.Count <= failFirst)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static async Task<(List<string> Kinds, AssistantMessage Final)> Drain(AssistantMessageEventStream stream)
    {
        var kinds = new List<string>();
        await foreach (var ev in stream.Events())
        {
            kinds.Add(ev.EventKind);
        }
        return (kinds, await stream.ResultAsync());
    }

    private static CompletionRequest Request(string model, string systemPrompt = "", string apiKey = "",
        IReadOnlyList<Message>? messages = null, IReadOnlyList<IAgentTool>? tools = null,
        IReadOnlyDictionary<string, object?>? extra = null) =>
        new(model,
            new LlmContext(systemPrompt, messages ?? [new UserMessage([new TextContent("hi")])], tools ?? []),
            new StreamConfig { ApiKey = apiKey, Extra = extra });

    // --- ports of pigo providers_test.go -----------------------------------------

    [Fact]
    public async Task OpenRouterProviderStreamsChatCompletions()
    {
        var capture = new CaptureHandler(OpenAIDecoderTests.ToolCallSse);
        var p = Providers.OpenRouter("http://capture.test", [new Model { Provider = "openrouter", Id = "openai/gpt-4o" }], new HttpClient(capture));

        Assert.Equal("openrouter", p.Name);
        var stream = await p.StreamCompletionAsync(Request("openai/gpt-4o", systemPrompt: "be brief", apiKey: "sk-test"), CancellationToken.None);
        var (kinds, final) = await Drain(stream);

        Assert.Equal(StreamEventKinds.Done, kinds[^1]);
        Assert.Equal(StopReasons.ToolUse, final.StopReason);

        // Wire assertions: path, auth header, and request body shape.
        Assert.Equal("/chat/completions", capture.Uri.AbsolutePath);
        Assert.Equal("Bearer sk-test", capture.Headers["Authorization"]);
        Assert.True(capture.Body["stream"]!.GetValue<bool>());
        Assert.Equal("openai/gpt-4o", capture.Body["model"]!.GetValue<string>());
        var messages = capture.Body["messages"]!.AsArray();
        Assert.Equal(2, messages.Count); // system + user
        Assert.Equal(("system", "be brief"), (messages[0]!["role"]!.GetValue<string>(), messages[0]!["content"]!.GetValue<string>()));
    }

    [Fact]
    public async Task OpenRouterMissingKeyIsEarlyError()
    {
        var p = Providers.OpenRouter("", null);

        var e = await Assert.ThrowsAsync<ProviderConfigException>(() => p.StreamCompletionAsync(Request("m"), CancellationToken.None));

        Assert.Contains("openrouter", e.Message);
    }

    [Fact]
    public async Task OllamaProviderNoAuth()
    {
        var capture = new CaptureHandler(OpenAIDecoderTests.ToolCallSse);
        var p = Providers.Ollama("http://capture.test", [new Model { Provider = "ollama", Id = "llama3" }], new HttpClient(capture));
        Assert.Equal("ollama", p.Name);

        // No API key configured — Ollama must not require one.
        var stream = await p.StreamCompletionAsync(Request("llama3"), CancellationToken.None);
        var (_, final) = await Drain(stream);

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.False(capture.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task NvidiaProviderStreamsChatCompletions()
    {
        var capture = new CaptureHandler(OpenAIDecoderTests.ToolCallSse);
        var p = Providers.Nvidia("http://capture.test", null, new HttpClient(capture));
        Assert.Equal("nvidia", p.Name);

        var stream = await p.StreamCompletionAsync(Request("z-ai/glm-5.3-flash", apiKey: "nvapi-test"), CancellationToken.None);
        var (kinds, _) = await Drain(stream);

        Assert.Equal(StreamEventKinds.Done, kinds[^1]);
        Assert.Equal("http://capture.test/chat/completions", capture.Uri!.ToString());
        Assert.Equal("Bearer nvapi-test", capture.Headers["Authorization"]);
        Assert.False(capture.Headers.ContainsKey("HTTP-Referer")); // OpenRouter's own
    }

    [Fact]
    public async Task NvidiaMissingKeyIsEarlyError()
    {
        var e = await Assert.ThrowsAsync<ProviderConfigException>(() =>
            Providers.Nvidia("", null).StreamCompletionAsync(Request("m"), CancellationToken.None));

        Assert.StartsWith("nvidia: missing API key: set the environment variable NVIDIA_API_KEY. ", e.Message);
    }

    [Fact]
    public async Task BedrockProviderStreamsAnthropicWire()
    {
        var capture = new CaptureHandler(AnthropicDecoderTests.ToolUseSse);
        var p = Providers.Bedrock("http://capture.test", [new Model { Provider = "bedrock", Id = "anthropic.claude-3" }], new HttpClient(capture));
        Assert.Equal("bedrock", p.Name);

        var stream = await p.StreamCompletionAsync(Request("anthropic.claude-3", systemPrompt: "sys", apiKey: "bedrock-key"), CancellationToken.None);
        var (kinds, _) = await Drain(stream);

        Assert.Equal(StreamEventKinds.Done, kinds[^1]);
        Assert.Equal("sys", capture.Body["system"]!.GetValue<string>());
        Assert.NotNull(capture.Body["max_tokens"]);
        Assert.True(capture.Body["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task BedrockMissingKeyIsEarlyError()
    {
        var p = Providers.Bedrock("", null);

        var e = await Assert.ThrowsAsync<ProviderConfigException>(() => p.StreamCompletionAsync(Request("m"), CancellationToken.None));

        Assert.Contains("bedrock", e.Message);
    }

    [Fact]
    public void ProvidersRegisterInModelRegistry()
    {
        var registry = new ModelRegistry();
        registry.RegisterProvider(Providers.OpenRouter("", [new Model { Provider = "openrouter", Id = "or-model" }]));
        registry.RegisterProvider(Providers.Ollama("", [new Model { Provider = "ollama", Id = "ol-model" }]));

        var (model, provider) = registry.Resolve("or-model");

        Assert.Equal(("or-model", "openrouter"), (model.Id, provider.Name));
    }

    // --- pi-net additions: OpenAI wire ------------------------------------------

    private static readonly Message[] ToolRoundTrip =
    [
        new UserMessage([new TextContent("read a.txt")]),
        new AssistantMessage([
            new ThinkingContent("hmm"),
            new TextContent("Reading."),
            new ToolCallContent("call_1", "read", JsonDocument.Parse("""{"path":"a.txt"}""").RootElement.Clone()),
        ]),
        new ToolResultMessage("call_1", "read", [new TextContent("hello")]),
    ];

    [Fact]
    public void OpenAIBodyCarriesToolCallsAndResults()
    {
        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(Request("m", messages: ToolRoundTrip)))!;
        var messages = body["messages"]!.AsArray();

        Assert.Equal(3, messages.Count); // no system prompt → no system entry
        var assistant = messages[1]!;
        Assert.Equal("Reading.", assistant["content"]!.GetValue<string>()); // thinking is not text
        var call = assistant["tool_calls"]![0]!;
        Assert.Equal(("call_1", "function", "read"), (call["id"]!.GetValue<string>(), call["type"]!.GetValue<string>(), call["function"]!["name"]!.GetValue<string>()));
        // OpenAI wants arguments as a JSON *string*.
        Assert.Equal("""{"path":"a.txt"}""", call["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal(("tool", "call_1", "hello"), (messages[2]!["role"]!.GetValue<string>(), messages[2]!["tool_call_id"]!.GetValue<string>(), messages[2]!["content"]!.GetValue<string>()));
        Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
    }

    [Fact]
    public void UnparsedArgumentsGoBackAsTheirOwnText()
    {
        // Invalid arguments are held as a JSON string (article 20). Their text
        // must go back verbatim, not as a quoted copy ("\"{bad").
        var bad = JsonSerializer.SerializeToElement("{\"path\":\"a.t");
        var history = new Message[] { new AssistantMessage([new ToolCallContent("c", "read", bad)]) };

        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(Request("m", messages: history)))!;

        Assert.Equal("{\"path\":\"a.t", body["messages"]![0]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
    }

    [Fact]
    public void OpenAIToolsUseTheFunctionSchema()
    {
        var tool = new SseFixtures.SchemaTool("read", """{"type":"object","properties":{"path":{"type":"string"}}}""");

        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(Request("m", tools: [tool])))!;

        var fn = body["tools"]![0]!;
        Assert.Equal("function", fn["type"]!.GetValue<string>());
        Assert.Equal("read", fn["function"]!["name"]!.GetValue<string>());
        Assert.Equal("object", fn["function"]!["parameters"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void NoToolsMeansNoToolsField()
    {
        var body = JsonNode.Parse(OpenAICompatDriver.EncodeRequest(Request("m")))!.AsObject();

        Assert.False(body.ContainsKey("tools"));
    }

    [Fact]
    public async Task OpenRouterSendsAttributionHeaders()
    {
        var capture = new CaptureHandler(OpenAIDecoderTests.ToolCallSse);
        var p = Providers.OpenRouter("http://capture.test", null, new HttpClient(capture));

        await Drain(await p.StreamCompletionAsync(Request("m", apiKey: "sk-test"), CancellationToken.None));

        Assert.Equal("pi-net", capture.Headers["X-Title"]);
        Assert.Equal("text/event-stream", capture.Headers["Accept"]);
        Assert.StartsWith("application/json", capture.Headers["Content-Type"]);
    }

    [Theory]
    [InlineData("openrouter", "https://openrouter.ai/api/v1/chat/completions")]
    [InlineData("ollama", "http://localhost:11434/v1/chat/completions")]
    [InlineData("nvidia", "https://integrate.api.nvidia.com/v1/chat/completions")]
    [InlineData("bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com/messages")]
    public async Task EmptyBaseUrlUsesTheDefault(string name, string expected)
    {
        var capture = new CaptureHandler(name == "bedrock" ? AnthropicDecoderTests.ToolUseSse : OpenAIDecoderTests.ToolCallSse);
        var client = new HttpClient(capture);
        var p = name switch
        {
            "openrouter" => Providers.OpenRouter("", null, client),
            "ollama" => Providers.Ollama(null, null, client),
            "nvidia" => Providers.Nvidia(null, null, client),
            _ => Providers.Bedrock("", null, client),
        };

        await Drain(await p.StreamCompletionAsync(Request("m", apiKey: "test-key"), CancellationToken.None));

        Assert.Equal(expected, capture.Uri.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankKeyIsMissing(string key)
    {
        var e = await Assert.ThrowsAsync<ProviderConfigException>(() =>
            Providers.OpenRouter("", null).StreamCompletionAsync(Request("m", apiKey: key), CancellationToken.None));

        Assert.Equal("openrouter: missing API key: set the environment variable OPENROUTER_API_KEY. "
            + "If you have set it already, open a new terminal: one that was open before does not see it.", e.Message);
    }

    [Fact]
    public async Task RetryRebuildsTheRequestBody()
    {
        // The transport retries 503 at connect time with a fresh request. Each
        // attempt must carry the full body again (an HttpContent is single-use).
        var capture = new CaptureHandler(OpenAIDecoderTests.ToolCallSse, failFirst: 1);
        var p = Providers.OpenRouter("http://capture.test", null, new HttpClient(capture));

        var (_, final) = await Drain(await p.StreamCompletionAsync(Request("m", apiKey: "sk-test"), CancellationToken.None));

        Assert.Equal(StopReasons.ToolUse, final.StopReason);
        Assert.Equal(2, capture.Requests.Count);
        Assert.Equal(capture.Requests[0].Body!.ToJsonString(), capture.Requests[1].Body!.ToJsonString());
        Assert.Equal("Bearer sk-test", capture.Requests[1].Headers["Authorization"]);
    }

    // --- pi-net additions: Anthropic wire ----------------------------------------

    [Fact]
    public void AnthropicBodyCarriesToolUseAndToolResult()
    {
        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: ToolRoundTrip)))!.AsObject();
        var messages = body["messages"]!.AsArray();

        Assert.False(body.ContainsKey("system")); // empty system prompt is omitted
        var blocks = messages[1]!["content"]!.AsArray();
        Assert.Equal(["text", "tool_use"], blocks.Select(b => b!["type"]!.GetValue<string>())); // thinking dropped
        // Anthropic wants input as an *object*.
        Assert.Equal("a.txt", blocks[1]!["input"]!["path"]!.GetValue<string>());
        var result = messages[2]!;
        Assert.Equal("user", result["role"]!.GetValue<string>());
        Assert.Equal(("tool_result", "call_1", "hello"), (result["content"]![0]!["type"]!.GetValue<string>(), result["content"]![0]!["tool_use_id"]!.GetValue<string>(), result["content"]![0]!["content"]!.GetValue<string>()));
    }

    [Fact]
    public void EmptyAssistantMessageGetsAnEmptyTextBlock()
    {
        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: [new AssistantMessage([new ThinkingContent("x")])])))!;

        var block = Assert.Single(body["messages"]![0]!["content"]!.AsArray())!;
        Assert.Equal(("text", ""), (block["type"]!.GetValue<string>(), block["text"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(null, 4096)]
    [InlineData(1000, 1000)]
    [InlineData(1000L, 1000)]
    [InlineData(1000.0, 1000)]
    [InlineData("1000", 4096)]
    public void MaxTokensComesFromExtra(object? value, int expected)
    {
        var extra = value is null ? null : new Dictionary<string, object?> { ["max_tokens"] = value };

        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", extra: extra)))!;

        Assert.Equal(expected, body["max_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void AnthropicToolsUseInputSchema()
    {
        var tool = new SseFixtures.SchemaTool("read", """{"type":"object"}""");

        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", tools: [tool])))!;

        Assert.Equal("object", body["tools"]![0]!["input_schema"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task BedrockSendsBearerToMessages()
    {
        var capture = new CaptureHandler(AnthropicDecoderTests.ToolUseSse);
        var p = Providers.Bedrock("http://capture.test", null, new HttpClient(capture));

        await Drain(await p.StreamCompletionAsync(Request("m", apiKey: "bedrock-key"), CancellationToken.None));

        Assert.Equal("/messages", capture.Uri.AbsolutePath);
        Assert.Equal("Bearer bedrock-key", capture.Headers["Authorization"]);
    }

    // --- 22.1: the Anthropic request must be one the API accepts -------------------

    [Fact]
    public void AnthropicBodyNamesTheModel()
    {
        // pigo sends no model at all: the server cannot know which one to use.
        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("claude-model-x")))!;

        Assert.Equal("claude-model-x", body["model"]!.GetValue<string>());
    }

    [Fact]
    public void FailedToolResultIsMarkedAsAnError()
    {
        var history = new Message[]
        {
            new AssistantMessage([new ToolCallContent("c1", "read", JsonDocument.Parse("{}").RootElement.Clone())]),
            new ToolResultMessage("c1", "read", [new TextContent("no such file")]) { IsError = true },
        };

        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: history)))!;

        Assert.True(body["messages"]![1]!["content"]![0]!["is_error"]!.GetValue<bool>());
    }

    [Fact]
    public void SuccessfulToolResultHasNoErrorFlag()
    {
        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: ToolRoundTrip)))!;

        Assert.False(body["messages"]![2]!["content"]![0]!.AsObject().ContainsKey("is_error"));
    }

    [Theory]
    [InlineData("\"{\\\"path\\\":\\\"a.t\"")] // unparsed arguments, held as a JSON string
    [InlineData("[1,2]")]
    [InlineData("null")]
    public void ToolUseInputIsAlwaysAnObject(string arguments)
    {
        // Anthropic requires input to be an object. Arguments that never parsed
        // (article 20) were rejected before the tool ran; {} keeps the request valid.
        var call = new ToolCallContent("c", "read", JsonDocument.Parse(arguments).RootElement.Clone());

        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: [new AssistantMessage([call])])))!;

        var input = body["messages"]![0]!["content"]![0]!["input"]!;
        Assert.Equal(JsonValueKind.Object, input.GetValueKind());
        Assert.Empty(input.AsObject());
    }

    [Fact]
    public void MissingArgumentsBecomeAnEmptyObjectInput()
    {
        var call = new ToolCallContent("c", "ls", default);

        var body = JsonNode.Parse(AnthropicCompatDriver.EncodeRequest(Request("m", messages: [new AssistantMessage([call])])))!;

        Assert.Equal(JsonValueKind.Object, body["messages"]![0]!["content"]![0]!["input"]!.GetValueKind());
    }
}
