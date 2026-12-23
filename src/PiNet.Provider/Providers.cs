// This file implements the first concrete Providers (US-013): Bedrock,
// OpenRouter, and Ollama. Each satisfies IProvider by building an
// HttpRequestMessage and delegating to the shared transport
// (Transport.StreamRequestAsync) with a provider-appropriate decoder — no
// bespoke HTTP/SSE handling per provider.
//
// Two backing driver shapes cover all three:
//
//   - OpenAICompatDriver — POSTs to {baseUrl}/chat/completions in the OpenAI
//     Chat Completions wire format, decoded by OpenAIDecoder. OpenRouter and
//     Ollama are instances of it; it is the generic OpenAI-compatible layer,
//     reusable for any gateway (Groq, together, local servers, …).
//   - AnthropicCompatDriver — POSTs the Anthropic Messages wire format, decoded
//     by AnthropicDecoder. Bedrock rides this: Anthropic-on-Bedrock speaks the
//     Messages API, so the decoder is reused wholesale.
//
// Failures follow the dual failure model (FR-13): only the earliest "cannot
// build the stream" case (missing key, bad request construction) is thrown;
// every runtime failure rides the stream as a terminal error event, which
// StreamRequestAsync already guarantees.
//
// Security (US-012 / US-026): API keys are referenced by provider name in any
// error; secret values are never logged or embedded in error text.

using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Provider;

/// <summary>
/// ProviderConfigException is the early "cannot build the stream" failure of a
/// concrete provider (missing API key, request body that cannot be built). Its
/// message names the provider, never a secret value.
/// </summary>
public sealed class ProviderConfigException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Constructors for the built-in concrete providers.</summary>
public static class Providers
{
    // Default endpoints per built-in provider. A base URL is a transport concern
    // (the decoders are URL-agnostic), so overriding it — e.g. pointing Ollama
    // at a remote host — needs no decoder change.
    internal const string OpenRouterBaseUrl = "https://openrouter.ai/api/v1";
    internal const string OllamaBaseUrl = "http://localhost:11434/v1";

    // NVIDIA's hosted NIM endpoint speaks the OpenAI Chat Completions format.
    internal const string NvidiaBaseUrl = "https://integrate.api.nvidia.com/v1";

    // A placeholder default; real Bedrock endpoints are region-specific
    // (bedrock-runtime.<region>.amazonaws.com) and supplied at construction.
    internal const string BedrockBaseUrl = "https://bedrock-runtime.us-east-1.amazonaws.com";

