// This file speaks OpenAI's Responses API (Go: internal/provider/responses.go,
// which uses OpenAI's SDK; here it is the same transport and IDecoder as for the
// other two protocols).
//
// Two things differ from Chat Completions:
//
//   - The conversation is a flat list of items, not of messages: a message, a
//     function_call, a function_call_output and a reasoning are items of their own.
//   - The model's reasoning comes back as an encrypted item. Sent again with the
//     next request, the model goes on thinking where it was, instead of starting
//     over after every tool call. pigo drops it.
//
// The server could also keep the conversation (store: true). pinet always says
// store: false: the history is in the session file, and nowhere else.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PiNet.Provider;

/// <summary>ResponsesDriver POSTs to {baseUrl}/responses and decodes with <see cref="ResponsesDecoder"/>.</summary>
internal sealed class ResponsesDriver(
    string name, string baseUrl, IReadOnlyList<Model> models, bool requiresAuth,
    IReadOnlyDictionary<string, string>? extraHeaders, HttpClient? client) : IProvider
{
    public string Name => name;

    public IReadOnlyList<Model> Models => models;

    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken) =>
        Providers.PostAsync(name, baseUrl + "/responses", requiresAuth, extraHeaders, client, request,
            () => EncodeRequest(request, name), new ResponsesDecoder { Provider = name, Model = request.Model }, cancellationToken);

    internal static byte[] EncodeRequest(CompletionRequest request, string provider)
    {
        var input = new JsonArray();
        foreach (var message in request.Context.Messages)
        {
            AddItems(input, message, provider, request.Model);
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["input"] = input,
            ["stream"] = true,
            ["store"] = false,
        };
        if (provider == "xai")
        {
            // The others send it without being asked, and some reject the field.
            body["include"] = new JsonArray("reasoning.encrypted_content");
        }
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            body["instructions"] = systemPrompt;
        }
        if (request.Config.ThinkingLevel is { } level)
        {
            body["reasoning"] = new JsonObject { ["effort"] = level.Effort() };
        }
        if (AnthropicCompatDriver.MaxOutputTokensFor(request) is > 0 and var limit)
        {
            body["max_output_tokens"] = limit;
        }
        if (request.Context.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([.. request.Context.Tools.Select(tool => new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = Providers.SchemaNode(tool),
                // Left out, the server rewrites the schema into its strict form,
                // in which every optional parameter is required.
                ["strict"] = false,
            })]);
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    private static void AddItems(JsonArray input, Message message, string provider, string model)
    {
        switch (message)
        {
            case UserMessage user:
                input.Add(new JsonObject { ["role"] = "user", ["content"] = Providers.UserContent(user, "input_text",
                    image => new JsonObject { ["type"] = "input_image", ["image_url"] = Providers.DataUrl(image) }) });
                break;
            case AssistantMessage assistant:
                var replay = Providers.IsFrom(assistant, Protocols.OpenAIResponses, provider, model);
                foreach (var content in assistant.Content)
                {
                    switch (content)
                    {
                        case ThinkingContent { ThinkingSignature.Length: > 0 } thinking when replay:
                            input.Add(JsonNode.Parse(thinking.ThinkingSignature));
                            break;
                        case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                            var item = new JsonObject { ["role"] = "assistant", ["content"] = text.Text };
                            if (replay && text.TextSignature is { } phase)
                            {
                                item["phase"] = phase;
                            }
                            input.Add(item);
                            break;
                        case ToolCallContent call:
                            input.Add(new JsonObject
                            {
                                ["type"] = "function_call",
                                ["call_id"] = call.Id,
                                ["name"] = call.Name,
                                ["arguments"] = Providers.ArgumentsText(call.Arguments),
                            });
                            break;
                    }
                }
                break;
            case ToolResultMessage result:
                input.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = result.ToolCallId,
                    ["output"] = result.Content.ContentToText(),
                });
                break;
        }
    }
}

