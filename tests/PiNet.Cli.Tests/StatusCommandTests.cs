// Tests for /status (Go: status_test.go and status_e2e_test.go in internal/cli/status).

namespace PiNet.Cli.Tests;

public sealed class StatusCommandTests : IDisposable
{
    private const string Key = "sk-fake-0123456789";

    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-status-").FullName;
    private readonly Counts _counts = new();
    private readonly SlashRegistry _slash = new();
    private readonly BashJobs _jobs = new();

    public void Dispose()
    {
        _jobs.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string Status(ActiveModel? active = null, CredentialStore? credentials = null, Action<InteractiveSession>? prepare = null)
    {
        active ??= new ActiveModel("m") { FixedWindow = 8000 };
        var session = InteractiveSession.Create(new SessionStore(_dir), "m", "p", "sys", []);
        prepare?.Invoke(session);
        StatusCommand.Add(_slash, active, credentials ?? Keys(), new Approvals(new TrustStore(Path.Combine(_dir, "trust.json")), _dir), session, _jobs, _counts);
        Assert.True(_slash.NeedsIdle("/status"));
        var read = UserLine.Read("/status", _slash);
        Assert.Equal(UserLineKind.Notice, read.Kind);
        return read.Text;
    }

    private static CredentialStore Keys(params string[] names) => new(getEnvironmentVariable: n => names.Contains(n) ? Key : null);

    [Fact]
    public void ANewSessionIsShownWhole()
    {
        var text = Status(credentials: Keys("OPENROUTER_API_KEY"));

        Assert.StartsWith($"pinet {CliApp.Version}, session ", text);
        Assert.Contains("\n\nmodel: m (provider: openrouter)\n  address: https://openrouter.ai/api/v1 (protocol: openai)\n  API key: from OPENROUTER_API_KEY\n  thinking: up to the model\n\n", text);
        Assert.Contains(" of 8000 tokens (0%)\n  older messages are summarized above 6000\n\n", text);
        Assert.Contains($"folder: not decided, pinet asks: {_dir}\n  skills and commands from files: none\n\n", text);
        Assert.EndsWith("used since pinet started: nothing yet", text);
        Assert.DoesNotContain("fake", text);
    }

    [Fact]
    public void AMissingKeyIsNamed()
    {
        Assert.Contains("API key: none; set OPENROUTER_API_KEY, then start pinet again", Status());
    }

    [Fact]
    public void AVariableOfTheUsersOwnIsNamed()
    {
        var credentials = Keys("OPENROUTER_API_KEY");
        credentials.UseVariable("openrouter", "WORK_KEY");
        Assert.Contains("API key: none; set WORK_KEY,", Status(credentials: credentials));
    }

    [Fact]
    public void OllamaNeedsNoKey() => Assert.Contains("API key: none, and none is needed", Status(new ActiveModel("ollama/qwen3")));

    [Fact]
    public void AGuessedWindowIsCalledAGuess() => Assert.Contains("of 128000 tokens (0%); the limit is a guess, the provider has not said\n", Status(new ActiveModel("m")));

    [Fact]
    public void AnAddressIsShownWithoutItsSecrets()
    {
        var settings = new Dictionary<string, ProviderSettings> { ["mine"] = new("https://me:secret@host.example:8443/v1?key=secret", Protocol: Protocols.Anthropic) };
        var text = Status(new ActiveModel("mine:m", settings));
        Assert.Contains("address: https://host.example:8443/v1 (protocol: anthropic)", text);
        Assert.DoesNotContain("secret", text);
        Assert.Equal("(not a full URL)", StatusCommand.Harmless("secret"));
    }

    [Fact]
    public void WithoutAWindowNothingIsSummarized()
    {
        var text = Status(new ActiveModel("m") { FixedWindow = 0 }, prepare: s => s.Context.Messages.Add(new UserMessage([new TextContent(new string('x', 4000))])));
        Assert.Matches(@"context: about 1\d\d\d tokens\n  older messages are only summarized when you use /compact", text);
    }

    [Fact]
    public void TheShareOfTheWindowIsShown()
    {
        var text = Status(prepare: s => s.Context.Messages.Add(new UserMessage([new TextContent(new string('x', 16000))])));
        Assert.Matches(@"context: about 40\d\d of 8000 tokens \(50%\)", text);
    }

    [Fact]
    public void TheUsersCommandsAreListed()
    {
        for (var i = 1; i <= 9; i++)
        {
            _slash.AddUser(new SlashCommand("c" + i, "", SlashCommandSource.User, _ => ""));
        }
        Assert.Contains("commands from files: /c1, /c2, /c3, /c4, /c5, /c6, /c7, /c8 and 1 more\n", Status());
    }

    [Fact]
    public void TheNumbersOfAllRunsAndOfTheLast()
    {
        AgentEvent Turn(int sent, int received) => new TurnEndEvent(new AssistantMessage([]) { StopReason = StopReasons.Length, Usage = sent == 0 ? null : new Usage(sent, received) }, []);
        AgentEvent Tool(string name, double seconds, bool isError = false) => new ToolExecutionEndEvent("1", name, new([]), isError) { Elapsed = TimeSpan.FromSeconds(seconds) };
        foreach (var ev in new[]
        {
            new AgentStartEvent(), new TurnStartEvent(), Turn(12000, 300), Tool("bash", 1.29), Tool("bash", 1, true), Tool("read", 0.012), new TurnStartEvent(), Turn(0, 0),
            new AgentStartEvent(), new CompactionStartEvent(1), new CompactionEndEvent(9, 5, 3, 1), new TurnStartEvent(), Turn(5, 1), new TurnStartEvent(), Turn(5, 1),
        })
        {
            _counts.Apply(ev);
        }

        Assert.EndsWith("used since pinet started: 5 requests, 12,010 tokens sent, 302 received (2 without a count)\n"
            + "  summaries: 1\n  replies cut off at the output limit: 4\n"
            + "  bash: 2 calls, 1 failed, 2.2 s\n  read: 1 call, 12 ms\n"
            + "used for your last message: 3 requests, 10 tokens sent, 2 received (1 without a count)", Status());
    }

    [Fact]
    public void TokensNobodyCountedAreUnknown()
    {
        _counts.Apply(new AgentStartEvent());
        _counts.Apply(new TurnStartEvent());
        Assert.EndsWith("started: 1 request, tokens unknown\nused for your last message: 1 request, tokens unknown", Status());
    }

    [Theory]
    [InlineData(0.9999, "999 ms")]
    [InlineData(59.99, "59.9 s")]
    [InlineData(60, "1 min 0 s")]
    [InlineData(3725, "62 min 5 s")]
    public void TimesAreForPeople(double seconds, string expected) => Assert.Equal(expected, StatusCommand.Time(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public async Task ACommandInTheBackgroundIsMentioned()
    {
        var tool = new BashTool { Dir = _dir, Jobs = _jobs };
        var started = await tool.ExecuteAsync("1", System.Text.Json.JsonSerializer.SerializeToElement(new { command = "sleep 30", run_in_background = true }), null, default);
        Assert.Contains("bash_1", RunReader.ContentText(started.Content));
        Assert.Contains("  commands in the background: 1, see /jobs\n", Status());
        _jobs.All[0].Stop();
        await _jobs.All[0].Ended.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ARunCountsEvenWhenTheFrontEndFails()
    {
        var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
        var run = new StartedRun(stream, new CancellationTokenSource(), () => { }) { Observe = _counts.Apply };
        var draining = run.DrainAsync(_ => throw new IOException("closed"));
        await stream.EmitAsync(new AgentStartEvent(), default);
        await stream.EmitAsync(new TurnStartEvent(), default);
        await stream.EmitAsync(new TurnStartEvent(), default);
        stream.SetResult([]);
        stream.Close();
        Assert.IsType<IOException>(await draining);
        Assert.Equal(2, _counts.All.Requests);
    }

    // The order of KeySource has to be that of GetApiKeyAsync.
    [Theory]
    [InlineData("given variable", "--api-key")]
    [InlineData("chosen variable", "WORK_KEY")]
    [InlineData("chosenunset variable", null)]
    [InlineData("second", "GEMINI_API_KEY")]
    [InlineData("variable second file", "GOOGLE_API_KEY")]
    [InlineData("file", "the file with keys")]
    [InlineData("login variable", "a login")]
    [InlineData("", null)]
    public async Task TheSourceIsWhereTheKeyIsFrom(string have, string? source)
    {
        var has = have.Split(' ');
        var values = new Dictionary<string, string>();
        if (has.Contains("chosen")) { values["WORK_KEY"] = "WORK_KEY"; }
        if (has.Contains("variable")) { values["GOOGLE_API_KEY"] = "GOOGLE_API_KEY"; }
        if (has.Contains("second")) { values["GEMINI_API_KEY"] = "GEMINI_API_KEY"; }
        var store = new CredentialStore(has.Contains("file") ? new ApiKeyConfig { Keys = { ["google"] = "the file with keys" } } : null, values.GetValueOrDefault);
        if (has.Contains("given")) { store.UseKey("google", "--api-key"); }
        if (has[0].StartsWith("chosen", StringComparison.Ordinal)) { store.UseVariable("google", "WORK_KEY"); }
        if (has.Contains("login")) { store.RegisterOAuth("google", new TokenSource(new OAuthToken("a login"), null)); }

        Assert.Equal(source, store.KeySource("google"));
        Assert.Equal(source ?? "", await store.GetApiKeyAsync("google", default));
    }
}
