// This file implements the faux provider (like pi's providers/faux.ts) and the
// loop integration tests that drive the whole agent loop through it — the
// project's primary core test seam (US-002 / Testing Decisions, #16).
//
// Unlike AgentLoopTests, which drives the loop with a coarse StreamFn that
// emits only a terminal StreamDoneEvent, the faux provider is a real IProvider
// whose StreamCompletionAsync replays a *fine-grained* script of
// AssistantMessageEvents (start → text/toolcall deltas → done) — one scripted
// turn per call. It is wired into the loop via AsStreamFn, the real seam, so
// the whole path (message_start / message_update / message_end, the six hooks,
// truncation protection, parallel ordering, and cancellation) is covered end
// to end without mocking any loop-internal function.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiNet.Agent;
using PiNet.Provider.Tests;

namespace PiNet.Agent.Tests;

public class FauxProviderTests
{
    private static readonly JsonElement EmptyArgs = JsonSerializer.SerializeToElement(new { });

    // TextTurn scripts a turn that streams text as start → text delta → done(end_turn).
    internal static AssistantMessageEvent[] TextTurn(string text)
    {
        var partial = new AssistantMessage([]);
        var withText = partial with { Content = [new TextContent(text)] };
        return
        [
            new StreamStartEvent(partial),
            new StreamTextEvent(withText),
            new StreamDoneEvent(withText with { StopReason = StopReasons.EndTurn }),
        ];
    }

    // ToolCallTurn scripts a turn that streams one tool call as
    // start → toolcall delta → done(tool_use).
    internal static AssistantMessageEvent[] ToolCallTurn(string id, string name, string args) =>
        ToolCallsTurn(StopReasons.ToolUse, new ToolCallContent(id, name, JsonDocument.Parse(args).RootElement.Clone()));

    internal static AssistantMessageEvent[] ToolCallsTurn(string stopReason, params ToolCallContent[] calls)
    {
        var withCalls = new AssistantMessage([.. calls]);
        return
        [
            new StreamStartEvent(new AssistantMessage([])),
            new StreamToolCallEvent(withCalls),
            new StreamDoneEvent(withCalls with { StopReason = stopReason }),
        ];
    }

    /// <summary>
    /// FauxProvider is a real IProvider that replays one scripted turn per
    /// StreamCompletionAsync call, in order. It records every request so tests
    /// can assert what the loop actually sent. Once the script is exhausted it
    /// replays a plain end_turn turn.
    /// </summary>
    internal sealed class FauxProvider(params AssistantMessageEvent[][] turns) : IProvider
    {
        private readonly Lock _gate = new();
        private readonly List<CompletionRequest> _requests = [];

        public string Name { get; init; } = "faux";

        public IReadOnlyList<Model> Models { get; init; } = [new Model { Provider = "faux", Id = "faux" }];

        // Delay optionally slows each emit, so a test can cancel mid-stream.
        public TimeSpan Delay { get; init; }

        // Cancelled completes when the provider's own work saw the token cancel.
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount
        {
            get { lock (_gate) { return _requests.Count; } }
        }

        public CompletionRequest RequestAt(int i)
        {
            lock (_gate) { return _requests[i]; }
        }

