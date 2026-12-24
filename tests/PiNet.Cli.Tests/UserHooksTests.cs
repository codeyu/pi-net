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
