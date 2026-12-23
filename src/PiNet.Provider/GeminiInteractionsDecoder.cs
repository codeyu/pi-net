// This file implements a streaming decoder for Google's Gemini Interactions API
// (POST /v1beta/interactions with "stream": true), the interface Google
// recommends for new projects since 2026. pigo implements only the older
// streamGenerateContent API (GeminiDecoder); this decoder is pi-net 21.1.
//
// Source: the Interactions OpenAPI spec
// (https://aistudio.google.com/api-reference/interactions.openapi.json,
// info.version v1beta). The stream is a sequence of events discriminated by
// event_type, structured much like Anthropic's:
//
//   interaction.created        → id / model of the interaction
//   step.start  {index, step}  → opens a step: model_output (text), thought,
//                                function_call {id, name, arguments}
//   step.delta  {index, delta} → text / thought_summary / thought_signature /
//                                arguments_delta (when argument streaming is on)
//   step.stop   {index, usage} → closes the step; usage is cumulative
//   interaction.status_update  → status, usage
//   interaction.completed      → the final status (completed, requires_action,
//                                incomplete, failed, cancelled, ...) and usage
//   error {error:{code,message}}
//
// The spec lists 25 delta variants and many step types (search, code
// execution, MCP, ...). Only the ones that map to text, thinking and function
// calls are decoded; the rest are skipped. Fields are read by event and delta
// type from a JsonDocument instead of one typed envelope: the same field name
// (arguments, content) has different shapes in different variants, and a
// variant this decoder does not use must never fail the whole stream.

using System.Text;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>
/// GeminiInteractionsDecoder is the stateful SSE decoder for the Gemini
/// Interactions API. It is not thread-safe: the transport drives it from a
/// single task.
/// </summary>
public sealed class GeminiInteractionsDecoder : IDecoder
{
    private const string ProviderName = "gemini";

    // Steps keyed by their index, enumerated in index order.
    private readonly SortedDictionary<int, Step> _steps = [];

    private string? _responseId;
    private string? _responseModel;
    private int _inputTokens;
    private int _outputTokens;
    private string? _status; // last interaction status seen
    private bool _done;

    /// <summary>Who was asked, recorded in the message: thinking goes back only to the one it came from.</summary>
    public string Provider { get; init; } = "google";

    public string? Model { get; init; }

