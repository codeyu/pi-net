// Tests for the user's commands before and after tool calls (group 12). They run in a
// real bash.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.AgentTool.Tests;

public sealed class HooksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-hooks-").FullName;
    private readonly List<AgentEvent> _events = [];
    private readonly List<string> _ran = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Hook Pre(string command, string matcher = "") => new(HookEvents.PreToolUse, command) { Matcher = matcher };

    private static Hook Post(string command, string matcher = "") => new(HookEvents.PostToolUse, command) { Matcher = matcher };

    private sealed class Tool(string name, Func<JsonElement, string> run) : IAgentTool
    {
        public string Name => name;
        public string Description => "";
        public JsonElement Schema { get; } = JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"command":{"type":"string"},"path":{"type":"string"}},"additionalProperties":false}""");
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;
        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentToolResult([new TextContent(run(args))]));
    }

    private HookDispatcher Hooks(IReadOnlyList<Hook> hooks, string[]? hidden = null) =>
        new(new HookRunner { Dir = _dir, HiddenEnvironment = hidden ?? [] }, () => hooks, text => text.Replace("SECRET", "***")) { SessionId = "s-1" };

    private async Task<ToolResultMessage> Call(object args, Hook[] hooks, string tool = "bash", Func<JsonElement, string>? run = null,
        BeforeToolCallFunc? ask = null, string[]? hidden = null, CancellationToken ct = default)
    {
        var registry = new ToolRegistry();
        registry.Register(new Tool(tool, a =>
        {
            _ran.Add(a.GetRawText());
            return run?.Invoke(a) ?? "output";
        }));
        var its = Hooks(hooks, hidden);
        var config = new ToolExecutorConfig { Registry = registry, BeforeToolCall = ask, PreToolUse = its.BeforeAsync, PostToolUse = its.AfterAsync, RetryDelays = [] };
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(config, new AgentToolCall("1", tool, JsonSerializer.SerializeToElement(args)), (ev, _) =>
        {
            _events.Add(ev);
            return ValueTask.CompletedTask;
        }, ct);
        return message;
    }

    private static string TextOf(ToolResultMessage message) => string.Concat(message.Content.OfType<TextContent>().Select(t => t.Text));

    private IEnumerable<string> Told => _events.OfType<HookEvent>().Select(e => $"{e.Hook}: {e.Text}");

    private static readonly object Remove = new { command = "rm -rf x" };

    [Theory]
    [InlineData(HookEvents.Stop, """echo '{"additionalContext":"x"}'""", "additionalContext is for")]
    [InlineData(HookEvents.SubagentStop, """echo '{"updatedInput":{}}'""", "updatedInput is for PreToolUse")]
    [InlineData(HookEvents.SessionStart, "echo SECRET >&2; exit 2", "a SessionStart hook cannot stop anything: ***")]
    [InlineData(HookEvents.SessionEnd, "exit 2", "a SessionEnd hook cannot stop anything")]
    [InlineData(HookEvents.Notification, """echo '{"decision":"block"}'""", "a Notification hook cannot stop anything")]
    public async Task WhatAMomentCannotDoIsAnError(string moment, string command, string expected)
    {
        var hooks = Hooks([new(moment, command)]);
        EmitFunc emit = (ev, _) =>
        {
            _events.Add(ev);
            return ValueTask.CompletedTask;
        };

        switch (moment)
        {
            case HookEvents.SessionStart: Assert.Equal("", await hooks.SessionStartAsync("startup", emit, default)); break;
            case HookEvents.SessionEnd: await hooks.SessionEndAsync(emit); break;
            case HookEvents.Notification: await hooks.NotifyAsync("m", emit, default); break;
            default: Assert.Null(await hooks.StopAsync(moment, "a", 0, emit, default)); break;
        }

        Assert.Contains(expected, Assert.Single(Told));
    }

    [Fact]
    public async Task HooksOfOneMomentAddUp()
    {
        var hooks = Hooks([
            new(HookEvents.UserPromptSubmit, "echo one SECRET"), new(HookEvents.UserPromptSubmit, "printf 'two\\r\\nlines\\r\\n'"), new(HookEvents.SessionStart, "echo other"),
            new(HookEvents.Stop, "echo a SECRET >&2; exit 2"), new(HookEvents.Stop, "exit 2"), new(HookEvents.Stop, "echo only talk")]);

        Assert.Equal((null, "one ***\ntwo\nlines"), await hooks.PromptAsync("p", null, default));
        Assert.Equal("a ***\nit gave no reason", await hooks.StopAsync(HookEvents.Stop, "", 0, null, default));
    }

    [Theory]
    [InlineData("", "bash", true)]
    [InlineData("*", "bash", true)]
    [InlineData("bash", "bash", true)]
    [InlineData("Bash", "bash", true)]
    [InlineData("bash", "kill_bash", false)]
    [InlineData("write | edit", "edit", true)]
    [InlineData("write|edit", "read", false)]
    [InlineData("web.*", "websearch", true)]
    [InlineData("bash.*", "kill_bash", false)] // the whole name
    [InlineData("a|b.*", "ab", false)]
    public void AMatcherChoosesTools(string matcher, string tool, bool expected) => Assert.Equal(expected, Pre("x", matcher).Matches(tool));

    [Theory]
    [InlineData("web(")]
    [InlineData(@"(.)\1")] // could take forever, so it is not supported
    public void AMatcherThatCannotBeUsedIsAnError(string matcher) => Assert.ThrowsAny<ArgumentException>(() => Pre("x", matcher).Matches("bash"));

    [Fact]
    public async Task AHookThatSaysNoStopsTheCall()
    {
        var asked = false;
        var result = await Call(Remove, [Pre("if grep -q 'rm -rf'; then echo 'no SECRET rm -rf' >&2; exit 2; fi", "bash")], ask: (_, _) =>
        {
            asked = true;
            return default;
        });

        Assert.Equal((true, "blocked by a hook of the user: no *** rm -rf"), (result.IsError, TextOf(result)));
        Assert.Empty(_ran);
        Assert.False(asked);
        Assert.Empty(_events.OfType<ToolExecutionStartEvent>());
    }

    [Fact]
    public async Task AHookThatSaysNothingLetsTheCallRun()
    {
        var hook = Pre("if grep -q 'rm -rf'; then exit 2; fi; echo checked", "bash");

        var result = await Call(new { command = "ls" }, [hook]);

        Assert.Equal((false, "output"), (result.IsError, TextOf(result)));
        Assert.Empty(Told);
    }

    // What goes wrong is not a yes.
    [Theory]
    [InlineData("jq-is-not-installed .", "it ended with code 127")]
    [InlineData("exit 1", "it ended with code 1")]
    [InlineData("""echo '{"decision":"deny"}'""", "not \"deny\"")]
    [InlineData("""echo '{"hookSpecificOutput":{"permissionDecision":"deny"}}'""", "hookSpecificOutput")]
    [InlineData("""echo '{"decision":"block"'""", "not understood")]
    [InlineData("""echo '{"additionalContext":"x"}'""", "for PostToolUse")]
    [InlineData("sleep 20", "more than 0.5 seconds")]
    public async Task AHookThatFailsStopsTheCallToo(string command, string why)
    {
        var watch = Stopwatch.StartNew();
        var result = await Call(Remove, [Pre(command) with { Timeout = command.StartsWith("sleep") ? TimeSpan.FromSeconds(0.5) : TimeSpan.FromSeconds(30) }]);

        Assert.True(result.IsError);
        Assert.Contains("it failed, so the call did not run", TextOf(result));
        Assert.Contains(why, TextOf(result));
        Assert.Empty(_ran);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task ABlockCanBeWrittenAsJson()
    {
        Assert.Equal("blocked by a hook of the user: not today", TextOf(await Call(Remove, [Pre("""echo '{"decision":"block","reason":"not today"}'""")])));
        Assert.Equal("blocked by a hook of the user: it gave no reason", TextOf(await Call(Remove, [Pre("exit 2")])));
    }

    // The user must be asked about what will really run.
    [Fact]
    public async Task ChangedArgumentsAreWhatTheUserIsAskedAbout()
    {
        string? asked = null;
        var result = await Call(Remove, [Pre("""echo '{"updatedInput":{"command":"trash x"}}'"""), Pre("""grep -q 'trash x' && echo '{"updatedInput":{"command":"trash x y"}}'""")], ask: (call, _) =>
        {
            asked = call.Arguments.GetRawText();
            return default;
        });

        Assert.Equal("""{"command":"trash x y"}""", asked);
        Assert.Equal([asked!], _ran);
        Assert.Equal(asked, ((JsonElement)Assert.Single(_events.OfType<ToolExecutionStartEvent>()).Args!).GetRawText());
        Assert.Equal("output\n[a hook of the user changed the arguments of this call to {\"command\":\"trash x y\"}]", TextOf(result));
        Assert.Equal(["PreToolUse: changed the arguments of bash", "PreToolUse: changed the arguments of bash"], Told);
    }

    [Fact]
    public async Task TheHookAfterTheCallSeesWhatRan()
    {
        await Call(Remove, [Pre("""echo '{"updatedInput":{"command":"trash x"}}'"""), Post("cat > post.json")]);

        Assert.Equal("trash x", (string)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "post.json")))!["tool_input"]!["command"]!);
    }

    [Fact]
    public async Task ChangedArgumentsMustFitTheTool()
    {
        var result = await Call(Remove, [Pre("""echo '{"updatedInput":{"cmd":"x"}}'""")]);

        Assert.True(result.IsError);
        Assert.Contains("not valid now", TextOf(result));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task AfterACallItsResultGetsWhatTheHooksSay()
    {
        var result = await Call(Remove,
            [Post("echo '2 errors SECRET' >&2; exit 2"), Post("""echo '{"additionalContext":"and a warning"}'"""), Post("echo talk"), Post("echo SECRET >&2; exit 9"), Post("""echo '{"updatedInput":{}}'""")]);

        Assert.False(result.IsError);
        Assert.Equal("output\n[a hook of the user, after this call] 2 errors ***\n[a hook of the user, after this call] and a warning", TextOf(result));
        Assert.Equal(["PostToolUse: 2 errors ***", "PostToolUse: and a warning", "PostToolUse: failed: it ended with code 9: ***", "PostToolUse: failed: updatedInput is for PreToolUse"], Told);
        // The end of the call has it too, for the screen.
        Assert.Contains("2 errors", string.Concat(Assert.Single(_events.OfType<ToolExecutionEndEvent>()).Result.Content.OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task AfterACallThatDidNotRunThereIsNothingToSay()
    {
        await Call(Remove, [Pre("exit 2"), Post("touch ran")]);
        await Call(Remove, [Post("touch ran")], ask: (_, _) => ValueTask.FromResult<BeforeToolCallDecision?>(new() { Block = true }));

        Assert.False(File.Exists(Path.Combine(_dir, "ran")));
    }

    [Fact]
    public async Task TheHookGetsTheCallAndItsResult()
    {
        await Call(new { path = "sub/ü.cs" }, [Pre("cat > pre.json; echo \"$PINET_EVENT $PINET_TOOL $PINET_FILE $PINET_PROJECT_DIR\" > env.txt"), Post("cat > post.json")],
            tool: "write", run: _ => throw new InvalidOperationException("disk full"));

        var folder = Path.GetFullPath(_dir).Replace('\\', '/');
        Assert.Equal($"PreToolUse write {folder}/sub/ü.cs {folder}", File.ReadAllText(Path.Combine(_dir, "env.txt")).Trim());
        var pre = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "pre.json")))!;
        Assert.Equal(["event_type", "session_id", "project_dir", "tool_name", "tool_input"], pre.AsObject().Select(p => p.Key));
        Assert.Equal(("PreToolUse", "s-1", "write", "sub/ü.cs"), ((string)pre["event_type"]!, (string)pre["session_id"]!, (string)pre["tool_name"]!, (string)pre["tool_input"]!["path"]!));
        var post = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "post.json")))!;
        Assert.True((bool)post["is_error"]!);
        Assert.Contains("disk full", (string)post["tool_response"]!);
    }

    [Fact]
    public async Task TheModelIsToldWhenAFormatterChangedTheFile()
    {
        var file = Path.Combine(_dir, "a.cs");
        string Write(JsonElement _)
        {
            File.WriteAllText(file, "int  x;");
            return "written";
        }

        var changed = await Call(new { path = "a.cs" }, [Post("printf 'int x;' > \"$PINET_FILE\"", "write|edit")], tool: "write", run: Write);
        var same = await Call(new { path = "a.cs" }, [Post("cat \"$PINET_FILE\"", "write|edit")], tool: "write", run: Write);

        Assert.Contains("changed the file after this call; read it again", TextOf(changed));
        Assert.Equal("written", TextOf(same));
    }

    [Fact]
    public async Task AHookDoesNotGetTheKeyOfTheModel()
    {
        const string Name = "PINET_TEST_HOOK_KEY";
        Environment.SetEnvironmentVariable(Name, "k");
        try
        {
            await Call(Remove, [Pre($"echo \"[${Name}]\" > key.txt")], hidden: [Name]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, null);
        }

        Assert.Equal("[]", File.ReadAllText(Path.Combine(_dir, "key.txt")).Trim());
    }

    // A hook need not read its input, nor wait for what it starts, nor be brief.
    [Fact]
    public async Task HooksMayBehaveBadly()
    {
        var big = new { command = new string('x', 2_000_000) };
        var watch = Stopwatch.StartNew();

        Assert.Equal("output", TextOf(await Call(big, [Pre("true"), Pre("sleep 15 &")])));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");

        // It never reads: the time limit counts all the same.
        Assert.Contains("more than 0.5 seconds", TextOf(await Call(big, [Pre("sleep 15") with { Timeout = TimeSpan.FromSeconds(0.5) }])));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"{watch.Elapsed}");

        var said = TextOf(await Call(Remove, [Post("head -c 3000000 /dev/zero | tr '\\0' 'e' >&2; exit 2")]));
        Assert.InRange(said.Length, 9_000, 11_000);
    }

    [Fact]
    public async Task AnInterruptedHookIsNotAYes()
    {
        using var cancel = new CancellationTokenSource(300);
        var watch = Stopwatch.StartNew();

        var result = await Call(Remove, [Pre("sleep 20")], ct: cancel.Token);

        Assert.Equal((true, "interrupted before it ran"), (result.IsError, TextOf(result)));
        Assert.Empty(_ran);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task WithoutBashNothingIsAllowed()
    {
        var runner = new HookRunner { Dir = _dir, ShellResolver = () => null };

        Assert.Contains("bash not found", (await runner.RunAsync(Pre("true"), [], new Dictionary<string, string>(), default)).Error);
    }
}
