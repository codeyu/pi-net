// Tests for the memories in pinet itself: who may save, what a new conversation knows, and /memory.

using System.Text.Json;
using System.Text.Json.Nodes;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public sealed class MemoryCliTests : IDisposable
{
    private const string Key = "fake-key-123456";
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-memcli-").FullName;
    private readonly List<JsonNode> _requests = [];

    public void Dispose() => Directory.Delete(_dir, true);

    private string Home => Path.Combine(_dir, "home");

    private MemoryStore Store => new(Path.Combine(Home, "memory"), MemoryStore.ProjectOf(_dir));

    private static string Tool(string name, object args) => JsonSerializer.Serialize(new
    {
        tool_calls = new[] { new { index = 0, id = "c-" + name, function = new { name, arguments = JsonSerializer.Serialize(args) } } },
    });

    private static string Say(string text) => JsonSerializer.Serialize(new { content = text });

    private async Task<string> Run(string[] args, string[] replies, Func<InteractiveSetup, int>? interactive = null)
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var code = await CliApp.RunAsync(["--base-url", server.Prefixes.Single(), .. args], new StringWriter(), stderr, _dir,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? Key : null), timeout.Token,
            interactive: interactive, home: Home, skills: Path.Combine(_dir, "skills"), getEnv: _ => null);
        Assert.True(code == 0, stderr.ToString());
        await serving.WaitAsync(timeout.Token);
        return stderr.ToString();
    }

    private static void Say(InteractiveSetup setup, string text, List<ToolApprovalEvent>? asked = null) =>
        Assert.Null(Conversation.NewRunFn(setup)(text, () => []).DrainAsync(ev =>
        {
            if (ev is ToolApprovalEvent question)
            {
                asked?.Add(question);
                question.Answer.SetResult(ToolApproval.Once);
            }
        }).GetAwaiter().GetResult());

    private string[] Tools(int request) => [.. _requests[request]["tools"]!.AsArray().Select(t => (string)t!["function"]!["name"]!).Where(n => n.StartsWith("memory_", StringComparison.Ordinal) || n == "session_search")];

    private string Messages(int request) => _requests[request]["messages"]!.ToJsonString();

    [Fact]
    public async Task WhatIsSavedIsKnownInTheNextConversation()
    {
        List<ToolApprovalEvent> asked = [];
        await Run([], [Tool("memory_save", new { name = "port", description = "the port is 8080", text = "why: 80 is taken" }), Say("ok")], setup =>
        {
            Say(setup, "remember", asked);
            return 0;
        });
        Assert.DoesNotContain("8080", Messages(0));
        Assert.DoesNotContain("from earlier conversations", Messages(1));
        Assert.Equal(["memory_search", "memory_save", "memory_delete", "session_search"], Tools(0));
        Assert.Equal("memory_save", Assert.Single(asked).ToolName);

        asked.Clear();
        await Run([], [Tool("memory_search", new { query = "port" }), Say("8080"), Say("ok"), Say("gone")], setup =>
        {
            Say(setup, "which port?", asked);
            Say(setup, "thanks");
            Assert.Contains("deleted port", setup.Slash.Resolve("/memory delete port")!.Status);
            Say(setup, "and now?");
            return 0;
        });
        Assert.Empty(asked);
        Assert.Contains("the port is 8080", Messages(0));
        Assert.DoesNotContain("80 is taken", Messages(0)); // only that there are details
        Assert.Contains("80 is taken", Messages(1));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Messages(2), "1 memory from earlier"));
        Assert.DoesNotContain("no memories any more", Messages(2));
        Assert.Contains("no memories any more", Messages(3));
    }

    [Fact]
    public async Task APromptAloneReadsButDoesNotSave()
    {
        await Run(["-p", "hi"], [Say("ok")]);
        Assert.Empty(Tools(0));

        Store.Save("port", "the port is 8080", "", false);
        await Run(["-p", "hi"], [Say("ok")]);
        Assert.Equal(["memory_search", "session_search"], Tools(0)); // the first prompt was saved
        Assert.Contains("the port is 8080", Messages(0));
    }

    [Theory]
    [InlineData("--no-memory")]
    [InlineData("--no-tools")]
    [InlineData("--disallowed-tools", "memory_search,memory_save,memory_delete,session_search")]
    public async Task ItCanBeTurnedOff(params string[] args)
    {
        Store.Save("port", "the port is 8080", "", true);
        foreach (var with in new[] { args, [.. args, "-p", "hi"] })
        {
            await Run(with, [Say("ok")], setup => { Say(setup, "hi"); return 0; });
            Assert.DoesNotContain("8080", Messages(0));
            Assert.DoesNotContain("memory_", _requests[0].ToJsonString());
            Assert.DoesNotContain("session_search", _requests[0].ToJsonString());
        }
    }

    [Fact]
    public async Task TheSettingInTheFileTurnsItOffToo()
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(Path.Combine(Home, "config.toml"), "no_memory = true");
        await Run([], [], setup => { Assert.DoesNotContain(setup.Tools, t => t is MemoryTool); return 0; });
        await Run(["--no-memory=false"], [], setup => { Assert.Contains(setup.Tools, t => t is MemoryTool); return 0; });
    }

    [Fact]
    public async Task ASubAgentHasNoMemories()
    {
        Store.Save("port", "the port is 8080", "", true);
        await Run(["-p", "hi"], [Tool("task", new { description = "d", prompt = "p" }), Say("report"), Say("done")]);
        Assert.Equal(["memory_search"], Tools(0));
        Assert.Empty(Tools(1));
        Assert.DoesNotContain("8080", Messages(1));
    }

    [Fact]
    public async Task AKeyIsNotSaved()
    {
        await Run(["--approve"], [Tool("memory_save", new { name = "key", description = "it is " + Key }), Say("ok")], setup => { Say(setup, "remember"); return 0; });
        Assert.Contains("not saved", Messages(1));
        Assert.Empty(Store.Load().Items);
    }

    [Fact]
    public async Task TheModelFindsWhatWasSaidBefore()
    {
        await Run(["-p", "which database?"], [Say("we take PostgreSQL")]);
        await Run(["-p", "what is it?", "--no-session"], [Tool("session_search", new { query = "database" }), Say("ok")]);
        Assert.Contains("user: which database?\\nyou: we take PostgreSQL", Messages(1));

        // Its own conversation is no earlier one, also when it is resumed.
        await Run(["--continue"], [Tool("session_search", new { query = "database" }), Tool("session_search", new { }), Say("ok")], setup =>
        {
            Say(setup, "and?");
            return 0;
        });
        Assert.Contains("Nothing found", Messages(1));
        Assert.Contains("There are no earlier conversations", Messages(2));
        await Run(["--continue", "-p", "and?"], [Tool("session_search", new { query = "database" }), Say("ok")]);
        Assert.Contains("Nothing found", _requests[1]["messages"]!.AsArray()[^1]!.ToJsonString());
    }

    [Fact]
    public async Task HistoryListsAndSearches()
    {
        await Run([], [], setup => { Assert.Equal("no earlier conversations about this project", setup.Slash.Resolve("/history")!.Status); return 0; });
        await Run(["-p", "which database?"], [Say("we take\nPostgreSQL \u001b[31m")]);
        await Run([], [], setup =>
        {
            var list = setup.Slash.Resolve("/history")!.Status!;
            Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d  \d{8}-\d{6}-\d{6}  which database\?\nto go on with one: pinet --resume <id>$", list);
            Assert.Contains("you asked: which database?\n  answer: we take PostgreSQL \\u001b[31m", setup.Slash.Resolve("/history postgresql")!.Status);
            Assert.Equal("nothing found for: zebra", setup.Slash.Resolve("/history zebra")!.Status);

            // An imported session is about the project it is imported in.
            var id = list.Split("  ")[1];
            var (header, tree) = new SessionStore(Path.Combine(Home, "sessions")).LoadTree(id);
            Assert.Equal(MemoryStore.ProjectOf(_dir), header.Project);
            var file = Path.Combine(_dir, "from-elsewhere.jsonl");
            File.WriteAllText(file, SessionStore.ToText(header with { Project = "other" }, tree));
            setup.Session.Import(file);
            Assert.Equal(MemoryStore.ProjectOf(_dir), setup.Session.Header.Project);
            Assert.Contains(id, setup.Slash.Resolve("/history")!.Status);
            Assert.DoesNotContain(setup.Session.Header.Id, setup.Slash.Resolve("/history")!.Status);
            return 0;
        });
    }

    [Fact]
    public async Task ASlowSearchDoesNotStopTheScreen()
    {
        var active = new ActiveModel("faux", "faux", new FauxProvider());
        var slash = new SlashRegistry();
        using var go = new ManualResetEventSlim();
        HistoryCommand.Add(slash, new SessionHistory(Path.Combine(_dir), "p") { Current = () => { go.Wait(); return null; } }, active);
        new SessionStore(_dir).Save(new SessionHeader { Id = "a", Project = "p", Title = "found it" }, [new UserMessage([new TextContent("x")])]);
        var shown = new TaskCompletionSource<string>();
        active.Later = shown.SetResult;

        Assert.Equal("searching …", slash.Resolve("/history")!.Status);
        go.Set();
        Assert.Contains("found it", await shown.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void TheQuestionShowsAllThatWillBeSaved()
    {
        var text = string.Join('\n', Enumerable.Range(0, 60));
        string Describe(object args) => Approvals.Describe("memory_save", JsonSerializer.SerializeToElement(args));
        Assert.Equal($"n, for this project\nd\n\n{text}", Describe(new { name = "n", description = "d", text }));
        Assert.Equal("n, for all projects\nd\\u202e", Describe(new { name = "n", description = "d\u202e", all_projects = true }));
    }

    [Fact]
    public void TheCommandListsShowsAndDeletes()
    {
        var store = Store;
        var slash = new SlashRegistry();
        MemoryCommand.Add(slash, store);
        string Type(string line) => slash.Resolve(line)!.Status!;

        Assert.StartsWith("no memories", Type("/memory"));
        store.Save("port", "8080", "because\u001b[31m", false);
        store.Save("lang", "中文", "", true);
        File.WriteAllText(Path.Combine(store.GlobalFolder, "my file.md"), "by hand");
        File.WriteAllText(Path.Combine(store.GlobalFolder, "empty.md"), "");
        var today = DateTime.Now.ToString("yyyy-MM-dd");

        Assert.Equal($"""
            for this project, in {store.ProjectFolder}:
              port  {today}  8080  (has details)
            for all projects, in {store.GlobalFolder}:
              lang  {today}  中文
              my file  {today}  by hand
            cannot be used: memory file {Path.Combine(store.GlobalFolder, "empty.md")}: it is empty
            """.ReplaceLineEndings("\n"), Type("/memory"));
        Assert.Equal($"port  {today}  8080  (has details)\n\nbecause\\u001b[31m\n\n{store.Find("port")!.Path}", Type("/memory show PORT"));
        Assert.StartsWith("deleted my file.", Type("/memory delete my file"));
        Assert.Equal("no memory \"my file\"; /memory lists them", Type("/memory show my file"));
        Assert.StartsWith("no memory", Type("/memory delete my file"));
        Assert.StartsWith("usage:", Type("/memory forget port"));
        Assert.Equal(2, store.Load().Items.Count);
    }
}
