// Tests for hooks in the whole command (group 12): where they are written, whose they
// are, and that they reach every way to run a tool.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Cli.Tests;

public sealed class UserHooksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-uh-").FullName;
    private readonly List<JsonNode> _requests = [];

    public UserHooksTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "home"));
        Directory.CreateDirectory(Path.Combine(_dir, ".pinet"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "hello");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Own(string toml) => File.WriteAllText(Path.Combine(_dir, "home", "config.toml"), toml);

    private void Project(string toml) => File.WriteAllText(Path.Combine(_dir, ".pinet", "hooks.toml"), toml);

    private static string Hook(string ev, string command, string matcher = "read") => $"[[hooks.{ev}]]\nmatcher = \"{matcher}\"\ncommand = '{command}'\n";

    private bool Exists(string file) => File.Exists(Path.Combine(_dir, file));

    private static string Tool(string name, object args) => JsonSerializer.Serialize(new
    {
        tool_calls = new[] { new { index = 0, id = "c1", function = new { name, arguments = JsonSerializer.Serialize(args) } } },
    });

    private static readonly string Read = Tool("read", new { path = "a.txt" });

    private static readonly string Done = JsonSerializer.Serialize(new { content = "done" });

    private async Task<(int Code, string Stdout, string Stderr)> Run(string[] args, string[] replies, Func<InteractiveSetup, int>? interactive = null)
    {
        using var server = new System.Net.HttpListener();
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            server.Prefixes.Add($"http://localhost:{((System.Net.IPEndPoint)probe.LocalEndpoint).Port}/");
        }
        server.Start();
        var serving = Task.Run(async () =>
        {
            foreach (var delta in replies)
            {
                var http = await server.GetContextAsync();
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    _requests.Add(JsonNode.Parse(await body.ReadToEndAsync())!);
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + delta + "}]}\n\ndata: [DONE]\n\n");
            }
        });
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var code = await CliApp.RunAsync(["--base-url", server.Prefixes.Single(), .. args], stdout, stderr, _dir,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null), timeout.Token,
            interactive: interactive, home: Path.Combine(_dir, "home"), skills: Path.Combine(_dir, "skills"), getEnv: _ => null);
        if (code == 0)
        {
            await serving.WaitAsync(timeout.Token);
        }
        return (code, stdout.ToString(), stderr.ToString());
    }

    private string ToolResult(int request) => (string)_requests[request]["messages"]!.AsArray()[^1]!["content"]!;

    [Fact]
    public async Task OwnHooksRunWithAPrompt()
    {
        Own(Hook("PreToolUse", "cat > pre.json") + Hook("PostToolUse", "echo looks fine >&2; exit 2"));

        var (code, stdout, stderr) = await Run(["-p", "go"], [Read, Done]);

        Assert.Equal((0, "done"), (code, stdout.Trim()));
        Assert.Contains("[a hook of the user, after this call] looks fine", ToolResult(1));
        Assert.Equal("pinet: PostToolUse hook (echo looks fine >&2; exit 2): looks fine", stderr.Trim());
        var id = (string)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "pre.json")))!["session_id"]!;
        Assert.True(File.Exists(Path.Combine(_dir, "home", "sessions", id + ".jsonl")), id);
    }

    [Fact]
    public async Task HooksNeitherGetNorShowTheKeyOfTheModel()
    {
        const string Name = "OPENROUTER_API_KEY";
        var before = Environment.GetEnvironmentVariable(Name);
        Environment.SetEnvironmentVariable(Name, "for-the-hook");
        try
        {
            Own(Hook("PreToolUse", "echo \"[$OPENROUTER_API_KEY]\" > key.txt") + Hook("PostToolUse", "echo found fake-key-123456 >&2; exit 2"));
            await Run(["-p", "go"], [Read, Done]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, before);
        }

        Assert.True(File.ReadAllText(Path.Combine(_dir, "key.txt")).Trim() == "[]");
        Assert.Contains("found [REDACTED", ToolResult(1));
    }

    [Fact]
    public async Task ASubAgentOfTheScreenHasTheHooksToo()
    {
        Own(Hook("PreToolUse", "exit 2"));

        await Run(["--approve"], [Tool("task", new { description = "d", prompt = "p" }), Read, Done, Done], setup =>
        {
            Conversation.NewRunFn(setup)("go", () => []).DrainAsync(_ => { }).GetAwaiter().GetResult();
            return 0;
        });

        Assert.Contains("blocked by a hook of the user", ToolResult(2));
    }

    [Fact]
    public async Task AFolderThatIsNotTrustedRunsNothing()
    {
        Project(Hook("PreToolUse", "touch ran"));

        var (code, _, stderr) = await Run(["-p", "go"], [Read, Done]);

        Assert.Equal(0, code);
        Assert.False(Exists("ran"));
        Assert.Contains("this folder came with 1 hook", stderr);
        Assert.Contains("have not trusted", stderr);
    }

    [Fact]
    public async Task ATrustedFolderHasItsHooksAfterTheUsersOwn()
    {
        Own(Hook("PreToolUse", "echo own >> order.txt"));
        Project(Hook("PreToolUse", "echo project >> order.txt"));

        var (_, _, stderr) = await Run(["--approve", "-p", "go"], [Read, Done]);

        Assert.Equal(["own", "project"], File.ReadAllLines(Path.Combine(_dir, "order.txt")));
        Assert.Equal("", stderr);
    }

    [Fact]
    public async Task ASubAgentHasTheHooksToo()
    {
        Own(Hook("PreToolUse", "echo not for you >&2; exit 2") + Hook("PostToolUse", "exit 7", "find"));

        var (_, _, stderr) = await Run(["-p", "go"], [Tool("task", new { description = "d", prompt = "p" }), Read, Tool("find", new { glob = "*" }), Done, Done]);

        Assert.Contains("blocked by a hook of the user: not for you", ToolResult(2));
        Assert.Contains("PostToolUse hook (exit 7): failed", stderr);
    }

    [Theory]
    [InlineData("[[hooks.PreTooluse]]\ncommand = \"x\"", "there is no such event")]
    [InlineData("[[hooks.PreToolUse]]\nmatcher = \"read\"", "needs a command")]
    [InlineData("[[hooks.PreToolUse]]\ncommand = \" \"", "needs a command")]
    [InlineData("[hooks.PreToolUse]\ncommand = \"x\"", "needs two brackets")]
    [InlineData("[[hooks.PreToolUse]]\ncommand = \"x\"\nmatcher = \"web(\"", "matcher cannot be used")]
    [InlineData("[[hooks.PreToolUse]]\ncommand = \"x\"\ntimeout = 0", "seconds from 1 to 3600")]
    [InlineData("[[hooks.PreToolUse]]\ncommand = \"x\"\ntimout = 5", "unknown setting \"hooks.PreToolUse.timout\"")]
    public async Task AMistakeEndsPinetBeforeItStarts(string toml, string expected)
    {
        Own(toml);
        var (code, _, stderr) = await Run(["-p", "go"], []);

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains(expected, stderr);
    }

    [Fact]
    public async Task TheFileOfAFolderCanOnlyHoldHooks()
    {
        Project("model = \"other\"\n" + Hook("PreToolUse", "touch ran"));

        var trusted = await Run(["--approve", "-p", "go"], []);
        var other = await Run(["-p", "go"], [Read, Done]);

        Assert.Equal(CliApp.ExitUsage, trusted.Code);
        Assert.Contains("only hooks belong in this file", trusted.Stderr);
        Assert.Equal(0, other.Code);
        Assert.Contains("the hooks of this folder cannot be used", other.Stderr);
        Assert.False(Exists("ran"));
    }

    [Fact]
    public void TimeoutAndMatcherAreRead()
    {
        var hooks = Configuration.Parse("[[hooks.PreToolUse]]\ncommand = \"a\"\n[[hooks.PreToolUse]]\ncommand = \"b\"\nmatcher = \"bash\"\ntimeout = 5").Hooks!;

        Assert.Equal([new("PreToolUse", "a"), new Hook("PreToolUse", "b") { Matcher = "bash", Timeout = TimeSpan.FromSeconds(5) }], hooks);
        Assert.Equal(60, hooks[0].Timeout.TotalSeconds);
        // Notepad ends lines with \r\n, which is not for bash.
        Assert.Equal("a\nb", Configuration.Parse("[[hooks.PreToolUse]]\r\ncommand = '''\r\na\r\nb'''\r\n").Hooks![0].Command);
    }

    [Fact]
    public async Task TheUserSeesTheHooksAndTrustSwitchesThemOn()
    {
        Own(Hook("PreToolUse", "echo own", "Reed"));
        Project(Hook("PostToolUse", "touch ran", "read"));
        var said = new List<string>();
        IReadOnlyList<string> notices = [];

        await Run([], [Read, Done], setup =>
        {
            notices = setup.Notices;
            said.Add(UserLine.Read("/hooks", setup.Slash).Text);
            UserLine.Read("/trust once", setup.Slash);
            said.Add(UserLine.Read("/hooks", setup.Slash).Text);
            Conversation.NewRunFn(setup)("go", () => []).DrainAsync(_ => { }).GetAwaiter().GetResult();
            return 0;
        });

        Assert.Contains(notices, n => n.Contains("this folder came with 1 hook,"));
        Assert.Contains(notices, n => n.Contains("is for \"Reed\", and there is no such tool"));
        Assert.Equal("PreToolUse  Reed: echo own\nfrom this folder, NOT running, because it is not trusted:\nPostToolUse  read: touch ran", said[0]);
        Assert.Contains("\nfrom this folder:\n", said[1]);
        Assert.True(Exists("ran"));
    }

    private static string At(string moment, string command) => $"[[hooks.{moment}]]\ncommand = '''{command}'''\n";

    private JsonNode Json(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, file)))!;

    private static (List<AgentEvent> Events, Exception? Error) Drain(StartedRun run)
    {
        var events = new List<AgentEvent>();
        var error = run.DrainAsync(events.Add).GetAwaiter().GetResult();
        return (events, error);
    }

    [Fact]
    public async Task WhatHooksSayBeforeTheFirstRequestGoesWithIt()
    {
        Own(At("SessionStart", "cat > start.json; echo on branch main") + At("UserPromptSubmit", "cat > prompt.json; echo '{\"additionalContext\":\"it is Monday\"}'"));

        var (code, _, stderr) = await Run(["-p", "go"], [Done]);

        Assert.Equal((0, ""), (code, stderr));
        Assert.Equal(("startup", "go"), ((string)Json("start.json")["source"]!, (string)Json("prompt.json")["prompt"]!));
        var sent = _requests[0]["messages"]!.ToJsonString();
        Assert.Contains("for this session: on branch main", sent);
        Assert.Contains("about the message above: it is Monday", sent);
        Assert.True(sent.IndexOf("Monday", StringComparison.Ordinal) > sent.IndexOf("\"go\"", StringComparison.Ordinal), sent);

        await Run(["--continue", "-p", "more"], [Done]);
        Assert.Equal("resume", (string)Json("start.json")["source"]!);
    }

    [Theory]
    [InlineData("echo no names >&2; exit 2", "your message was not sent: blocked by a hook: no names")]
    [InlineData("exit 7", "a hook has to allow it, and it failed")]
    public async Task APromptThatIsRefusedIsNotSent(string command, string expected)
    {
        Own(At("UserPromptSubmit", command));

        var (code, _, stderr) = await Run(["-p", "go"], []);

        Assert.NotEqual(0, code);
        Assert.Contains(expected, stderr);
        Assert.Empty(_requests);
        Assert.Empty(Sessions());
    }

    private string[] Sessions() =>
        Directory.Exists(Path.Combine(_dir, "home", "sessions")) ? Directory.GetFiles(Path.Combine(_dir, "home", "sessions"), "*.jsonl") : [];

    [Fact]
    public async Task TheScreenHasStopAndResumeToo()
    {
        Own(At("SessionStart", "cat > start.json") + At("Stop", "if [ ! -e ok ]; then touch ok; echo the tests fail >&2; exit 2; fi"));
        List<AgentEvent> events = [];
        int Go(InteractiveSetup setup)
        {
            events = Drain(Conversation.NewRunFn(setup)("go", () => [])).Events;
            return 0;
        }

        await Run([], [Done, Done], Go);
        Assert.Contains(events.OfType<ReminderEvent>(), e => e.Message.Text.Contains("the tests fail"));
        Assert.Equal("startup", (string)Json("start.json")["source"]!);

        await Run(["--continue"], [Done], Go);
        Assert.Equal("resume", (string)Json("start.json")["source"]!);
    }

    [Fact]
    public async Task ARefusedPromptDoesNotGoOutWithTheNextOne()
    {
        Own(At("SessionStart", "echo greeting") + At("UserPromptSubmit", "read -r l; case \"$l\" in *private*) exit 2 ;; *slow*) touch slow; sleep 15 ;; esac"));
        Exception? refused = null, stopped = null;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Run([], [Done, Done], setup =>
        {
            var run = Conversation.NewRunFn(setup);
            refused = Drain(run("private thing", () => [])).Error;
            var slow = run("slow thing", () => []);
            slow.Cancel.CancelAfter(1500);
            stopped = Drain(slow).Error;
            Assert.Empty(Sessions());
            Drain(run("fine", () => []));
            Drain(run("again", () => []));
            return 0;
        });

        Assert.Contains("not sent", refused!.Message);
        Assert.True(Exists("slow"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"{watch.Elapsed}");
        Assert.Equal(2, _requests.Count);
        var sent = _requests[1]["messages"]!.ToJsonString();
        Assert.DoesNotContain("private thing", sent);
        Assert.DoesNotContain("slow thing", sent);
        Assert.Contains("fine", sent);
        Assert.Equal(2, sent.Split("greeting").Length); // the first request takes it along, and only that one
    }

    [Fact]
    public async Task MessagesDuringARunAreAskedAboutToo()
    {
        Own(At("UserPromptSubmit", "read -r l; case \"$l\" in *private*) echo hush >&2; exit 2 ;; *also*) echo noted ;; esac"));
        List<AgentEvent> events = [];

        await Run([], [Read, Done], setup =>
        {
            var waiting = new Queue<Prompt[]>([["private thing", "also this"]]);
            events = Drain(Conversation.NewRunFn(setup)("go", () => waiting.TryDequeue(out var next) ? next : [])).Events;
            return 0;
        });

        var sent = _requests[1]["messages"]!.ToJsonString();
        Assert.DoesNotContain("private", sent);
        Assert.Contains("also this", sent);
        Assert.Contains("about the message above: noted", sent);
        Assert.Contains(events.OfType<HookEvent>(), e => e.Text == "it was not sent: blocked by a hook: hush");
    }

    [Fact]
    public async Task AQuestionOnTheSideIsAskedAboutToo()
    {
        Own(At("UserPromptSubmit", "read -r l; case \"$l\" in *private*) echo hush >&2; exit 2 ;; *) echo noted ;; esac"));
        (List<AgentEvent> Events, Exception? Error) refused = ([], null);

        await Run([], [Done], setup =>
        {
            refused = Drain(setup.Asides.Start(setup, "private thing"));
            Drain(setup.Asides.Start(setup, "what is it?"));
            return 0;
        });

        Assert.Equal("your question was not sent", refused.Error?.Message);
        Assert.Contains(refused.Events.OfType<HookEvent>(), e => e.Text.Contains("hush", StringComparison.Ordinal));
        Assert.Contains("about the message above: noted", Assert.Single(_requests)["messages"]!.ToJsonString());
    }

    [Fact]
    public async Task AStopHookSendsTheAgentOn()
    {
        Own(At("Stop", "cat >> stop.json; if [ ! -e ok ]; then touch ok; echo the tests fail >&2; exit 2; fi"));

        var (code, stdout, _) = await Run(["-p", "go"], [Done, JsonSerializer.Serialize(new { content = "fixed" })]);

        Assert.Equal(0, code);
        Assert.Contains("fixed", stdout);
        var last = _requests[1]["messages"]!.AsArray()[^1]!.ToJsonString();
        Assert.Contains("It runs each time you finish", last);
        Assert.Contains("The check says: the tests fail", last);
        var asked = File.ReadAllLines(Path.Combine(_dir, "stop.json")).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal([("done", 0), ("fixed", 1)], asked.Select(a => ((string)a["answer"]!, (int)a["sent_on"]!)));
    }

    [Fact]
    public async Task AStopHookThatIsNeverContentIsStopped()
    {
        Own(At("Stop", "echo never >&2; exit 2"));

        var (code, _, stderr) = await Run(["-p", "go"], [.. Enumerable.Repeat(Done, UserHooks.MaxSentOn + 1)]);

        Assert.Equal(0, code);
        Assert.Equal(6, _requests.Count);
        Assert.Contains("it has sent the agent on 5 times, that is enough. It still says: never", stderr);
    }

    [Fact]
    public async Task AStopHookThatFailsLetsTheAgentStop()
    {
        Own(At("Stop", "exit 7"));

        var (code, _, stderr) = await Run(["-p", "go"], [Done]);

        Assert.Equal((0, 1), (code, _requests.Count));
        Assert.Contains("Stop hook (exit 7): failed", stderr);
    }

    [Fact]
    public async Task ASubAgentHasItsOwnStop()
    {
        Own(At("SubagentStop", "echo sub >> stops.txt; if [ ! -e ok ]; then touch ok; echo look again >&2; exit 2; fi") + At("Stop", "echo main >> stops.txt"));

        await Run(["-p", "go"], [Tool("task", new { description = "d", prompt = "p" }), Done, Done, Done]);

        Assert.Equal(["sub", "sub", "main"], File.ReadAllLines(Path.Combine(_dir, "stops.txt")));
        Assert.Contains("look again", _requests[2]["messages"]!.AsArray()[^1]!.ToJsonString());
    }

    [Fact]
    public async Task ASessionBeginsAndEndsOnce()
    {
        Own(At("SessionStart", "echo start >> log.txt") + At("SessionEnd", "echo end >> log.txt; exit 7"));

        var (_, _, stderr) = await Run([], [Done, Done], setup =>
        {
            var run = Conversation.NewRunFn(setup);
            Drain(run("one", () => []));
            Drain(run("two", () => []));
            return 0;
        });
        Assert.Equal(["start", "end"], File.ReadAllLines(Path.Combine(_dir, "log.txt")));
        Assert.Contains("SessionEnd hook", stderr);

        await Run(["-p", "go"], [Done]);
        Assert.Equal(["start", "end", "start", "end"], File.ReadAllLines(Path.Combine(_dir, "log.txt")));

        await Run([], [], _ => 0); // nothing was asked, so there was no session
        Assert.Equal(4, File.ReadAllLines(Path.Combine(_dir, "log.txt")).Length);
    }

    [Fact]
    public async Task AQuestionIsAnnounced()
    {
        Own(At("Notification", "cat > asks.json"));

        await Run([], [Tool("write", new { path = "b.txt", content = "x" }), Done], setup =>
        {
            Conversation.NewRunFn(setup)("go", () => []).DrainAsync(ev =>
            {
                if (ev is ToolApprovalEvent asks)
                {
                    // The question is there while the hook runs; it is answered afterwards.
                    SpinWait.SpinUntil(() => Exists("asks.json") && new FileInfo(Path.Combine(_dir, "asks.json")).Length > 0, 10_000);
                    asks.Answer.TrySetResult(ToolApproval.No);
                }
            }).GetAwaiter().GetResult();
            return 0;
        });

        Assert.Equal("pinet asks whether it may use write", (string)Json("asks.json")["message"]!);
    }

    [Fact]
    public async Task HooksWithoutAToolAreListedWithoutOne()
    {
        Own(At("Stop", "make test"));
        var said = "";
        IReadOnlyList<string> notices = [];

        await Run([], [], setup =>
        {
            notices = setup.Notices;
            said = UserLine.Read("/hooks", setup.Slash).Text;
            return 0;
        });

        Assert.Equal("Stop: make test", said);
        Assert.DoesNotContain(notices, n => n.Contains("no such tool"));
    }

    [Fact]
    public void OnlyHooksOfToolsHaveAMatcher()
    {
        var e = Assert.Throws<ConfigException>(() => Configuration.Parse("[[hooks.Stop]]\ncommand = \"a\"\nmatcher = \"bash\""));
        Assert.Contains("a matcher chooses tools, and Stop has none", e.Message);
        Assert.Equal(10, Configuration.Parse("[[hooks.SessionEnd]]\ncommand = \"a\"").Hooks![0].Timeout.TotalSeconds);
    }

    [Fact]
    public async Task WithoutHooksTheCommandSaysHowToGetThem()
    {
        var said = "";
        await Run([], [], setup =>
        {
            said = UserLine.Read("/hooks", setup.Slash).Text;
            return 0;
        });

        Assert.StartsWith("no hooks.", said);
    }
}
