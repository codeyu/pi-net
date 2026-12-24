// pi-net tests for the line-based REPL (Go: internal/cli/repl/repl_test.go). The
// agent side is the real loop over FauxProvider; the console is a reader and a
// writer.

using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public sealed class ReplTests : IDisposable
{
    private readonly SessionStore _store = new(Path.Combine(Path.GetTempPath(), "pinet-repl-" + Guid.NewGuid().ToString("N")));
    private readonly StringWriter _out = new() { NewLine = "\n" };

    public void Dispose()
    {
        if (Directory.Exists(_store.Directory))
        {
            Directory.Delete(_store.Directory, recursive: true);
        }
    }

    private Repl NewRepl(IProvider provider, TextReader input, string resume = "", Action<ConsoleColor?>? color = null, bool approved = true, params IAgentTool[] tools)
    {
        var session = resume.Length > 0
            ? InteractiveSession.Resume(_store, resume, "system", tools)
            : InteractiveSession.Create(_store, "faux", "faux", "system", tools);
        var active = new ActiveModel("faux", "faux", provider) { FixedWindow = 8000 };
        var slash = new SlashRegistry();
        var approvals = new Approvals(new TrustStore(Path.Combine(_store.Directory, "trust.json")), _store.Directory, approved);
        SessionCommands.Add(slash, active, approvals);
        BranchCommands.Add(slash, active, session);
        slash.AddUser(new SlashCommand("twice", "", SlashCommandSource.User, args => $"{args} {args}"));
        var setup = new InteractiveSetup(active, tools, new CredentialStore(getEnvironmentVariable: _ => null), session, slash, approvals, ["a startup notice"]);
        return new Repl(setup, Conversation.NewRunFn(setup), input, _out, color);
    }

    private async Task<string> Run(IProvider provider, string typed, string resume = "", params IAgentTool[] tools)
    {
        Assert.Equal(0, await NewRepl(provider, new StringReader(typed), resume, tools: tools).RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        return _out.ToString();
    }

    [Fact]
    public async Task ItAnswersKeepsTheConversationAndSavesIt()
    {
        var provider = new FauxProvider(TextTurn("Hello 你好"), TextTurn("Again"));

        var text = await Run(provider, "hi\n\nmore\n/exit\nnever sent\n");

        Assert.Contains("a startup notice\n", text);
        Assert.Contains("pinet(faux)> Hello 你好\n", text);
        Assert.Contains("Again\n", text);
        Assert.Equal(3, provider.RequestAt(1).Context.Messages.Count);
        Assert.Equal(4, _store.Load(Assert.Single(_store.List()).Id).Messages.Count);
    }

    [Fact]
    public async Task TheEndOfTheInputLeaves()
    {
        Assert.EndsWith("pinet(faux)> \n", await Run(new FauxProvider(TextTurn("ok")), "hi"));
    }

    [Fact]
    public async Task ToolsShowTheirArgumentsAndTheirOutcome()
    {
        var provider = new FauxProvider(
            ToolCallsTurn(StopReasons.ToolUse, new ToolCallContent("1", "echo", System.Text.Json.JsonDocument.Parse("""{"x":"y"}""").RootElement),
                new ToolCallContent("2", "missing", default)),
            TextTurn("done"));

        var text = await Run(provider, "go\n", tools: EchoTool());

        Assert.Contains("→ echo {\"x\":\"y\"}\n← echo: ", text);
        Assert.Contains("→ missing\n← missing failed: unknown tool \"missing\"\n", text);
        Assert.True(text.IndexOf("← missing", StringComparison.Ordinal) < text.IndexOf("done", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheTaskListIsShownInFull()
    {
        var provider = new FauxProvider(ToolCallTurn("1", "todo", """{"todos":[{"content":"a","status":"completed"},{"content":"b","status":"pending"}]}"""),
            ToolCallTurn("2", "todo", "{}"), TextTurn("ok"));

        Assert.Contains("→ todo\n← todo:\n  [x] a\n  [ ] b\n  (1/2 completed)\n→ todo\n← todo failed: ", await Run(provider, "go\n", tools: new TodoTool()));
    }

    [Fact]
    public async Task ADiffIsShownInColor()
    {
        var diff = "Edited a (1 replacement(s))\n--- a/a\n+++ b/a\n@@ -1,2 +1,2 @@\n same\n-old\n+new\n";
        var provider = new FauxProvider(ToolCallTurn("1", "edit", "{}"), TextTurn("ok"), ToolCallTurn("2", "edit", "{}"), TextTurn("ok"));
        var tool = new ExecTool("edit", _ => Task.FromResult(new AgentToolResult([new TextContent(diff)]) { Details = new EditDetails("a", 1, "x") }));
        var colors = new List<ConsoleColor?>();
        async Task Go() => await NewRepl(provider, new StringReader("go\n"), color: colors.Add, tools: tool).RunAsync().WaitAsync(TimeSpan.FromSeconds(20));

        await Go();
        Assert.Contains("← edit: Edited a (1 replacement(s))\n  @@ -1,2 +1,2 @@\n   same\n  -old\n  +new\nok\n", _out.ToString());
        Assert.Equal([ConsoleColor.Cyan, ConsoleColor.Red, ConsoleColor.Green], colors.OfType<ConsoleColor>().TakeLast(3));

        diff += string.Concat(Enumerable.Range(1, 48).Select(i => $"+n{i}\n"));
        await Go();
        Assert.Contains("  +n46\n  … 2 more lines\nok\n", _out.ToString());
    }

    [Fact]
    public async Task CommandsWorkAsInTheTui()
    {
        var provider = new FauxProvider(TextTurn("ok"));

        var text = await Run(provider, "/twice ab\n/nope\n/model\n/help\n/quit\n");

        Assert.Equal("ab ab", RunReader.ContentText(Assert.IsType<UserMessage>(provider.RequestAt(0).Context.Messages[^1]).Content));
        Assert.Contains("unknown command \"/nope\"\n", text);
        Assert.Contains("model: faux (provider: faux)\n", text);
        Assert.Contains("/exit — leave pinet\n", text);
    }

    [Fact]
    public async Task AFailedRunSaysWhyAndTheNextPromptWorks()
    {
        var failed = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "http 401" };
        var provider = new FauxProvider([new StreamErrorEvent(failed)], TextTurn("fine now"));

        var text = await Run(provider, "a\nb\n");

        Assert.Contains("error: http 401\n", text);
        Assert.Contains("fine now\n", text);
    }

    [Fact]
    public async Task AResumedSessionGoesOn()
    {
        _store.Save(new SessionHeader { Id = "old", UpdatedAt = DateTime.UtcNow, Model = "m" }, SampleMessages());
        var provider = new FauxProvider(TextTurn("more"));

        var text = await Run(provider, "and now?\n", resume: "old");

        Assert.Contains($"session old, resumed with {SampleMessages().Count} messages", text);
        Assert.Equal(SampleMessages().Count + 1, provider.RequestAt(0).Context.Messages.Count);
    }

    [Fact]
    public async Task ControlCharactersDoNotReachTheTerminal()
    {
        // Clear the screen, and set the clipboard.
        var text = await Run(new FauxProvider(TextTurn("a\u001b[2Jb\tc\u001b]52;c;eA==\u0007\u009bd\r\ne")), "hi\n");

        Assert.Contains("a[2Jb\tc]52;c;eA==d\ne\n", text);
        Assert.DoesNotContain(text, c => char.IsControl(c) && c is not ('\n' or '\t'));
    }

    private sealed class HangingTool
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IAgentTool Tool => new ExecTool("hang", async ct =>
        {
            Started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new AgentToolResult([]);
        });
    }

    [Fact]
    public async Task InterruptStopsTheRunNotTheRepl()
    {
        var hanging = new HangingTool();
        var repl = NewRepl(new FauxProvider(ToolCallTurn("1", "hang", "{}"), TextTurn("still here")), new StringReader("go\nnext\n"), tools: hanging.Tool);
        Assert.False(repl.Interrupt()); // no run: the default, ending pinet, applies

        var running = Task.Run(repl.RunAsync);
        await hanging.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(repl.Interrupt());

        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("→ hang\n^C interrupted\n", _out.ToString());
        Assert.Contains("still here\n", _out.ToString());
        Assert.False(repl.Interrupt());
    }

    [Theory]
    [InlineData("y\ny\n", 2, "yes to each")]
    [InlineData("a\n", 2, "asked once")]
    [InlineData("\nno\n", 0, "no is the default")]
    [InlineData("what?\nYES\nn\n", 1, "asks until it gets an answer")]
    [InlineData("", 0, "the end of the input is a no")]
    public async Task ItAsksBeforeAToolActs(string answers, int expected, string why)
    {
        var runs = 0;
        var act = new ExecTool("act", _ => { runs++; return Task.FromResult(new AgentToolResult([])); });
        var provider = new FauxProvider(ToolCallTurn("1", "act", "{\"x\":\"y\"}"), ToolCallTurn("2", "act", "{}"), TextTurn("finished"));

        await NewRepl(provider, new StringReader("go\n" + answers), approved: false, tools: act).RunAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(expected == runs, why);
        Assert.Contains("allow act?\n{\"x\":\"y\"}\n[y]es", _out.ToString());
        Assert.Contains("finished\n", _out.ToString());
    }

    // Typist hands out lines as they are typed. Like a console, a read waits and
    // cannot be cancelled.
    private sealed class Typist : TextReader
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string> _lines = [];

        public void Type(string line) => _lines.Add(line);

        public override string? ReadLine() => _lines.Take();
    }

    [Fact]
    public async Task CtrlCAtAQuestionIsANoAndTheNextLineIsAPrompt()
    {
        var runs = 0;
        var act = new ExecTool("act", _ => { runs++; return Task.FromResult(new AgentToolResult([])); });
        var provider = new FauxProvider(ToolCallTurn("1", "act", "{}"), TextTurn("answer"));
        var typist = new Typist();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repl = NewRepl(provider, typist, approved: false, color: c => { if (c == ConsoleColor.Yellow) { asked.TrySetResult(); } }, tools: act);

        var running = Task.Run(repl.RunAsync);
        typist.Type("go");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(repl.Interrupt());
        typist.Type("yes"); // for the prompt, not for the question
        typist.Type("/exit");

        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(0, runs);
        Assert.Equal("yes", RunReader.ContentText(Assert.IsType<UserMessage>(provider.RequestAt(1).Context.Messages[^1]).Content));
        Assert.Contains("^C interrupted\n", _out.ToString());
    }

    // CtrlCWithEnter presses Ctrl+C at the question and lets the typed "yes" arrive
    // right behind it, while the REPL is still waiting for the line.
    private sealed class CtrlCWithEnter : TextReader
    {
        private int _lines;

        public Repl? Repl { get; set; }

        public override string? ReadLine()
        {
            switch (_lines++)
            {
                case 0:
                    return "go";
                case 1:
                    Repl!.Interrupt();
                    return "yes";
                default:
                    return null;
            }
        }
    }

    [Fact]
    public async Task ALineThatComesWithCtrlCIsNotLost()
    {
        for (var i = 0; i < 20; i++) // which one is seen first varies
        {
            var runs = 0;
            var act = new ExecTool("act", _ => { runs++; return Task.FromResult(new AgentToolResult([])); });
            var keys = new CtrlCWithEnter();
            var provider = new FauxProvider(ToolCallTurn("1", "act", "{}"), TextTurn("answer"));
            keys.Repl = NewRepl(provider, keys, approved: false, tools: act);

            await keys.Repl.RunAsync().WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(0, runs);
            Assert.Equal("yes", RunReader.ContentText(Assert.IsType<UserMessage>(provider.RequestAt(1).Context.Messages[^1]).Content));
        }
    }

    [Fact]
    public async Task CompactSummarizesSavesAndAResumedSessionStillHasIt()
    {
        var provider = new FauxProvider(TextTurn("reply one"), TextTurn(new string('b', 9000)), TextTurn("SUMMARY"), TextTurn("after"));

        var text = await Run(provider, $"/compact\n{new string('a', 9000)}\nmore\n/compact now\n/compact\ngo on\n");

        Assert.Contains("nothing to summarize", text);
        Assert.Contains("usage: /compact", text);
        Assert.Contains("3 messages summarized, the last 1 kept", text);
        Assert.Equal(3, provider.RequestAt(3).Context.Messages.Count);

        var again = new FauxProvider(TextTurn("resumed"));
        var id = Assert.Single(_store.List()).Id;
        Assert.Equal(7, _store.Load(id).Messages.Count);
        await Run(again, "hi\n", resume: id);
        Assert.Contains("SUMMARY", RunReader.ContentText(((UserMessage)again.RequestAt(0).Context.Messages[0]).Content));
    }

    [Fact]
    public async Task ColorsAreAlwaysReset()
    {
        var colors = new List<ConsoleColor?>();
        var provider = new FauxProvider(ToolCallTurn("1", "missing", "{}"), TextTurn("done"));

        await NewRepl(provider, new StringReader("go\n"), color: colors.Add).RunAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([ConsoleColor.Green, null, ConsoleColor.Red, null], colors);
    }

    private sealed class ClosedWriter : StringWriter
    {
        public override void Write(char value) => throw new IOException("broken pipe");

        public override void Write(string? value) => throw new IOException("broken pipe");
    }

    [Fact]
    public async Task AClosedOutputEndsItQuietly()
    {
        var active = new ActiveModel("faux", "faux", new FauxProvider());
        var setup = new InteractiveSetup(active, [], new CredentialStore(getEnvironmentVariable: _ => null),
            InteractiveSession.Create(_store, "faux", "faux", "s", []), new SlashRegistry(), new Approvals(new TrustStore("none"), "."), []);

        Assert.Equal(CliApp.ExitFailure, await new Repl(setup, Conversation.NewRunFn(setup), new StringReader("hi\n"), new ClosedWriter()).RunAsync());
    }

    [Fact]
    public async Task ASubAgentsCallsSayWhoseTheyAre()
    {
        var provider = new FauxProvider(
            ToolCallTurn("1", "task", """{"description":"find it","prompt":"p"}"""), // the main agent
            ToolCallTurn("1", "echo", "{}"), TextTurn("the report"), // its sub-agent
            ToolCallTurn("1", "echo", "{}"), TextTurn("done")); // an id used again belongs to no task

        var text = await Run(provider, "go\n", tools: [EchoTool(), new TaskTool()]);

        Assert.Contains("→ task find it\n  [find it] echo\n← task [find it]: the report\n→ echo\n← echo: echo\ndone\n", text);
    }

    [Fact]
    public async Task TreeChangesWhatTheModelSees()
    {
        var provider = new FauxProvider(TextTurn("a1"), TextTurn("a2"), TextTurn("a3"));

        var text = await Run(provider, "q1\nq2\n/tree 1\nq3\n/tree\n/fork 1\n/session\n");

        Assert.Contains("at the end of 1: q1\n", text);
        Assert.Equal(["q1", "q3"], provider.RequestAt(2).Context.Messages.OfType<UserMessage>().Select(m => RunReader.ContentText(m.Content)));
        Assert.Contains("1. q1\n2. ├─ q2\n3. └─ q3  ← here\n", text);
        Assert.Contains("messages: 0\n", text);
        Assert.Equal(6, _store.LoadTree(Assert.Single(_store.List()).Id).Tree.Entries.Count);
    }
}
