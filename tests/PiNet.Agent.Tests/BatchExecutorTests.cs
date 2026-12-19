using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class BatchExecutorTests
{
    // BatchTool is a configurable IAgentTool with an execution mode.
    private sealed class BatchTool(
        string name,
        Func<CancellationToken, AgentToolResult> run,
        ToolExecutionMode mode = ToolExecutionMode.Parallel) : IAgentTool
    {
        public string Name => name;
        public string Description => "batch";
        public JsonElement Schema => default;
        public ToolExecutionMode ExecutionMode => mode;

        // Synchronous body, like a Go tool: whatever run does (sleep, block)
        // happens on the calling thread before the task is returned.
        public Task<AgentToolResult> ExecuteAsync(
            string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            Task.FromResult(run(cancellationToken));
    }

    private static AgentToolResult Text(string text, bool? terminate = null) =>
        new([new TextContent(text)]) { Terminate = terminate };

    private static BatchTool EchoTool(string name, ToolExecutionMode mode, bool terminate) =>
        new(name, _ => Text(name, terminate), mode);

    private static BatchConfig ConfigFor(params IAgentTool[] tools)
    {
        var r = new ToolRegistry();
        foreach (var tool in tools)
        {
            r.Register(tool);
        }
        return new BatchConfig { Executor = new ToolExecutorConfig { Registry = r } };
    }

    private static List<AgentToolCall> CallsFor(params string[] names) =>
        names.Select((n, i) => new AgentToolCall($"c{i}", n, JsonSerializer.Deserialize<JsonElement>("{}"))).ToList();

    private static string TextOf(ToolResultMessage msg) =>
        msg.Content is [TextContent tc, ..] ? tc.Text : "";

    private static Task<(IReadOnlyList<ToolResultMessage> Results, bool Terminate)> Run(
        BatchConfig config, List<AgentToolCall> calls, CancellationToken ct = default) =>
        BatchExecutor.ExecuteToolCallsAsync(config, calls, emit: null, ct);

    // Parallel execution returns results at their source index regardless of
    // completion order.
    [Fact]
    public async Task ParallelPreservesOrder()
    {
        // t0 sleeps longest, t2 shortest — so completion order is reversed, but
        // the result list must still be [t0, t1, t2].
        BatchTool Mk(string name, int delayMs) => new(name, _ =>
        {
            Thread.Sleep(delayMs);
            return Text(name);
        });
        var config = ConfigFor(Mk("t0", 30), Mk("t1", 15), Mk("t2", 1));

        var (results, term) = await Run(config, CallsFor("t0", "t1", "t2"));

        Assert.False(term, "no tool terminates; batch must not terminate");
        Assert.Equal(["t0", "t1", "t2"], results.Select(TextOf));
    }

    // Parallel tools overlap in time — even tools that block their thread.
    [Fact]
    public async Task ParallelRunsConcurrently()
    {
        var gate = new object();
        var running = 0;
        var maxConcurrent = 0;
        using var started = new CountdownEvent(3);
        using var block = new ManualResetEventSlim();

        BatchTool Mk(string name) => new(name, _ =>
        {
            lock (gate)
            {
                running++;
                maxConcurrent = Math.Max(maxConcurrent, running);
            }
            started.Signal();
            block.Wait(TimeSpan.FromSeconds(2)); // hold until all have started (bounded, so a bug fails instead of hanging)
            lock (gate)
            {
                running--;
            }
            return Text(name);
        });
        var config = ConfigFor(Mk("a"), Mk("b"), Mk("c"));

        var release = Task.Run(() =>
        {
            started.Wait(TimeSpan.FromSeconds(5));
            block.Set();
        });
        await Run(config, CallsFor("a", "b", "c"));
        await release;

        Assert.Equal(3, maxConcurrent);
    }

    // One sequential tool serializes the batch; record the order tools ran in.
    [Fact]
    public async Task SequentialWhenAnyToolSequential()
    {
        var order = new List<string>();
        BatchTool Mk(string name, ToolExecutionMode mode) => new(name, _ =>
        {
            lock (order)
            {
                order.Add(name);
            }
            return Text(name);
        }, mode);
        // "b" is sequential → whole batch runs serially in source order.
        var config = ConfigFor(
            Mk("a", ToolExecutionMode.Parallel), Mk("b", ToolExecutionMode.Sequential), Mk("c", ToolExecutionMode.Parallel));

        await Run(config, CallsFor("a", "b", "c"));

        Assert.Equal(["a", "b", "c"], order);
    }

    // The global ForceSequential flag serializes even all-parallel tools.
    [Fact]
    public async Task ForceSequential()
    {
        var order = new List<string>();
        BatchTool Mk(string name) => new(name, _ =>
        {
            lock (order)
            {
                order.Add(name);
            }
            return Text(name);
        });
        var config = ConfigFor(Mk("a"), Mk("b"));
        config.ForceSequential = true;

        await Run(config, CallsFor("a", "b"));

        Assert.Equal(["a", "b"], order);
    }

    [Fact]
    public async Task TerminateOnlyWhenAll()
    {
        // Mixed: one terminates, one does not → batch must NOT terminate.
        var mixed = ConfigFor(EchoTool("term", ToolExecutionMode.Parallel, true), EchoTool("noterm", ToolExecutionMode.Parallel, false));
        var (_, term) = await Run(mixed, CallsFor("term", "noterm"));
        Assert.False(term, "batch with one non-terminating tool must not terminate");

        // All terminate → batch terminates.
        var all = ConfigFor(EchoTool("t1", ToolExecutionMode.Parallel, true), EchoTool("t2", ToolExecutionMode.Parallel, true));
        var (_, term2) = await Run(all, CallsFor("t1", "t2"));
        Assert.True(term2, "batch with all terminating tools must terminate");
    }

    // Cancelling mid-batch fills the remaining calls with aborted error results.
    [Fact]
    public async Task SequentialAbort()
    {
        using var cts = new CancellationTokenSource();
        var first = new BatchTool("first", _ =>
        {
            cts.Cancel(); // abort after the first tool starts
            return Text("first");
        }, ToolExecutionMode.Sequential);
        var config = ConfigFor(first, EchoTool("second", ToolExecutionMode.Sequential, false));

        var (results, _) = await Run(config, CallsFor("first", "second"), cts.Token);

        Assert.Equal(2, results.Count);
        Assert.True(results[1].IsError, "second (post-abort) result must be an error result");
    }

    [Fact]
    public async Task Empty()
    {
        var config = new BatchConfig { Executor = new ToolExecutorConfig { Registry = new ToolRegistry() } };
        var (results, term) = await Run(config, []);
        Assert.Empty(results);
        Assert.False(term);
    }
}