    /// <summary>
    /// OpenRouter builds the OpenRouter provider — the reference
    /// OpenAI-compatible gateway. baseUrl defaults to the public endpoint when
    /// empty. client defaults to the transport's shared client (pi-net: the
    /// parameter replaces pigo's httptest server in tests).
    /// </summary>
    public static IProvider OpenRouter(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        new OpenAICompatDriver(
            "openrouter",
            string.IsNullOrEmpty(baseUrl) ? OpenRouterBaseUrl : baseUrl,
            models ?? [],
            requiresAuth: true,
            extraHeaders: new Dictionary<string, string>
            {
                // OpenRouter attribution headers (optional but recommended).
                ["HTTP-Referer"] = "https://github.com/codeyu/pi-net",
                ["X-Title"] = "pi-net",
            },
            client);

    /// <summary>
    /// Ollama builds the Ollama provider (local, OpenAI-compatible, no auth).
    /// baseUrl defaults to the local daemon when empty.
    /// </summary>
    public static IProvider Ollama(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        new OpenAICompatDriver(
            "ollama",
            string.IsNullOrEmpty(baseUrl) ? OllamaBaseUrl : baseUrl,
            models ?? [],
            requiresAuth: false,
            extraHeaders: null,
            client);

    /// <summary>
    /// Nvidia builds the NVIDIA provider (hosted NIM, OpenAI-compatible, Bearer
    /// auth). baseUrl defaults to the public endpoint when empty.
    /// </summary>
    public static IProvider Nvidia(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        new OpenAICompatDriver(
            "nvidia",
            string.IsNullOrEmpty(baseUrl) ? NvidiaBaseUrl : baseUrl,
            models ?? [],
            requiresAuth: true,
            extraHeaders: null,
            client);

    /// <summary>
    /// Bedrock builds the Bedrock provider, reusing the Anthropic Messages
    /// decoder (Anthropic-on-Bedrock speaks the Messages wire format). baseUrl
    /// defaults to a us-east-1 runtime endpoint when empty; real deployments
    /// pass the region-specific URL. Auth is a Bearer token (Bedrock API keys);
    /// SigV4 signing, when required, is layered by the caller's HTTP client.
    /// </summary>
    public static IProvider Bedrock(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        new AnthropicCompatDriver(
            "bedrock",
            string.IsNullOrEmpty(baseUrl) ? BedrockBaseUrl : baseUrl,
            models ?? [],
            pathFor: null,
            authHeader: (request, apiKey) => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey),
            client);

    /// <summary>
    /// MissingApiKey says what to do, not only what is wrong. A new variable is
    /// not seen by a terminal that is already open, which looks as if setting it
    /// had not worked (58.2). variable is given when the user chose another name.
    /// </summary>
    public static ProviderConfigException MissingApiKey(string provider, string? variable = null) =>
        new($"{provider}: missing API key: set the environment variable {variable ?? CredentialStore.EnvironmentVariablesFor(provider)[0]}. " +
            "If you have set it already, open a new terminal: one that was open before does not see it.");

    // NewPost builds one POST of a pre-encoded JSON body that accepts SSE. It is
    // called once per connection attempt, so a retry never reuses a consumed
    // body (the bytes are shared, the HttpContent is not).
    internal static HttpRequestMessage NewPost(string url, byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return request;
    }

    // SchemaNode returns a tool's JSON Schema as a node, {} when it has none.
    internal static JsonNode SchemaNode(IAgentTool tool) =>
        tool.Schema.ValueKind == JsonValueKind.Undefined
            ? new JsonObject()
            : JsonNode.Parse(tool.Schema.GetRawText())!;
}

/// <summary>
/// OpenAICompatDriver is the shared backing for every OpenAI-compatible
/// provider. It holds the provider identity, endpoint, model catalog, and the
/// auth scheme; StreamCompletionAsync builds the chat-completions request and
/// hands it to the transport with a fresh OpenAIDecoder.
/// </summary>
internal sealed class OpenAICompatDriver(
    string name,
    string baseUrl,
    IReadOnlyList<Model> models,
    bool requiresAuth,
    IReadOnlyDictionary<string, string>? extraHeaders,
    HttpClient? client) : IProvider
{
    public string Name => name;

    public IReadOnlyList<Model> Models => models;

    /// <summary>StreamCompletionAsync builds the OpenAI Chat Completions request and streams it.</summary>
    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        // requiresAuth: an Authorization: Bearer header is sent. Ollama (local)
        // needs none; OpenRouter does.
        if (requiresAuth && string.IsNullOrWhiteSpace(request.Config.ApiKey))
        {
            // Early "cannot build the stream": reference the provider, never a value.
            throw Providers.MissingApiKey(name);
        }
        byte[] body;
        try
        {
            body = EncodeRequest(request);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new ProviderConfigException($"{name}: build request body: {e.Message}", e);
        }
        var apiKey = request.Config.ApiKey;
        return Transport.StreamRequestAsync(new TransportConfig
        {
            Client = client,
            NewRequest = () =>
            {
                var http = Providers.NewPost(baseUrl + "/chat/completions", body);
                if (requiresAuth)
                {
                    http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                foreach (var (key, value) in extraHeaders ?? new Dictionary<string, string>())
                {
                    http.Headers.TryAddWithoutValidation(key, value);
                }
                return http;
            },
            Decoder = new OpenAIDecoder(),
        }, cancellationToken);
    }

    /// <summary>
    /// EncodeRequest serializes a CompletionRequest into an OpenAI Chat
    /// Completions JSON body with streaming enabled and usage requested.
    /// </summary>
    internal static byte[] EncodeRequest(CompletionRequest request)
    {
        var messages = new JsonArray();
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = systemPrompt });
        }
        foreach (var m in request.Context.Messages)
        {
            if (EncodeMessage(m) is { } entry)
            {
                messages.Add(entry);
            }
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (EncodeTools(request.Context.Tools) is { } tools)
        {
            body["tools"] = tools;
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    // EncodeMessage maps one message onto the OpenAI wire shape. An assistant
    // message carries content + tool_calls in a single entry; a tool result
    // becomes a role:"tool" entry keyed by tool_call_id.
    private static JsonObject? EncodeMessage(Message m)
    {
        switch (m)
        {
            case UserMessage user:
                return new JsonObject { ["role"] = "user", ["content"] = user.Content.ContentToText() };
            case AssistantMessage assistant:
                var entry = new JsonObject { ["role"] = "assistant", ["content"] = assistant.Content.ContentToText() };
                var toolCalls = new JsonArray();
                foreach (var call in assistant.Content.OfType<ToolCallContent>())
                {
                    var toolCall = new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = ArgumentsText(call.Arguments),
                        },
                    };
                    if (call.ThoughtSignature is { Length: > 0 } signature)
                    {
                        // Gemini's OpenAI-compatible endpoint rejects the next
                        // request (400) without the signature it sent (24.1).
                        // Only Gemini produces one, so other gateways never see
                        // this field.
                        toolCall["extra_content"] = new JsonObject
                        {
                            ["google"] = new JsonObject { ["thought_signature"] = signature },
                        };
                    }
                    toolCalls.Add(toolCall);
                }
                if (toolCalls.Count > 0)
                {
                    entry["tool_calls"] = toolCalls;
                }
                return entry;
            case ToolResultMessage result:
                return new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = result.ToolCallId,
                    ["content"] = result.Content.ContentToText(),
                };
            default:
                return null;
        }
    }