/// <summary>
/// ResponsesDecoder is the stateful SSE decoder of the Responses API. Every event
/// names the output item it belongs to by its index. The deltas are for showing
/// progress; output_item.done has the whole item, and what it says counts.
/// </summary>
public sealed class ResponsesDecoder : IDecoder
{
    private static readonly JsonSerializerOptions WireOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly SortedDictionary<int, Item> _items = [];
    private string? _responseId;
    private string? _responseModel;
    private Usage? _usage;
    private bool _started;
    private bool _done;

    /// <summary>Who was asked, recorded in the message: reasoning goes back only to the one it came from.</summary>
    public string Provider { get; init; } = "openai";

    public string? Model { get; init; }

    public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
    {
        WireEvent ev;
        try
        {
            ev = JsonSerializer.Deserialize<WireEvent>(payload, WireOptions) ?? throw new JsonException("null payload");
        }
        catch (JsonException e)
        {
            throw new JsonException("openai-responses: parse event: " + e.Message, e);
        }
        if (_done)
        {
            return [];
        }
        switch (ev.Type)
        {
            case "response.created" or "response.in_progress":
                _responseId = ev.Response?.Id;
                _responseModel = ev.Response?.Model;
                if (_started)
                {
                    return [];
                }
                _started = true;
                return [new StreamStartEvent(Partial())];

            case "response.output_item.added":
                return ev.Item is null ? [] : Changed(Update(ItemAt(ev.OutputIndex), ev.Item.Value, whole: false));
            case "response.output_item.done":
                return ev.Item is null ? [] : Changed(Update(ItemAt(ev.OutputIndex), ev.Item.Value, whole: true));

            case "response.output_text.delta" or "response.refusal.delta":
                return Changed(ItemAt(ev.OutputIndex, "message"), item => item.Text.Append(ev.Delta));
            case "response.reasoning_summary_text.delta" or "response.reasoning_text.delta":
                return Changed(ItemAt(ev.OutputIndex, "reasoning"), item => item.Text.Append(ev.Delta));
            case "response.reasoning_summary_part.added" when ItemAt(ev.OutputIndex, "reasoning") is { Text.Length: > 0 } item:
                item.Text.Append("\n\n");
                return [];
            case "response.function_call_arguments.delta":
                return Changed(ItemAt(ev.OutputIndex, "function_call"), item => item.Arguments.Append(ev.Delta));

            case "response.completed":
                return Complete(ev.Response, null);
            case "response.incomplete":
                return ev.Response?.IncompleteDetails?.Reason is null or "max_output_tokens"
                    ? Complete(ev.Response, StopReasons.Length)
                    : throw ProviderStreamException.Build(Provider, "incomplete", ev.Response.IncompleteDetails.Reason);
            case "response.failed":
                throw ProviderStreamException.Build(Provider, ev.Response?.Error?.Code, ev.Response?.Error?.Message);
            case "error":
                throw ProviderStreamException.Build(Provider, ev.Error?.Code ?? ev.Code, ev.Error?.Message ?? ev.Message);
            default:
                return []; // the many events that repeat what others say, and new ones
        }
    }

    /// <summary>
    /// Finish is an error when the answer has not ended: this protocol always says
    /// so, and what came until then may be half a tool call.
    /// </summary>
    public IReadOnlyList<AssistantMessageEvent> Finish() =>
        _done ? [] : throw new ProviderStreamException(Provider, "", "the answer was cut off: the stream ended without response.completed");

    private Item ItemAt(int index, string type = "")
    {
        if (!_items.TryGetValue(index, out var item))
        {
            _items[index] = item = new Item { Type = type };
        }
        return item;
    }

    private static Item Update(Item item, JsonElement wire, bool whole)
    {
        string? Text(string name) => wire.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        item.Type = Text("type") ?? item.Type;
        item.CallId = Text("call_id") ?? item.CallId;
        item.Name = Text("name") ?? item.Name;
        item.Phase = Text("phase") ?? item.Phase;
        if (!whole)
        {
            return item;
        }
        switch (item.Type)
        {
            case "function_call":
                if (Text("arguments") is { Length: > 0 } arguments)
                {
                    item.Arguments = new ToolArgumentsBuffer();
                    item.Arguments.Append(arguments);
                }
                item.Arguments.Closed = true;
                break;
            case "message" when Parts(wire, "content") is { Length: > 0 } text:
                item.Text.Clear().Append(text);
                break;
            case "reasoning":
                if (item.Text.Length == 0)
                {
                    item.Text.Append(Parts(wire, "summary"));
                }
                // Without its content a reasoning is only an id, and with store:
                // false the server does not know that id.
                if (Text("encrypted_content") is { Length: > 0 } || Parts(wire, "content").Length > 0)
                {
                    var node = JsonObject.Create(wire)!;
                    foreach (var name in node.Where(p => p.Value is null || p.Key == "status").Select(p => p.Key).ToList())
                    {
                        node.Remove(name); // the server sends these and does not accept them
                    }
                    item.Signature = node.ToJsonString();
                }
                break;
        }
        return item;
    }

