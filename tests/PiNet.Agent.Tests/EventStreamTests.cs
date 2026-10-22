using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class EventStreamTests
{
    // NormalCompletion drives a producer that emits events and sets a result,
    // then verifies the consumer sees every event and ResultAsync yields the
    // captured value.
    [Fact]
    public async Task NormalCompletion()
    {
        var s = new EventStream<AgentEvent, IReadOnlyList<AgentMessage>>(0);
        IReadOnlyList<AgentMessage> want = [new UserMessage([new TextContent("hi")])];

        var producer = Task.Run(async () =>
        {
            await s.EmitAsync(new TurnStartEvent());
            await s.EmitAsync(new AgentEndEvent(want));
            s.SetResult(want);
            s.Close();
        });

        var got = 0;
        await foreach (var _ in s.Events())
        {
            got++;
        }
        await producer;
        Assert.Equal(2, got);

        var res = await s.ResultAsync();
        Assert.Single(res);
        Assert.Equal(Roles.User, res[0].Role);
    }

    // IsCompleteCallback verifies the IsComplete/ExtractResult callbacks
    // auto-capture the result on the terminal event.
    [Fact]
    public async Task IsCompleteCallback()
    {
        var s = new EventStream<AgentEvent, IReadOnlyList<AgentMessage>>(4)
        {
            IsComplete = e => e.EventType == EventTypes.AgentEnd,
            ExtractResult = e => ((AgentEndEvent)e).Messages,
        };

        IReadOnlyList<AgentMessage> msgs = [new AssistantMessage([])];
        var producer = Task.Run(async () =>
        {
            await s.EmitAsync(new MessageStartEvent(null));
            await s.EmitAsync(new AgentEndEvent(msgs));
            s.Close();
        });

        await foreach (var _ in s.Events())
        {
        }
        await producer;

        var res = await s.ResultAsync();
        Assert.Single(res);
    }

    // Cancellation verifies that a cancelled token unblocks a producer stuck on
    // EmitAsync (consumer stopped reading) and that ResultAsync throws the
    // cancellation.
    [Fact]
    public async Task Cancellation()
    {
        var s = new EventStream<AgentEvent, IReadOnlyList<AgentMessage>>(0);
        using var cts = new CancellationTokenSource();

        // First emit has no consumer; it blocks until cancel.
        var emit = Task.Run(async () => await s.EmitAsync(new TurnStartEvent(), cts.Token));

        // Give the producer a moment to block on the send, then cancel.
        await Task.Delay(20);
        Assert.False(emit.IsCompleted, "Emit should block while nobody is reading");
        cts.Cancel();

        var finished = await Task.WhenAny(emit, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.True(finished == emit, "Emit did not unblock after cancel (task leak)");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => emit);

        // ResultAsync with a cancelled token returns promptly with the cancellation.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.ResultAsync(cts.Token));
    }

    // IncompleteClose verifies Close without a result yields
    // EventStreamIncompleteException.
    [Fact]
    public async Task IncompleteClose()
    {
        var s = new EventStream<AgentEvent, IReadOnlyList<AgentMessage>>(1);
        s.Close();
        await Assert.ThrowsAsync<EventStreamIncompleteException>(() => s.ResultAsync());
    }

    // SetErrorWins verifies SetError is reported and a later SetResult is
    // ignored (first outcome wins).
    [Fact]
    public async Task SetErrorWins()
    {
        var s = new EventStream<AgentEvent, IReadOnlyList<AgentMessage>>(1);
        var sentinel = new OperationCanceledException();
        s.SetError(sentinel);
        s.SetResult([]);
        s.Close();

        var err = await Assert.ThrowsAsync<OperationCanceledException>(() => s.ResultAsync());
        Assert.Same(sentinel, err);
    }
}
