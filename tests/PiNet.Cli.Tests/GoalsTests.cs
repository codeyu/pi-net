// Tests for /goal (group 13), in the whole program with a scripted provider.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Cli.Tests;

public sealed class GoalsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-goal-").FullName;
    private readonly List<JsonNode> _requests = [];
    private readonly List<AgentEvent> _events = [];
    private string? _baseUrl;

    public GoalsTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "home"));
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "hello");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Tool(string name, object args, int id = 1) => JsonSerializer.Serialize(new
    {
        tool_calls = new[] { new { index = 0, id = "c" + id, function = new { name, arguments = JsonSerializer.Serialize(args) } } },
    });

    private static readonly string Read = Tool("read", new { path = "a.txt" });

    private static readonly string Talk = JsonSerializer.Serialize(new { content = "I think so" });

    private static string Goal(string status = "complete", string summary = "failed to compile before, works now") => Tool("goal", new { status, summary });

    // Every reply says that it took 100 + 10 tokens, unless tokens is false.
    private async Task Play(string[] replies, Action<InteractiveSetup> play, string[]? args = null, bool tokens = true)
    {
        using var server = new System.Net.HttpListener();
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            _baseUrl = $"http://localhost:{((System.Net.IPEndPoint)probe.LocalEndpoint).Port}/";
        }
        server.Prefixes.Add(_baseUrl);
        server.Start();
        var serving = Task.Run(async () =>
        {
            // One request too many gets an error, or the test would wait for ever.
            for (var i = 0; ; i++)
            {
                var http = await server.GetContextAsync();
                var delta = i < replies.Length ? replies[i] : "400";
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    _requests.Add(JsonNode.Parse(await body.ReadToEndAsync())!);
                }
                if (delta == "400")
                {
                    http.Response.StatusCode = 400;
                    http.Response.Close();
                    continue;
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + delta + "}]}\n\n"
                    + (tokens ? "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":10}}\n\n" : "") + "data: [DONE]\n\n");
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["--base-url", _baseUrl, .. args ?? []], new StringWriter(), stderr, _dir,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null), timeout.Token,
            interactive: setup =>
            {
                play(setup);
                return 0;
            }, home: Path.Combine(_dir, "home"), skills: Path.Combine(_dir, "skills"), getEnv: _ => null);
        Assert.True(code == 0, stderr.ToString());
        server.Stop();
        await Assert.ThrowsAnyAsync<Exception>(() => serving.WaitAsync(timeout.Token));
        Assert.Equal(replies.Length, _requests.Count);
    }

    private Exception? Type(InteractiveSetup setup, string line, Action<StartedRun>? started = null)
    {
        var read = UserLine.Read(line, setup.Slash, setup.Images);
        Assert.True(read.Kind == UserLineKind.Prompt, read.Text);
        var run = Conversation.NewRunFn(setup)(read.Prompt, () => []);
        started?.Invoke(run);
        return run.DrainAsync(_events.Add).GetAwaiter().GetResult();
    }

    private static string Say(InteractiveSetup setup, string line)
    {
        var read = UserLine.Read(line, setup.Slash);
        Assert.Equal(UserLineKind.Notice, read.Kind);
        return read.Text;
    }

    private IEnumerable<string> Told => _events.OfType<GoalEvent>().Select(e => $"{e.Status}: {e.Text}");

    private string Last(int request) => _requests[request]["messages"]!.AsArray()[^1]!.ToJsonString();

    private IEnumerable<string> ToolsOf(int request) => _requests[request]["tools"]!.AsArray().Select(t => (string)t!["function"]!["name"]!);

    [Fact]
    public async Task TheAgentGoesOnUntilItSaysThatTheGoalIsReached()
    {
        var after = "";
        await Play([Talk, Read, Talk, Goal(), Talk], setup =>
        {
            Assert.Null(Type(setup, "make a.txt blue"));
            Assert.Null(Type(setup, "/goal make it red"));
            after = Say(setup, "/goal");
            // The list of tools does not change again.
            Type(setup, "thanks");
        });

        Assert.DoesNotContain("goal", ToolsOf(0));
        Assert.All([1, 2, 3, 4], i => Assert.Equal("goal", ToolsOf(i).Last()));
        Assert.Contains("Work on this goal until it is reached:\\n\\nmake it red", Last(1));
        Assert.Contains("You stopped before the goal is reached", Last(3));
        Assert.Contains("make it red", Last(3));
        Assert.Contains("It is about the goal that the user has set", Last(3));
        Assert.Equal("complete: failed to compile before, works now", Told.Last());
        Assert.Equal(2, Told.Count());
        Assert.Contains("still asks before", Told.First());
        Assert.Equal("goal: make it red\nstatus: complete: failed to compile before, works now\ntokens: 330\ntold to go on: 1 times", after);
        Assert.DoesNotContain("You stopped", Last(4));
    }

    [Fact]
    public async Task ABlockedGoalCanBeTakenUpAgain()
    {
        await Play([Goal("blocked", " "), Goal("blocked", "no key"), Goal()], setup =>
        {
            Type(setup, "/goal x");
            Assert.Contains("blocked: no key", Say(setup, "/goal"));
            Type(setup, "/goal resume");
            Assert.Contains("no goal to go on with", Say(setup, "/goal resume"));
        }, ["--approve"]);

        Assert.Contains("the summary is empty", Last(1));
        Assert.Contains("Go on with this goal:\\n\\nx", Last(2));
        Assert.Contains("blocked: no key", Told);
        Assert.DoesNotContain("still asks", Told.First());
    }

    [Fact]
    public async Task AModelThatOnlyTalksIsPaused()
    {
        await Play([Talk, Read, Talk, Talk, Talk, Talk], setup => Type(setup, "/goal x"));

        // The read in between counts as work.
        Assert.StartsWith("paused: the model answered 3 times without doing anything", Told.Last());
    }

    [Fact]
    public async Task AModelThatNeverFinishesIsPaused()
    {
        await Play([.. Enumerable.Repeat(new[] { Read, Talk }, Goals.MaxSentOn + 1).SelectMany(r => r)], setup => Type(setup, "/goal x"));

        Assert.StartsWith("paused: the model stopped 25 times", Told.Last());
    }

    [Fact]
    public async Task TheLimitCountsWhileTheModelUsesTools()
    {
        await Play([Read, Read, Read, Goal()], setup =>
        {
            Type(setup, "/goal --tokens 300 x");
            Assert.Contains("tokens: 330 of 300", Say(setup, "/goal"));
            Type(setup, "/goal resume"); // with 300 more
            Assert.Contains("tokens: 110 of 300", Say(setup, "/goal"));
        });

        Assert.Contains("with up to 300 tokens", Told.First());
        Assert.Contains("paused: it has used 330 tokens, and the limit is 300. /goal resume allows as many again", Told);
        Assert.StartsWith("complete", Told.Last());
    }

    [Fact]
    public async Task TheLimitCountsSubAgentsToo()
    {
        await Play([Tool("task", new { description = "d", prompt = "p" }), Read, Talk], setup => Type(setup, "/goal --tokens 250 x"));

        // The third reply is the sub-agent's last one: 110 of the main agent and 220.
        Assert.Contains("it has used 330 tokens", Told.Last());
        Assert.DoesNotContain("goal", ToolsOf(1));
    }

    [Fact]
    public async Task ALimitThatCannotBeKeptIsSaid()
    {
        await Play([Read], setup => Type(setup, "/goal --tokens 1m x"), tokens: false);

        Assert.StartsWith("paused: the provider does not say how many tokens", Told.Last());
    }

    [Fact]
    public async Task AfterAnErrorOrCtrlCTheGoalCanBeResumed()
    {
        await Play(["400", Read, Goal()], setup =>
        {
            Type(setup, "/goal x");
            Assert.Contains("status: paused: the run was interrupted or failed", Say(setup, "/goal"));
            Type(setup, "/goal resume", run => run.Cancel.Cancel());
            Assert.Contains("status: paused", Say(setup, "/goal"));
            Type(setup, "/goal resume");
        });

        Assert.StartsWith("complete", Told.Last());
    }

    [Fact]
    public async Task AStopHookDecidesWhetherItIsReallyComplete()
    {
        File.WriteAllText(Path.Combine(_dir, "home", "config.toml"),
            "[[hooks.Stop]]\ncommand = 'echo ran >> ran.txt; if [ ! -e ok ]; then touch ok; echo the tests fail >&2; exit 2; fi'\n");

        await Play([Talk, Goal(), Read, Goal()], setup => Type(setup, "/goal x"));

        Assert.Contains("The check says: the tests fail\\n\\nWhen it is corrected, call the goal tool again.", Last(2));
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_dir, "ran.txt")).Length); // not when it only stops
        Assert.Single(Told, t => t.StartsWith("complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGoalThatAHookRefusesIsNotSent()
    {
        File.WriteAllText(Path.Combine(_dir, "home", "config.toml"), "[[hooks.UserPromptSubmit]]\ncommand = 'exit 2'\n");

        await Play([], setup =>
        {
            Assert.Contains("not sent", Type(setup, "/goal x")!.Message);
            Assert.Contains("status: paused", Say(setup, "/goal"));
        });
    }

    [Fact]
    public async Task AnotherMessageIsNotWorkOnTheGoal()
    {
        await Play([Goal("blocked", "b"), Talk, Goal(), Talk], setup =>
        {
            Type(setup, "/goal x");
            Type(setup, "what is missing?");
            Type(setup, "say it is done");
            Assert.Contains("status: blocked", Say(setup, "/goal"));
        });

        Assert.Contains("you are not working on a goal now", Last(3));
        Assert.Single(Told, t => t.StartsWith("blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGoalWhoseImageCannotBeSentDoesNotBegin()
    {
        File.WriteAllText(Path.Combine(_dir, "bad.png"), "no image");
        await Play([Talk], setup =>
        {
            Assert.Equal(UserLineKind.Notice, UserLine.Read("/goal look at @image:bad.png", setup.Slash, setup.Images).Kind);
            Type(setup, "hello");
            Assert.Contains("it has not begun", Say(setup, "/goal"));
        });

        Assert.Empty(Told);
    }

    [Fact]
    public async Task TheCommandExplainsItself()
    {
        await Play([], setup =>
        {
            Assert.StartsWith("there is no goal. usage:", Say(setup, "/goal"));
            Assert.Contains("no goal to go on with", Say(setup, "/goal resume"));
            Assert.Contains("Ctrl+C", Say(setup, "/goal pause"));
            Assert.StartsWith("usage", Say(setup, "/goal --tokens 5x do it"));
            Assert.StartsWith("usage", Say(setup, "/goal --tokens 5k"));
            Assert.StartsWith("usage", Say(setup, "/goal --token 5k x"));
            UserLine.Read("/goal x", setup.Slash);
            Assert.Equal("there is no goal now", Say(setup, "/goal clear"));
            Assert.StartsWith("there is no goal.", Say(setup, "/goal"));
            Assert.True(setup.Slash.NeedsIdle("/goal x"));
        });
        await Play([], setup => Assert.Contains("needs tools", Say(setup, "/goal x")), ["--no-tools"]);
    }

    [Fact]
    public async Task TheSummaryIsOnTheScreenOnce()
    {
        var output = new StringWriter();
        await Play([Goal(summary: "all done")], setup =>
            new Repl(setup, Conversation.NewRunFn(setup), new StringReader("/goal x\n"), output).RunAsync().GetAwaiter().GetResult());

        Assert.Contains("→ goal complete", output.ToString());
        Assert.Contains("goal complete: all done", output.ToString());
        Assert.Equal(2, output.ToString().Split("all done").Length);
    }

    [Theory]
    [InlineData("5", 5L)]
    [InlineData("200k", 200_000L)]
    [InlineData("2M", 2_000_000L)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("k", null)]
    [InlineData("1.5m", null)]
    [InlineData("99999999999999999999", null)]
    public void TokensAreRead(string text, long? expected) => Assert.Equal(expected, Goals.ParseTokens(text));

    [Fact]
    public async Task ALongRunIsRemindedOfTheGoal()
    {
        File.WriteAllLines(Path.Combine(_dir, "a.txt"), Enumerable.Range(0, 250).Select(i => $"line {i} of a file that is quite long, with words"));

        await Play([Read, Read, Talk, Goal()], setup => Type(setup, "/goal make it red"), ["--context-window", "9000"], tokens: false);

        Assert.Contains(_events, e => e is CompactionEndEvent { Summarized: > 0 });
        Assert.Contains("Older messages were summarized. You are working on a goal. Go on with it:\\n\\nmake it red", Last(3));
    }

    [Fact]
    public void SummariesCountToo()
    {
        var goals = new Goals();
        goals.Observe(new CompactionEndEvent(1, 1, 1, 1) { Usage = new(5, 6) });
        goals.Observe(new TurnStartEvent());
        Assert.Equal(11, goals.Tokens);
    }

    [Fact]
    public void AGoalThatWasSummarizedAwayIsRepeated()
    {
        var registry = new SlashRegistry();
        var goals = new Goals();
        goals.Add(registry, true);
        var question = new UserMessage([new TextContent(registry.Resolve("/goal make it red").Prompt)]);
        var context = new AgentContext { Messages = [question] };
        Assert.Null(goals.Remind(context)); // not begun
        Assert.True(goals.Begin(question));
        Assert.Null(goals.Remind(context));

        context.Messages.Add(new CompactionMessage("summary"));
        var reminder = goals.Remind(context)!;
        Assert.Contains("make it red", reminder.Text);
        context.Messages.Add(reminder);
        Assert.Null(goals.Remind(context));
        goals.Settle();
        context.Messages.Add(new CompactionMessage("summary"));
        Assert.Null(goals.Remind(context));
    }
}