    // Parts joins the texts of a list such as [{"type":"output_text","text":"..."}].
    private static string Parts(JsonElement wire, string name) =>
        wire.TryGetProperty(name, out var parts) && parts.ValueKind == JsonValueKind.Array
            ? string.Concat(parts.EnumerateArray().Select(part =>
                part.TryGetProperty("text", out var text) || part.TryGetProperty("refusal", out text) ? text.GetString() : ""))
            : "";

    private IReadOnlyList<AssistantMessageEvent> Changed(Item item, Action<Item>? change = null)
    {
        change?.Invoke(item);
        return item.Type switch
        {
            "message" => [new StreamTextEvent(Partial())],
            "reasoning" => [new StreamThinkingEvent(Partial())],
            "function_call" => [new StreamToolCallEvent(Partial())],
            _ => [],
        };
    }

    private IReadOnlyList<AssistantMessageEvent> Complete(WireResponse? response, string? stopReason)
    {
        _done = true;
        if (response?.Usage is { } usage)
        {
            _usage = new Usage(usage.InputTokens, usage.OutputTokens);
        }
        foreach (var item in _items.Values)
        {
            item.Arguments.Closed = true;
        }
        stopReason ??= _items.Values.Any(i => i.Type == "function_call") ? StopReasons.ToolUse : StopReasons.EndTurn;
        return [new StreamDoneEvent(Partial() with { StopReason = stopReason })];
    }

    private AssistantMessage Partial()
    {
        var content = new List<Content>(_items.Count);
        foreach (var item in _items.Values)
        {
            switch (item.Type)
            {
                case "message":
                    content.Add(new TextContent(item.Text.ToString()) { TextSignature = item.Phase });
                    break;
                case "reasoning":
                    content.Add(new ThinkingContent(item.Text.ToString()) { ThinkingSignature = item.Signature });
                    break;
                case "function_call":
                    content.Add(new ToolCallContent(item.CallId, item.Name, item.Arguments.ToElement()));
                    break;
            }
        }
        return new AssistantMessage(content)
        {
            Api = Protocols.OpenAIResponses,
            Provider = Provider,
            Model = Model,
            ResponseId = _responseId,
            ResponseModel = _responseModel,
            Usage = _usage,
        };
    }

    private sealed class Item
    {
        public string Type { get; set; } = ""; // message | reasoning | function_call, or one pinet does not know
        public StringBuilder Text { get; } = new();
        public string CallId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Phase { get; set; }
        public string? Signature { get; set; } // the whole reasoning item, as JSON
        public ToolArgumentsBuffer Arguments { get; set; } = new();
    }

    private sealed record WireEvent(
        string? Type, int OutputIndex, [property: JsonConverter(typeof(TextOnly))] string? Delta, JsonElement? Item,
        WireResponse? Response, WireError? Error, string? Code, string? Message);

    private sealed record WireResponse(string? Id, string? Model, WireUsage? Usage, WireError? Error, WireReason? IncompleteDetails);

    private sealed record WireReason(string? Reason);

    private sealed record WireUsage(int InputTokens, int OutputTokens);

    private sealed record WireError([property: JsonConverter(typeof(TextOnly))] string? Code, string? Message);

    // Some gateways give a number as the code; a delta of an event we skip can be an object.
    private sealed class TextOnly : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            return value.RootElement.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => value.RootElement.GetString(),
                _ => value.RootElement.GetRawText(),
            };
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }
}
