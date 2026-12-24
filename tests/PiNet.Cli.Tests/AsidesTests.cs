// Tests for /btw and for the reminders of the agent (group 13), in both front ends.

using System.Collections.Concurrent;
using System.Text.Json;
using PiNet.AgentTool.Tests;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public sealed class AsidesTests : IDisposable
{
    private readonly SessionStore _store = new(Path.Combine(Path.GetTempPath(), "pinet-aside-" + Guid.NewGuid().ToString("N")));
    private readonly FakeTime _time = new(new(2026, 1, 5, 14, 0, 0, TimeSpan.Zero));
    private readonly ConcurrentQueue<object> _posted = new();
    private InteractiveSetup _setup = null!;
    private TuiApp _app = null!;
    private TestTerminal? _term;

    public void Dispose()
    {
        _term?.Dispose();
        if (Directory.Exists(_store.Directory))
        {
            Directory.Delete(_store.Directory, recursive: true);
        }
    }

    private InteractiveSetup Setup(IProvider provider, params IAgentTool[] tools)
    {
        var schedule = new Schedule(_time);
        var session = InteractiveSession.Create(_store, "faux", "faux", "system", tools);
        var active = new ActiveModel("faux", "faux", provider) { FixedWindow = 100_000 };
        var slash = new SlashRegistry();
        var approvals = new Approvals(new TrustStore(Path.Combine(_store.Directory, "trust.json")), _store.Directory, false);
        SessionCommands.Add(slash, active, approvals);
        BranchCommands.Add(slash, active, session);
        _setup = new InteractiveSetup(active, tools, new CredentialStore(getEnvironmentVariable: _ => null), session, slash, approvals, []) { Schedule = schedule };
        _setup.Asides.Add(slash, () => session.Header.Id);
        RemindersCommand.Add(slash, schedule);
        return _setup;
    }

    private TestTerminal Terminal(IProvider provider, params IAgentTool[] tools)
    {
        _app = Interactive.NewApp(Setup(provider, tools), _posted.Enqueue);
        return _term = new TestTerminal(_app, 80, 30, new TerminalOptions());
    }

    private void Show()
    {
        while (_posted.TryDequeue(out var message))
        {
            _term!.Post(message);
        }
    }

    private async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++)
        {
            Show();
            await Task.Delay(10);
        }
        Assert.True(done(), _term!.Text);
    }

    private Task<string> Repl(string typed) => Repl(new StringReader(typed));

    private async Task<string> Repl(TextReader typed)
    {
        var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(0, await new Repl(_setup, Conversation.NewRunFn(_setup), typed, output).RunAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        return output.ToString();
    }

    private void Remind(object args) => _setup.Schedule.Tools()[0].ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default).GetAwaiter().GetResult();

    private static string[] Sent(FauxProvider provider, int request) => [.. provider.RequestAt(request).Context.Messages.Select(m => m switch
    {
        UserMessage u => "user: " + RunReader.ContentText(u.Content),
        AssistantMessage a => a.ToolCalls().Any() ? "call" : "assistant: " + RunReader.ContentText(a.Content),
        ToolResultMessage r => "result: " + RunReader.ContentText(r.Content),
        _ => m.Role,
    })];

    // --- /btw ---------------------------------------------------------------

    [Fact]
    public async Task ASideQuestionKnowsTheConversationAndLeavesNothingInIt()
    {
        var provider = new FauxProvider(TextTurn("I am here"), TextTurn("it is **blue**"), TextTurn("because"), TextTurn("onward"));
        Setup(provider, EchoTool());

        var text = await Repl("hi\n/btw which colour?\n/btw\twhy?\n/btw\ngo on\n");

        Assert.Contains("it is **blue**\n", text);
        Assert.Contains("you asked: which colour?\nit is **blue**\n\nyou asked: why?\nbecause\n", text);
        var first = Sent(provider, 1);
        Assert.Equal(["user: hi", "assistant: I am here"], first[..2]);
        Assert.Contains("question on the side", first[2]);
        Assert.EndsWith("The question: which colour?", first[2]);
        // The next one follows on it.
        var second = Sent(provider, 2);
        Assert.Equal(["user: hi", "assistant: I am here", "user: (on the side) which colour?", "assistant: it is **blue**"], second[..^1]);
        Assert.EndsWith("The question: why?", second[^1]);
        // The conversation has none of it, on the wire and in the file.
        Assert.Equal(["user: hi", "assistant: I am here", "user: go on"], Sent(provider, 3));
        Assert.Equal(4, _store.Load(Assert.Single(_store.List()).Id).Messages.Count);
        // The same beginning, so the provider's cache serves both.
        Assert.Equal(provider.RequestAt(0).Context.SystemPrompt, provider.RequestAt(1).Context.SystemPrompt);
        Assert.Equal(provider.RequestAt(0).Context.Tools.Select(t => t.Name), provider.RequestAt(1).Context.Tools.Select(t => t.Name));
        Assert.Equal(4, _setup.Counts.All.Requests);
        Assert.Equal(1, _setup.Counts.Last!.Requests);
    }

    [Fact]
    public async Task ASideQuestionMayLookButNotTouch()
    {
        var ran = new List<string>();
        ExecTool Tool(string name) => new(name, _ => { ran.Add(name); return Task.FromResult(new AgentToolResult([new TextContent(name + " ran")])); });
        var provider = new FauxProvider(ToolCallTurn("1", "write", "{}"), ToolCallTurn("2", "read", "{}"), ToolCallTurn("3", "memory_save", "{}"), ToolCallTurn("4", "memory_search", "{}"), TextTurn("so"));
        Setup(provider, Tool("write"), Tool("read"), Tool("memory_save"), Tool("memory_search"));
        _setup.Approvals.Command("once"); // also when everything is allowed

        await Repl("/btw what is in it?\n");

        Assert.Equal(["read", "memory_search"], ran);
        Assert.Contains("does not work in a question on the side", Sent(provider, 1)[^1]);
        Assert.Equal("result: read ran", Sent(provider, 2)[^1]);
        Assert.Empty(_setup.Session.Context.Messages);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task ASideQuestionEndsAfterSomeRequests()
    {
        var provider = new FauxProvider([.. Enumerable.Range(0, 30).Select(i => ToolCallTurn("c" + i, "read", "{}"))]);
        Setup(provider, EchoTool("read"));

        Assert.Contains($"error: no answer after {Asides.MostRequests} requests", await Repl("/btw what?\n/btw\n"));
        Assert.Equal(Asides.MostRequests, provider.CallCount);
    }

    [Fact]
    public async Task AnAnswerWithTheLastRequestCounts()
    {
        var provider = new FauxProvider([.. Enumerable.Range(1, Asides.MostRequests - 1).Select(i => ToolCallTurn("c" + i, "read", "{}")), TextTurn("there")]);
        Setup(provider, EchoTool("read"));

        Assert.DoesNotContain("error", await Repl("/btw what?\n"));
    }

    [Fact]
    public async Task WithoutAQuestionItSaysHowAndOtherWordsAreOtherCommands()
    {
        Setup(new FauxProvider(TextTurn("x")));

        var text = await Repl("/btw\n/btwx y\n");

        Assert.Contains(Asides.Usage, text);
        Assert.Contains("unknown command \"/btwx\"", text);
    }

    [Fact]
    public async Task OtherSessionsHaveOtherSideQuestions()
    {
        var provider = new FauxProvider(TextTurn("a"), TextTurn("b"), TextTurn("c"));
        Setup(provider);

        var text = await Repl("hi\n/btw one?\n/clone\n/btw\n/btw two?\n");

        Assert.Contains(Asides.Usage, text);
        Assert.Equal(3, Sent(provider, 2).Length);
    }

    [Fact]
    public async Task ASideQuestionIsAnsweredWhileTheAgentWorks()
    {
        var gate = new TaskCompletionSource();
        var provider = new FauxProvider(ToolCallTurn("1", "wait", "{}"), TextTurn("on the side"), TextTurn("done with the work"));
        var term = Terminal(provider, new ExecTool("wait", async _ => { await gate.Task; return new AgentToolResult([new TextContent("waited")]); }));
        _setup.Approvals.Command("once");
        term.Press("work\n");
        await Until(() => _app.State.Transcript.Any(e => e.Kind == EntryKind.ToolCall));

        term.Press("/btw how long?\n");
        await Until(() => !_app.State.AsideRunning);

        Assert.True(_app.State.Running);
        Assert.Contains("btw> on the side", term.Text);
        // The call has no result yet, so it is not sent: no provider would accept it.
        Assert.Equal(["user: work"], Sent(provider, 1)[..^1]);
        gate.SetResult();
        await Until(() => !_app.State.Running);
        Assert.Contains("done with the work", term.Text);
        Assert.Equal(["user: work", "call", "result: waited"], Sent(provider, 2));
        Assert.Equal(4, _setup.Session.Context.Messages.Count);
    }

    [Fact]
    public async Task ASideQuestionInTheMiddleKnowsWhatWasSentLast()
    {
        var gate = new TaskCompletionSource();
        var provider = new FauxProvider(ToolCallTurn("1", "echo", "{}"), ToolCallTurn("2", "wait", "{}"), TextTurn("aside"), TextTurn("end"), TextTurn("later"));
        var term = Terminal(provider, EchoTool(), new ExecTool("wait", async _ => { await gate.Task; return new AgentToolResult([]); }));
        _setup.Approvals.Command("once");
        term.Press("work\n");
        await Until(() => _app.State.Transcript.Count(e => e.Kind == EntryKind.ToolCall) == 2);

        term.Press("/btw and?\n");
        await Until(() => !_app.State.AsideRunning);
        Assert.Equal(["user: work", "call", "result: echo"], Sent(provider, 2)[..^1]);

        gate.SetResult();
        await Until(() => !_app.State.Running);
        // Afterwards the whole conversation again.
        term.Press("/btw and now?\n");
        await Until(() => !_app.State.AsideRunning);
        Assert.Contains("assistant: end", Sent(provider, 4));
        // It is not "the last run" of /status.
        Assert.Equal((5, 3), (_setup.Counts.All.Requests, _setup.Counts.Last!.Requests));
    }

    [Fact]
    public async Task BeforeTheFirstRequestItKnowsWhatWasSaid()
    {
        var provider = new FauxProvider(TextTurn("aside"), TextTurn("end"));
        Setup(provider);
        // Nobody reads the events yet, so the run waits before its first request.
        var run = Conversation.NewRunFn(_setup)("work", () => []);
        _setup.Session.Context.Messages.Add(new UserMessage([new TextContent("the run changes its list")]));

        Assert.Null(await _setup.Asides.Start(_setup, "what?").DrainAsync(_ => { }).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(["user: work"], Sent(provider, 0)[..^1]);
        Assert.Null(await run.DrainAsync(_ => { }).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task EachReplyOfASideQuestionHasOneEntry()
    {
        var both = new AssistantMessage([new TextContent("I look"), new ToolCallContent("1", "read", JsonSerializer.SerializeToElement(new { }))]);
        AssistantMessageEvent[] first =
        [
            new StreamStartEvent(new AssistantMessage([])),
            new StreamTextEvent(new AssistantMessage([new TextContent("I")])),
            new StreamTextEvent(new AssistantMessage([new TextContent("I look")])),
            new StreamDoneEvent(both with { StopReason = StopReasons.ToolUse }),
        ];
        var term = Terminal(new FauxProvider(first, TextTurn("found")), EchoTool("read"));

        term.Press("/btw what?\n");
        await Until(() => !_app.State.AsideRunning);

        Assert.Equal(["I look", "found"], _app.State.Transcript.Where(e => e.Kind == EntryKind.Aside).Select(e => e.Text));
        Assert.Contains("btw: read", term.Text);
    }

    [Fact]
    public async Task OneSideQuestionAtATimeAndCtrlCStopsIt()
    {
        var provider = new FauxProvider(TextTurn("slow")) { Delay = TimeSpan.FromSeconds(30) };
        var term = Terminal(provider);
        term.Press("/btw one?\n");
        await Until(() => provider.CallCount == 1);
        Assert.Contains("answering /btw", term.Text);
        Assert.InRange(_app.NextDueMs(0), 1, 1000); // the spinner turns

        term.Press("/btw two?\n");
        Assert.Contains("still being answered", term.Text);
        term.Press('c', Modifiers.Ctrl);
        await provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => !_app.State.AsideRunning);

        Assert.Equal(1, provider.CallCount);
        Assert.False(_app.State.CtrlCArmed); // it did not count for leaving
        Assert.Contains("Enter to send", term.Text);
    }

    [Fact]
    public async Task CtrlCStopsTheRunFirst()
    {
        var provider = new FauxProvider(TextTurn("slow")) { Delay = TimeSpan.FromSeconds(30) };
        var term = Terminal(provider);
        term.Press("work\n/btw one?\n");
        await Until(() => provider.CallCount == 2);

        term.Press('c', Modifiers.Ctrl);
        await Until(() => !_app.State.Running);
        Assert.True(_app.State.AsideRunning);
        _app.Dispose(); // leaving stops it
        await Until(() => !_app.State.AsideRunning);
    }

    [Fact]
    public async Task AFailedSideQuestionSaysSo()
    {
        var term = Terminal(new FauxProvider([new StreamStartEvent(new AssistantMessage([])), new StreamDoneEvent(new AssistantMessage([new TextContent("half")]) { StopReason = StopReasons.Error, ErrorMessage = "no luck" })]));

        term.Press("/btw one?\n");
        await Until(() => !_app.State.AsideRunning);
        term.Press("/btw\n");

        Assert.Contains("error: /btw: no luck", term.Text);
        Assert.Contains("usage: /btw", term.Text); // it is not among the earlier ones
    }

    // --- reminders ------------------------------------------------------------

    [Fact]
    public async Task AReminderStartsARunWhenNothingElseDoes()
    {
        var provider = new FauxProvider(TextTurn("I set it"), TextTurn("the build is green"), TextTurn("yes"));
        var term = Terminal(provider);
        term.Press("look at the build in 10 minutes\n");
        Remind(new { text = "look at the build", in_minutes = 10 });
        _time.Now += TimeSpan.FromMinutes(10);

        // Not while the agent works, and not lost either.
        term.Post(new DueMessage());
        Assert.Single(_setup.Schedule.All);
        await Until(() => !_app.State.Running);
        term.Press("half a line");
        term.Post(new DueMessage());
        Assert.True(_app.State.Running);
        term.Post(new DueMessage());
        await Until(() => !_app.State.Running);

        Assert.Contains("due now: reminder-1, set at 2026-01-05 14:00: look at the build", term.Text);
        Assert.Contains("the build is green", term.Text);
        Assert.Contains("> half a line", term.Text);
        Assert.Equal(2, provider.CallCount);
        var sent = Sent(provider, 1)[^1];
        Assert.Contains("This is from pinet", sent);
        Assert.Contains("You have set this for yourself", sent);
        Assert.Contains("It is 2026-01-05 14:10 now.", sent);
        // It is in the session, and the user did not say it.
        var saved = _store.Load(Assert.Single(_store.List()).Id).Messages;
        Assert.Equal([Roles.User, Roles.Assistant, Roles.Reminder, Roles.Assistant], saved.Select(m => m.Role));
    }

    [Fact]
    public async Task AReminderWaitsWhileTheUserChooses()
    {
        var term = Terminal(new FauxProvider(TextTurn("a")));
        Remind(new { text = "x", in_minutes = 1 });
        _time.Now += TimeSpan.FromMinutes(1);
        term.Press("/models\n");
        term.Post(new DueMessage());
        Assert.False(_app.State.Running);

        term.Key(KeyCode.Escape, Modifiers.None);
        term.Post(new DueMessage());
        await Until(() => !_app.State.Running && _setup.Schedule.All.Count == 0);
    }

    // Gives a line when it is told to, as a user who is away.
    private sealed class SlowReader(Task<string?> line) : TextReader
    {
        public override string? ReadLine() => line.GetAwaiter().GetResult();
    }

    [Fact]
    public async Task TheReplRunsAReminderWhileItWaitsForALine()
    {
        var typed = new TaskCompletionSource<string?>();
        var provider = new FauxProvider(TextTurn("reminded"));
        Setup(provider);
        Remind(new { text = "x", in_minutes = 1 });
        var repl = Task.Run(() => Repl(new SlowReader(typed.Task))); // it waits on the thread it is called on
        await Task.Delay(700);
        Assert.Equal(0, provider.CallCount);

        _time.Now += TimeSpan.FromMinutes(1);
        for (var i = 0; i < 500 && _store.List().Count == 0; i++)
        {
            await Task.Delay(10);
        }
        typed.SetResult("/exit");

        Assert.EndsWith("due now: reminder-1, set at 2026-01-05 14:00: x\nIt is 2026-01-05 14:01 now.\nreminded\n\npinet(faux)> ", await repl);
    }

    [Fact]
    public async Task SeveralAreOneRunAndTheLastOneAloneSaysSo()
    {
        var provider = new FauxProvider([.. Enumerable.Range(0, 12).Select(i => TextTurn("ok " + i))]);
        var term = Terminal(provider);
        Remind(new { text = "first", every_minutes = 5 });
        Remind(new { text = "second", every_minutes = 5 });
        for (var i = 0; i < Schedule.MostAlone + 1; i++)
        {
            _time.Now += TimeSpan.FromMinutes(5);
            term.Post(new DueMessage());
            await Until(() => !_app.State.Running);
        }

        Assert.Equal(Schedule.MostAlone, provider.CallCount);
        Assert.Contains("reminder-1, set at 2026-01-05 14:00, every 5 minutes: first\nreminder-2", Sent(provider, 0)[^1]);
        Assert.DoesNotContain("now wait until", Sent(provider, 8)[^1]);
        Assert.Contains("now wait until the user writes again", Sent(provider, 9)[^1]);
        // Somebody is there again.
        term.Press("hi\n");
        await Until(() => !_app.State.Running);
        term.Post(new DueMessage());
        Assert.True(_app.State.Running);
        await Until(() => !_app.State.Running);
    }

    [Fact]
    public async Task TheUserSeesAndStopsThem()
    {
        Setup(new FauxProvider());
        Remind(new { text = "one\u001b[2J", in_minutes = 5 });

        var text = await Repl("/reminders\n/reminders stop reminder-1\n/reminders stop reminder-1\n/reminders\n/reminders x\n");

        Assert.Contains("reminder-1  2026-01-05 14:05: one", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.Contains("stopped reminder-1\n", text);
        Assert.Contains("no reminder \"reminder-1\"", text);
        Assert.Contains("no reminders. Ask", text);
        Assert.Contains("usage: /reminders", text);
    }

    [Fact]
    public async Task WhatAReminderChangedCanBeUndone()
    {
        var file = Path.Combine(_store.Directory, "a.txt");
        Directory.CreateDirectory(_store.Directory);
        File.WriteAllText(file, "old");
        var files = new FileHistory();
        var provider = new FauxProvider(TextTurn("ok"), ToolCallTurn("1", "write", """{"path":"a.txt","content":"new"}"""), TextTurn("written"));
        var term = Terminal(provider, new WriteTool { Root = _store.Directory, History = files });
        _setup.Session.Files = files;
        _setup.Approvals.Command("once");
        term.Press("hi\n");
        await Until(() => !_app.State.Running);
        Remind(new { text = "write it", in_minutes = 1 });
        _time.Now += TimeSpan.FromMinutes(1);
        term.Post(new DueMessage());
        await Until(() => !_app.State.Running);
        Assert.Equal("new", File.ReadAllText(file));

        Assert.StartsWith("due: reminder-1", Assert.Single(BranchCommands.Rewinds(_setup.Session)).Label);
        Assert.Contains("back to before: due: reminder-1", BranchCommands.Rewind(_setup.Session, "1"));
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Equal(2, _setup.Session.Context.Messages.Count);
    }
}
