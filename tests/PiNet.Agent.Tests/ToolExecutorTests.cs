using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class ToolExecutorTests
{
    private delegate Task<AgentToolResult> RunFunc(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken);

    // ExecTool is a configurable IAgentTool for executor tests.
    private sealed class ExecTool(string name, RunFunc run, string schema = "") : IAgentTool
    {
        public string Name => name;
        public string Description => "exec";
        public JsonElement Schema { get; } =
            schema.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(schema);
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(
            string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            run(id, args, onUpdate, cancellationToken);
    }

    private static AgentToolResult Text(string text) => new([new TextContent(text)]);

    private static ToolExecutorConfig NewExecConfig(IAgentTool tool)
    {
        var r = new ToolRegistry();
        r.Register(tool);
        return new ToolExecutorConfig { Registry = r };
    }

    private static string TextOf(ToolResultMessage msg) =>
        msg.Content is [TextContent tc, ..] ? tc.Text : "";

    private static AgentToolCall Call(string name, string? args = null) =>
        new("1", name, args is null ? default : JsonSerializer.Deserialize<JsonElement>(args));

    private static Task<(ToolResultMessage Message, bool Terminate)> Execute(
        ToolExecutorConfig config, AgentToolCall call, EmitFunc? emit = null, CancellationToken ct = default) =>
        ToolExecutor.ExecuteToolCallAsync(config, call, emit, ct);

    // Counts calls instead of throwing: the executor turns any exception from a
    // tool into an error result, so a throwing "must not run" check (Go:
    // t.Fatal) would be swallowed and the test would pass anyway.
    private sealed class RunCounter
    {
        public int Calls;

        public RunFunc Run => (id, args, onUpdate, ct) =>
        {
            Calls++;
            return Task.FromResult(Text("ran"));
        };
    }

    [Fact]
    public async Task Normal()
    {
        var config = NewExecConfig(new ExecTool("echo", (id, args, onUpdate, ct) => Task.FromResult(Text("done"))));

        var events = new List<AgentEvent>();
        var (msg, term) = await Execute(config, Call("echo"), (ev, ct) => { events.Add(ev); return ValueTask.CompletedTask; });

        Assert.False(msg.IsError);
        Assert.Equal("done", TextOf(msg));
        Assert.False(term, "normal result should not terminate");
        Assert.Equal([EventTypes.ToolExecutionStart, EventTypes.ToolExecutionEnd], events.Select(e => e.EventType));
    }

    [Fact]
    public async Task UnknownTool()
    {
        var config = new ToolExecutorConfig { Registry = new ToolRegistry() };
        var (msg, _) = await Execute(config, Call("ghost"));
        Assert.True(msg.IsError);
    }

    [Fact]
    public async Task ValidationFailure()
    {
        const string schema = """{"type":"object","properties":{"n":{"type":"integer"}},"required":["n"],"additionalProperties":false}""";
        var counter = new RunCounter();
        var config = NewExecConfig(new ExecTool("need", counter.Run, schema));
        var (msg, _) = await Execute(config, Call("need", "{}"));
        Assert.True(msg.IsError);
        Assert.Equal(0, counter.Calls); // execute must not run on validation failure
    }

    [Fact]
    public async Task Block()
    {
        var counter = new RunCounter();
        var config = NewExecConfig(new ExecTool("echo", counter.Run));
        config.BeforeToolCall = (call, ct) => ValueTask.FromResult<BeforeToolCallDecision?>(new() { Block = true });
        var (msg, _) = await Execute(config, Call("echo"));
        Assert.True(msg.IsError);
        Assert.Equal(0, counter.Calls); // execute must not run when blocked
    }

    // Go: the tool returns an error. C#: the returned task is faulted.
    [Fact]
    public async Task ToolError()
    {
        var config = NewExecConfig(new ExecTool("boom", (id, args, onUpdate, ct) =>
            Task.FromException<AgentToolResult>(new InvalidOperationException("kaboom"))));
        var (msg, _) = await Execute(config, Call("boom"));
        Assert.True(msg.IsError);
    }

    // Go: the tool panics. C#: ExecuteAsync throws synchronously, before any task
    // exists — a different path from a faulted task, caught by the same try.
    [Fact]
    public async Task PanicRecovered()
    {
        var config = NewExecConfig(new ExecTool("panic", (id, args, onUpdate, ct) => throw new NullReferenceException("oops")));
        var (msg, _) = await Execute(config, Call("panic"));
        Assert.True(msg.IsError);
    }

    [Fact]
    public async Task AfterToolCallOverride()
    {
        var config = NewExecConfig(new ExecTool("echo", (id, args, onUpdate, ct) => Task.FromResult(Text("orig"))));
        config.AfterToolCall = (call, result, isError, ct) => ValueTask.FromResult<AfterToolCallResult?>(new()
        {
            Content = [new TextContent("overridden")],
            IsError = true,
            Terminate = true,
        });
        var (msg, terminate) = await Execute(config, Call("echo"));
        Assert.Equal("overridden", TextOf(msg));
        Assert.True(msg.IsError, "isError override failed");
        Assert.True(terminate, "terminate override failed");
    }

    [Fact]
    public async Task UpdateCallback()
    {
        var config = NewExecConfig(new ExecTool("stream", (id, args, onUpdate, ct) =>
        {
            onUpdate?.Invoke(Text("partial"));
            return Task.FromResult(Text("final"));
        }));
        var updates = 0;
        await Execute(config, Call("stream"), (ev, ct) =>
        {
            if (ev.EventType == EventTypes.ToolExecutionUpdate)
            {
                updates++;
            }
            return ValueTask.CompletedTask;
        });
        Assert.Equal(1, updates);
    }

    [Fact]
    public async Task AbortedContext()
    {
        var counter = new RunCounter();
        var config = NewExecConfig(new ExecTool("echo", counter.Run));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (msg, _) = await Execute(config, Call("echo"), ct: cts.Token);
        Assert.True(msg.IsError);
        Assert.Equal(0, counter.Calls); // execute must not run when already cancelled
    }

    // Not in pigo: the block decision's Content and Details replace the default
    // message (FR-26: a permission system explains the refusal to the model).
    [Fact]
    public async Task BlockWithCustomContent()
    {
        var counter = new RunCounter();
        var config = NewExecConfig(new ExecTool("echo", counter.Run));
        config.BeforeToolCall = (call, ct) => ValueTask.FromResult<BeforeToolCallDecision?>(new()
        {
            Block = true,
            Content = [new TextContent("denied: outside workspace")],
            Details = "policy-7",
        });
        var (msg, _) = await Execute(config, Call("echo"));
        Assert.True(msg.IsError);
        Assert.Equal("denied: outside workspace", TextOf(msg));
        Assert.Equal("policy-7", msg.Details);
        Assert.Equal(0, counter.Calls);
    }
}
