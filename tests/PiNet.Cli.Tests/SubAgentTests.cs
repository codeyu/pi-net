// pi-net tests for sub-agents in the whole command and on screen (group 11). A
// local server stands in for the model and answers by who is asking.

using System.Text.Json;
using System.Text.Json.Nodes;
using PiNet.Cli.Tui;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class SubAgentTests : IDisposable
{
    private const string Key = "fake-key-123456";

    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-sub-").FullName;
    private readonly List<JsonNode> _requests = [];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Tool(string name, object args) => JsonSerializer.Serialize(new
    {
        tool_calls = new[] { new { index = 0, id = "c1", function = new { name, arguments = JsonSerializer.Serialize(args) } } },
    });

    private static string Say(string text) => JsonSerializer.Serialize(new { content = text });

    private static bool IsSub(JsonNode request) => System(request).StartsWith("You are a sub-agent", StringComparison.Ordinal);

    private static string System(JsonNode request) => (string)request["messages"]![0]!["content"]!;

    // Serve answers the main agent and the sub-agent from a list each.
    private async Task Serve(global::System.Net.HttpListener server, Queue<string> main, Queue<string> sub)
    {
        while (main.Count + sub.Count > 0)
        {
            var http = await server.GetContextAsync();
            using (var body = new StreamReader(http.Request.InputStream))
            {
                _requests.Add(JsonNode.Parse(await body.ReadToEndAsync())!);
            }
            http.Response.ContentType = "text/event-stream";
            await using var reply = new StreamWriter(http.Response.OutputStream);
            await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + (IsSub(_requests[^1]) ? sub : main).Dequeue() + "}]}\n\ndata: [DONE]\n\n");
        }
    }

    private async Task<string> Run(string[] args, Queue<string> main, Queue<string> sub, Func<InteractiveSetup, int>? interactive = null)
    {
        using var server = new global::System.Net.HttpListener();
        using (var probe = new global::System.Net.Sockets.TcpListener(global::System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            server.Prefixes.Add($"http://localhost:{((global::System.Net.IPEndPoint)probe.LocalEndpoint).Port}/");
        }
        server.Start();
        var serving = Serve(server, main, sub);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var code = await CliApp.RunAsync(["--base-url", server.Prefixes.Single(), .. args], stdout, stderr, _dir,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? Key : null), timeout.Token,
            interactive: interactive, home: Path.Combine(_dir, "home"), skills: Path.Combine(_dir, "skills"), getEnv: _ => null);

        Assert.True(code == 0, stderr.ToString());
        await serving.WaitAsync(timeout.Token);
        return stdout.ToString();
    }

    private static readonly object Task1 = new { description = "look at notes", prompt = "read notes.txt" };

    [Fact]
    public async Task ASubAgentSetsNoReminders()
    {
        await Run([], new([Tool("task", Task1), Say("done")]), new([Say("report")]), setup =>
        {
            Conversation.NewRunFn(setup)("go", () => []).DrainAsync(_ => { }).GetAwaiter().GetResult();
            return 0;
        });

        Assert.Contains("schedule_create", _requests[0]["tools"]!.ToJsonString());
        Assert.True(IsSub(_requests[1]));
        Assert.DoesNotContain("schedule_", _requests[1]["tools"]!.ToJsonString());
    }

    [Fact]
    public async Task ASubAgentKnowsTheFolderButNothingOfTheConversation()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "PROJECT RULE 7");
        Directory.CreateDirectory(Path.Combine(_dir, "skills"));
        File.WriteAllText(Path.Combine(_dir, "skills", "demo.md"), "---\ndescription: for demonstrations\n---\nbody");
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), $"the key is {Key} ok");

        var output = await Run(["--output-format", "stream-json", "--disallowed-tools", "websearch", "-p", "secret of the conversation"],
            new([Tool("task", Task1), Say("done")]), new([Tool("read", new { path = "notes.txt" }), Say("the report")]));

        Assert.Equal([false, true, true, false], _requests.Select(IsSub));
        var (main, sub) = (_requests[0], _requests[1]);
        Assert.Contains("PROJECT RULE 7", System(sub));
        Assert.Contains(Path.GetFileName(_dir), System(sub));
        Assert.DoesNotContain("secret of the conversation", sub.ToJsonString());
        Assert.Contains("for demonstrations", sub["messages"]!.ToJsonString()); // the reminder with the skills
        Assert.Equal((string)main["model"]!, (string)sub["model"]!);

        static string[] Tools(JsonNode request) => [.. request["tools"]!.AsArray().Select(t => (string)t!["function"]!["name"]!)];
        Assert.Contains("task", Tools(main));
        Assert.DoesNotContain("websearch", Tools(sub));
        Assert.Equal(Tools(main).Except(["task", "bash_output", "kill_bash"]), Tools(sub));
        Assert.Contains("run_in_background", main["tools"]!.ToJsonString());
        Assert.DoesNotContain("run_in_background", sub["tools"]!.ToJsonString());

        // Keys are hidden from the sub-agent as well, and only its report goes back.
        Assert.Contains("[REDACTED:OPENROUTER_API_KEY]", _requests[2].ToJsonString());
        Assert.DoesNotContain(Key, _requests[2].ToJsonString());
        Assert.Contains("the report", _requests[3].ToJsonString());
        Assert.DoesNotContain("REDACTED", _requests[3].ToJsonString());
        Assert.Equal(4, (int)JsonNode.Parse(output.Trim().Split('\n')[^1])!["stats"]!["requests"]!);
    }

    [Theory]
    [InlineData(ToolApproval.Once)]
    [InlineData(ToolApproval.No)]
    public async Task ASubAgentAsksToo(ToolApproval answer)
    {
        var state = new TuiState();
        await Run([], new([Tool("task", Task1), Say("done")]), new([Tool("write", new { path = "new.txt", content = "x" }), Say("report")]), setup =>
        {
            Assert.True(state.Submit("go", out _));
            var error = Conversation.NewRunFn(setup)("go", () => []).DrainAsync(ev =>
            {
                state.ApplyEvent(1, ev);
                if (state.Question is { } question)
                {
                    Assert.Equal("write", question.Tool);
                    state.AnswerQuestion(answer);
                }
            }).GetAwaiter().GetResult();
            Assert.Null(error);
            Assert.Contains("used since pinet started: 4 requests", UserLine.Read("/status", setup.Slash).Text);
            return 0;
        });

        Assert.Contains(Path.GetFileName(_dir), System(_requests[1]));
        Assert.Equal(answer == ToolApproval.Once, File.Exists(Path.Combine(_dir, "new.txt")));
        Assert.Contains(state.Transcript, e => e.Text.StartsWith("allow write?\n(sub-agent: look at notes)\nnew.txt\n", StringComparison.Ordinal));
        Assert.Equal(answer == ToolApproval.No, _requests[2].ToJsonString().Contains("did not allow this tool call", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RewindTakesBackWhatASubAgentWrote()
    {
        await Run(["--approve"], new([Tool("task", Task1), Say("done")]), new([Tool("write", new { path = "new.txt", content = "x" }), Say("report")]), setup =>
        {
            Assert.Null(Conversation.NewRunFn(setup)("go", () => []).DrainAsync(_ => { }).GetAwaiter().GetResult());
            Assert.EndsWith("new.txt", Assert.Single(Assert.Single(setup.Session.Files.Turns).Files));
            return 0;
        });
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("", 4)]
    [InlineData("1", 1)]
    [InlineData("16", 16)]
    [InlineData("0", null)]
    [InlineData("17", null)]
    [InlineData("many", null)]
    public void TheNumberAtOnceCanBeSet(string? value, int? expected)
    {
        string? Env(string name) => name == "PINET_MAX_SUBAGENTS" ? value : null;

        if (expected is null)
        {
            Assert.Contains("PINET_MAX_SUBAGENTS", Assert.Throws<ArgumentException>(() => CliApp.SubAgentsAtOnce(Env)).Message);
            return;
        }
        Assert.Equal(expected, CliApp.SubAgentsAtOnce(Env));
    }

    [Fact]
    public async Task AWrongNumberEndsPinetBeforeItStarts()
    {
        var stderr = new StringWriter();

        Assert.Equal(CliApp.ExitUsage, await CliApp.RunAsync(["-p", "x"], new StringWriter(), stderr, _dir, new CredentialStore(getEnvironmentVariable: _ => null), default,
            home: _dir, skills: _dir, getEnv: n => n == "PINET_MAX_SUBAGENTS" ? "x" : null));
        Assert.Contains("PINET_MAX_SUBAGENTS", stderr.ToString());
    }

    // ---- on screen ----

    private static ToolExecutionStartEvent Start(string id, string tool, object args) => new(id, tool, JsonSerializer.SerializeToElement(args));

    private static ToolExecutionUpdateEvent In(string id, AgentEvent ev) => new(id, "task", new AgentToolResult([]) { Details = new SubAgentProgress(ev) });

    private static ToolExecutionEndEvent End(string id, string text) => new(id, "task", new([new TextContent(text)]), false);

    // Two side by side; the sub-agents' own calls have the same ids as the tasks.
    private static readonly AgentEvent[] TwoTasks =
    [
        Start("a", "task", new { description = "first", prompt = "p" }),
        Start("b", "task", new { description = "second", prompt = "p" }),
        In("a", Start("a", "read", new { path = "a.txt" })),
        In("a", new ToolExecutionEndEvent("a", "read", new([new TextContent("NOT SHOWN")]), false)),
        In("a", new TurnEndEvent(new AssistantMessage([new TextContent("NOT SHOWN")]), [])),
        In("b", Start("b", "grep", new { pattern = "x" })),
        In("a", Start("c", "read", new { path = "b.txt" })),
    ];

    [Fact]
    public void TheCallShowsWhatItsSubAgentDoes()
    {
        var state = new TuiState();
        Assert.True(state.Submit("go", out _));
        foreach (var ev in TwoTasks)
        {
            state.ApplyEvent(1, ev);
        }

        Assert.Equal([("task first", 2, "read b.txt"), ("task second", 1, "grep x")],
            state.Transcript.Skip(1).Select(e => (e.Text, e.SubCalls, e.SubCall)));

        static string[] Rows(TranscriptEntry entry, int width) =>
            [.. ToolCard.Call(entry, expanded: false, width, TuiTheme.Build(ThemeMode.Dark)).Select(r => string.Concat(r.Select(s => s.Text)))];
        Assert.Equal(["task first", "2 tool calls · read b.txt"], Rows(state.Transcript[1], 40));
        Assert.Equal("1 tool call …", Rows(state.Transcript[2], 13)[1].Replace(" ·…", " …"));

        state.ApplyEvent(1, End("a", "the report"));
        Assert.Equal(["ToolCall: task first", "ToolResult: the report", "ToolCall: task second"], state.Transcript.Skip(1).Select(e => $"{e.Kind}: {e.Text}"));
        Assert.Equal(["task first", "2 tool calls"], Rows(state.Transcript[1], 40));
        // After the end nothing changes any more.
        state.ApplyEvent(1, In("a", Start("d", "read", new { path = "late.txt" })));
        Assert.Equal(["task first", "2 tool calls"], Rows(state.Transcript[1], 40));
    }

    [Fact]
    public void AProviderThatUsesAnIdAgainStartsTheCountAnew()
    {
        var state = new TuiState();
        Assert.True(state.Submit("go", out _));
        foreach (var ev in (AgentEvent[])[.. TwoTasks, End("a", "r"), End("b", "r"), .. TwoTasks[..3]])
        {
            state.ApplyEvent(1, ev);
        }

        Assert.Equal(1, state.Transcript.Last(e => e.Text == "task first").SubCalls);
    }
}
