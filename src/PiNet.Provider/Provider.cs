// This file defines the provider streaming abstraction (US-003/US-007 base):
// the StreamFn contract, the per-delta AssistantMessageEvent set, and the
// provider-level EventStream that a provider pushes deltas onto while yielding
// a final AssistantMessage.
//
// Contract (FR-13): a StreamFn never expresses a request failure by throwing.
// Runtime failures are encoded as an error event plus a terminal assistant
// message (stopReason=error/aborted + errorMessage). Throwing is reserved for
// the earliest "could not even build the stream" case.

namespace PiNet.Provider;

/// <summary>
/// AssistantMessageEvent is the closed hierarchy of provider stream deltas. The
/// loop dispatches on the concrete type; the raw event is also surfaced to
/// consumers via MessageUpdateEvent.AssistantMessageEvent.
/// </summary>
public abstract record AssistantMessageEvent
{
    // Only types in this assembly can derive (Go: unexported marker method).
    private protected AssistantMessageEvent() { }

    /// <summary>EventKind returns the delta discriminant (see StreamEventKinds).</summary>
    public abstract string EventKind { get; }
}

/// <summary>AssistantMessageEvent kinds.</summary>
public static class StreamEventKinds
{
    public const string Start = "start";
    public const string Text = "text";
    public const string Thinking = "thinking";
    public const string ToolCall = "toolcall";
    public const string Done = "done";
    public const string Error = "error";
}

/// <summary>StreamStartEvent carries the initial (usually empty) partial message.</summary>
public sealed record StreamStartEvent(AssistantMessage Partial) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.Start;
}

/// <summary>StreamTextEvent carries the partial message after a text delta.</summary>
public sealed record StreamTextEvent(AssistantMessage Partial) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.Text;
}

/// <summary>StreamThinkingEvent carries the partial after a thinking delta.</summary>
public sealed record StreamThinkingEvent(AssistantMessage Partial) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.Thinking;
}

/// <summary>StreamToolCallEvent carries the partial after a tool-call delta.</summary>
public sealed record StreamToolCallEvent(AssistantMessage Partial) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.ToolCall;
}

/// <summary>StreamDoneEvent is the terminal success event; Message is the final response.</summary>
public sealed record StreamDoneEvent(AssistantMessage Message) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.Done;
}

/// <summary>
/// StreamErrorEvent is the terminal failure event; Message carries the terminal
/// assistant message (stopReason=error/aborted + errorMessage).
/// </summary>
public sealed record StreamErrorEvent(AssistantMessage Message, Exception? Error = null) : AssistantMessageEvent
{
    public override string EventKind => StreamEventKinds.Error;
}

/// <summary>
/// ProviderStream builds the provider-level stream: deltas of type
/// AssistantMessageEvent with a final AssistantMessage result (Go:
/// NewAssistantMessageEventStream). Inside this solution the closed type is
/// aliased as AssistantMessageEventStream (see the csproj).
/// </summary>
public static class ProviderStream
{
    /// <summary>
    /// Create returns a stream wired with the done/error completion callbacks:
    /// IsComplete fires on done/error, ExtractResult takes the terminal event's message.
    /// </summary>
    public static AssistantMessageEventStream Create(int buffer = 0) => new(buffer)
    {
        IsComplete = e => e is StreamDoneEvent or StreamErrorEvent,
        ExtractResult = e => e switch
        {
            StreamDoneEvent d => d.Message,
            StreamErrorEvent x => x.Message,
            _ => throw new InvalidOperationException($"not a terminal event: {e.EventKind}"),
        },
    };
}

/// <summary>
/// LlmContext is the shaped request handed to a StreamFn: the system prompt, the
/// LLM-bound messages (UI-only messages already filtered), and the tools.
/// </summary>
public sealed record LlmContext(
    string SystemPrompt,
    IReadOnlyList<Message> Messages,
    IReadOnlyList<IAgentTool> Tools);

/// <summary>StreamConfig carries per-request settings for a StreamFn.</summary>
public sealed record StreamConfig
{
    public string ApiKey { get; init; } = "";

    /// <summary>ThinkingLevel is how much the model should think; null leaves it to the model.</summary>
    public ThinkingLevel? ThinkingLevel { get; init; }

    /// <summary>Extra holds provider-specific options; opaque to the loop.</summary>
    public IReadOnlyDictionary<string, object?>? Extra { get; init; }

    /// <summary>OnWait hears of it when the provider makes the request wait.</summary>
    public WaitCallback? OnWait { get; init; }
}

/// <summary>WaitCallback is told how long a request waits before it is sent again, and why.</summary>
public delegate ValueTask WaitCallback(TimeSpan wait, string reason, CancellationToken cancellationToken);

/// <summary>
/// StreamFn produces a provider stream for a model + shaped context. Per the
/// contract it throws only for early "cannot build the stream" failures; all
/// runtime failures ride the returned stream as error events.
/// </summary>
public delegate Task<AssistantMessageEventStream> StreamFn(
    string model, LlmContext llm, StreamConfig config, CancellationToken cancellationToken);
