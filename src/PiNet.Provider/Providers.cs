// This file implements the providers (US-013). A provider is a row of the table
// in ProviderRegistry.cs plus one of three drivers, by the protocol it speaks:
//
//   - OpenAICompatDriver: Chat Completions, decoded by OpenAIDecoder;
//   - ResponsesDriver (its own file): OpenAI's Responses API;
//   - AnthropicCompatDriver: Anthropic's Messages API, decoded by AnthropicDecoder.
//
// A driver builds the request; HTTP, SSE and retries are the transport's.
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
    // A placeholder default; real Bedrock endpoints are region-specific
    // (bedrock-runtime.<region>.amazonaws.com) and supplied at construction.
    internal const string BedrockBaseUrl = "https://bedrock-runtime.us-east-1.amazonaws.com";

    /// <summary>
    /// Create builds a provider: one of <see cref="ProviderRegistry"/>, or any
    /// other server when baseUrl says where it is. Null means the registry's value;
    /// a server that is not in the registry speaks Chat Completions and needs no key
    /// (one that is there is sent). client is for tests.
    /// </summary>
    /// <exception cref="ProviderConfigException">There is no address for this protocol.</exception>
    public static IProvider Create(
        string name, string? protocol = null, string? baseUrl = null, IReadOnlyList<Model>? models = null, HttpClient? client = null)
    {
        (protocol, baseUrl) = Address(name, protocol, baseUrl);
        models ??= [];
        var needsKey = ProviderRegistry.Find(name)?.NeedsKey ?? false;
        var headers = name == "openrouter" ? OpenRouterHeaders : null;
        return protocol switch
        {
            Protocols.OpenAI => new OpenAICompatDriver(name, baseUrl, models, needsKey, headers, client),
            Protocols.OpenAIResponses => new ResponsesDriver(name, baseUrl, models, needsKey, headers, client),
            Protocols.Anthropic => new AnthropicCompatDriver(name, baseUrl, models, needsKey, headers, client),
            Protocols.GeminiInteractions => new GeminiInteractionsDriver(name, baseUrl, models, needsKey, headers, client),
            _ => throw new ProviderConfigException($"unknown protocol \"{protocol}\" (there are: {string.Join(", ", Protocols.All)})"),
        };
    }

    /// <summary>Address fills in what the registry knows about a provider.</summary>
    /// <exception cref="ProviderConfigException">There is no address for this protocol.</exception>
    public static (string Protocol, string BaseUrl) Address(string name, string? protocol, string? baseUrl)
    {
        var spec = ProviderRegistry.Find(name);
        protocol ??= spec?.DefaultProtocol ?? Protocols.OpenAI;
        if (string.IsNullOrEmpty(baseUrl))
        {
            baseUrl = spec?.AddressFor(protocol) ?? throw new ProviderConfigException(
                spec is null
                    ? $"{name}: no address"
                    : $"{name} is not known to speak {protocol}, only {string.Join(", ", spec.Addresses.Select(a => a.Protocol))}; if it does, give the address too");
        }
        return (protocol, baseUrl);
    }

    // How OpenRouter knows which application sends a request (optional).
    private static readonly Dictionary<string, string> OpenRouterHeaders = new()
    {
        ["HTTP-Referer"] = "https://github.com/codeyu/pi-net",
        ["X-Title"] = "pi-net",
    };

    /// <summary>OpenRouter is the OpenRouter provider; an empty baseUrl means its own address.</summary>
    public static IProvider OpenRouter(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        Create("openrouter", null, baseUrl, models, client);

    /// <summary>Ollama is the Ollama provider on this machine, or at baseUrl.</summary>
    public static IProvider Ollama(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        Create("ollama", null, baseUrl, models, client);

    /// <summary>Nvidia is NVIDIA's hosted NIM endpoint.</summary>
    public static IProvider Nvidia(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        Create("nvidia", null, baseUrl, models, client);

    /// <summary>
    /// Bedrock builds the Bedrock provider: Anthropic's Messages format with a
    /// Bearer token (Bedrock API keys). It is not in the registry, and so cannot be
    /// chosen: the address depends on the region, and the path on the model.
    /// </summary>
    public static IProvider Bedrock(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
        new AnthropicCompatDriver(
            "bedrock", string.IsNullOrEmpty(baseUrl) ? BedrockBaseUrl : baseUrl, models ?? [], requiresAuth: true, extraHeaders: null, client);

    /// <summary>
    /// PostAsync is what all drivers do with a request. The key goes into the
    /// Authorization header in every protocol: Anthropic accepts it there as well as
    /// in x-api-key, and so do those who copy its API. Only Google does not: keyHeader
    /// is for its own. Without a key none is sent.
    /// </summary>
    /// <exception cref="ProviderConfigException">The key is missing, or the request cannot be encoded.</exception>
    internal static Task<AssistantMessageEventStream> PostAsync(
        string name, string url, bool requiresAuth, IReadOnlyDictionary<string, string>? headers, HttpClient? client,
        CompletionRequest request, Func<byte[]> encode, IDecoder decoder, CancellationToken cancellationToken,
        string? keyHeader = null)
    {
        var apiKey = request.Config.ApiKey;
        var hasKey = !string.IsNullOrWhiteSpace(apiKey);
        if (requiresAuth && !hasKey)
        {
            throw MissingApiKey(name);
        }
        byte[] body;
        try
        {
            body = encode();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new ProviderConfigException($"{name}: build request body: {e.Message}", e);
        }
        return Transport.StreamRequestAsync(new TransportConfig
        {
            Client = client,
            NewRequest = () =>
            {
                var http = NewPost(url, body);
                if (hasKey && keyHeader is not null)
                {
                    http.Headers.TryAddWithoutValidation(keyHeader, apiKey);
                }
                else if (hasKey)
                {
                    http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                foreach (var (key, value) in headers ?? new Dictionary<string, string>())
                {
                    http.Headers.TryAddWithoutValidation(key, value);
                }
                return http;
            },
            Decoder = decoder,
            OnWait = request.Config.OnWait,
        }, cancellationToken);
    }

    /// <summary>
    /// UserContent is the content of a user message: a string, which everybody
    /// understands, or with images a list of parts. Each protocol names them its way.
    /// </summary>
    internal static JsonNode UserContent(UserMessage message, string textType, Func<ImageContent, JsonObject> encodeImage)
    {
        if (!message.Content.Any(c => c is ImageContent))
        {
            return message.Content.ContentToText();
        }
        var parts = new JsonArray();
        foreach (var content in message.Content)
        {
            if (content is ImageContent image)
            {
                parts.Add(encodeImage(image));
            }
            else if (content is TextContent text && !string.IsNullOrWhiteSpace(text.Text))
            {
                parts.Add(new JsonObject { ["type"] = textType, ["text"] = text.Text });
            }
        }
        return parts;
    }

    internal static string DataUrl(ImageContent image) => $"data:{image.MimeType};base64,{image.Data}";

    /// <summary>
    /// IsFrom says whether a message came from the same model, at the same
    /// provider, over the same protocol. Only then may its reasoning be sent back:
    /// it is encrypted or signed, and anybody else refuses the request.
    /// </summary>
    internal static bool IsFrom(AssistantMessage message, string protocol, string provider, string model) =>
        message.Api == protocol && message.Provider == provider && message.Model == model;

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

    // ArgumentsText is the arguments as the JSON text OpenAI expects (Go:
    // string(tc.Arguments)). Arguments that never parsed are held as a JSON
    // string (ToolArgumentsBuffer); their text is the string itself, not a
    // quoted copy of it.
    internal static string ArgumentsText(JsonElement arguments) => arguments.ValueKind switch
    {
        JsonValueKind.Undefined => "",
        JsonValueKind.String => arguments.GetString()!,
        _ => arguments.GetRawText(),
    };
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

    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken) =>
        Providers.PostAsync(name, baseUrl + "/chat/completions", requiresAuth, extraHeaders, client, request,
            () => EncodeRequest(request, name), new OpenAIDecoder { Provider = name, Model = request.Model }, cancellationToken);

    /// <summary>
    /// EncodeRequest serializes a CompletionRequest into an OpenAI Chat
    /// Completions JSON body with streaming enabled and usage requested.
    /// </summary>
    internal static byte[] EncodeRequest(CompletionRequest request, string provider = "")
    {
        var messages = new JsonArray();
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = systemPrompt });
        }
        foreach (var m in request.Context.Messages)
        {
            if (EncodeMessage(m, provider, request.Model) is { } entry)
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
        switch (request.Config.ThinkingLevel)
        {
            case null:
                break;
            case ThinkingLevel.Off when HasThinkingSwitch(provider):
                body["thinking"] = new JsonObject { ["type"] = "disabled" };
                break;
            case { } level when provider == "openrouter":
                body["reasoning"] = new JsonObject { ["effort"] = level.Effort() };
                break;
            case { } level:
                body["reasoning_effort"] = level.Effort();
                break;
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    // These take the level as everybody does, but "off" in a field of its own.
    private static bool HasThinkingSwitch(string provider) =>
        provider is "deepseek" or "zai" or "zai-coding" or "bigmodel" or "bigmodel-coding" or "moonshotai" or "moonshotai-cn" or "kimi-coding";

    // EncodeMessage maps one message onto the OpenAI wire shape. An assistant
    // message carries content + tool_calls in a single entry; a tool result
    // becomes a role:"tool" entry keyed by tool_call_id.
    private static JsonObject? EncodeMessage(Message m, string provider, string model)
    {
        switch (m)
        {
            case UserMessage user:
                return new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = Providers.UserContent(user, "text", image => new JsonObject
                    {
                        ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = Providers.DataUrl(image) },
                    }),
                };
            case AssistantMessage assistant:
                var entry = new JsonObject { ["role"] = "assistant", ["content"] = assistant.Content.ContentToText() };
                var replay = Providers.IsFrom(assistant, Protocols.OpenAI, provider, model);
                if (replay && assistant.Content.OfType<ThinkingContent>().FirstOrDefault(t => t.ThinkingSignature is { Length: > 0 }) is { } signed)
                {
                    // openrouter/free and openrouter/auto are not models: another one
                    // answers next time. It can use what it can read, but not what is
                    // signed or encrypted for the one before (61.1).
                    var details = JsonNode.Parse(signed.ThinkingSignature!)!;
                    if (!model.StartsWith("openrouter/", StringComparison.Ordinal) || ReasoningDetails.AnyoneCanRead(details))
                    {
                        entry["reasoning_details"] = details;
                    }
                }
                else if (replay && provider != "openrouter"
                    && string.Concat(assistant.Content.OfType<ThinkingContent>().Select(t => t.Thinking)) is { Length: > 0 } reasoning)
                {
                    // Only those who sent it get it back, and some of them (DeepSeek,
                    // Kimi) refuse a tool call that comes without it.
                    entry["reasoning_content"] = reasoning;
                }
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
                            ["arguments"] = Providers.ArgumentsText(call.Arguments),
                        },
                    };
                    if (call.ThoughtSignature is { Length: > 0 } signature && (assistant.Provider ?? provider) == provider)
                    {
                        // Gemini's OpenAI-compatible endpoint rejects the next
                        // request (400) without the signature it sent (24.1).
                        // Nobody else gets it, not even after the user switched
                        // from Gemini to them (61.2).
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
/// AnthropicCompatDriver speaks Anthropic's Messages API: Anthropic itself, and
/// those who offer the same API for their own models.
/// </summary>
internal sealed class AnthropicCompatDriver(
    string name,
    string baseUrl,
    IReadOnlyList<Model> models,
    bool requiresAuth,
    IReadOnlyDictionary<string, string>? extraHeaders,
    HttpClient? client) : IProvider
{
    // Anthropic requires max_tokens, and the model's thinking counts too: 4096, as
    // it was before, can be used up before the answer starts. Every current model
    // accepts this many.
    internal const int DefaultMaxTokens = 32000;

    // For the two highest thinking levels; Anthropic's advice for them.
    internal const int HighMaxTokens = 64000;

    // There is a newer version, but nothing in it concerns this request, and those
    // who copied the API know only this one.
    internal const string Version = "2023-06-01";

    public string Name => name;

    public IReadOnlyList<Model> Models => models;

    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken) =>
        Providers.PostAsync(name, baseUrl + "/messages", requiresAuth,
            new Dictionary<string, string>(extraHeaders ?? new Dictionary<string, string>()) { ["anthropic-version"] = Version }, client, request,
            () => EncodeRequest(request, name), new AnthropicDecoder { Provider = name, Model = request.Model }, cancellationToken);

    /// <summary>
    /// EncodeRequest serializes a CompletionRequest into an Anthropic Messages
    /// JSON body with streaming enabled. The system prompt is a top-level field;
    /// tool results and tool calls follow the Messages content-block shape.
    /// </summary>
    internal static byte[] EncodeRequest(CompletionRequest request, string provider = "")
    {
        var messages = new JsonArray();
        foreach (var m in request.Context.Messages)
        {
            if (EncodeMessage(m, provider, request.Model) is not { } entry)
            {
                continue;
            }
            if (messages.LastOrDefault() is JsonObject last && last["content"] is JsonArray results && (string?)last["role"] == "user"
                && (string?)entry["role"] == "user")
            {
                // The results of calls made together belong in one message. In
                // several, the model learns from the history to call one at a time.
                foreach (var block in Blocks(entry["content"]!))
                {
                    results.Add(block);
                }
                continue;
            }
            messages.Add(entry);
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
        };
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            body["system"] = systemPrompt;
        }
        if (provider is "anthropic" or "openrouter")
        {
            // Each request repeats the conversation so far. Others cache it by
            // themselves; Anthropic only when asked, and else charges all of it
            // again for every tool call.
            body["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }
        var maxTokens = MaxOutputTokensFor(request);
        var level = request.Config.ThinkingLevel;
        body["max_tokens"] = maxTokens > 0 ? maxTokens : level >= ThinkingLevel.XHigh ? HighMaxTokens : DefaultMaxTokens;
        if (level == ThinkingLevel.Off)
        {
            body["thinking"] = new JsonObject { ["type"] = "disabled" };
        }
        else if (level is { } effort)
        {
            // There is no minimal.
            body["output_config"] = new JsonObject { ["effort"] = (effort == ThinkingLevel.Minimal ? ThinkingLevel.Low : effort).Effort() };
        }
        if (EncodeTools(request.Context.Tools) is { } tools)
        {
            body["tools"] = tools;
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    // EncodeMessage maps one message onto the Anthropic Messages wire shape.
    // Assistant tool calls become tool_use blocks; tool results become a user
    // message carrying a tool_result block (Anthropic's convention).
    private static JsonObject? EncodeMessage(Message m, string provider, string model)
    {
        switch (m)
        {
            case UserMessage user:
                return new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = Providers.UserContent(user, "text", image => new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = image.MimeType, ["data"] = image.Data },
                    }),
                };
            case AssistantMessage assistant:
                var blocks = new JsonArray();
                var replay = Providers.IsFrom(assistant, Protocols.Anthropic, provider, model);
                foreach (var c in assistant.Content)
                {
                    switch (c)
                    {
                        // Without its signature a thinking block is refused. The text
                        // may well be empty: the signature holds the reasoning.
                        case ThinkingContent { ThinkingSignature.Length: > 0 } thinking when replay:
                            blocks.Add(thinking.Redacted
                                ? new JsonObject { ["type"] = "redacted_thinking", ["data"] = thinking.ThinkingSignature }
                                : new JsonObject { ["type"] = "thinking", ["thinking"] = thinking.Thinking, ["signature"] = thinking.ThinkingSignature });
                            break;
                        case TextContent text when !string.IsNullOrWhiteSpace(text.Text): // a blank one is refused
                            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                            break;
                        case ToolCallContent call:
                            blocks.Add(new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = ToolId(call.Id),
                                ["name"] = call.Name,
                                ["input"] = InputObject(call.Arguments),
                            });
                            break;
                    }
                }
                return blocks.Count == 0 ? null : new JsonObject { ["role"] = "assistant", ["content"] = blocks };
            case ToolResultMessage result:
                var entry = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = ToolId(result.ToolCallId),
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

    // Blocks takes the content of a message out of it, as a list.
    private static List<JsonNode> Blocks(JsonNode content)
    {
        if (content is not JsonArray array)
        {
            return string.IsNullOrWhiteSpace((string?)content) ? [] : [new JsonObject { ["type"] = "text", ["text"] = (string?)content }];
        }
        var blocks = array.Select(block => block!).ToList();
        array.Clear(); // a node can have only one parent
        return blocks;
    }

    // ToolId replaces what Anthropic does not accept in an id. After /model the
    // history can hold ids such as "functions.bash:0", which Kimi makes.
    private static string ToolId(string id) =>
        string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_'));

    // InputObject is a tool call's arguments as the object the Messages API
    // requires for tool_use.input. Arguments that are not an object — ones that
    // never parsed (held as a JSON string, article 20), or missing — become {}:
    // that call was already rejected before it ran, and its tool result says so.
    internal static JsonObject InputObject(JsonElement arguments) =>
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
