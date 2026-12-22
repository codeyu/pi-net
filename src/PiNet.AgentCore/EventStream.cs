using System.Threading.Channels;

namespace PiNet.AgentCore;

/// <summary>
/// EventStream is the C# equivalent of pi's EventStream&lt;T,R&gt;: a producer
/// pushes events onto a channel while a consumer iterates over them, and a
/// terminal event yields a final result R. It replaces pi's async generator
/// (event-stream.ts).
///
/// Design (research §2.2):
///   - Iteration: Events() returns IAsyncEnumerable&lt;T&gt; for
///     <c>await foreach (var ev in s.Events())</c>.
///   - Result: ResultAsync(ct) waits until the producer sets a result (or the
///     stream fails/cancels). The result is NOT sent on the event channel, so a
///     consumer that stops reading events can still obtain it.
///   - Cancellation: the producer passes a CancellationToken when sending, so a
///     consumer that stops reading never leaks the producer task.
///
/// pi's isComplete/extractResult callbacks are retained as optional properties
/// so a producer can let the stream detect the terminal event itself; a producer
/// may instead call SetResult explicitly. Either path resolves the result
/// exactly once.
/// </summary>
public sealed class EventStream<T, R>
{
    private readonly Channel<T> _channel;

    // A Go unbuffered channel (buffer 0) has no direct Channel<T> equivalent:
    // bounded channels need capacity >= 1. We emulate the rendezvous by using
    // capacity 1 and having Emit wait until the slot is free again, i.e. until
    // a consumer has received the event.
    private readonly bool _rendezvous;

    // TaskCompletionSource plays the role of Go's sync.Once + closed resultCh:
    // the first TrySetResult/TrySetException wins, later calls are no-ops.
    private readonly TaskCompletionSource<R> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// NewEventStream constructs an EventStream with the given channel buffer size.
    /// A buffer of 0 gives fully synchronous back-pressure (each Emit waits until a
    /// consumer receives), matching pi's sequential <c>await emit(...)</c>.
    /// </summary>
    public EventStream(int buffer = 0)
    {
        if (buffer < 0)
        {
            buffer = 0;
        }
        _rendezvous = buffer == 0;
        _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(Math.Max(buffer, 1))
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>
    /// IsComplete reports whether an event is the terminal one. Optional: if
    /// set, Emit auto-captures the result via ExtractResult when it returns true.
    /// </summary>
    public Func<T, bool>? IsComplete { get; set; }

    /// <summary>
    /// ExtractResult derives the final result from the terminal event. Required
    /// when IsComplete is set.
    /// </summary>
    public Func<T, R>? ExtractResult { get; set; }

    /// <summary>
    /// Events returns the event sequence. Iterating over it terminates when the
    /// producer calls Close.
    /// </summary>
    public IAsyncEnumerable<T> Events(CancellationToken cancellationToken = default) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// EmitAsync sends an event to consumers, honoring cancellation. If the token
    /// is cancelled before the event is received, EmitAsync throws
    /// OperationCanceledException. When IsComplete is configured and reports true
    /// for the event, the result is captured (once) before the send.
    /// </summary>
    public async ValueTask EmitAsync(T @event, CancellationToken cancellationToken = default)
    {
        if (IsComplete is not null && IsComplete(@event) && ExtractResult is not null)
        {
            SetResult(ExtractResult(@event));
        }
        await _channel.Writer.WriteAsync(@event, cancellationToken);
        if (_rendezvous)
        {
            // Wait until the consumer has taken the event (the slot is free).
            await _channel.Writer.WaitToWriteAsync(cancellationToken);
        }
    }

    /// <summary>
    /// SetResult records the final result. Only the first call wins; later calls
    /// (including SetError) are no-ops. Safe to call before Close.
    /// </summary>
    public void SetResult(R result) => _result.TrySetResult(result);

    /// <summary>
    /// SetError records a terminal error as the stream's outcome. Only the first
    /// call among SetResult/SetError wins.
    /// </summary>
    public void SetError(Exception error) => _result.TrySetException(error);

    /// <summary>
    /// Close completes the event channel, ending consumer iteration. If no result
    /// was set, ResultAsync will throw EventStreamIncompleteException. Call exactly
    /// once from the producer after the last Emit.
    /// </summary>
    public void Close()
    {
        // Ensure a waiting ResultAsync never blocks forever if the producer
        // forgot to set a result.
        _result.TrySetException(new EventStreamIncompleteException());
        _channel.Writer.Complete();
    }

    /// <summary>
    /// ResultAsync waits until the producer sets a result/error, the token is
    /// cancelled, or the stream closes without a result. It is safe to call
    /// concurrently and returns the same outcome on every call.
    /// </summary>
    public Task<R> ResultAsync(CancellationToken cancellationToken = default) =>
        _result.Task.WaitAsync(cancellationToken);
}

/// <summary>
/// EventStreamIncompleteException is thrown by ResultAsync when the event
/// channel closed without any result being set (the producer ended abnormally
/// without a terminal event).
/// </summary>
public sealed class EventStreamIncompleteException()
    : InvalidOperationException("agent: event stream ended without a result");
