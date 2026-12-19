// This file implements the Anthropic Messages API streaming decoder (US-008).
// It is a stateful IDecoder (see Transport.cs) that translates Anthropic SSE
// event payloads into the provider-agnostic AssistantMessageEvent set,
// accumulating a partial AssistantMessage as deltas arrive.
//
// Anthropic streams a fixed event sequence:
//
//   message_start        → seeds id/model and initial usage (input tokens)
//   content_block_start  → opens a text / thinking / tool_use block at an index
//   content_block_delta  → text_delta / thinking_delta / signature_delta /
//                          input_json_delta append to the open block
//   content_block_stop   → closes the block (tool_use JSON is parsed here)
//   message_delta        → carries the final stop_reason and output-token usage
//   message_stop         → terminal; the accumulated message is emitted as done
//   error                → a runtime error payload → terminal error event
//
// Per the dual failure model the decoder never crashes the stream: malformed
// payloads and Anthropic `error` events are thrown, and the transport turns the
// exception into a terminal StreamErrorEvent.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Agent;

/// <summary>
/// AnthropicStreamException is an Anthropic `error` event received mid-stream
/// (for example overloaded_error). ErrorType keeps the wire type so callers can
/// tell retryable errors apart later.
/// </summary>
public sealed class AnthropicStreamException(string errorType, string message) : Exception(message)
{
    public string ErrorType { get; } = errorType;
}

/// <summary>
/// AnthropicDecoder is the stateful SSE decoder for the Anthropic Messages API.
/// It is not thread-safe: the transport drives it from a single task.
/// </summary>
public sealed class AnthropicDecoder : IDecoder
{
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    // Blocks keyed by Anthropic's content-block index. A SortedDictionary keeps
    // them in index order, which is what Go gets from order + sort.Ints.
    private readonly SortedDictionary<int, Block> _blocks = [];

    private string? _responseId;
    private string? _responseModel;
    private int _inputTokens;
    private int _outputTokens;
    private string? _stopReason; // mapped stop reason (null until message_delta)
    private bool _done;          // message_stop / done already emitted

    /// <summary>Decode turns one Anthropic SSE data payload into zero or more events.</summary>
    public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
    {
        WireEvent ev;
        try
        {
            ev = JsonSerializer.Deserialize<WireEvent>(payload, WireOptions)
                ?? throw new JsonException("null payload");
        }
        catch (JsonException e)
        {
            throw new JsonException("anthropic: parse event: " + e.Message, e);
        }

        switch (ev.Type)
        {
            case "message_start":
                return OnMessageStart(ev);
            case "content_block_start":
                return OnBlockStart(ev);
            case "content_block_delta":
                return OnBlockDelta(ev);
            case "content_block_stop":
                // Nothing to emit; the block is already in the partial. Closing it
                // lets its tool JSON be parsed once (see Block.Arguments).
                if (_blocks.TryGetValue(ev.Index, out var closed))
                {
                    closed.Closed = true;
                }
                return [];
            case "message_delta":
                OnMessageDelta(ev);
                return [];
            case "message_stop":
                return FinishDone();
            case "error":
                var type = ev.Error?.Type is { Length: > 0 } t ? t : "";
                var message = type.Length > 0 ? "anthropic " + type : "anthropic stream error";
                if (ev.Error?.Message is { Length: > 0 } m)
                {
                    message += ": " + m;
                }
                throw new AnthropicStreamException(type, message);
            default:
                // ping and unknown event types are ignored (forward-compatible).
                return [];
        }
    }

    /// <summary>
    /// Finish flushes a terminal done event if the stream ended without an explicit
    /// message_stop, so a partial response is delivered rather than lost.
    /// </summary>
    public IReadOnlyList<AssistantMessageEvent> Finish() => _done ? [] : FinishDone();

    private IReadOnlyList<AssistantMessageEvent> OnMessageStart(WireEvent ev)
    {
        if (ev.Message is { } message)
        {
            _responseId = message.Id;
            _responseModel = message.Model;
            if (message.Usage is { } usage)
            {
                _inputTokens = usage.InputTokens;
                _outputTokens = usage.OutputTokens;
            }
        }
        return [new StreamStartEvent(Partial())];
    }

    private IReadOnlyList<AssistantMessageEvent> OnBlockStart(WireEvent ev)
    {
        if (ev.ContentBlock is not { } cb)
        {
            return [];
        }
        var block = new Block { Kind = cb.Type ?? "" };
        switch (cb.Type)
        {
            case "text":
                block.Text.Append(cb.Text);
                break;
            case "thinking":
                block.Thinking.Append(cb.Thinking);
                break;
            case "redacted_thinking":
                block.Redacted = true;
                break;
            case "tool_use":
                block.ToolId = cb.Id ?? "";
                block.ToolName = cb.Name ?? "";
                break;
        }
        _blocks[ev.Index] = block;

        return cb.Type switch
        {
            "thinking" or "redacted_thinking" => [new StreamThinkingEvent(Partial())],
            "tool_use" => [new StreamToolCallEvent(Partial())],
            _ => [new StreamTextEvent(Partial())],
        };
    }

