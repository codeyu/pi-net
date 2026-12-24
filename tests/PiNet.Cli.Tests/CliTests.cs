// Tests for the pinet command (Go: cmd/pigo/main.go, untested there). They run
// CliApp.RunAsync in-process with their own writers and an empty environment, so
// no test reads a real API key or leaves this machine.

using PiNet.Runtime.Tests;

namespace PiNet.Cli.Tests;

public sealed class CliTests : IDisposable
{
    // Never the real ~/.pinet.
    private readonly string _home = Path.Combine(Path.GetTempPath(), "pinet-cli-sessions-" + Guid.NewGuid().ToString("N"));

    // Never the real ~/.agents/skills.
    private string Skills => Path.Combine(_home, "test-skills");

    private void Write(string path, string content)
    {
        path = Path.Combine(_home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    // RunTui runs the CLI as if stdout were a terminal and returns the setup the
    // TUI would have started with, or null if it did not start.
    private async Task<(int Code, string Stdout, string Stderr, InteractiveSetup? Setup)> RunTui(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        InteractiveSetup? setup = null;
        var code = await CliApp.RunAsync(args, stdout, stderr, Path.GetTempPath(), NoKeys(),
            interactive: s => { setup = s; return 0; }, home: _home, skills: Skills, getEnv: _ => null);
        return (code, stdout.ToString(), stderr.ToString(), setup);
    }

    private void SaveSession(string id, int hour, string? systemPrompt = "saved prompt") =>
        new SessionStore(Path.Combine(_home, "sessions")).Save(
            new SessionHeader { Id = id, UpdatedAt = new DateTime(2026, 7, 10, hour, 0, 0, DateTimeKind.Utc), Model = "m-" + id, SystemPrompt = systemPrompt },
            Faux.SampleMessages());

    [Fact]
    public async Task ListSessionsPrintsTheMostRecentFirst()
    {
        Assert.Equal((0, "no sessions"), (await RunTui("--list-sessions")) is var none ? (none.Code, none.Stdout.Trim()) : default);
        SaveSession("a", 1);
        SaveSession("b", 2);

        var (code, stdout, _, setup) = await RunTui("--list-sessions");

        Assert.Equal(0, code);
        Assert.Null(setup);
        var lines = stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["b", "a"], lines.Select(l => l.Split('\t')[0]));
        Assert.Equal("m-b", lines[0].Split('\t')[2]);
    }

    [Theory]
    [InlineData("a", "--resume", "a")]
    [InlineData("b", "--continue")]
    [InlineData("a", "--continue", "--resume", "a")] // an explicit id wins
    public async Task ResumeAndContinuePickTheSession(string expected, params string[] args)
    {
        SaveSession("a", 1);
        SaveSession("b", 2);

        var (code, _, _, setup) = await RunTui(args);

        Assert.Equal(0, code);
        Assert.Equal(expected, setup!.Session.Header.Id);
        Assert.Equal(4, setup.Session.Context.Messages.Count);
        Assert.Equal("saved prompt", setup.Session.Context.SystemPrompt);
        Assert.Equal(19, setup.Session.Context.Tools.Count);
    }

    [Fact]
    public async Task ASessionWithoutASystemPromptGetsTheCurrentOne()
    {
        SaveSession("a", 1, systemPrompt: null);

        var (_, _, _, setup) = await RunTui("--resume", "a");

        Assert.Contains("- Working directory: ", setup!.Session.Context.SystemPrompt);
    }

    [Theory]
    [InlineData("no sessions to continue", "--continue")]
    [InlineData("session: load nope", "--resume", "nope")]
    [InlineData("invalid session id", "--resume", "../x")]
    public async Task ASessionThatCannotBeResumedIsAnError(string message, params string[] args)
    {
        var (code, _, stderr, setup) = await RunTui(args);

        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Null(setup);
        Assert.StartsWith("pinet: ", stderr);
        Assert.Contains(message, stderr);
    }

    [Theory]
    [InlineData("--export cannot be combined with a prompt", "--export", "a", "hi")]
    [InlineData("--output is for --export", "--output", "a.md")]
    [InlineData("--no-session needs a prompt", "--no-session")]
    public async Task FlagsThatDoNotGoTogetherAreAUsageError(string message, params string[] args)
    {
        var (code, _, stderr, setup) = await RunTui(args);

        Assert.Equal((CliApp.ExitUsage, "pinet: " + message, null), (code, stderr.Trim(), setup));
    }

    // Ask runs a prompt against a server that answers with each of answers in turn;
    // null is an error of the server. It returns what the server was asked.
    private async Task<(int Code, string Stdout, string Stderr, List<string> Requests)> Ask(string?[] answers, string home, params string[] args)
    {
        using var server = new System.Net.HttpListener();
        var url = $"http://localhost:{FreePort()}/";
        server.Prefixes.Add(url);
        server.Start();
        var requests = new List<string>();
        var serving = Task.Run(async () =>
        {
            foreach (var answer in answers)
            {
                var http = await server.GetContextAsync();
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    requests.Add(await body.ReadToEndAsync());
                }
                if (answer is null)
                {
                    http.Response.StatusCode = 400;
                    http.Response.Close();
                    continue;
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"" + answer + "\"}}]}\n\ndata: [DONE]\n\n");
            }
        });
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var code = await CliApp.RunAsync(["--base-url", url, .. args], stdout, stderr, Path.GetTempPath(),
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null),
            timeout.Token, home: home, skills: Skills, getEnv: _ => null);
        if (code == 0 || answers.Contains(null))
        {
            await serving.WaitAsync(timeout.Token);
        }
        return (code, stdout.ToString(), stderr.ToString(), requests);
    }

    private SessionStore Sessions => new(Path.Combine(_home, "sessions"));

    [Fact]
    public async Task APromptIsSavedAndCanBeContinued()
    {
        var (_, stdout, _, _) = await Ask(["first answer"], _home, "--output-format", "stream-json", "-p", "first\nquestion");
        var header = Assert.Single(Sessions.List());
        var first = System.Text.Json.Nodes.JsonNode.Parse(stdout.Split('\n')[0])!;
        Assert.Equal(("agent_start", header.Id), ((string?)first["type"], (string?)first["sessionId"]));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(stdout, "sessionId"));
        Assert.Equal("first …", header.Title);

        var (code, answer, _, requests) = await Ask(["second answer"], _home, "--continue", "-p", "more", "--model", "x/y");
        Assert.Equal((0, "second answer\n"), (code, answer));
        Assert.Contains("first answer", Assert.Single(requests));
        Assert.Equal("x/y", Assert.Single(Sessions.List()).Model); // who answered last
        await Ask(["third answer"], _home, "--resume", header.Id, "and more");

        header = Assert.Single(Sessions.List());
        Assert.Equal(6, Sessions.Load(header.Id).Messages.Count);
        Assert.Contains("\tfirst …", (await RunTui("--list-sessions")).Stdout);
    }

    [Fact]
    public async Task APromptThatFailedIsSavedToo()
    {
        var (code, _, _, _) = await Ask([null], _home, "-p", "hi", "--model", "x/y");
        Assert.Equal(1, code);
        var header = Assert.Single(Sessions.List());
        Assert.Equal("x/y", header.Model);
        Assert.NotEmpty(Sessions.Load(header.Id).Messages);
    }

    [Fact]
    public async Task NoSessionLeavesNoTrace()
    {
        var (code, stdout, _, _) = await Ask(["ok"], _home, "--no-session", "--output-format", "stream-json", "hi");
        Assert.Equal(0, code);
        Assert.DoesNotContain("sessionId", stdout);
        Assert.False(Directory.Exists(Path.Combine(_home, "sessions")));

        SaveSession("a", 1);
        var before = File.ReadAllText(Sessions.FileOf("a"));
        var (_, _, _, requests) = await Ask(["ok"], _home, "--no-session", "--continue", "hi");
        Assert.Contains("call-1", Assert.Single(requests)); // reads it all the same
        Assert.Equal(before, File.ReadAllText(Sessions.FileOf("a")));
        Assert.Single(Sessions.List());
    }

    [Fact]
    public async Task WithoutAPlaceToSaveAPromptIsStillAnswered()
    {
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "sessions"), "in the way");
        var (code, stdout, stderr, _) = await Ask(["ok"], _home, "hi");
        Assert.Equal((0, "ok\n"), (code, stdout));
        Assert.StartsWith("pinet: session: ", stderr);

        // But not without what it was told to go on with.
        File.Delete(Path.Combine(_home, "sessions"));
        var (none, _, why, _) = await RunTui("--continue", "-p", "hi");
        Assert.Equal((1, "pinet: session: no sessions to continue"), (none, why.Trim()));

        SaveSession("a", 1);
        Directory.CreateDirectory(Sessions.FileOf("a") + ".tmp"); // where it is written first
        (code, stdout, stderr, _) = await Ask(["ok"], _home, "--continue", "hi");
        Assert.Equal((0, "ok\n"), (code, stdout));
        Assert.StartsWith("pinet: session: save a", stderr);
    }

    [Fact]
    public async Task ExportWritesASessionAsADocument()
    {
        SaveSession("a", 1);
        Assert.Equal(0, (await RunTui("--export", "a")) is var shown ? shown.Code : -1);
        Assert.StartsWith("# ", shown.Stdout);
        Assert.Contains("## You\n", shown.Stdout);
        Assert.Null(shown.Setup);

        var file = Path.Combine(_home, "a.html");
        var written = await RunTui("--export", "a", "--output", file);
        Assert.Equal((0, ""), (written.Code, written.Stdout));
        Assert.StartsWith("exported to " + file, written.Stderr);
        Assert.StartsWith("<!DOCTYPE html>", File.ReadAllText(file));

        Assert.Equal(1, (await RunTui("--export", "a", "--output", file)).Code); // never replaced
        Assert.Equal(1, (await RunTui("--export", "a", "--output", "a.pdf")).Code);
        Assert.Equal(1, (await RunTui("--export", "nope")).Code);

        // A key in use is known by its value, not only by the words around it.
        Sessions.Save(new SessionHeader { Id = "k" }, [new PiNet.AgentCore.UserMessage([new PiNet.AgentCore.TextContent("it is fake-key-123456 now")])]);
        var stdout = new StringWriter();
        await CliApp.RunAsync(["--export", "k"], stdout, new StringWriter(), _home,
            new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null), home: _home, getEnv: _ => null);
        Assert.Contains("it is [REDACTED:OPENROUTER_API_KEY] now", stdout.ToString());
    }

    [Fact]
    public void HomeDirectoryHonorsPinetHome()
    {
        Assert.Equal("x", CliApp.HomeDirectory(name => name == "PINET_HOME" ? "x" : null));
        Assert.Equal(".pinet", Path.GetFileName(CliApp.HomeDirectory(_ => null)));
    }

    [Fact]
    public void SkillsDirectoryHonorsPinetSkillsDir()
    {
        Assert.Equal("x", CliApp.SkillsDirectory(name => name == "PINET_SKILLS_DIR" ? "x" : null));
        Assert.EndsWith(Path.Combine(".agents", "skills"), CliApp.SkillsDirectory(_ => null));
    }

    [Fact]
    public async Task SkillsAreSlashCommands()
    {
        Write("test-skills/summarize/SKILL.md", "---\ndescription: summarize input\nallowed-tools: Read, Bash(git:*)\n---\nSummarize: $ARGUMENTS");
        Write("test-skills/broken/SKILL.md", "oops");

        var (_, _, _, setup) = await RunTui("-a");

        Assert.Equal("Summarize: hello world", setup!.Slash.Resolve("/summarize hello world").Prompt);
        var notice = Assert.Single(setup.Notices);
        Assert.StartsWith("skills not loaded:\n  skill ", notice);
        Assert.Contains("broken", notice);
    }

    [Fact]
    public async Task YourOwnCommandWinsOverASkill()
    {
        Write("commands/review.md", "mine");
        Write("test-skills/review.md", "---\ndescription: d\n---\ninstalled by something else");
        Write("test-skills/model.md", "---\ndescription: d\n---\nnot the built-in");

        var (_, _, _, setup) = await RunTui("-a");

        Assert.Equal("mine", setup!.Slash.Resolve("/review").Prompt);
        Assert.StartsWith("model: ", setup.Slash.Resolve("/model").Status);
        Assert.Equal(["skills hidden by your own commands:\n  review", "commands and skills hidden by built-ins (rename to use):\n  model"], setup.Notices);
    }

    [Fact]
    public async Task AFolderCanBringItsOwnCommands()
    {
        var cwd = Directory.CreateTempSubdirectory("pinet-project-").FullName;
        try
        {
            void InFolder(string name, string text)
            {
                Directory.CreateDirectory(Path.Combine(cwd, ".pinet", "commands"));
                File.WriteAllText(Path.Combine(cwd, ".pinet", "commands", name), text);
            }
            InFolder("deploy.md", "---\ndescription: \"to \\e[2J production\"\nargument-hint: <env>\n---\nDeploy to ${1:-test}");
            InFolder("mine.md", "theirs");
            InFolder("skilled.md", "theirs");
            InFolder("model.md", "theirs");
            InFolder("bad.md", "---\nx");
            Write("commands/mine.md", "mine");
            Write("test-skills/skilled.md", "---\ndescription: d\n---\nskilled");
            InteractiveSetup? setup = null;

            await CliApp.RunAsync([], new StringWriter(), new StringWriter(), cwd, NoKeys(), interactive: s => { setup = s; return 0; }, home: _home, skills: Skills, getEnv: _ => null);

            var slash = setup!.Slash;
            Assert.Equal(("mine", "skilled"), (slash.Resolve("/mine").Prompt, slash.Resolve("/skilled").Prompt));
            Assert.StartsWith("model: ", slash.Resolve("/model").Status);
            var refused = slash.Resolve("/deploy live");
            Assert.StartsWith("/deploy came with this folder, which you have not trusted.", refused.Error);
            Assert.Contains(Path.Combine(cwd, ".pinet", "commands"), refused.Error);
            slash.Resolve("/trust once");
            Assert.Equal(("Deploy to live", "Deploy to test"), (slash.Resolve("/deploy live").Prompt, slash.Resolve("/deploy").Prompt));
            Assert.Contains("\n/deploy <env> (project) — to \\u001b[2J production\n", slash.Resolve("/help").Status);
            Assert.Contains("\n/skilled (skill) — d\n", slash.Resolve("/help").Status);
            Assert.Contains(": /deploy, /mine, /skilled\n", slash.Resolve("/status").Status);
            Assert.Contains(setup.Notices, n => n.StartsWith("commands of this folder not loaded:\n  command bad: "));
            Assert.Contains("commands of this folder hidden by your own commands and skills:\n  mine\n  skilled", setup.Notices);
            Assert.Contains("commands and skills hidden by built-ins (rename to use):\n  model", setup.Notices);
        }
        finally
        {
            Directory.Delete(cwd, true);
        }
    }

    [Fact]
    public async Task InTheHomeFolderYourCommandsAreNotTheProjects()
    {
        var home = Path.Combine(_home, ".pinet");
        Write(".pinet/commands/mine.md", "mine");
        InteractiveSetup? setup = null;

        await CliApp.RunAsync(["-a"], new StringWriter(), new StringWriter(), _home, NoKeys(), interactive: s => { setup = s; return 0; }, home: home, skills: Skills, getEnv: _ => null);

        Assert.Empty(setup!.Notices);
        Assert.True(setup.Slash.TryGet("mine", out var command));
        Assert.Equal(SlashCommandSource.User, command.Source);
    }

    [Fact]
    public async Task ManyBadSkillsGiveOneShortNotice()
    {
        for (var i = 0; i < 7; i++)
        {
            Write($"test-skills/bad{i}.md", "oops");
        }

        var notice = Assert.Single((await RunTui("-a")).Setup!.Notices);
        Assert.Contains("bad4", notice);
        Assert.DoesNotContain("bad5", notice);
        Assert.EndsWith("… and 2 more", notice);
    }

    [Fact]
    public async Task UserSlashCommandsAreLoadedFromHome()
    {
        var commands = Path.Combine(_home, "commands");
        Directory.CreateDirectory(commands);
        File.WriteAllText(Path.Combine(commands, "review.md"), "Review $ARGUMENTS");

        var (_, _, _, setup) = await RunTui("-a");

        Assert.Equal("Review a.cs", setup!.Slash.Resolve("/review a.cs").Prompt);
        Assert.Empty(setup.Notices);
    }

    [Fact]
    public async Task CommandsNeverSeeTheKeyOfAModelSwitchedToLater()
    {
        var (_, _, _, setup) = await RunTui("--model", "ollama/llama3");

        var bash = Assert.Single(setup!.Tools.OfType<BashTool>());
        Assert.Equal(["OLLAMA_API_KEY", "TAVILY_API_KEY", "BRAVE_API_KEY"], bash.HiddenEnvironment);
        Assert.False(setup.Slash.Resolve("/model openrouter/free").Status is null);
        Assert.Equal("openrouter", setup.Active.ProviderName);

        // The run asks for the key before a command can be started.
        await foreach (var _ in Conversation.NewRunFn(setup)("hi", () => []).Stream.Events(default))
        {
        }
        Assert.Contains("OPENROUTER_API_KEY", bash.HiddenEnvironment);
        // Not pinet's business: the user's own programs may need it.
        Assert.DoesNotContain("OPENAI_API_KEY", bash.HiddenEnvironment);
    }

    [Fact]
    public async Task SlashCommandProblemsAreNoticesNotFailures()
    {
        var commands = Path.Combine(_home, "commands");
        Directory.CreateDirectory(commands);
        var builtin = "cli-test-" + Guid.NewGuid().ToString("N");
        SlashRegistry.RegisterBuiltin(builtin, "", _ => "built-in");
        File.WriteAllText(Path.Combine(commands, builtin + ".md"), "mine");

        var shadowed = await RunTui("-a");
        File.WriteAllText(Path.Combine(commands, "bad.md"), "---\nnever closed");
        File.WriteAllText(Path.Combine(commands, "good.md"), "good");
        var bad = await RunTui("-a");

        Assert.Contains(builtin, Assert.Single(shadowed.Setup!.Notices));
        Assert.Equal(0, bad.Code);
        Assert.Equal(2, bad.Setup!.Notices.Count);
        Assert.StartsWith("commands not loaded:\n  command bad: ", bad.Setup.Notices[0]);
        Assert.Equal("good", bad.Setup.Slash.Resolve("/good").Prompt); // pigo: unknown command
        Assert.Equal("built-in", bad.Setup.Slash.Resolve("/" + builtin).Prompt);
    }

    // An empty environment: no API key is ever found.
    private static CredentialStore NoKeys() => new(getEnvironmentVariable: _ => null);

    // Never the real ~/.pinet: its config.toml would change what these tests do.
    private static readonly string NoHome = Path.Combine(Path.GetTempPath(), "pinet-no-home-" + Guid.NewGuid().ToString("N"));

    private static async Task<(int Code, string Stdout, string Stderr)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, stdout, stderr, Path.GetTempPath(), NoKeys(), home: NoHome, getEnv: _ => null);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Theory]
    [InlineData(new[] { "-p", "hello" }, "hello")]
    [InlineData(new[] { "--print", "hello" }, "hello")]
    [InlineData(new[] { "-p=hello" }, "hello")]
    [InlineData(new[] { "--print=a=b" }, "a=b")]
    [InlineData(new[] { "read", "the", "README" }, "read the README")]
    [InlineData(new[] { "-phello" }, "hello")]
    [InlineData(new[] { "-p", "-x" }, "-x")] // the next argument is the value, whatever it looks like
    [InlineData(new[] { "-p=" }, "=")]       // pflag's own corner case
    [InlineData(new[] { "-", "a" }, "- a")]
    [InlineData(new[] { "--", "-p", "x" }, "-p x")]
    [InlineData(new[] { "fix", "--no-tools", "it", "--", "--model" }, "fix it --model")] // flags may follow the prompt
    public void PromptFromFlagsOrPositionalArgs(string[] args, string expected)
    {
        Assert.True(CliApp.TryParse(args, out var options, out _));

        Assert.Equal(expected, options.Prompt);
    }

    [Fact]
    public void FlagsAndDefaults()
    {
        Assert.True(CliApp.TryParse(["-p", "x"], out var defaults, out _));
        Assert.Equal(("text", "", new ConfigLayer()), (defaults.OutputFormat, defaults.BaseUrl, defaults.ToLayer()));

        Assert.True(CliApp.TryParse(["--model", "ollama/llama3", "--base-url=http://h:11434/v1", "--output-format", "stream-json", "--no-tools", "-p", "x"], out var set, out _));
        Assert.Equal(("ollama/llama3", "http://h:11434/v1", "stream-json", (bool?)true), (set.Model, set.BaseUrl, set.OutputFormat, set.NoTools));
    }

    [Theory]
    [InlineData(new[] { "--bogus" }, "unknown flag: --bogus")]
    [InlineData(new[] { "--p", "x" }, "unknown flag: --p")]
    [InlineData(new[] { "-model", "x" }, "unknown shorthand flag: 'm' in -model")] // one dash was enough before article 38
    [InlineData(new[] { "-print", "x" }, "write --print or -p")]                   // pflag would run the prompt "rint"
    [InlineData(new[] { "-print=x" }, "write --print or -p")]
    [InlineData(new[] { "---model", "x" }, "bad flag syntax: ---model")]
    [InlineData(new[] { "--model" }, "flag needs an argument: --model")]
    [InlineData(new[] { "-p" }, "flag needs an argument: 'p' in -p")]
    [InlineData(new[] { "--no-tools=maybe", "x" }, "invalid argument \"maybe\" for \"--no-tools\" flag")]
    public async Task BadFlagsAreUsageErrors(string[] args, string message)
    {
        var (code, _, stderr) = await Run(args);

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains(message, stderr);
    }

    [Fact]
    public async Task VersionPrintsOneLineForABugReport()
    {
        Assert.Equal((CliApp.ExitOk, $"pinet {CliApp.Version}", ""), await Run("--version") is var (code, stdout, stderr) ? (code, stdout.Trim(), stderr) : default);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--no-tools", "hi", "--help", "--bogus")]
    public async Task HelpListsEveryFlagAndSucceeds(params string[] args)
    {
        var (code, stdout, stderr) = await Run(args);

        Assert.Equal((CliApp.ExitOk, ""), (code, stderr));
        foreach (var flag in new[] { "print", "model", "base-url", "output-format", "no-tools", "no-tui", "no-skills", "no-memory", "approve", "allowed-tools", "disallowed-tools", "context-window", "list-sessions", "resume", "continue", "version", "help" })
        {
            Assert.Contains($"--{flag} ", stdout);
        }
        Assert.Contains("(default \"openrouter/free\")", stdout);
    }

    [Theory]
    [InlineData("--no-tools", true)]
    [InlineData("--no-tools=T", true)]
    [InlineData("--no-tools=0", false)]
    public void BooleanFlagsTakeAValueOnlyAfterEquals(string flag, bool expected)
    {
        Assert.True(CliApp.TryParse([flag, "false"], out var options, out _));

        Assert.Equal((expected, "false"), (options.NoTools, options.Prompt));
    }

    [Fact]
    public async Task NoPromptIsAUsageError()
    {
        var (code, stdout, stderr) = await Run();

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Equal("", stdout);
        Assert.Contains("no prompt", stderr);
    }

    [Fact]
    public async Task NoPromptOnATerminalStartsTheTui()
    {
        // Program passes `interactive` only when stdout is a terminal.
        var cwd = Path.GetTempPath();
        InteractiveSetup? seen = null;

        var code = await CliApp.RunAsync(["--model", "ollama/llama3"], new StringWriter(), new StringWriter(), cwd, NoKeys(),
            interactive: setup => { seen = setup; return 7; }, home: _home, skills: Skills, getEnv: _ => null);

        Assert.Equal(7, code);
        Assert.NotNull(seen);
        Assert.Equal(("ollama/llama3", "ollama"), (seen.Active.Model, seen.Active.ProviderName)); // same model id the headless path uses
        Assert.Equal(19, seen.Tools.Count);
        Assert.Contains("- Working directory: " + cwd, seen.Session.Context.SystemPrompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoTuiStartsTheReplWithOrWithoutATerminal(bool terminal)
    {
        InteractiveSetup? seen = null;

        var code = await CliApp.RunAsync(["--no-tui", "--model", "ollama/llama3"], new StringWriter(), new StringWriter(), Path.GetTempPath(), NoKeys(),
            interactive: terminal ? _ => 1 : null, home: _home, skills: Skills, getEnv: _ => null, repl: setup => { seen = setup; return Task.FromResult(7); });

        Assert.Equal(7, code);
        Assert.Equal("ollama/llama3", seen?.Active.Model);
    }

    [Theory]
    [InlineData("read,grep", null, "read grep")]
    [InlineData("bash", null, "bash bash_output kill_bash")]
    [InlineData("bash", "kill_bash", "bash bash_output")]
    [InlineData("Read, BASH", "bash", "read")]
    [InlineData(null, "bash, write ,edit", "read grep find webfetch websearch todo task schedule_create schedule_list schedule_delete memory_search memory_save memory_delete session_search")]
    public async Task ToolListsNarrowTheTools(string? allowed, string? disallowed, string expected)
    {
        string[] args = [.. allowed is null ? [] : new[] { "--allowed-tools", allowed }, .. disallowed is null ? [] : new[] { "--disallowed-tools=" + disallowed }];

        var (code, _, _, setup) = await RunTui(args);

        Assert.Equal(0, code);
        Assert.Equal(expected, string.Join(' ', setup!.Tools.Select(t => t.Name)));
        Assert.Equal(setup.Tools, setup.Session.Context.Tools); // what the model is offered
    }

    [Theory]
    [InlineData("unknown tool \"bsh\"", "--disallowed-tools", "bsh")]
    [InlineData("no tool named", "--allowed-tools", " , ")]
    [InlineData("leave no tool", "--allowed-tools", "read", "--disallowed-tools", "read")]
    [InlineData("--no-tools leaves nothing", "--no-tools", "--allowed-tools", "read")]
    public async Task AToolListThatDoesNotDoWhatItSaysIsAnError(string message, params string[] args)
    {
        foreach (var prompt in new string[][] { [], ["-p", "hi"] })
        {
            var (code, _, stderr, setup) = await RunTui([.. args, .. prompt]);

            Assert.Equal(CliApp.ExitUsage, code);
            Assert.Null(setup);
            Assert.Contains(message, stderr);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true, "-a")]
    [InlineData(true, "--approve")]
    [InlineData(false, "--approve=false")]
    public async Task ApproveIsForThisSession(bool trusted, params string[] args)
    {
        var (_, _, _, setup) = await RunTui(args);

        Assert.Equal(trusted, setup!.Approvals.IsTrusted);
        Assert.Equal(!trusted, setup.Notices.Any(n => n.Contains("/trust on", StringComparison.Ordinal)));
        Assert.False(File.Exists(Path.Combine(_home, "trust.json")));
    }

    [Fact]
    public void ShortFlagsCanBeJoinedButApproveNeedsTwoDashes()
    {
        Assert.True(CliApp.TryParse(["-ap", "hi"], out var options, out _));
        Assert.Equal((true, "hi"), (options.Approve, options.Prompt));

        Assert.False(CliApp.TryParse(["-approve"], out _, out var error)); // would be -a -p "prove"
        Assert.Contains("--approve", error);
    }

    [Theory]
    [InlineData(128000)]
    [InlineData(32000, "--context-window", "32000")]
    [InlineData(0, "--context-window=0")]
    public async Task TheContextWindowCanBeGiven(int expected, params string[] args) =>
        Assert.Equal(expected, (await RunTui(args)).Setup!.Active.ContextWindow);

    [Theory]
    [InlineData("-1")]
    [InlineData("32k")]
    [InlineData("")]
    public void AContextWindowIsANumber(string value)
    {
        Assert.False(CliApp.TryParse(["--context-window", value], out _, out var error));
        Assert.Contains("--context-window", error);
    }

    [Fact]
    public async Task NoSkillsLoadsNone()
    {
        Write("test-skills/greet.md", "---\nname: greet\ndescription: d\n---\nhi");

        Assert.True((await RunTui()).Setup!.Slash.TryGet("greet", out _));
        Assert.False((await RunTui("--no-skills")).Setup!.Slash.TryGet("greet", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheModelLoadsASkillByItself(bool interactive)
    {
        using var server = new System.Net.HttpListener();
        var url = $"http://localhost:{FreePort()}/";
        server.Prefixes.Add(url);
        server.Start();
        Write("test-skills/greet/SKILL.md", "---\ndescription: how to greet\n---\nSay ahoy. See words.md.");
        Write("test-skills/greet/words.md", "ahoy matey");
        var words = Path.Combine(Skills, "greet", "words.md");
        static string Call(string name, object arguments) => System.Text.Json.JsonSerializer.Serialize(new
        {
            tool_calls = new[] { new { index = 0, id = "c-" + name, function = new { name, arguments = System.Text.Json.JsonSerializer.Serialize(arguments) } } },
        });
        var requests = new List<string>();
        var serving = Task.Run(async () =>
        {
            foreach (var delta in new[] { Call("skill", new { name = "greet" }), Call("read", new { path = words }), """{"content":"done"}""" })
            {
                var http = await server.GetContextAsync();
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    requests.Add(await body.ReadToEndAsync());
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + delta + "}]}\n\ndata: [DONE]\n\n");
            }
        });
        var credentials = new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null);
        var stderr = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cwd = Directory.CreateTempSubdirectory("pinet-skill-").FullName;
        try
        {
            // Not trusted: neither call may ask.
            var code = await CliApp.RunAsync(interactive ? ["--base-url", url] : ["--base-url", url, "-p", "go"], new StringWriter(), stderr, cwd,
                credentials, timeout.Token, home: _home, skills: Skills, getEnv: _ => null,
                interactive: setup => Conversation.NewRunFn(setup)("go", () => []).DrainAsync(ev => Assert.IsNotType<ToolApprovalEvent>(ev)).GetAwaiter().GetResult() is null ? 0 : 1);
            Assert.True(code == 0, stderr.ToString());
        }
        finally
        {
            Directory.Delete(cwd, true);
        }
        await serving.WaitAsync(timeout.Token);
        Assert.Contains("1 skill can be loaded with the skill tool:\\n- greet: how to greet", requests[0]);
        Assert.Contains("Say ahoy. See words.md.", requests[1]);
        Assert.Contains("ahoy matey", requests[2]);
    }

    [Fact]
    public async Task TheSkillToolIsThereOnlyWhenTheModelHasASkill()
    {
        async Task<bool> Has(params string[] args) => (await RunTui(args)).Setup!.Tools.Any(t => t.Name == "skill");

        Assert.False(await Has());
        Write("test-skills/mine.md", "---\ndescription: d\ndisable-model-invocation: true\n---\nhi");
        Assert.False(await Has());
        Assert.False(await Has("--allowed-tools", "read,skill")); // a known name, also without skills
        Write("test-skills/greet.md", "---\ndescription: d\n---\nhi");
        Assert.True(await Has());
        Assert.True(await Has("--allowed-tools", "read,skill"));
        Assert.False(await Has("--disallowed-tools", "skill"));
        Assert.False(await Has("--no-skills"));
        Assert.False(await Has("--no-tools"));
        Assert.True((await RunTui("--no-tools")).Setup!.Slash.TryGet("mine", out _)); // the user still has them
    }

    [Fact]
    public async Task APromptNeverStartsTheTui()
    {
        var started = false;

        var code = await CliApp.RunAsync(["-p", "hi"], new StringWriter(), new StringWriter(), Path.GetTempPath(), NoKeys(),
            interactive: _ => { started = true; return 0; }, home: _home, skills: Skills, getEnv: _ => null);

        Assert.False(started);
        Assert.Equal(CliApp.ExitFailure, code); // headless, missing key
    }

    [Fact]
    public async Task TheTuiDoesNotStartWithAnUnreadableAgentsFile()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(cwd, "AGENTS.md"));
        try
        {
            var started = false;
            var stderr = new StringWriter();

            var code = await CliApp.RunAsync([], new StringWriter(), stderr, cwd, NoKeys(), interactive: _ => { started = true; return 0; }, home: _home, skills: Skills, getEnv: _ => null);

            Assert.False(started);
            Assert.Equal(CliApp.ExitFailure, code);
            Assert.StartsWith("pinet: read ", stderr.ToString());
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [Fact]
    public async Task UnknownOutputFormatIsAUsageError()
    {
        var (code, _, stderr) = await Run("--output-format", "xml", "-p", "x");

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains("unknown --output-format \"xml\"", stderr);
    }

    [Fact]
    public async Task MissingKeyFailsWithExitOneAndNoNetwork()
    {
        // OpenRouter needs a key; with an empty environment the provider refuses
        // before any request is built, so this never leaves the machine.
        var (code, stdout, stderr) = await Run("--no-tools", "-p", "hi");

        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Equal("", stdout);
        Assert.Contains("openrouter: missing API key", stderr);
    }

    [Theory]
    [InlineData("openai/gpt-4o", "", "openrouter", "openai/gpt-4o")]
    [InlineData("openrouter/free", "", "openrouter", "openrouter/free")] // part of the id, not a prefix to strip like ollama/
    [InlineData("ollama/llama3", "", "ollama", "llama3")]
    [InlineData("llama3", "http://localhost:11434/v1", "ollama", "llama3")]
    [InlineData("nvidia/z-ai/glm-5.3-flash", "", "nvidia", "z-ai/glm-5.3-flash")]
    [InlineData("nvidia/nvidia/nemotron-3-ultra-550b-a55b", "", "nvidia", "nvidia/nemotron-3-ultra-550b-a55b")]
    [InlineData("nvidia/nemotron-3-super-120b-a12b", "", "openrouter", "nvidia/nemotron-3-super-120b-a12b")] // the maker, not the host
    [InlineData("mistral:7b", "http://localhost:11434/v1", "ollama", "mistral:7b")] // a size, not a provider
    [InlineData("ollama:mistral:7b", "", "ollama", "mistral:7b")]
    [InlineData("openai:gpt-6", "", "openai", "gpt-6")]
    [InlineData("groq:openai/gpt-oss-120b", "", "groq", "openai/gpt-oss-120b")]
    [InlineData("z-ai/glm:free", "", "openrouter", "z-ai/glm:free")]
    [InlineData("claude-opus-5-6", "", "anthropic", "claude-opus-5-6")]
    [InlineData("gemini-flash", "", "google", "gemini-flash")]
    [InlineData("gpt-6", "http://box/v1", "openrouter", "gpt-6")] // the key of OpenAI must not go to box
    [InlineData("openai:gpt-6", "http://box/v1", "openai", "gpt-6")]
    [InlineData("nobody:x", "", "openrouter", "nobody:x")]
    public void ResolveProvider(string model, string baseUrl, string expectedName, string expectedId)
    {
        var choice = ModelChoice.For(Configuration.Resolve(new ConfigLayer { Model = model }), baseUrl);
        var (provider, name, wireId) = ModelChoice.Build(choice.Model, choice.Settings);

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedName, provider.Name);
        Assert.Equal(expectedId, Assert.Single(provider.Models).Id);
        Assert.Equal(expectedId, wireId);
    }

    [Fact]
    public void EveryPresetResolvesToTheProviderItIsListedUnder()
    {
        Assert.All(Presets.All, p => Assert.Equal(p.Provider, ModelChoice.Resolve(p.Id, new Dictionary<string, ProviderSettings>()).Provider));
        Assert.Distinct(Presets.All.Select(p => p.Id));
        Assert.Contains(Presets.All, p => p.Id == Configuration.DefaultModel);
    }

    [Fact]
    public void FreePresetsAndOnlyThoseSayFree()
    {
        // A paid model that says "free" costs the user money: one missing ":free" is enough.
        static bool IsFree(PresetModel p) => p.Id == "openrouter/free" || p.Id.EndsWith(":free", StringComparison.Ordinal);

        Assert.All(Presets.All, p => Assert.Equal(IsFree(p), p.DisplayName.Contains("free", StringComparison.OrdinalIgnoreCase)));
        Assert.True(Presets.All.Count(IsFree) > 1);
        Assert.All(Presets.All.Where(IsFree), p => Assert.Equal("openrouter", p.Provider));
    }

    [Theory]
    [InlineData("ollama/llama3", "llama3")]
    [InlineData("nvidia/z-ai/glm-5.3-flash", "z-ai/glm-5.3-flash")]
    [InlineData("openrouter/free", "openrouter/free")]
    public async Task TheServerGetsTheIdItKnows(string model, string expected)
    {
        // A real request to a local server: the id has to be right on the wire,
        // not only in the provider's model list.
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/v1";
        var received = ReceiveOne(server);

        await CliApp.RunAsync(["--no-tools", "--model", model, "--base-url", url, "-p", "hi"],
            new StringWriter(), new StringWriter(), Directory.GetCurrentDirectory(),
            new CredentialStore(getEnvironmentVariable: _ => "fake-key"), home: _home, skills: Skills, getEnv: _ => null);

        Assert.Contains($"\"model\":\"{expected}\"", await received.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheUiSendsTheIdTheServerKnowsToo()
    {
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/v1";
        var (_, _, _, setup) = await RunTui("--no-tools", "--model", "ollama/llama3", "--base-url", url);
        var received = ReceiveOne(server);

        var run = Conversation.NewRunFn(setup!)("hi", () => []);
        await foreach (var _ in run.Stream.Events(CancellationToken.None))
        {
            // The run waits for its events to be read.
        }

        Assert.Contains("\"model\":\"llama3\"", await received.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("ollama/llama3", setup!.Session.Header.Model); // the user's name for it
    }

    // ReceiveOne answers one request with 400, which is not retried, and returns it.
    private static async Task<string> ReceiveOne(System.Net.Sockets.TcpListener server)
    {
        using var client = await server.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var text = "";
        var buffer = new byte[65536];
        while (!text.Contains("\"stream_options\"", StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(buffer);
            if (n == 0)
            {
                break;
            }
            text += System.Text.Encoding.UTF8.GetString(buffer, 0, n);
        }
        await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        return text;
    }

    [Fact]
    public void BuiltinToolsAreRootedAtTheWorkingDirectory()
    {
        var tools = CliApp.BuiltinTools("C:/work", disabled: false, ["SOME_KEY"]);

        Assert.Equal(["read", "write", "edit", "grep", "find", "bash", "bash_output", "kill_bash", "webfetch", "websearch", "todo", "skill", "task"], tools.Select(t => t.Name));
        Assert.Equal("C:/work", tools.OfType<ReadTool>().Single().Root);
        Assert.Equal("C:/work", tools.OfType<BashTool>().Single().Dir);
        Assert.Equal(["SOME_KEY"], tools.OfType<BashTool>().Single().HiddenEnvironment);
        Assert.Empty(CliApp.BuiltinTools("C:/work", disabled: true, ["SOME_KEY"]));
        Assert.Equal((4, 2), (tools.OfType<TaskTool>().Single().AtOnce, CliApp.BuiltinTools("C:/work", disabled: false, subAgentsAtOnce: 2).OfType<TaskTool>().Single().AtOnce));
    }

    [Fact]
    public async Task CommandsInTheBackgroundEndWithPinet()
    {
        // The runners of the CI all have a bash; so does whoever uses pinet.
        BashJobs? jobs = null;
        var said = new List<string>();
        string Start(InteractiveSetup setup) => RunReader.ContentText(setup.Tools.OfType<BashTool>().Single().ExecuteAsync("1",
            System.Text.Json.JsonDocument.Parse("""{"command":"sleep 60\n# more","run_in_background":true}""").RootElement, null, default).GetAwaiter().GetResult().Content);

        await CliApp.RunAsync([], new StringWriter(), new StringWriter(), Path.GetTempPath(), NoKeys(), interactive: setup =>
        {
            void Type(string line) => said.Add(UserLine.Read(line, setup.Slash).Text);
            jobs = setup.Tools.OfType<BashTool>().Single().Jobs;
            Type("/jobs");
            Start(setup);
            Start(setup);
            Type("/jobs stop bash_1");
            jobs!.All[0].Ended.Wait(20_000);
            Type("/jobs stop bash_1");
            Type("/jobs stop bash_9");
            Type("/jobs stop");
            Type("/jobs");
            return 0;
        }, home: _home, skills: Skills, getEnv: _ => null);

        Assert.Equal(["no commands in the background", "stopped bash_1", "bash_1 had ended already", "no background command \"bash_9\"", "usage: /jobs, or /jobs stop <id>"], said[..5]);
        Assert.Matches(@"^bash_1  stopped, since \d\d:\d\d: sleep 60 …\nbash_2  running, since \d\d:\d\d: sleep 60 …$", said[5]);
        await jobs!.All[1].Ended.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("stopped", jobs.All[1].Status);
    }

    [Fact]
    public async Task WhatTheToolsWriteCanBeRewound()
    {
        var (_, _, _, setup) = await RunTui();
        Assert.Same(setup!.Session.Files, setup.Tools.OfType<WriteTool>().Single().History);
        Assert.Same(setup.Session.Files, setup.Tools.OfType<EditTool>().Single().History);
    }

    [Fact]
    public void SystemPromptReadsOnlyTheWorkingDirectorysAgentsFile()
    {
        var parent = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(parent, "app");
        Directory.CreateDirectory(cwd);
        try
        {
            File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "PARENT RULE");
            File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Always answer in haiku.");

            var prompt = CliApp.BuildSystemPrompt(cwd);

            Assert.StartsWith(SystemPrompt.DefaultBaseInstruction, prompt);
            Assert.Contains("- Working directory: " + cwd, prompt);
            Assert.Matches(@"- OS: (windows|linux|darwin)/\w+", prompt);
            Assert.EndsWith("Always answer in haiku.", prompt);
            Assert.DoesNotContain("PARENT RULE", prompt);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task UnreadableAgentsFileFailsWithExitOne()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(cwd, "AGENTS.md")); // a directory: exists, unreadable
        try
        {
            var stderr = new StringWriter();

            var code = await CliApp.RunAsync(["-p", "hi"], new StringWriter(), stderr, cwd, NoKeys(), home: NoHome, getEnv: _ => null);

            Assert.Equal(CliApp.ExitFailure, code);
            Assert.StartsWith("pinet: read " + Path.Combine(cwd, "AGENTS.md"), stderr.ToString());
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    // --- keeping the API key from the model (33.1) ---------------------------

    [Fact]
    public async Task CommandsDoNotInheritTheKeyInUse()
    {
        var bash = Assert.IsType<BashTool>((await RunTui()).Setup!.Tools.Single(t => t.Name == "bash"));

        Assert.Contains("OPENROUTER_API_KEY", bash.HiddenEnvironment);
    }

    [Fact]
    public async Task HeadlessNeverSendsAKeyFoundInAFile()
    {
        // The whole command against a local server standing in for the model: it
        // asks for a file that holds the key, then answers.
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "notes.txt"), "the key is fake-key-123456 ok");
        using var server = new System.Net.HttpListener();
        var url = $"http://localhost:{FreePort()}/";
        server.Prefixes.Add(url);
        server.Start();
        var requests = new List<string>();
        var serving = Task.Run(async () =>
        {
            foreach (var delta in new[]
            {
                """{"tool_calls":[{"index":0,"id":"c1","function":{"name":"read","arguments":"{\"path\":\"notes.txt\"}"}}]}""",
                """{"content":"done"}""",
            })
            {
                var http = await server.GetContextAsync();
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    requests.Add(await body.ReadToEndAsync());
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + delta + "}]}\n\ndata: [DONE]\n\n");
            }
        });
        var credentials = new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var code = await CliApp.RunAsync(["--base-url", url, "-p", "go"], stdout, stderr, _home, credentials, timeout.Token, home: _home, skills: Skills, getEnv: _ => null);

        Assert.True(code == 0, stderr.ToString());
        await serving.WaitAsync(timeout.Token);
        Assert.Contains("[REDACTED:OPENROUTER_API_KEY]", requests[1]);
        Assert.DoesNotContain("fake-key-123456", requests[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheModelHearsThatABackgroundCommandHasEnded(bool interactive)
    {
        // As above: whoever runs this has a bash.
        using var server = new System.Net.HttpListener();
        var url = $"http://localhost:{FreePort()}/";
        server.Prefixes.Add(url);
        server.Start();
        var requests = new List<string>();
        static string Bash(string arguments) => "{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"bash\",\"arguments\":" + System.Text.Json.JsonSerializer.Serialize(arguments) + "}}]}";
        var serving = Task.Run(async () =>
        {
            foreach (var delta in new[] { Bash("""{"command":"sleep 0.8; exit 6","run_in_background":true}"""), Bash("""{"command":"sleep 1.5"}"""), """{"content":"done"}""" })
            {
                var http = await server.GetContextAsync();
                using (var body = new StreamReader(http.Request.InputStream))
                {
                    requests.Add(await body.ReadToEndAsync());
                }
                http.Response.ContentType = "text/event-stream";
                await using var reply = new StreamWriter(http.Response.OutputStream);
                await reply.WriteAsync("data: {\"choices\":[{\"delta\":" + delta + "}]}\n\ndata: [DONE]\n\n");
            }
        });
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string[] args = ["--base-url", url, "--approve"];
        var credentials = new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? "fake-key-123456" : null);

        var code = await CliApp.RunAsync(interactive ? args : [.. args, "--output-format", "stream-json", "-p", "go"], stdout, stderr, _home, credentials, timeout.Token,
            interactive: setup =>
            {
                var error = Conversation.NewRunFn(setup)("go", () => []).DrainAsync(_ => { }).GetAwaiter().GetResult();
                var status = UserLine.Read("/status", setup.Slash).Text;
                Assert.Contains("used since pinet started: 3 requests, tokens unknown\n  bash: 2 calls, ", status);
                Assert.Contains("API key: from OPENROUTER_API_KEY", status);
                return error is null ? 0 : 1;
            },
            home: _home, skills: Skills, getEnv: _ => null);

        Assert.True(code == 0, stderr.ToString());
        await serving.WaitAsync(timeout.Token);
        Assert.DoesNotContain("has ended", requests[1]);
        Assert.Contains("The background command bash_1 has ended (exited with code 6): sleep 0.8; exit 6", requests[2]);
        if (!interactive)
        {
            var end = System.Text.Json.Nodes.JsonNode.Parse(stdout.ToString().Trim().Split('\n')[^1])!;
            Assert.Equal((3, 2), ((int)end["stats"]!["requests"]!, (int)end["stats"]!["tools"]!["bash"]!["calls"]!));
            Assert.Contains("{\"type\":\"reminder\",\"about\":\"jobs\",\"text\":\"The background command bash_1 has ended", stdout.ToString());
        }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
    }
}
