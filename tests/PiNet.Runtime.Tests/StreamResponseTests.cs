
namespace PiNet.Runtime.Tests;

public class StreamResponseTests
{
    // FakeStream builds a StreamFn that replays a fixed sequence of events,
    // pushing each onto a provider stream from a producer task.
    private static StreamFn FakeStream(params AssistantMessageEvent[] events) => (model, llm, config, ct) =>
    {
        var s = ProviderStream.Create();
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var ev in events)
                {
                    await s.EmitAsync(ev, ct);
                }
            }
            catch (Exception e)
            {
                s.SetError(e);
            }
            finally
            {
                s.Close();
            }
        }, CancellationToken.None);
        return Task.FromResult(s);
    };

    // Single-event provider used by the key/order tests.
    private static StreamFn DoneStream(Action? onCall = null, Action<StreamConfig>? seeConfig = null) => (model, llm, config, ct) =>
    {
        onCall?.Invoke();
        seeConfig?.Invoke(config);
        return FakeStream(new StreamDoneEvent(new AssistantMessage([]) { StopReason = StopReasons.EndTurn }))(model, llm, config, ct);
    };

    // RunStream drives StreamAssistantResponseAsync with an emit that records events.
    private static async Task<(AssistantMessage Message, List<AgentEvent> Events)> RunStream(
        AgentContext agentContext, LoopConfig config)
    {
        var got = new List<AgentEvent>();
        var msg = await StreamResponse.StreamAssistantResponseAsync(agentContext, config, (ev, ct) =>
        {
            got.Add(ev);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        return (msg, got);
    }

    [Fact]
    public async Task AWaitOfTheProviderIsAnEventBeforeTheReply()
    {
        var config = new LoopConfig
        {
            Model = "m",
            Stream = async (model, llm, request, ct) =>
            {
                await request.OnWait!(TimeSpan.FromSeconds(36), "limit", ct);
                return await DoneStream()(model, llm, request, ct);
            },
        };

        var (_, events) = await RunStream(new AgentContext(), config);

        Assert.Equal(new WaitEvent(TimeSpan.FromSeconds(36), "limit"), events[0]);
        Assert.IsType<MessageEndEvent>(events[^1]);
    }

    [Fact]
    public async Task BackfillAndEvents()
    {
        var partial0 = new AssistantMessage([]);
        var partial1 = new AssistantMessage([new TextContent("hel")]);
        var final = new AssistantMessage([new TextContent("hello")]) { StopReason = StopReasons.EndTurn };

        var config = new LoopConfig
        {
            Model = "fake",
            Stream = FakeStream(new StreamStartEvent(partial0), new StreamTextEvent(partial1), new StreamDoneEvent(final)),
        };
        var agentContext = new AgentContext { Messages = [new UserMessage([])] };

        var (msg, events) = await RunStream(agentContext, config);

        Assert.Equal(StopReasons.EndTurn, msg.StopReason);
        // Context should hold the user message + the final assistant message (the
        // placeholder was replaced, not appended twice).
        Assert.Equal(2, agentContext.Messages.Count);
        var last = Assert.IsType<AssistantMessage>(agentContext.Messages[1]);
        Assert.Single(last.Content);
        // Event order: message_start, message_update, message_end.
        Assert.Equal(
            [EventTypes.MessageStart, EventTypes.MessageUpdate, EventTypes.MessageEnd],
            events.Select(e => e.EventType));
    }

    [Fact]
    public async Task ErrorEvent()
    {
        var errMsg = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "boom" };
        var config = new LoopConfig { Model = "fake", Stream = FakeStream(new StreamErrorEvent(errMsg)) };
        var agentContext = new AgentContext();

        var (msg, events) = await RunStream(agentContext, config);

        Assert.Equal(StopReasons.Error, msg.StopReason);
        Assert.Equal("boom", msg.ErrorMessage);
        // No start event was sent; error should still append the terminal message.
        Assert.Single(agentContext.Messages);
        Assert.Equal(EventTypes.MessageEnd, events[^1].EventType);
    }

    [Fact]
    public async Task DynamicApiKey()
    {
        string? seenKey = null;
        var config = new LoopConfig
        {
            Model = "fake",
            ApiKey = "static-key",
            Provider = "test",
            Stream = DoneStream(seeConfig: c => seenKey = c.ApiKey),
            GetApiKey = (provider, ct) => ValueTask.FromResult("dynamic-key"),
        };
        await RunStream(new AgentContext(), config);
        Assert.Equal("dynamic-key", seenKey);

        // Empty dynamic key falls back to static.
        config.GetApiKey = (provider, ct) => ValueTask.FromResult("");
        await RunStream(new AgentContext(), config);
        Assert.Equal("static-key", seenKey);
    }

    [Fact]
    public async Task TransformAndConvertOrder()
    {
        var order = new List<string>();
        var config = new LoopConfig
        {
            Model = "fake",
            TransformContext = (msgs, ct) => { order.Add("transform"); return msgs; },
            ConvertToLlm = msgs => { order.Add("convert"); return msgs; },
            Stream = DoneStream(onCall: () => order.Add("stream")),
        };
        await RunStream(new AgentContext(), config);
        Assert.Equal(["transform", "convert", "stream"], order);
    }

    [Fact]
    public async Task EarlyBuildFailure()
    {
        var config = new LoopConfig
        {
            Model = "fake",
            Stream = (model, llm, c, ct) => throw new TimeoutException("deadline exceeded"),
        };
        var (msg, _) = await RunStream(new AgentContext(), config);
        Assert.Equal(StopReasons.Error, msg.StopReason);
        Assert.Equal("deadline exceeded", msg.ErrorMessage);
    }

    // Not in pigo: a provider that closes without a terminal event falls back to
    // ResultAsync, which reports EventStreamIncompleteException as an error message.
    [Fact]
    public async Task ClosedWithoutTerminalEvent()
    {
        var config = new LoopConfig
        {
            Model = "fake",
            Stream = FakeStream(new StreamStartEvent(new AssistantMessage([]))),
        };
        var agentContext = new AgentContext();
        var (msg, events) = await RunStream(agentContext, config);

        Assert.Equal(StopReasons.Error, msg.StopReason);
        Assert.Equal(new EventStreamIncompleteException().Message, msg.ErrorMessage);
        Assert.Equal([EventTypes.MessageStart], events.Select(e => e.EventType));
    }

    [Fact]
    public async Task StoreAssignsToLoopConfig()
    {
        // The method group fits LoopConfig.GetApiKey without an adapter.
        var store = new CredentialStore(ApiKeyConfig.Load("""{"keys":{"test":"from-store"}}"""), _ => null);
        var config = new LoopConfig { Provider = "test", GetApiKey = store.GetApiKeyAsync };

        Assert.Equal("from-store", await config.GetApiKey!("test", CancellationToken.None));
    }
}
