using System.Text.Json;

namespace PiNet.Runtime.Tests;

public class AgentLoopTests
{
    private static readonly JsonElement EmptyArgs = JsonSerializer.Deserialize<JsonElement>("{}");

    // LoopTool is a minimal tool whose body is a delegate.
    private sealed class LoopTool(string name, Func<CancellationToken, Task<AgentToolResult>> run) : IAgentTool
    {
        public string Name => name;
        public string Description => "loop test tool";
        public JsonElement Schema => default;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(
            string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            run(cancellationToken);
    }

    private static LoopTool EchoTool(string name = "echo") =>
        new(name, _ => Task.FromResult(new AgentToolResult([new TextContent(name)])));

    private static AssistantMessage EndTurn(string text = "") =>
        new(text.Length == 0 ? [] : [new TextContent(text)]) { StopReason = StopReasons.EndTurn };

    // OneToolAssistant builds an assistant message with a single tool call.
    private static AssistantMessage OneToolAssistant(string id, string name) =>
        new([new ToolCallContent(id, name, EmptyArgs)]) { StopReason = StopReasons.ToolUse };

    private static UserMessage User(string text = "") => new(text.Length == 0 ? [] : [new TextContent(text)]);

    // DoneStream returns a provider stream that emits a single done event.
    private static Task<AssistantMessageEventStream> DoneStream(AssistantMessage message, CancellationToken ct)
    {
        var s = ProviderStream.Create();
        _ = Task.Run(async () =>
        {
            try
            {
                await s.EmitAsync(new StreamDoneEvent(message), ct);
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
    }

    // ScriptedStream replays messages in order, one per call; extra calls get a
    // plain end_turn. seen (optional) records the model and context of each call.
    private static StreamFn ScriptedStream(IReadOnlyList<AssistantMessage> messages, List<(string Model, LlmContext Llm, StreamConfig Config)>? seen = null)
    {
        var i = 0;
        return (model, llm, config, ct) =>
        {
            seen?.Add((model, llm, config));
            var msg = i < messages.Count ? messages[i] : EndTurn();
            i++;
            return DoneStream(msg, ct);
        };
    }

    private static RunConfig NewRunConfig(StreamFn stream, params IAgentTool[] tools)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        return new RunConfig
        {
            Loop = new LoopConfig { Model = "fake", Stream = stream },
            Batch = new BatchConfig { Executor = new ToolExecutorConfig { Registry = registry } },
        };
    }

    private static AgentContext NewContext(params AgentMessage[] messages) => new() { Messages = [.. messages] };

    // Collect drains the stream, returning the events in order and the run result.
    private static async Task<(List<AgentEvent> Events, IReadOnlyList<AgentMessage> Messages)> Collect(LoopEventStream stream)
    {
        var events = new List<AgentEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var ev in stream.Events(timeout.Token))
        {
            events.Add(ev);
        }
        return (events, await stream.ResultAsync(timeout.Token));
    }

    private static List<string> Kinds(List<AgentEvent> events) => events.Select(e => e.EventType).ToList();

    private static int Count(List<AgentEvent> events, string kind) => events.Count(e => e.EventType == kind);

    // --- ports of pigo loop_test.go ---------------------------------------------

    [Fact]
    public async Task NoToolCallsSingleTurn()
    {
        var config = NewRunConfig(ScriptedStream([EndTurn("hi")]));

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(
            [EventTypes.AgentStart, EventTypes.TurnStart, EventTypes.MessageEnd, EventTypes.TurnEnd, EventTypes.AgentEnd],
            Kinds(events));
        Assert.Single(messages);
    }

    [Fact]
    public async Task InnerLoopFeedsToolResults()
    {
        var config = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn("done")]), EchoTool());

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(2, Count(events, EventTypes.TurnStart));
        Assert.Equal(1, Count(events, EventTypes.ToolExecutionEnd));
        // assistant(tool) + toolResult + assistant(done)
        Assert.Equal(3, messages.Count);
        Assert.IsType<ToolResultMessage>(messages[1]);
    }

    [Fact]
    public async Task FollowUpMessagesContinue()
    {
        var served = false;
        var config = NewRunConfig(ScriptedStream([EndTurn("first"), EndTurn("second")]));
        config = With(config, followUp: (_, _) =>
        {
            if (served)
            {
                return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]);
            }
            served = true;
            return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([User("more")]);
        });

        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(2, Count(events, EventTypes.TurnStart));
    }

    [Fact]
    public async Task ShouldStopAfterTurn()
    {
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()]), EchoTool()),
            shouldStop: (_, _) => ValueTask.FromResult(true));

        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(1, Count(events, EventTypes.TurnStart));
        Assert.Equal(EventTypes.AgentEnd, events[^1].EventType);
    }

    [Fact]
    public async Task SteeringInjected()
    {
        var seen = new List<(string Model, LlmContext Llm, StreamConfig Config)>();
        var pulled = false;
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()], seen), EchoTool()),
            steering: _ =>
            {
                if (pulled)
                {
                    return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]);
                }
                pulled = true;
                return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([User("steer")]);
            });
        var ctx = NewContext(User());

        await Collect(AgentLoop.Start(ctx, config));

        Assert.Contains(ctx.Messages, m => m is UserMessage { Content: [TextContent { Text: "steer" }] });
        // Stronger than pigo's check: the steering message reached the second
        // request, right after the tool result.
        Assert.IsType<UserMessage>(seen[1].Llm.Messages[^1]);
        Assert.IsType<ToolResultMessage>(seen[1].Llm.Messages[^2]);
    }

    [Fact]
    public async Task PrepareNextTurnSwapsModel()
    {
        var seen = new List<(string Model, LlmContext Llm, StreamConfig Config)>();
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()], seen), EchoTool()),
            prepare: (_, _) => ValueTask.FromResult<TurnUpdate?>(new TurnUpdate { Model = "swapped-model" }));

        await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(["fake", "swapped-model"], seen.Select(s => s.Model));
    }

    [Fact]
    public async Task LengthFailsToolCalls()
    {
        var truncated = OneToolAssistant("c1", "echo") with { StopReason = StopReasons.Length };
        var config = NewRunConfig(ScriptedStream([truncated, EndTurn()]), EchoTool());

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(0, Count(events, EventTypes.ToolExecutionEnd));
        var failed = Assert.Single(messages.OfType<ToolResultMessage>());
        Assert.True(failed.IsError);
        Assert.Equal("c1", failed.ToolCallId);
    }

    [Fact]
    public async Task ErrorStopEndsRun()
    {
        var config = NewRunConfig(ScriptedStream([new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "boom" }]));

        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(1, Count(events, EventTypes.TurnStart));
        Assert.Equal(EventTypes.AgentEnd, events[^1].EventType);
    }

    [Fact]
    public async Task AllTerminateStopsRun()
    {
        var quit = new LoopTool("quit", _ => Task.FromResult(new AgentToolResult([new TextContent("bye")]) { Terminate = true }));
        var config = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "quit"), EndTurn()]), quit);

        // The tools have ended the run, so nobody is asked for more input.
        var asked = false;
        config = With(config, followUp: (_, _) => { asked = true; return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]); });
        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(1, Count(events, EventTypes.TurnStart));
        Assert.False(asked);
    }

    [Fact]
    public async Task ContinueRejectsAssistantLast()
    {
        var stream = AgentLoop.Continue(NewContext(new AssistantMessage([])), NewRunConfig(ScriptedStream([])));

        var events = new List<AgentEvent>();
        await foreach (var ev in stream.Events())
        {
            events.Add(ev);
        }
        Assert.Empty(events);
        await Assert.ThrowsAsync<ContinueFromAssistantException>(() => stream.ResultAsync());
    }

    [Fact]
    public async Task ContinueRunsWhenLastNonAssistant()
    {
        var config = NewRunConfig(ScriptedStream([EndTurn("resumed")]));
        var ctx = NewContext(new AssistantMessage([]), new ToolResultMessage("c1", "echo", []));

        var (events, messages) = await Collect(AgentLoop.Continue(ctx, config));

        Assert.Equal(1, Count(events, EventTypes.TurnStart));
        // The result holds only what this run added.
        Assert.Single(messages);
    }

    // --- pi-net additions ---------------------------------------------------------

    [Fact]
    public async Task CallerConfigIsNotChanged()
    {
        // Go passes RunConfig by value, so a model swap stays inside the run.
        // LoopConfig is a class here: without a copy the caller's object would
        // change and the NEXT run would start on the swapped model.
        var seen = new List<(string Model, LlmContext Llm, StreamConfig Config)>();
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn(), EndTurn()], seen), EchoTool()),
            prepare: (_, _) => ValueTask.FromResult<TurnUpdate?>(new TurnUpdate { Model = "swapped", ThinkingLevel = ThinkingLevel.High }));

        await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal("fake", config.Loop.Model);
        Assert.Null(config.Loop.ThinkingLevel);
        Assert.Equal(ThinkingLevel.High, seen[1].Config.ThinkingLevel);
    }

    [Fact]
    public async Task PrepareNextTurnSwapsContext()
    {
        var seen = new List<(string Model, LlmContext Llm, StreamConfig Config)>();
        var other = EchoTool("other");
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()], seen), EchoTool()),
            prepare: (_, _) => ValueTask.FromResult<TurnUpdate?>(new TurnUpdate { SystemPrompt = "be brief", Tools = [other] }));

        await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal("be brief", seen[1].Llm.SystemPrompt);
        Assert.Same(other, Assert.Single(seen[1].Llm.Tools));
    }

    [Fact]
    public async Task SteeringIsNotPulledAfterATextOnlyTurn()
    {
        var pulls = 0;
        var config = With(NewRunConfig(ScriptedStream([EndTurn("hi")])),
            steering: _ =>
            {
                pulls++;
                return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]);
            });

        await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal(0, pulls);
    }

    [Fact]
    public async Task HooksRunInOrderAfterEachTurn()
    {
        var log = new List<string>();
        var config = new RunConfig
        {
            Loop = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()])).Loop,
            Batch = NewRunConfig(ScriptedStream([]), EchoTool()).Batch,
            GetSteeringMessages = _ => { log.Add("steer"); return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]); },
            PrepareNextTurn = (_, _) => { log.Add("prepare"); return ValueTask.FromResult<TurnUpdate?>(null); },
            ShouldStopAfterTurn = (_, _) => { log.Add("stop?"); return ValueTask.FromResult(false); },
            GetFollowUpMessages = (_, _) => { log.Add("follow-up"); return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]); },
        };

        await Collect(AgentLoop.Start(NewContext(User()), config));

        // Turn 1 (tools): steer, prepare, stop?. Turn 2 (text): prepare, stop?. Then follow-up.
        Assert.Equal(["steer", "prepare", "stop?", "prepare", "stop?", "follow-up"], log);
    }

    [Fact]
    public async Task TurnEndCarriesToolResults()
    {
        var config = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()]), EchoTool());

        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), config));

        var first = events.OfType<TurnEndEvent>().First();
        Assert.Equal("c1", Assert.Single(first.ToolResults).ToolCallId);
        Assert.Equal(StopReasons.ToolUse, first.Message.StopReason);
    }

    [Fact]
    public async Task AgentEndCarriesTheRunsMessages()
    {
        var config = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn()]), EchoTool());

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User("prompt")), config));

        Assert.Equal(messages, ((AgentEndEvent)events[^1]).Messages);
        Assert.DoesNotContain(messages, m => m is UserMessage);   // the prompt predates the run
    }

    [Fact]
    public async Task HookExceptionFaultsTheStream()
    {
        // In Go a panicking hook crashes the process. An exception in a
        // fire-and-forget task would be swallowed and the consumer would wait
        // forever; the loop must close the stream and report the error.
        var config = With(NewRunConfig(ScriptedStream([EndTurn()])),
            shouldStop: (_, _) => throw new InvalidOperationException("hook broke"));
        var stream = AgentLoop.Start(NewContext(User()), config);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<AgentEvent>();
        await foreach (var ev in stream.Events(timeout.Token))
        {
            events.Add(ev);
        }
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => stream.ResultAsync(timeout.Token));
        Assert.Equal("hook broke", e.Message);
        Assert.DoesNotContain(events, ev => ev is AgentEndEvent);
    }

    [Fact]
    public async Task CancellationEndsTheRunWithWhatItHas()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var slow = new LoopTool("slow", async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new AgentToolResult([]);
        });
        var config = NewRunConfig(ScriptedStream([OneToolAssistant("c1", "slow"), EndTurn()]), slow);
        var stream = AgentLoop.Start(NewContext(User()), config, cts.Token);

        var collect = Collect(stream);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        var (events, messages) = await collect;

        // Like Go: agent_end is dropped once the context is cancelled, but the
        // result still holds the messages produced so far.
        Assert.DoesNotContain(events, ev => ev is AgentEndEvent);
        Assert.IsType<AssistantMessage>(messages[0]);
    }

    // --- 18.1: the run's messages are tracked, not sliced by index ---------------

    // Shape describes messages compactly: role plus the first text or tool call id.
    private static string Shape(IEnumerable<AgentMessage> messages) => string.Join(",", messages.Select(m => m switch
    {
        AssistantMessage { Content: [TextContent t, ..] } => "assistant:" + t.Text,
        AssistantMessage { Content: [ToolCallContent c, ..] } => "assistant:call " + c.Id,
        ToolResultMessage r => "toolResult:" + r.ToolCallId,
        UserMessage { Content: [TextContent t, ..] } => "user:" + t.Text,
        _ => m.Role,
    }));

    private const string ExpectedRun = "assistant:call c1,toolResult:c1,assistant:final";

    private static async Task<(List<AgentEvent> Events, IReadOnlyList<AgentMessage> Messages)> RunWithPrepare(
        AgentContext ctx, Func<AgentContext, TurnUpdate?> prepare)
    {
        var calls = 0;
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn("final")]), EchoTool()),
            prepare: (c, _) => ValueTask.FromResult(calls++ == 0 ? prepare(c) : null));
        return await Collect(AgentLoop.Start(ctx, config));
    }

    private static AgentContext History(int n) =>
        NewContext([.. Enumerable.Range(0, n).Select(i => (AgentMessage)User("old" + i))]);

    [Fact]
    public async Task TrimmedContextKeepsTheRunsMessages()
    {
        // The common use of PrepareNextTurn: keep only the tail of a long history.
        // pigo slices Messages[startIdx..]; the trimmed list is shorter than
        // startIdx, so the run reported no messages at all.
        var (events, messages) = await RunWithPrepare(History(6), c => new TurnUpdate { Messages = c.Messages[^2..] });

        Assert.Equal(ExpectedRun, Shape(messages));
        Assert.Equal(ExpectedRun, Shape(((AgentEndEvent)events[^1]).Messages));
    }

    [Fact]
    public async Task GrownContextDoesNotShiftTheResult()
    {
        // Inserting a note at the front shifts every index by one: the slice
        // would start one message too early and pick up the last prompt.
        var (_, messages) = await RunWithPrepare(History(3), c => new TurnUpdate { Messages = [User("summary"), .. c.Messages] });

        Assert.Equal(ExpectedRun, Shape(messages));
    }

    [Fact]
    public async Task ReplacedContextKeepsTheRunsMessages()
    {
        // Compaction: the whole history becomes one summary message.
        var (_, messages) = await RunWithPrepare(History(2), _ => new TurnUpdate { Messages = [User("summary")] });

        Assert.Equal(ExpectedRun, Shape(messages));
    }

    [Fact]
    public async Task InjectedMessagesBelongToTheRun()
    {
        var steered = false;
        var followed = false;
        var config = With(NewRunConfig(ScriptedStream([OneToolAssistant("c1", "echo"), EndTurn("a"), EndTurn("b")]), EchoTool()),
            steering: _ => ValueTask.FromResult<IReadOnlyList<AgentMessage>>(steered ? [] : [User("steer")]),
            followUp: (_, _) => ValueTask.FromResult<IReadOnlyList<AgentMessage>>(followed ? [] : [User("more")]));
        config = With(config, prepare: (_, _) => { steered = true; return ValueTask.FromResult<TurnUpdate?>(null); });
        var followUp = config.GetFollowUpMessages!;
        config = With(config, followUp: async (c, ct) => { var r = await followUp(c, ct); followed = true; return r; });

        var (_, messages) = await Collect(AgentLoop.Start(NewContext(User("prompt")), config));

        Assert.Equal("assistant:call c1,toolResult:c1,user:steer,assistant:a,user:more,assistant:b", Shape(messages));
    }

    [Fact]
    public async Task CancelledStreamKeepsThePartialReply()
    {
        // Cancelled while the reply is still streaming: the partial message is
        // in the context, so it belongs in the result too.
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        StreamFn stream = (model, llm, config, ct) =>
        {
            var s = ProviderStream.Create();
            _ = Task.Run(async () =>
            {
                try
                {
                    await s.EmitAsync(new StreamStartEvent(new AssistantMessage([new TextContent("half")])), ct);
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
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
        var run = Collect(AgentLoop.Start(NewContext(User()), NewRunConfig(stream), cts.Token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        var (_, messages) = await run;

        Assert.Equal("assistant:half", Shape(messages));
    }

    [Fact]
    public async Task ResultMatchesWhatTheContextGained()
    {
        // A stream that cannot even be built yields an error reply that is not
        // back-filled into the context; the result must not invent it.
        var config = NewRunConfig((_, _, _, _) => throw new InvalidOperationException("no network"));
        var ctx = NewContext(User("prompt"));

        var (events, messages) = await Collect(AgentLoop.Start(ctx, config));

        Assert.Equal(ctx.Messages.Skip(1), messages);
        Assert.Equal(StopReasons.Error, events.OfType<TurnEndEvent>().Single().Message.StopReason);
    }

    // With returns a copy of config with the given hooks set.
    private static RunConfig With(
        RunConfig config,
        Func<AgentContext, CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? followUp = null,
        Func<CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? steering = null,
        Func<AgentContext, CancellationToken, ValueTask<TurnUpdate?>>? prepare = null,
        Func<AgentContext, CancellationToken, ValueTask<bool>>? shouldStop = null) => new()
    {
        Loop = config.Loop,
        Batch = config.Batch,
        GetFollowUpMessages = followUp ?? config.GetFollowUpMessages,
        GetSteeringMessages = steering ?? config.GetSteeringMessages,
        PrepareNextTurn = prepare ?? config.PrepareNextTurn,
        ShouldStopAfterTurn = shouldStop ?? config.ShouldStopAfterTurn,
        EventBuffer = config.EventBuffer,
    };
}
