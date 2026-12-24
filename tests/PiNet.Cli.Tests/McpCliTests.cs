// Tests for MCP servers in the whole of pinet, with a real server
// (JsonRpcTestProgram in PiNet.AgentTool.Tests) and a model that says what it is told.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Cli.Tests;

public sealed class McpCliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-mcpcli-").FullName;
    private readonly List<JsonNode> _requests = [];

    private string Home => Path.Combine(_dir, "home");

    private string LogFile => Path.Combine(_dir, "log.txt");

    public McpCliTests() => Directory.CreateDirectory(Home);

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Program => Path.Combine(
        AppContext.BaseDirectory.Replace("PiNet.Cli.Tests", "PiNet.AgentTool.Tests"), "PiNet.AgentTool.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private void Config(string more = "", string name = "t", string way = "new") => File.AppendAllText(Path.Combine(Home, "config.toml"),
        $"\n[mcp_servers.{name}]\ncommand = '{Program}'\nargs = [\"mcp\", \"{way}\"]\nenv = {{ MCP_LOG = '{LogFile}' }}\n{more}\n");

    private static string Tool(string name, object args) => JsonSerializer.Serialize(new
    {
        tool_calls = new[] { new { index = 0, id = "c-" + name, function = new { name, arguments = JsonSerializer.Serialize(args) } } },
    });

    private static string Say(string text) => JsonSerializer.Serialize(new { content = text });

    private async Task<(int Code, string Error)> Run(string[] args, string[] replies, Func<InteractiveSetup, int>? interactive = null)
    {
        _requests.Clear();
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
        var stderr = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var code = await CliApp.RunAsync(["--base-url", server.Prefixes.Single(), .. args], new StringWriter(), stderr, _dir,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "sk-secret-of-the-test" : null), timeout.Token,
            interactive: interactive, home: Home, skills: Path.Combine(_dir, "skills"), getEnv: _ => null);
        if (code == 0)
        {
            await serving.WaitAsync(timeout.Token);
        }
        return (code, stderr.ToString());
    }

    private static List<string> Ask(InteractiveSetup setup)
    {
        var asked = new List<string>();
        Assert.Null(Conversation.NewRunFn(setup)("go", () => []).DrainAsync(ev =>
        {
            if (ev is ToolApprovalEvent question)
            {
                asked.Add(question.ToolName);
                question.Answer.SetResult(ToolApproval.Once);
            }
        }).GetAwaiter().GetResult());
        return asked;
    }

    private string[] Tools(int request) => [.. (_requests[request]["tools"]?.AsArray() ?? []).Select(t => (string)t!["function"]!["name"]!).Where(n => n.StartsWith("mcp__", StringComparison.Ordinal))];

    private string Last(int request) => (string)_requests[request]["messages"]!.AsArray()[^1]!["content"]!;

    [Fact]
    public async Task TheModelUsesAToolOfAServerAndTheUserIsAsked()
    {
        Config("free_tools = [\"nothing\"]");
        var (code, error) = await Run([], [Tool("mcp__t__echo", new { text = "it is sk-secret-of-the-test" }), Tool("mcp__t__nothing", new { }), Tool("mcp__t__echo", new { }), Say("ok")], setup =>
        {
            Assert.Equal(["mcp__t__echo"], Ask(setup)); // not for the free one, nor for a call without what the schema requires
            return 0;
        });
        Assert.True(code == 0, error);
        Assert.Contains("mcp__t__echo", Tools(0));
        Assert.Contains("it is ", Last(1));
        Assert.DoesNotContain("sk-secret", Last(1));
        Assert.Equal("(no output)", Last(2));
        Assert.Contains("Invalid arguments", Last(3));
    }

    [Fact]
    public async Task TwoServersAndOneThatFailsWorkSideBySide()
    {
        Config();
        Config(name: "other", way: "old");
        File.AppendAllText(Path.Combine(Home, "config.toml"), "\n[mcp_servers.gone]\ncommand = \"no-such-program\"\n");
        var (_, error) = await Run(["-p", "hi"], [Tool("mcp__other__echo", new { text = "x" }), Say("ok")]);
        Assert.Contains("mcp__t__echo", Tools(0));
        Assert.Contains("mcp__other__echo", Tools(0));
        Assert.Equal("x", Last(1));
        Assert.Contains("pinet: MCP server gone: does not work: cannot start \"no-such-program\"", error);
        Assert.Contains("pinet: MCP server t: the tool broken was left out", error);

        await Run([], [], setup =>
        {
            Assert.Contains(setup.Notices, n => n.StartsWith("MCP server gone: does not work", StringComparison.Ordinal));
            var list = setup.Slash.Resolve("/mcp")!.Status!;
            Assert.Contains("tokens in every request\n  mcp__t__echo  says it again\n", list);
            Assert.Matches(@"(?m)^t: runs \(MCP 2026-07-28\), about 1\d\d tokens", list);
            Assert.Contains("other: runs (MCP 2025-03-26)", list);
            Assert.Contains("gone: does not work: cannot start", list);
            return 0;
        });
    }

    [Fact]
    public async Task ToolsOfServersCanBeChosen()
    {
        Config("free_tools = [\"echo\"]");
        await Run(["--allowed-tools", "read,mcp__t__echo", "-p", "hi"], [Say("ok")]);
        Assert.Equal(["mcp__t__echo"], Tools(0));
        await Run(["--allowed-tools", "mcp__t", "--disallowed-tools", "mcp__t__fail", "-p", "hi"], [Say("ok")]);
        Assert.True(Tools(0).Length > 5);
        Assert.DoesNotContain("mcp__t__fail", Tools(0));
        await Run(["--disallowed-tools", "mcp__t__fail"], [], setup =>
        {
            var list = setup.Slash.Resolve("/mcp")!.Status!;
            Assert.Contains("mcp__t__fail  [turned off]", list);
            Assert.Contains("mcp__t__echo  [does not ask]", list);
            return 0;
        });
        await Run(["--allowed-tools", "mcp__t__nothing"], [], setup =>
        {
            Assert.Contains("about 8 tokens", setup.Slash.Resolve("/mcp")!.Status);
            return 0;
        });

        var (code, error) = await Run(["--disallowed-tools", "mcp__t__ehco", "-p", "hi"], []);
        Assert.Equal(2, code);
        Assert.Contains("unknown tool \"mcp__t__ehco\"", error);
    }

    [Theory]
    [InlineData("--no-tools")]
    [InlineData("--allowed-tools", "read")]
    [InlineData("--disallowed-tools", "mcp__t")]
    public async Task AServerThatNobodyCanUseIsNotStarted(params string[] args)
    {
        Config();
        await Run([.. args, "-p", "hi"], [Say("ok")]);
        Assert.Empty(Tools(0));
        Assert.False(File.Exists(LogFile));
        Assert.Equal(2, (await Run([], [])).Code); // nor when pinet does not run at all
        Assert.False(File.Exists(LogFile));
    }

    [Fact]
    public async Task ARuleAboutAServerThatDoesNotStartIsNoError()
    {
        File.WriteAllText(Path.Combine(Home, "config.toml"), "disallowed_tools = [\"mcp__gone__delete\"]\n[mcp_servers.gone]\ncommand = \"no-such-program\"\n");
        await Run(["-p", "hi"], [Say("ok")]);
        Assert.Single(_requests);

        // But if nothing else is allowed there is nothing left, and it says why.
        var (code, error) = await Run(["--allowed-tools", "mcp__gone", "-p", "hi"], []);
        Assert.Equal(2, code);
        Assert.Contains("no-such-program", error);
    }

    [Fact]
    public async Task WithoutServersTheCommandSaysHow() => await Run([], [], setup =>
    {
        Assert.Contains("config.toml", setup.Slash.Resolve("/mcp")!.Status);
        return 0;
    });
}
