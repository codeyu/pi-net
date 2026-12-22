// This file implements the Gemini streaming decoder (US-010): a stateful
// IDecoder (see Transport.cs) for the Google Gemini streamGenerateContent SSE
// stream (alt=sse). Like the other provider decoders it knows nothing about
// URLs — choosing the endpoint is a transport concern.
//
// Gemini streams a sequence of GenerateContentResponse snapshots, each carrying
// incremental candidate parts:
//
//   {"candidates":[{"content":{"parts":[{"text":"Hel"}],"role":"model"}}]}   → text delta
//   {"candidates":[{"content":{"parts":[{"functionCall":{"name":"f",
//       "args":{"a":1}}}]}}]}                                                → function call
//   {"candidates":[{"content":{"parts":[{"thought":true,
//       "text":"reasoning"}]}}]}                                             → thinking delta
//   {"candidates":[{"finishReason":"STOP"}]}                                → stop reason
//   {"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":5}}      → usage
//
// Unlike OpenAI, Gemini function calls arrive as one complete part (args is a
// full JSON object, not an accumulated string). pigo assumed they carry no
// call id and always synthesizes call_N; current models do send one, and it is
// used when present (pi-net 24.1). Gemini reports STOP even when a functionCall
// is present, so the presence of any function call maps the stop reason to
// tool_use.
//
// Parts may carry an opaque thoughtSignature (Gemini 3+ thinking models). It
// must be sent back on the same part, or the next request fails with 400 for
// function calls, so it is kept: on the ToolCallContent for a functionCall
// part (only the first of parallel calls has one), and as the TextContent's
// TextSignature for text, where streaming may deliver it in an empty-text part.
// pigo drops it; keeping it is pi-net 21.2.
//
// This is Google's generateContent API, now called legacy but still fully
// supported. The newer Interactions API has its own decoder (pi-net 21.1).

