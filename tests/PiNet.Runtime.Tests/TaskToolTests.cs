// Tests for the task tool (#454; Go: internal/runtime/task_test.go and
// subagent_progress_test.go): a real parent loop and real sub-agents over
// FauxProvider.

using System.Text.Json;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class TaskToolTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static JsonElement Args(string prompt) => JsonSerializer.SerializeToElement(new { description = "a task", prompt });

    private static string TextOf(IEnumerable<Content> content) => string.Concat(content.OfType<TextContent>().Select(t => t.Text));

    private static SubAgentSpec Child(IProvider provider, params IAgentTool[] tools) =>
        new() { Name = "task", Description = "", SystemPrompt = "child", Tools = tools, NewRunConfig = _ => NewRunConfig(provider, tools) };

    private static ToolCallContent Call(string id, string prompt) => new(id, "task", Args(prompt));

    [Fact]
    public async Task ReportsComeBackInTheOrderOfTheCalls()
    {
        // The first one can only finish after the second has: they work side by side.
        var second = new TaskCompletionSource();
        var children = new Queue<SubAgentSpec>(
        [
            Child(new FauxProvider(ToolCallTurn("1", "wait", "{}"), TextTurn("report 1")), new ExecTool("wait", async ct =>
            {
                await second.Task.WaitAsync(Soon, ct);
                return new([]);
            })),
            Child(new FauxProvider(ToolCallTurn("1", "go", "{}"), TextTurn("report 2")), new ExecTool("go", _ =>
            {
                second.TrySetResult();
                return Task.FromResult(new AgentToolResult([]));
            })),
        ]);
        var parent = new FauxProvider(ToolCallsTurn(StopReasons.ToolUse, Call("a", "one"), Call("b", "two")), TextTurn("done"));
        var task = new TaskTool().For(() => { lock (children) { return children.Dequeue(); } });
        var context = new AgentContext { Messages = [new UserMessage([new TextContent("go")])], Tools = [task] };
        var stats = new RunStats();
        var events = new List<AgentEvent>();

        await foreach (var ev in AgentRunner.StartRun(context, NewRunConfig(parent, task)).Events(new CancellationTokenSource(Soon).Token))
        {
            stats.Apply(ev);
            events.Add(ev);
        }

        Assert.Equal(["report 1", "report 2"], context.Messages.OfType<ToolResultMessage>().Select(r => TextOf(r.Content)).Order());
        Assert.Equal(["a", "b"], context.Messages.OfType<ToolResultMessage>().Select(r => r.ToolCallId));
        // Two requests of the parent, two of each sub-agent, and the tools of all.
        Assert.Equal(6, stats.Requests);
        Assert.Equal(["go", "task", "wait"], stats.Tools.Keys);
        // The parent's own turns are its own only.
        Assert.Equal(2, events.OfType<TurnEndEvent>().Count());
    }

    [Fact]
    public async Task OnlySoManyWorkAtOnceOverAllRuns()
    {
        var (now, most, open) = (0, 0, new TaskCompletionSource());
        var listed = new TaskTool(2);
        IAgentTool Run() => listed.For(() => Child(new FauxProvider(ToolCallTurn("1", "work", "{}"), TextTurn("ok")), new ExecTool("work", async _ =>
        {
            var working = Interlocked.Increment(ref now);
            InterlockedMax(ref most, working);
            await open.Task;
            Interlocked.Decrement(ref now);
            return new([]);
        })));
        var (one, other) = (Run(), Run());

        var calls = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? one : other).ExecuteAsync("x", Args("go"), null, default)).ToList();
        while (Volatile.Read(ref now) < 2)
        {
            await Task.Delay(5);
        }
        await Task.Delay(150); // time for a third one to begin, if it could
        open.SetResult();
        await Task.WhenAll(calls).WaitAsync(Soon);

        Assert.Equal(2, most);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var seen = Volatile.Read(ref target); value > seen; seen = Volatile.Read(ref target))
        {
            Interlocked.CompareExchange(ref target, value, seen);
        }
    }

    [Fact]
    public async Task AFailureGivesThePlaceBackAndWaitingCanBeCancelled()
    {
        var failed = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "429" };
        var block = new TaskCompletionSource();
        var children = new Queue<SubAgentSpec>(
        [
            Child(new FauxProvider([new StreamDoneEvent(failed)])),
            Child(new FauxProvider(ToolCallTurn("1", "block", "{}")), new ExecTool("block", async _ => { await block.Task; return new([]); })),
        ]);
        var task = new TaskTool(1).For(children.Dequeue);

        var error = await Assert.ThrowsAsync<SubAgentException>(() => task.ExecuteAsync("1", Args("go"), null, default).WaitAsync(Soon));
        Assert.Contains("429", error.Message);

        var working = task.ExecuteAsync("2", Args("go"), null, default); // gets the place
        using var cancel = new CancellationTokenSource();
        var waiting = task.ExecuteAsync("3", Args("go"), null, cancel.Token);
        Assert.False(waiting.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Soon));
        block.SetResult();
        await working.WaitAsync(Soon);
        Assert.Empty(children);
    }

    [Fact]
    public async Task TheListedToolRunsNothing() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TaskTool().ExecuteAsync("1", Args("go"), null, default));

    [Fact]
    public async Task WhatTheSubAgentEmitsReachesTheParent()
    {
        // As a question to the user does.
        SubAgentSpec spec = new()
        {
            Name = "task", Description = "",
            NewRunConfig = emit => new RunConfig
            {
                Loop = NewRunConfig(new FauxProvider(ToolCallTurn("1", "echo", "{}"), TextTurn("ok"))).Loop,
                Batch = new BatchConfig
                {
                    Executor = new ToolExecutorConfig
                    {
                        Registry = NewRunConfig(new FauxProvider(), EchoTool()).Batch.Executor.Registry,
                        BeforeToolCall = async (call, ct) =>
                        {
                            await emit(new ToolApprovalEvent(call.Id, call.Name, call.Arguments, new()), ct);
                            return null;
                        },
                    },
                },
            },
        };
        var seen = new List<string>();

        await new TaskTool().For(() => spec).ExecuteAsync("1", Args("go"), r => seen.Add(Assert.IsType<SubAgentProgress>(r.Details).Event.EventType), default).WaitAsync(Soon);

        Assert.True(seen.IndexOf(EventTypes.ToolApproval) is var asked and > 0 && asked < seen.IndexOf(EventTypes.ToolExecutionStart), string.Join(",", seen));
    }

    [Fact]
    public async Task StreamJsonHasTheSubAgentsEventsInsideTheCall()
    {
        var task = new TaskTool().For(() => Child(new FauxProvider(ToolCallTurn("1", "echo", "{}"), TextTurn("the report")), EchoTool()));
        var parent = new FauxProvider(ToolCallsTurn(StopReasons.ToolUse, Call("a", "one")), TextTurn("done"));
        var output = new StringWriter();

        await Headless.RunAsync(
            new AgentContext { Messages = [new UserMessage([new TextContent("go")])], Tools = [task] },
            new HeadlessConfig { Run = NewRunConfig(parent, task), Mode = HeadlessMode.StreamJson, Out = output });

        var lines = output.ToString();
        Assert.Contains("""{"type":"tool_execution_update","toolCallId":"a","toolName":"task","event":{"type":"tool_execution_start","toolCallId":"1","toolName":"echo"}}""", lines);
        Assert.Contains("""{"type":"tool_execution_update","toolCallId":"a","toolName":"task","event":{"type":"turn_end","stopReason":"end_turn","text":"the report"}}""", lines);
        Assert.Contains("\"stats\":{\"requests\":4,", lines);
    }
}
