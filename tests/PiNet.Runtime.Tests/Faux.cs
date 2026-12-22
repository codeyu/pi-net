// The faux provider (like pi's providers/faux.ts) and the helpers around it.
// Shared by the runtime tests and, as linked source, by the CLI and TUI tests.

using System.Text.Json;

namespace PiNet.Runtime.Tests;

internal static class Faux
{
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

    // A small multi-turn transcript: prompt, reply with a tool call, tool
    // result, final reply.
    internal static List<Message> SampleMessages() =>
    [
        new UserMessage([new TextContent("read main.go")]),
        new AssistantMessage([new TextContent("Reading it."), new ToolCallContent("call-1", "read", JsonDocument.Parse("""{"path":"main.go"}""").RootElement.Clone())])
        {
            StopReason = StopReasons.ToolUse,
        },
        new ToolResultMessage("call-1", "read", [new TextContent("package main")]),
        new AssistantMessage([new TextContent("It is package main.")]) { StopReason = StopReasons.EndTurn },
    ];
}