    /// <summary>Decode turns one SSE data payload into zero or more events.</summary>
    public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException e)
        {
            throw new JsonException("gemini interactions: parse event: " + e.Message, e);
        }
        using (doc)
        {
            var ev = doc.RootElement;
            if (ev.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("gemini interactions: parse event: not a JSON object");
            }
            // The spec's stream schema wraps each event in {"data": ...}; its
            // examples show the bare event. Accept both.
            if (!ev.TryGetProperty("event_type", out _) && ev.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
            {
                ev = inner;
            }
            return Str(ev, "event_type") switch
            {
                "interaction.created" => OnCreated(ev),
                "step.start" => OnStepStart(ev),
                "step.delta" => OnStepDelta(ev),
                "step.stop" => OnStepStop(ev),
                "interaction.status_update" => OnStatusUpdate(ev),
                "interaction.completed" => OnCompleted(ev),
                "error" => throw ErrorFrom(ev.TryGetProperty("error", out var error) ? error : default),
                _ => [], // unknown events are ignored (forward-compatible)
            };
        }
    }

    /// <summary>
    /// Finish: this API always says that it is done. A stream that just ends was cut
    /// off, maybe in the middle of a tool call (61.2; it used to count as an answer).
    /// </summary>
    /// <exception cref="ProviderStreamException">interaction.completed never came.</exception>
    public IReadOnlyList<AssistantMessageEvent> Finish() =>
        _done ? [] : throw new ProviderStreamException(ProviderName, "", "the answer was cut off: the stream ended without interaction.completed");

    private IReadOnlyList<AssistantMessageEvent> OnCreated(JsonElement ev)
    {
        if (ev.TryGetProperty("interaction", out var interaction))
        {
            ReadInteraction(interaction);
        }
        return [new StreamStartEvent(Partial())];
    }

    private IReadOnlyList<AssistantMessageEvent> OnStepStart(JsonElement ev)
    {
        var index = Int(ev, "index");
        if (!ev.TryGetProperty("step", out var s) || s.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        var step = new Step { Type = Str(s, "type") ?? "" };
        switch (step.Type)
        {
            case "model_output":
                AppendTexts(step.Text, s, "content");
                break;
            case "thought":
                AppendTexts(step.Thinking, s, "summary");
                step.Signature = Str(s, "signature");
                break;
            case "function_call":
                step.CallId = Str(s, "id") ?? "";
                step.CallName = Str(s, "name") ?? "";
                // Without argument streaming the whole object is here.
                if (s.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object)
                {
                    step.InitialArguments = args.Clone();
                }
                break;
            default:
                // Built-in tool steps (search, code execution, ...) have no
                // counterpart in AssistantMessage content: skipped.
                return [];
        }
        _steps[index] = step;
        return [EventFor(step)];
    }

    private IReadOnlyList<AssistantMessageEvent> OnStepDelta(JsonElement ev)
    {
        if (ev.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
            && metadata.TryGetProperty("total_usage", out var usage))
        {
            ReadUsage(usage);
        }
        if (!_steps.TryGetValue(Int(ev, "index"), out var step)
            || !ev.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        switch (Str(delta, "type"))
        {
            case "text":
                step.Text.Append(Str(delta, "text"));
                break;
            case "thought_summary":
                // content is one Content item, e.g. {"type":"text","text":"..."}.
                if (delta.TryGetProperty("content", out var content))
                {
                    AppendText(step.Thinking, content);
                }
                break;
            case "thought_signature":
                step.Signature += Str(delta, "signature");
                break;
            case "arguments_delta":
                step.StreamedArguments ??= new ToolArgumentsBuffer();
                step.StreamedArguments.Append(Str(delta, "arguments"));
                break;
            default:
                return [];
        }
        return [EventFor(step)];
    }

    private IReadOnlyList<AssistantMessageEvent> OnStepStop(JsonElement ev)
    {
        if (ev.TryGetProperty("usage", out var usage))
        {
            ReadUsage(usage);
        }
        if (_steps.TryGetValue(Int(ev, "index"), out var step))
        {
            step.Close();
        }
        return [];
    }

    private IReadOnlyList<AssistantMessageEvent> OnStatusUpdate(JsonElement ev)
    {
        if (Str(ev, "status") is { Length: > 0 } status)
        {
            _status = status;
        }
        if (ev.TryGetProperty("usage", out var usage))
        {
            ReadUsage(usage);
        }
        return [];
    }

    private IReadOnlyList<AssistantMessageEvent> OnCompleted(JsonElement ev)
    {
        if (ev.TryGetProperty("interaction", out var interaction))
        {
            ReadInteraction(interaction);
            if (_status == "failed")
            {
                // A failed interaction carries its errors; report the first one.
                var first = interaction.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                    ? errors[0]
                    : default;
                throw ErrorFrom(first);
            }
        }
        return FinishDone();
    }

    private IReadOnlyList<AssistantMessageEvent> FinishDone()
    {
        if (_done)
        {
            return [];
        }
        if (_status == "requires_continuation")
        {
            // The server wants the request resumed with a continuation token;
            // this client cannot do that yet. Fail loudly instead of returning
            // a silently truncated answer.
            throw new ProviderStreamException(ProviderName, "requires_continuation",
                "gemini requires_continuation: resuming an interaction is not supported");
        }
        _done = true;
        foreach (var step in _steps.Values)
        {
            step.Close();
        }
        var hasToolCall = _steps.Values.Any(s => s.Type == "function_call");
        return [new StreamDoneEvent(Partial() with { StopReason = MapStatus(_status, hasToolCall) })];
    }

    /// <summary>
    /// MapStatus maps the final interaction status to a stop reason.
    /// requires_action means the model is waiting for function results.
    /// incomplete is the max-output-tokens case (budget_exceeded is its
    /// deprecated name). A function call also means tool_use when the status is
    /// missing or plain completed, so tools are never silently skipped.
    /// </summary>
    internal static string MapStatus(string? status, bool hasToolCall) => status switch
    {
        "requires_action" => StopReasons.ToolUse,
        "incomplete" or "budget_exceeded" => StopReasons.Length,
        "cancelled" => StopReasons.Aborted,
        _ when hasToolCall => StopReasons.ToolUse,
        _ => StopReasons.EndTurn, // completed, missing, and anything new
    };

    private void ReadInteraction(JsonElement interaction)
    {
        if (interaction.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (Str(interaction, "id") is { Length: > 0 } id)
        {
            _responseId = id;
        }
        if (Str(interaction, "model") is { Length: > 0 } model)
        {
            _responseModel = model;
        }
        if (Str(interaction, "status") is { Length: > 0 } status)
        {
            _status = status;
        }
        if (interaction.TryGetProperty("usage", out var usage))
        {
            ReadUsage(usage);
        }
    }

    // ReadUsage records cumulative totals; absent fields keep earlier values.
    private void ReadUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (usage.TryGetProperty("total_input_tokens", out var input) && input.TryGetInt32(out var i))
        {
            _inputTokens = i;
        }
        if (usage.TryGetProperty("total_output_tokens", out var output) && output.TryGetInt32(out var o))
        {
            // The thinking is counted apart here, though it costs the same; the
            // other protocols count it as output.
            _outputTokens = o + Int(usage, "total_thought_tokens");
        }
    }

    private AssistantMessageEvent EventFor(Step step) => step.Type switch
    {
        "thought" => new StreamThinkingEvent(Partial()),
        "function_call" => new StreamToolCallEvent(Partial()),
        _ => new StreamTextEvent(Partial()),
    };

    // Partial materializes the accumulated state in step-index order.
    private AssistantMessage Partial()
    {
        var content = new List<Content>(_steps.Count);
        foreach (var step in _steps.Values)
        {
            content.Add(step.Type switch
            {
                "thought" => new ThinkingContent(step.Thinking.ToString())
                {
                    ThinkingSignature = step.Signature is { Length: > 0 } sig ? sig : null,
                },
                "function_call" => new ToolCallContent(step.CallId, step.CallName, step.Arguments()),
                _ => new TextContent(step.Text.ToString()),
            });
        }
        return new AssistantMessage(content)
        {
            Api = Protocols.GeminiInteractions,
            Provider = Provider,
            Model = Model,
            ResponseId = _responseId,
            ResponseModel = _responseModel,
            Usage = _inputTokens != 0 || _outputTokens != 0 ? new Usage(_inputTokens, _outputTokens) : null,
        };
    }

    private static ProviderStreamException ErrorFrom(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object
            ? ProviderStreamException.Build(ProviderName, Str(error, "code"), Str(error, "message"))
            : ProviderStreamException.Build(ProviderName, null, null);

    // AppendTexts appends the text of every {"type":"text"} item of an array property.
    private static void AppendTexts(StringBuilder sb, JsonElement owner, string property)
    {
        if (owner.TryGetProperty(property, out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                AppendText(sb, item);
            }
        }
    }

    private static void AppendText(StringBuilder sb, JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object && Str(item, "type") is null or "text")
        {
            sb.Append(Str(item, "text"));
        }
    }

    // Str returns a string property, or null when it is missing or not a string.
    private static string? Str(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Int(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : 0;

    // Step accumulates one step's streaming state.
    private sealed class Step
    {
        public string Type { get; init; } = "";
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public string? Signature { get; set; }
        public string CallId { get; set; } = "";
        public string CallName { get; set; } = "";
        public JsonElement? InitialArguments { get; set; }
        public ToolArgumentsBuffer? StreamedArguments { get; set; }

        public void Close()
        {
            if (StreamedArguments is not null)
            {
                StreamedArguments.Closed = true;
            }
        }

        // Arguments: streamed fragments win when there are any (the step's own
        // arguments object is then a placeholder); otherwise the complete
        // object from step.start, or {}.
        public JsonElement Arguments() =>
            StreamedArguments?.ToElement()
            ?? InitialArguments
            ?? new ToolArgumentsBuffer().ToElement();
    }
}