        public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken)
        {
            AssistantMessageEvent[] turn;
            lock (_gate)
            {
                turn = _requests.Count < turns.Length ? turns[_requests.Count] : TextTurn("");
                _requests.Add(request);
            }
            var stream = ProviderStream.Create();
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var ev in turn)
                    {
                        if (Delay > TimeSpan.Zero)
                        {
                            await Task.Delay(Delay, cancellationToken);
                        }
                        await stream.EmitAsync(ev, cancellationToken);
                    }
                }
                catch (Exception e)
                {
                    if (e is OperationCanceledException)
                    {
                        Cancelled.TrySetResult();
                    }
                    stream.SetError(e);
                }
                finally
                {
                    stream.Close();
                }
            }, CancellationToken.None);
            return Task.FromResult(stream);
        }
    }

    // ExecTool is a tool whose body is a delegate.
    internal sealed class ExecTool(string name, Func<CancellationToken, Task<AgentToolResult>> run) : IAgentTool
    {
        public string Name => name;
        public string Description => "faux seam tool";
        public JsonElement Schema => default;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            run(cancellationToken);
    }

    internal static ExecTool EchoTool(string name = "echo") =>
        new(name, _ => Task.FromResult(new AgentToolResult([new TextContent(name)])));

    // NewRunConfig wires a provider into the loop via AsStreamFn (the real seam)
    // and registers the given tools. No loop-internal function is mocked — only
    // the provider boundary.
    internal static RunConfig NewRunConfig(IProvider provider, params IAgentTool[] tools) => NewRunConfig(provider, tools, null);

    // RunConfig is a class with init-only hooks (not a record), so the hooks are
    // passed in here rather than set with `with`.
    internal static RunConfig NewRunConfig(
        IProvider provider,
        IAgentTool[] tools,
        Func<AgentContext, CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? followUp,
        Func<CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? steering = null,
        Func<AgentContext, CancellationToken, ValueTask<TurnUpdate?>>? prepare = null,
        Func<AgentContext, CancellationToken, ValueTask<bool>>? shouldStop = null)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }
        return new RunConfig
        {
            Loop = new LoopConfig { Model = "faux", Stream = provider.AsStreamFn() },
            Batch = new BatchConfig { Executor = new ToolExecutorConfig { Registry = registry } },
            GetFollowUpMessages = followUp,
            GetSteeringMessages = steering,
            PrepareNextTurn = prepare,
            ShouldStopAfterTurn = shouldStop,
        };
    }

    private static UserMessage User(string text = "") => new(text.Length == 0 ? [] : [new TextContent(text)]);

    private static AgentContext NewContext(params AgentMessage[] messages) => new() { Messages = [.. messages] };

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

    private static int Count(List<AgentEvent> events, string kind) => events.Count(e => e.EventType == kind);

    private static string TextOf(AgentMessage message) =>
        message is AssistantMessage a ? string.Concat(a.Content.OfType<TextContent>().Select(t => t.Text)) : "";

    // --- ports of pigo faux_provider_test.go ------------------------------------

    [Fact]
    public async Task TextToolText()
    {
        var provider = new FauxProvider(
            TextTurn("thinking about it"),                     // turn 1: plain text, no tool
            ToolCallTurn("call-1", "echo", """{"msg":"hello"}"""), // turn 2: tool call
            TextTurn("all done"));                             // turn 3: final text
        // A follow-up injected once moves the loop past the first natural
        // (text-only) turn end into the tool-call turn.
        var served = false;
        var config = NewRunConfig(provider, [EchoTool()], followUp: (_, _) =>
        {
            if (served)
            {
                return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]);
            }
            served = true;
            return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([User("go on")]);
        });

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User("start")), config));

        // Event shape: per-turn message deltas, one tool execution, bracketed by agent_start/agent_end.
        Assert.Equal(EventTypes.AgentStart, events[0].EventType);
        Assert.Equal(EventTypes.AgentEnd, events[^1].EventType);
        Assert.True(Count(events, EventTypes.MessageStart) >= 3);
        Assert.True(Count(events, EventTypes.MessageEnd) >= 3);
        Assert.True(Count(events, EventTypes.MessageUpdate) >= 3);
        Assert.Equal(1, Count(events, EventTypes.ToolExecutionStart));
        Assert.Equal(1, Count(events, EventTypes.ToolExecutionEnd));
        Assert.Equal(3, Count(events, EventTypes.TurnStart));

        // assistant(text) + user(follow-up) + assistant(tool) + toolResult + assistant(text).
        Assert.Equal(5, messages.Count);
        Assert.Equal("thinking about it", TextOf(messages[0]));
        Assert.IsType<UserMessage>(messages[1]);
        Assert.Single(Assert.IsType<AssistantMessage>(messages[2]).ToolCalls());
        var result = Assert.IsType<ToolResultMessage>(messages[3]);
        Assert.Equal("call-1", result.ToolCallId);
        Assert.False(result.IsError);
        Assert.Equal("all done", TextOf(messages[4]));

        Assert.Equal(3, provider.CallCount);
        Assert.Equal("faux", provider.RequestAt(0).Model);
    }

    [Fact]
    public async Task SixHooks()
    {
        var provider = new FauxProvider(
            ToolCallTurn("call-1", "echo", "{}"), // turn 1: tool → after-turn hooks fire
            TextTurn("second"));                  // turn 2: end (after the model swap)
        var fired = new HashSet<string>();
        var stopCalls = 0;
        var config = NewRunConfig(provider, [EchoTool()],
            // No follow-up: the tool-call turn already drives turn 2.
            followUp: (_, _) => { fired.Add("followUp"); return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]); },
            steering: _ => { fired.Add("steering"); return ValueTask.FromResult<IReadOnlyList<AgentMessage>>([]); },
            prepare: (_, _) => { fired.Add("prepare"); return ValueTask.FromResult<TurnUpdate?>(new TurnUpdate { Model = "swapped-model" }); },
            shouldStop: (_, _) => { fired.Add("shouldStop"); stopCalls++; return ValueTask.FromResult(false); });
        config.Loop.Provider = "faux";
        config.Loop.TransformContext = (messages, _) => { fired.Add("transform"); return messages; };
        config.Loop.ConvertToLlm = messages => { fired.Add("convert"); return messages; };
        config.Loop.GetApiKey = (_, _) => { fired.Add("apiKey"); return ValueTask.FromResult("dyn-key"); };

        await Collect(AgentLoop.Start(NewContext(User("hi")), config));

        Assert.Subset(fired, new HashSet<string> { "transform", "convert", "apiKey" });
        Assert.Subset(fired, new HashSet<string> { "followUp", "steering", "prepare", "shouldStop" });
        Assert.NotEqual(0, stopCalls);
        // GetApiKey's dynamic key reached the provider request.
        Assert.Equal("dyn-key", provider.RequestAt(0).Config.ApiKey);
        // PrepareNextTurn swapped the model before turn 2.
        Assert.Equal(2, provider.CallCount);
        Assert.Equal("dyn-key", provider.RequestAt(1).Config.ApiKey);
        Assert.Equal("swapped-model", provider.RequestAt(1).Model);
    }

    [Fact]
    public async Task TruncationProtection()
    {
        // Turn 1: a tool call that arrives truncated. Turn 2: end.
        var provider = new FauxProvider(
            ToolCallsTurn(StopReasons.Length, new ToolCallContent("t1", "echo", EmptyArgs)),
            TextTurn("recovered"));

        var (events, messages) = await Collect(AgentLoop.Start(NewContext(User()), NewRunConfig(provider, EchoTool())));

        Assert.Equal(0, Count(events, EventTypes.ToolExecutionEnd));
        Assert.Contains(messages, m => m is ToolResultMessage { IsError: true, ToolCallId: "t1" });
    }

    [Fact]
    public async Task ParallelOrderingPreserved()
    {
        // Three calls in a fixed order; the tools sleep in reverse so completion
        // order differs from source order.
        var provider = new FauxProvider(
            ToolCallsTurn(StopReasons.ToolUse,
                new ToolCallContent("a0", "slow", EmptyArgs),
                new ToolCallContent("a1", "mid", EmptyArgs),
                new ToolCallContent("a2", "fast", EmptyArgs)),
            TextTurn("done"));
        ExecTool Make(string name, int ms) => new(name, async ct =>
        {
            await Task.Delay(ms, ct);
            return new AgentToolResult([new TextContent(name)]);
        });

        var (_, messages) = await Collect(AgentLoop.Start(NewContext(User()),
            NewRunConfig(provider, Make("slow", 25), Make("mid", 12), Make("fast", 1))));

        Assert.Equal(["a0", "a1", "a2"], messages.OfType<ToolResultMessage>().Select(r => r.ToolCallId));
    }

    [Fact]
    public async Task StreamCancellation()
    {
        var provider = new FauxProvider(TextTurn("never fully delivered")) { Delay = TimeSpan.FromMilliseconds(50) };
        using var cts = new CancellationTokenSource();
        var stream = AgentLoop.Start(NewContext(User()), NewRunConfig(provider), cts.Token);

        // Read the first event, then cancel while the provider is still streaming.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = stream.Events(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await events.MoveNextAsync());
        cts.Cancel();
        // Draining must terminate, not hang.
        while (await events.MoveNextAsync())
        {
        }
        await events.DisposeAsync();

        // A set result is acceptable; if the result is an error it must be the cancellation.
        try
        {
            await stream.ResultAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // --- pi-net additions -----------------------------------------------------------

    [Fact]
    public async Task UpdatesCarryThePartialMessage()
    {
        // The fine-grained script is what makes this observable: message_update
        // carries the provider's partial snapshot and the event that produced it.
        var provider = new FauxProvider(TextTurn("hello"));

        var (events, _) = await Collect(AgentLoop.Start(NewContext(User()), NewRunConfig(provider)));

        var update = Assert.Single(events.OfType<MessageUpdateEvent>());
        Assert.Equal("hello", TextOf(update.Message!));
        Assert.IsType<StreamTextEvent>(update.AssistantMessageEvent);
    }

    [Fact]
    public async Task EachRequestCarriesTheGrowingContext()
    {
        var provider = new FauxProvider(ToolCallTurn("c1", "echo", "{}"), TextTurn("done"));

        await Collect(AgentLoop.Start(NewContext(User("go")), NewRunConfig(provider, EchoTool())));

        Assert.Equal(["user"], provider.RequestAt(0).Context.Messages.Select(m => m.Role));
        Assert.Equal(["user", "assistant", "toolResult"], provider.RequestAt(1).Context.Messages.Select(m => m.Role));
        Assert.Equal("c1", ((ToolResultMessage)provider.RequestAt(1).Context.Messages[2]).ToolCallId);
    }

    [Fact]
    public async Task CancellationReachesTheProvider()
    {
        // The token the loop hands the provider is the run's token: cancelling
        // the run stops the provider's own work, not just the consumer.
        var provider = new FauxProvider(TextTurn("slow")) { Delay = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource();
        var stream = AgentLoop.Start(NewContext(User()), NewRunConfig(provider), cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var (_, messages) = await Collect(stream);

        Assert.Empty(messages);
        // The loop stops reading on its own; this checks the provider stopped
        // too, instead of streaming for 30 seconds nobody listens to.
        await provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ResolvedThroughTheModelRegistry()
    {
        // The faux provider is a full IProvider: registry → Resolve → AsStreamFn.
        var registry = new ModelRegistry();
        registry.RegisterProvider(new FauxProvider(TextTurn("via registry")));
        var (model, resolved) = registry.Resolve("faux");

        var config = NewRunConfig(resolved);
        config.Loop.Model = model.Id;
        var (_, messages) = await Collect(AgentLoop.Start(NewContext(User()), config));

        Assert.Equal("via registry", TextOf(Assert.Single(messages)));
    }

    // RealProviderThroughTheLoop goes one step past the faux seam: a real
    // OpenAI-compatible provider (article 22) whose HTTP replies are scripted,
    // so encoding, transport, decoding and the loop run together. The second
    // request must carry the tool call and its result in OpenAI's wire shape.
    [Fact]
    public async Task RealProviderThroughTheLoop()
    {
        var replies = new Queue<string>([
            SseFixtures.Lines(
                """{"id":"r1","model":"m","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"echo","arguments":"{}"}}]}}]}""",
                """{"id":"r1","model":"m","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""",
                "[DONE]"),
            SseFixtures.Lines(
                """{"id":"r2","model":"m","choices":[{"index":0,"delta":{"content":"done"}}]}""",
                """{"id":"r2","model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
                "[DONE]"),
        ]);
        var handler = new ScriptedHandler(replies);
        var provider = Providers.Ollama("http://scripted.test", null, new HttpClient(handler));

        var (_, messages) = await Collect(AgentLoop.Start(NewContext(User("go")), NewRunConfig(provider, EchoTool())));

        Assert.Equal(["assistant", "toolResult", "assistant"], messages.Select(m => m.Role));
        Assert.Equal("done", TextOf(messages[2]));
        var second = handler.Bodies[1]["messages"]!.AsArray();
        Assert.Equal("call_1", second[1]!["tool_calls"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(("tool", "call_1", "echo"), (second[2]!["role"]!.GetValue<string>(), second[2]!["tool_call_id"]!.GetValue<string>(), second[2]!["content"]!.GetValue<string>()));
    }

    // ScriptedHandler answers each request with the next SSE body and records
    // the request bodies.
    private sealed class ScriptedHandler(Queue<string> replies) : HttpMessageHandler
    {
        public List<JsonNode> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(replies.Dequeue(), Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
