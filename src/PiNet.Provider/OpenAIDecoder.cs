// This file implements the OpenAI-compatible streaming decoder (US-009): a
// stateful IDecoder (see Transport.cs) for the OpenAI Chat Completions SSE
// stream, which is also the wire format spoken by most third-party gateways
// (OpenRouter, Groq, together, local servers, …). Choosing the base URL is a
// transport concern (NewRequest builds the HttpRequestMessage), so this decoder
// knows nothing about URLs and serves every OpenAI-compatible provider.
//
// OpenAI streams a sequence of chat.completion.chunk objects:
//
//   {"choices":[{"delta":{"role":"assistant"}}]}                 → first chunk
//   {"choices":[{"delta":{"content":"Hel"}}]}                    → text delta
//   {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1",
//       "function":{"name":"f","arguments":"{\"a\":"}}}]}]}       → tool-call delta
//   {"choices":[{"finish_reason":"tool_calls"}]}                 → stop reason
//   {"usage":{"prompt_tokens":10,"completion_tokens":5}}         → final usage
//   [DONE]                                                        → dropped by the transport
//
// Malformed payloads and inline error objects are thrown; the transport turns
// the exception into a terminal StreamErrorEvent.

using System.Text;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>
/// OpenAIDecoder is the stateful SSE decoder for the OpenAI Chat Completions API
/// and compatible gateways. It is not thread-safe: the transport drives it from
/// a single task.
/// </summary>
public sealed class OpenAIDecoder : IDecoder
{
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly ReasoningDetails _details = new(); // OpenRouter

    // Tool calls keyed by their delta index (see InferIndex for a missing one),
    // enumerated in index order.
    private readonly SortedDictionary<int, ToolCall> _toolCalls = [];

    private string? _responseId;
    private string? _responseModel;
    private int _inputTokens;
    private int _outputTokens;
    private string? _finishReason; // raw finish_reason (null until it arrives)
    private bool _done;

    /// <summary>Who was asked, recorded in the message: reasoning goes back only to the one it came from.</summary>
    public string Provider { get; init; } = "openai";

    public string? Model { get; init; }

    /// <summary>Decode turns one OpenAI SSE data payload into zero or more events.</summary>
    public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
    {
        WireChunk chunk;
        try
        {
            chunk = JsonSerializer.Deserialize<WireChunk>(payload, WireOptions)
                ?? throw new JsonException("null payload");
        }
        catch (JsonException e)
        {
            throw new JsonException("openai: parse chunk: " + e.Message, e);
        }
        if (chunk.Error is { } error)
        {
            // Some gateways report an error inline, inside a 200 stream.
            throw ProviderStreamException.Build("openai", error.Type, error.Message);
        }

        if (chunk.Id is { Length: > 0 } id)
        {
            _responseId = id;
        }
        if (chunk.Model is { Length: > 0 } model)
        {
            _responseModel = model;
        }
        if (chunk.Usage is { } usage)
        {
            _inputTokens = usage.PromptTokens;
            _outputTokens = usage.CompletionTokens;
        }

        var events = new List<AssistantMessageEvent>();
        foreach (var choice in chunk.Choices ?? [])
        {
            // Not part of OpenAI's format: DeepSeek, Kimi, GLM and others send it.
            if (choice.Delta?.ReasoningContent is { Length: > 0 } reasoning)
            {
                _reasoning.Append(reasoning);
                events.Add(new StreamThinkingEvent(Partial()));
            }
            if (choice.Delta?.Content is { Length: > 0 } content)
            {
                _text.Append(content);
                events.Add(new StreamTextEvent(Partial()));
            }
            if (choice.Delta?.ReasoningDetails is { } details)
            {
                // The same in two forms: "reasoning" for people, the details to send
                // back. Others (Groq, Ollama) send only "reasoning"; that is left
                // out, as before: not all of them take it back.
                _details.Add(details);
                if (choice.Delta is { ReasoningContent: null or "", Reasoning: { Length: > 0 } words })
                {
                    _reasoning.Append(words);
                    events.Add(new StreamThinkingEvent(Partial()));
                }
            }
            foreach (var delta in choice.Delta?.ToolCalls ?? [])
            {
                ApplyToolDelta(delta);
                events.Add(new StreamToolCallEvent(Partial()));
            }
            if (choice.FinishReason is { Length: > 0 } reason)
            {
                _finishReason = reason;
            }
        }
        return events;
    }

    /// <summary>
    /// Finish emits the terminal done event. OpenAI has no terminal payload the
    /// decoder sees ([DONE] is dropped by the transport), so the end of the
    /// stream is the only place the response completes.
    /// </summary>
    public IReadOnlyList<AssistantMessageEvent> Finish()
    {
        if (_done)
        {
            return [];
        }
        _done = true;
        // OpenAI never says that one tool call's arguments are complete; at the
        // end of the stream they all are, so parse them now.
        foreach (var call in _toolCalls.Values)
        {
            call.Arguments.Closed = true;
        }
        var message = Partial();
        if (message.StopReason is null)
        {
            message = message with { StopReason = StopReasons.EndTurn };
        }
        return [new StreamDoneEvent(message)];
    }