    private IReadOnlyList<AssistantMessageEvent> OnBlockDelta(WireEvent ev)
    {
        if (ev.Delta is not { } delta)
        {
            return [];
        }
        if (!_blocks.TryGetValue(ev.Index, out var block))
        {
            // A delta for an unseen index: open a bare block so we don't drop data.
            block = new Block();
            _blocks[ev.Index] = block;
        }
        switch (delta.Type)
        {
            case "text_delta":
                block.Text.Append(delta.Text);
                return [new StreamTextEvent(Partial())];
            case "thinking_delta":
                block.Thinking.Append(delta.Thinking);
                return [new StreamThinkingEvent(Partial())];
            case "signature_delta":
                // The signature belongs to the thinking block it rides on.
                block.ThinkingSignature += delta.Signature;
                return [new StreamThinkingEvent(Partial())];
            case "input_json_delta":
                block.AppendToolJson(delta.PartialJson);
                return [new StreamToolCallEvent(Partial())];
            default:
                return [];
        }
    }

    private void OnMessageDelta(WireEvent ev)
    {
        if (ev.Delta?.StopReason is { Length: > 0 } reason)
        {
            _stopReason = MapStopReason(reason);
        }
        if (ev.Usage is { } usage)
        {
            // message_delta reports cumulative output tokens (and sometimes input).
            if (usage.OutputTokens != 0)
            {
                _outputTokens = usage.OutputTokens;
            }
            if (usage.InputTokens != 0)
            {
                _inputTokens = usage.InputTokens;
            }
        }
        // No event kind for usage/stop-reason accumulation; the values surface in
        // the terminal done message.
    }

    // FinishDone builds the terminal assistant message and marks the decoder done.
    private IReadOnlyList<AssistantMessageEvent> FinishDone()
    {
        if (_done)
        {
            return [];
        }
        _done = true;
        // Blocks still open (a stream cut short) are final now too.
        foreach (var block in _blocks.Values)
        {
            block.Closed = true;
        }
        var message = Partial();
        if (message.StopReason is null)
        {
            message = message with { StopReason = StopReasons.EndTurn };
        }
        return [new StreamDoneEvent(message)];
    }

    // Partial materializes the accumulated state into a fresh AssistantMessage
    // snapshot, content in block-index order.
    private AssistantMessage Partial()
    {
        var content = new List<Content>(_blocks.Count);
        foreach (var block in _blocks.Values)
        {
            content.Add(block.Kind switch
            {
                "thinking" or "redacted_thinking" => new ThinkingContent(block.Thinking.ToString())
                {
                    ThinkingSignature = block.ThinkingSignature.Length > 0 ? block.ThinkingSignature : null,
                    Redacted = block.Redacted,
                },
                "tool_use" => new ToolCallContent(block.ToolId, block.ToolName, block.Arguments()),
                _ => new TextContent(block.Text.ToString()),
            });
        }
        return new AssistantMessage(content)
        {
            Api = "anthropic",
            Provider = "anthropic",
            StopReason = _stopReason,
            ResponseId = _responseId,
            ResponseModel = _responseModel,
            Usage = _inputTokens != 0 || _outputTokens != 0 ? new Usage(_inputTokens, _outputTokens) : null,
        };
    }

    /// <summary>MapStopReason maps an Anthropic stop_reason; unknown values are a natural end_turn.</summary>
    internal static string MapStopReason(string reason) => reason switch
    {
        "max_tokens" => StopReasons.Length,
        "tool_use" => StopReasons.ToolUse,
        _ => StopReasons.EndTurn, // end_turn, stop_sequence, and anything new
    };

    // Block accumulates one content block's streaming state.
    private sealed class Block
    {
        private readonly StringBuilder _toolJson = new();
        private JsonElement? _parsedArguments;

        public string Kind { get; init; } = ""; // text | thinking | redacted_thinking | tool_use
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public string ThinkingSignature { get; set; } = "";
        public bool Redacted { get; set; }
        public string ToolId { get; set; } = "";
        public string ToolName { get; set; } = "";
        public bool Closed { get; set; }

        public void AppendToolJson(string? fragment)
        {
            _toolJson.Append(fragment);
            _parsedArguments = null;
        }

        /// <summary>
        /// Arguments returns the tool input as a JsonElement. Go keeps the raw,
        /// possibly incomplete JSON in a json.RawMessage; a JsonElement can only
        /// hold valid JSON. So:
        ///   - empty input → {} (as in Go);
        ///   - an open block → the raw text as a JSON string, cheap and visible to
        ///     a UI, without parsing every fragment;
        ///   - a closed block → parsed once and cached. Input that still does not
        ///     parse stays a JSON string: the tool's object schema then rejects it
        ///     and the tool is not run, like invalid raw JSON in Go.
        /// </summary>
        public JsonElement Arguments()
        {
            var raw = _toolJson.ToString().Trim();
            if (raw.Length == 0)
            {
                return EmptyObject;
            }
            if (!Closed)
            {
                return JsonSerializer.SerializeToElement(raw);
            }
            if (_parsedArguments is { } cached)
            {
                return cached;
            }
            try
            {
                using var doc = JsonDocument.Parse(raw);
                _parsedArguments = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                _parsedArguments = JsonSerializer.SerializeToElement(raw);
            }
            return _parsedArguments.Value;
        }
    }

    // Wire types: the discriminated envelope shared by every Anthropic SSE data
    // payload; fields are populated selectively by event type.
    private sealed record WireEvent(
        string? Type, int Index, WireMessage? Message, WireContentBlock? ContentBlock,
        WireDelta? Delta, WireUsage? Usage, WireError? Error);

    private sealed record WireMessage(string? Id, string? Model, WireUsage? Usage);

    private sealed record WireContentBlock(string? Type, string? Text, string? Thinking, string? Id, string? Name);

    private sealed record WireDelta(string? Type, string? Text, string? Thinking, string? Signature, string? PartialJson, string? StopReason);

    private sealed record WireUsage(int InputTokens, int OutputTokens);

    private sealed record WireError(string? Type, string? Message);
}