using System.Text;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>
/// GeminiDecoder is the stateful SSE decoder for the Gemini
/// streamGenerateContent API. It is not thread-safe: the transport drives it
/// from a single task.
/// </summary>
public sealed class GeminiDecoder : IDecoder
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly StringBuilder _text = new();
    private readonly StringBuilder _thinking = new();
    private string? _textSignature; // thoughtSignature of the latest text part
    private readonly List<ToolCallContent> _calls = [];

    private string? _responseId;
    private string? _responseModel;
    private int _inputTokens;
    private int _outputTokens;
    private string? _stopReason; // mapped stop reason (null until finishReason)
    private bool _hasToolCall;
    private bool _done;

    /// <summary>Decode turns one Gemini SSE data payload into zero or more events.</summary>
    public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
    {
        WireResponse response;
        try
        {
            // Gemini's JSON is camelCase, which is what JsonSerializerOptions.Web expects.
            response = JsonSerializer.Deserialize<WireResponse>(payload, JsonSerializerOptions.Web)
                ?? throw new JsonException("null payload");
        }
        catch (JsonException e)
        {
            throw new JsonException("gemini: parse response: " + e.Message, e);
        }
        if (response.Error is { } error)
        {
            // Gemini's error type is its status (RESOURCE_EXHAUSTED, ...).
            throw ProviderStreamException.Build("gemini", error.Status, error.Message);
        }

        if (response.ResponseId is { Length: > 0 } id)
        {
            _responseId = id;
        }
        if (response.ModelVersion is { Length: > 0 } model)
        {
            _responseModel = model;
        }
        if (response.UsageMetadata is { } usage)
        {
            _inputTokens = usage.PromptTokenCount;
            _outputTokens = usage.CandidatesTokenCount;
        }

        var events = new List<AssistantMessageEvent>();
        foreach (var candidate in response.Candidates ?? [])
        {
            foreach (var part in candidate.Content?.Parts ?? [])
            {
                if (part.FunctionCall is { } call)
                {
                    // The whole call arrives in one part; args is already an object.
                    var args = call.Args.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? EmptyObject : call.Args;
                    // Gemini 3+ rejects the next request (400) unless the
                    // thoughtSignature comes back on this exact call.
                    // Current models send an id; pigo assumed none ever comes
                    // and always synthesizes one (24.1: the real one wins).
                    var callId = call.Id is { Length: > 0 } realId ? realId : "call_" + _calls.Count;
                    _calls.Add(new ToolCallContent(callId, call.Name ?? "", args)
                    {
                        ThoughtSignature = NonEmpty(part.ThoughtSignature),
                    });
                    _hasToolCall = true;
                    events.Add(new StreamToolCallEvent(Partial()));
                }
                else if (part.Thought)
                {
                    _thinking.Append(part.Text);
                    events.Add(new StreamThinkingEvent(Partial()));
                }
                else if (part.Text is { Length: > 0 } || NonEmpty(part.ThoughtSignature) is not null)
                {
                    // A text answer's signature sits on its final part, and when
                    // streaming it may come in a part whose text is empty.
                    _text.Append(part.Text);
                    _textSignature = NonEmpty(part.ThoughtSignature) ?? _textSignature;
                    events.Add(new StreamTextEvent(Partial()));
                }
            }
            if (candidate.FinishReason is { Length: > 0 } reason)
            {
                _stopReason = MapFinishReason(reason, _hasToolCall);
            }
        }
        return events;
    }

    /// <summary>
    /// Finish emits the terminal done event; Gemini has no terminal payload, so
    /// the end of the stream completes the response.
    /// </summary>
    public IReadOnlyList<AssistantMessageEvent> Finish()
    {
        if (_done)
        {
            return [];
        }
        _done = true;
        var message = Partial();
        if (message.StopReason is null)
        {
            message = message with { StopReason = _hasToolCall ? StopReasons.ToolUse : StopReasons.EndTurn };
        }
        return [new StreamDoneEvent(message)];
    }

    // Partial materializes the accumulated state: thinking first (if any), then
    // text, then the function calls in arrival order.
    private AssistantMessage Partial()
    {
        var content = new List<Content>(_calls.Count + 2);
        if (_thinking.Length > 0)
        {
            content.Add(new ThinkingContent(_thinking.ToString()));
        }
        if (_text.Length > 0 || _textSignature is not null)
        {
            content.Add(new TextContent(_text.ToString()) { TextSignature = _textSignature });
        }
        content.AddRange(_calls);
        return new AssistantMessage(content)
        {
            Api = "gemini",
            Provider = "google",
            StopReason = _stopReason,
            ResponseId = _responseId,
            ResponseModel = _responseModel,
            Usage = _inputTokens != 0 || _outputTokens != 0 ? new Usage(_inputTokens, _outputTokens) : null,
        };
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// MapFinishReason maps a Gemini finishReason. Gemini reports STOP even next
    /// to a functionCall, so a tool call wins and maps to tool_use. Unknown
    /// reasons are a natural end_turn.
    /// </summary>
    internal static string MapFinishReason(string reason, bool hasToolCall) =>
        hasToolCall ? StopReasons.ToolUse
        : reason == "MAX_TOKENS" ? StopReasons.Length
        : StopReasons.EndTurn; // STOP, SAFETY, RECITATION, and anything new

    // Wire types: the streamed GenerateContentResponse envelope (camelCase).
    private sealed record WireResponse(
        string? ResponseId, string? ModelVersion, List<WireCandidate>? Candidates, WireUsage? UsageMetadata, WireError? Error);

    private sealed record WireCandidate(WireContent? Content, string? FinishReason);

    private sealed record WireContent(List<WirePart>? Parts, string? Role);

    // One part: text, thinking text (thought=true), or a functionCall, plus
    // the opaque thoughtSignature that must be sent back on the same part.
    private sealed record WirePart(string? Text, bool Thought, WireFunctionCall? FunctionCall, string? ThoughtSignature);

    // Args deserializes to a standalone JsonElement (the serializer clones it).
    private sealed record WireFunctionCall(string? Name, JsonElement Args, string? Id);

    private sealed record WireUsage(int PromptTokenCount, int CandidatesTokenCount);

    private sealed record WireError(int Code, string? Status, string? Message);
}