    // ArgumentsText is the arguments as the JSON text OpenAI expects (Go:
    // string(tc.Arguments)). Arguments that never parsed are held as a JSON
    // string (ToolArgumentsBuffer); their text is the string itself, not a
    // quoted copy of it.
    private static string ArgumentsText(JsonElement arguments) => arguments.ValueKind switch
    {
        JsonValueKind.Undefined => "",
        JsonValueKind.String => arguments.GetString()!,
        _ => arguments.GetRawText(),
    };

    // EncodeTools maps tools onto the OpenAI function-tool schema.
    private static JsonArray? EncodeTools(IReadOnlyList<IAgentTool> tools)
    {
        if (tools.Count == 0)
        {
            return null;
        }
        var array = new JsonArray();
        foreach (var tool in tools)
        {
            array.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = Providers.SchemaNode(tool),
                },
            });
        }
        return array;
    }
}

/// <summary>
/// AnthropicCompatDriver backs Anthropic-wire providers that are not the direct
/// Anthropic API — Bedrock being the case here. It POSTs the Messages wire
/// format and decodes with AnthropicDecoder.
/// </summary>
internal sealed class AnthropicCompatDriver(
    string name,
    string baseUrl,
    IReadOnlyList<Model> models,
    Func<string, string>? pathFor,
    Action<HttpRequestMessage, string>? authHeader,
    HttpClient? client) : IProvider
{
    // Anthropic requires max_tokens; a safe default when none is given.
    internal const int DefaultMaxTokens = 4096;

    public string Name => name;

    public IReadOnlyList<Model> Models => models;

    /// <summary>
    /// StreamCompletionAsync builds the Anthropic Messages request and streams
    /// it, decoding with AnthropicDecoder.
    /// </summary>
    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Config.ApiKey))
        {
            throw Providers.MissingApiKey(name);
        }
        byte[] body;
        try
        {
            body = EncodeRequest(request);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new ProviderConfigException($"{name}: build request body: {e.Message}", e);
        }
        // pathFor is the endpoint path appended to baseUrl (Bedrock's invoke
        // path embeds the model id, so it is derived per request).
        var path = pathFor?.Invoke(request.Model) ?? "/messages";
        var apiKey = request.Config.ApiKey;
        return Transport.StreamRequestAsync(new TransportConfig
        {
            Client = client,
            NewRequest = () =>
            {
                var http = Providers.NewPost(baseUrl + path, body);
                authHeader?.Invoke(http, apiKey);
                return http;
            },
            Decoder = new AnthropicDecoder(),
        }, cancellationToken);
    }

    /// <summary>
    /// EncodeRequest serializes a CompletionRequest into an Anthropic Messages
    /// JSON body with streaming enabled. The system prompt is a top-level field;
    /// tool results and tool calls follow the Messages content-block shape.
    /// </summary>
    internal static byte[] EncodeRequest(CompletionRequest request)
    {
        var messages = new JsonArray();
        foreach (var m in request.Context.Messages)
        {
            if (EncodeMessage(m) is { } entry)
            {
                messages.Add(entry);
            }
        }
        var body = new JsonObject
        {
            // Required by the Messages API (pigo omitted it, so the server could
            // not know which model to run).
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
        };
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            body["system"] = systemPrompt;
        }
        var maxTokens = MaxOutputTokensFor(request);
        body["max_tokens"] = maxTokens > 0 ? maxTokens : DefaultMaxTokens;
        if (EncodeTools(request.Context.Tools) is { } tools)
        {
            body["tools"] = tools;
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    // EncodeMessage maps one message onto the Anthropic Messages wire shape.
    // Assistant tool calls become tool_use blocks; tool results become a user
    // message carrying a tool_result block (Anthropic's convention).
    private static JsonObject? EncodeMessage(Message m)
    {
        switch (m)
        {
            case UserMessage user:
                return new JsonObject { ["role"] = "user", ["content"] = user.Content.ContentToText() };
            case AssistantMessage assistant:
                var blocks = new JsonArray();
                foreach (var c in assistant.Content)
                {
                    switch (c)
                    {
                        case TextContent text:
                            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                            break;
                        case ToolCallContent call:
                            blocks.Add(new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = call.Id,
                                ["name"] = call.Name,
                                ["input"] = InputObject(call.Arguments),
                            });
                            break;
                    }
                }
                if (blocks.Count == 0)
                {
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "" });
                }
                return new JsonObject { ["role"] = "assistant", ["content"] = blocks };
            case ToolResultMessage result:
                var entry = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.ToolCallId,
                        ["content"] = result.Content.ContentToText(),
                    }),
                };
                if (result.IsError)
                {
                    // Tells the model the call failed, instead of leaving it to
                    // guess from the result text.
                    entry["content"]![0]!["is_error"] = true;
                }
                return entry;
            default:
                return null;
        }
    }

    // InputObject is a tool call's arguments as the object the Messages API
    // requires for tool_use.input. Arguments that are not an object — ones that
    // never parsed (held as a JSON string, article 20), or missing — become {}:
    // that call was already rejected before it ran, and its tool result says so.
    private static JsonObject InputObject(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(arguments.GetRawText())!.AsObject()
            : new JsonObject();

    // EncodeTools maps tools onto the Anthropic tool schema.
    private static JsonArray? EncodeTools(IReadOnlyList<IAgentTool> tools)
    {
        if (tools.Count == 0)
        {
            return null;
        }
        var array = new JsonArray();
        foreach (var tool in tools)
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = Providers.SchemaNode(tool),
            });
        }
        return array;
    }

    /// <summary>
    /// MaxOutputTokensFor pulls a max-output hint from the request Extra map, if
    /// any, so callers can bound Anthropic responses without a registry lookup
    /// here. Go accepts int and float64 (what JSON decoding yields); C# callers
    /// also naturally pass long.
    /// </summary>
    internal static int MaxOutputTokensFor(CompletionRequest request) =>
        request.Config.Extra?.GetValueOrDefault("max_tokens") switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)d,
            _ => 0,
        };
}