    // ApplyToolDelta merges one tool-call fragment: id and name usually arrive
    // in the first fragment, arguments in every one.
    private void ApplyToolDelta(WireToolDelta delta)
    {
        var index = delta.Index ?? InferIndex(delta);
        if (!_toolCalls.TryGetValue(index, out var call))
        {
            call = new ToolCall();
            _toolCalls[index] = call;
        }
        if (delta.Id is { Length: > 0 } id)
        {
            call.Id = id;
        }
        if (delta.Function?.Name is { Length: > 0 } name)
        {
            call.Name = name;
        }
        // Gemini's OpenAI-compatible endpoint (24.1): the thought signature that
        // must come back on the next request.
        if (delta.ExtraContent?.Google?.ThoughtSignature is { Length: > 0 } signature)
        {
            call.ThoughtSignature = signature;
        }
        call.Arguments.Append(delta.Function?.Arguments);
    }

    // InferIndex decides which call a fragment without an index belongs to.
    // OpenAI always sends one, but Gemini's compatible endpoint does not, and
    // reading it as 0 glues parallel calls into one (29.1). The id tells the
    // calls apart, or the name when there is no id; a fragment that brings
    // neither, or repeats the last call's id, continues the last call.
    private int InferIndex(WireToolDelta delta)
    {
        if (_toolCalls.Count == 0)
        {
            return 0;
        }
        var (lastIndex, last) = _toolCalls.Last();
        var startsNewCall = delta.Id is { Length: > 0 } id
            ? id != last.Id
            : delta.Function?.Name is { Length: > 0 };
        return startsNewCall ? lastIndex + 1 : lastIndex;
    }

    // Partial materializes the accumulated state: the reasoning and the text (if
    // any), then the tool calls in index order.
    private AssistantMessage Partial()
    {
        var content = new List<Content>(_toolCalls.Count + 2);
        // The details only once they are complete: they are of no use before.
        var details = _done && !_details.IsEmpty ? _details.ToJson() : null;
        if (_reasoning.Length > 0 || details is not null)
        {
            content.Add(new ThinkingContent(_reasoning.ToString()) { ThinkingSignature = details });
        }
        if (_text.Length > 0)
        {
            content.Add(new TextContent(_text.ToString()));
        }
        foreach (var call in _toolCalls.Values)
        {
            content.Add(new ToolCallContent(call.Id, call.Name, call.Arguments.ToElement()) { ThoughtSignature = call.ThoughtSignature });
        }
        return new AssistantMessage(content)
        {
            Api = Protocols.OpenAI,
            Provider = Provider,
            Model = Model,
            StopReason = _finishReason is null ? null : MapFinishReason(_finishReason, _toolCalls.Count > 0),
            ResponseId = _responseId,
            ResponseModel = _responseModel,
            Usage = _inputTokens != 0 || _outputTokens != 0 ? new Usage(_inputTokens, _outputTokens) : null,
        };
    }

    /// <summary>
    /// MapFinishReason maps an OpenAI finish_reason; unknown values are a
    /// natural end_turn. "stop" next to tool calls is tool_use: Gemini's
    /// OpenAI-compatible endpoint reports it that way (24.1).
    /// </summary>
    internal static string MapFinishReason(string reason, bool hasToolCalls = false) => reason switch
    {
        "length" => StopReasons.Length,
        "tool_calls" or "function_call" => StopReasons.ToolUse,
        "stop" when hasToolCalls => StopReasons.ToolUse,
        _ => StopReasons.EndTurn, // stop, content_filter, and anything new
    };

    private sealed class ToolCall
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public ToolArgumentsBuffer Arguments { get; } = new();
        public string? ThoughtSignature { get; set; }
    }

    // Wire types: the streamed chat.completion.chunk envelope. Everything is
    // nullable: real chunks send "content": null and "finish_reason": null.
    private sealed record WireChunk(string? Id, string? Model, List<WireChoice>? Choices, WireUsage? Usage, WireError? Error);

    private sealed record WireChoice(WireDelta? Delta, string? FinishReason);

    private sealed record WireDelta(
        string? Content, string? ReasoningContent, string? Reasoning, JsonElement? ReasoningDetails, List<WireToolDelta>? ToolCalls);

    private sealed record WireToolDelta(int? Index, string? Id, string? Type, WireFunction? Function, WireExtraContent? ExtraContent);

    // extra_content.google: Gemini's vendor extension on a tool call.
    private sealed record WireExtraContent(WireGoogle? Google);

    private sealed record WireGoogle(string? ThoughtSignature);

    private sealed record WireFunction(string? Name, string? Arguments);

    private sealed record WireUsage(int PromptTokens, int CompletionTokens);

    private sealed record WireError(string? Message, string? Type);
}
