// pi-net tests for the interactive TUI as a whole (pigo tests only the state
// machine). Tuinet.Testing's TestTerminal runs TuiApp over an in-memory
// terminal, so keys go in and the screen comes out with no real console. The
// agent side is the real loop over FauxProvider (article 23); events the drain
// task posts are collected and replayed into the terminal in order, which keeps
// the tests deterministic.

using System.Collections.Concurrent;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public class TuiAppTests
{
    private const string FakeKey = "fake-key-123456";

    private sealed class Harness : IDisposable
    {
        private readonly ConcurrentQueue<object> _posted = new();

        public Harness(IProvider provider, params IAgentTool[] tools)
            : this(provider, new SessionStore(Path.Combine(Path.GetTempPath(), "pinet-tui-" + Guid.NewGuid().ToString("N"))), "", true, tools)
        {
        }

        public Harness(IProvider provider, SessionStore store, string resumeId, bool approved, params IAgentTool[] tools)
        {
            Store = store;
            var session = resumeId.Length > 0
                ? InteractiveSession.Resume(store, resumeId, "other", tools)
                : InteractiveSession.Create(store, "faux", "faux", "system", tools);
            Active = new ActiveModel("faux", "faux", provider);
            Approvals = new Approvals(new TrustStore(Path.Combine(store.Directory, "trust.json")), store.Directory, approved);
            SessionCommands.Add(Slash, Active, Approvals);
            BranchCommands.Add(Slash, Active, session);
            var setup = new InteractiveSetup(Active, tools, new CredentialStore(getEnvironmentVariable: n => n == "OPENROUTER_API_KEY" ? FakeKey : null), session, Slash, Approvals, ["a startup notice"]);
            session.Files = Files;
            SessionId = session.Header.Id;
            App = Interactive.NewApp(setup, Post, new Clipboard(text => { Copied.Add(text); return true; }, () => null));
            Term = new TestTerminal(App, 60, 12, new TerminalOptions());
        }

        public SessionStore Store { get; }

        public string SessionId { get; }

        public FileHistory Files { get; } = new();

        public List<string> Copied { get; } = [];

        public SlashRegistry Slash { get; } = new();

        public Approvals Approvals { get; }

        public ActiveModel Active { get; }

        // The session's messages on disk at the moment RunDoneMessage was posted.
        public string[]? SavedWhenDone { get; private set; }

        private void Post(object message)
        {
            if (message is RunDoneMessage)
            {
                SavedWhenDone = Store.List() is [var header, ..] ? Texts(Store.Load(header.Id).Messages) : [];
            }
            _posted.Enqueue(message);
        }

        public TuiApp App { get; }

        public TestTerminal Term { get; }

        // Settle waits for the run's drain task, then replays what it posted.
        public async Task Settle()
        {
            await App.Drain.WaitAsync(TimeSpan.FromSeconds(10));
            while (_posted.TryDequeue(out var message))
            {
                Term.Post(message);
            }
        }

        // Question replays what is posted until the run waits for an answer.
        public async Task Question()
        {
            for (var i = 0; i < 200 && App.State.Question is null; i++)
            {
                while (_posted.TryDequeue(out var message))
                {
                    Term.Post(message);
                }
                await Task.Delay(10);
            }
            Assert.NotNull(App.State.Question);
        }

        public void Dispose()
        {
            Term.Dispose();
            if (Directory.Exists(Store.Directory))
            {
                Directory.Delete(Store.Directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TypingAndEnterRunsTheAgentAndShowsTheAnswer()
    {
        using var h = new Harness(new FauxProvider(TextTurn("Hello from the agent")));

        h.Term.Press("hello\n");
        Assert.Contains("running", h.Term.Text);
        await h.Settle();

        Assert.Contains("you> hello", h.Term.Text);
        Assert.Contains("Hello from the agent", h.Term.Text);
        Assert.Contains("Enter to send", h.Term.Text);
        Assert.False(h.App.State.Running);
    }

    [Fact]
    public async Task ExitLeavesUnlessARunIsInProgress()
    {
        using var h = new Harness(new FauxProvider(TextTurn("hello")));

        h.Term.Press("hi\n");
        h.Term.Press("/exit\n");
        Assert.Contains("a run is in progress", h.Term.Text);
        Assert.False(h.App.State.ExitRequested);
        await h.Settle();
        Assert.DoesNotContain(h.App.State.Transcript, e => e.Text.Contains("steer", StringComparison.Ordinal));

        h.Term.Press("/exit\n");
        Assert.True(h.App.State.ExitRequested);
    }

    // Asking types a prompt to an agent that then wants to run the tool "act" twice.
    private static (Harness Harness, Func<int> Runs) Asking()
    {
        var runs = 0;
        var tool = new ExecTool("act", _ => { runs++; return Task.FromResult(new AgentToolResult([new TextContent("acted")])); });
        var provider = new FauxProvider(ToolCallTurn("c1", "act", "{\"x\":\"y\"}"), ToolCallTurn("c2", "act", "{}"), TextTurn("finished"));
        var h = new Harness(provider, new SessionStore(Path.Combine(Path.GetTempPath(), "pinet-tui-" + Guid.NewGuid().ToString("N"))), "", false, tool);
        h.Term.Press("go\n");
        return (h, () => runs);
    }

    [Fact]
    public async Task AToolWaitsForTheAnswerAndOnceIsOnce()
    {
        var (h, runs) = Asking();
        using var _ = h;

        await h.Question();
        Assert.Contains("· allow act?", h.Term.Text);
        Assert.Contains("  {\"x\":\"y\"}", h.Term.Text);
        Assert.Contains("▸ No", h.Term.Text);
        Assert.Equal(0, runs());

        h.Term.Key(KeyCode.Down, Modifiers.None);
        h.Term.Press("\n"); // yes, this once
        await h.Question(); // the second call asks again
        Assert.Equal(1, runs());
        h.Term.Key(KeyCode.Escape, Modifiers.None);
        await h.Settle();

        Assert.Equal(1, runs());
        Assert.Contains("the user did not allow", h.Term.Text);
        Assert.Contains("finished", h.Term.Text);
        Assert.False(h.Approvals.IsTrusted);
    }

    [Fact]
    public async Task ASessionAnswerIsNotAskedAgain()
    {
        var (h, runs) = Asking();
        using var _ = h;

        await h.Question();
        h.Term.Key(KeyCode.Down, Modifiers.None);
        h.Term.Key(KeyCode.Down, Modifiers.None);
        h.Term.Press("\n");
        await h.Settle();

        Assert.Equal(2, runs());
        Assert.True(h.Approvals.IsTrusted);
    }

    [Fact]
    public async Task FinishingALineThatWasBeingTypedAgreesToNothing()
    {
        var (h, runs) = Asking();
        using var _ = h;
        await h.Question();

        h.Term.Press("yay\n");
        await h.Question();
        h.Term.Press("\n");
        await h.Settle();

        Assert.Equal(0, runs());
        Assert.Contains("> yay", h.Term.Text); // still there to be sent
    }

    [Fact]
    public async Task CompactIsARunWithoutAPromptAndNotSteering()
    {
        var gate = new TaskCompletionSource();
        using var h = new Harness(new FauxProvider(ToolCallTurn("1", "wait", "{}"), TextTurn("done")), new ExecTool("wait", async _ =>
        {
            await gate.Task;
            return new AgentToolResult([]);
        }));
        h.Term.Press("/compact\n");
        await h.Settle();
        Assert.Contains("nothing to summarize", h.Term.Text);

        h.Term.Press("go\n/compact\n");
        Assert.Contains("a run is in progress", h.Term.Text);
        Assert.Empty(h.App.State.DrainSteering());
        gate.SetResult();
        await h.Settle();

        Assert.Contains("done", h.Term.Text);
    }

    [Fact]
    public async Task CtrlCEndsARunThatIsWaitingForAnAnswer()
    {
        var (h, runs) = Asking();
        using var _ = h;
        await h.Question();

        h.Term.Press('c', Modifiers.Ctrl);
        await h.Settle();

        Assert.Equal(0, runs());
        Assert.Null(h.App.State.Question);
        Assert.False(h.App.State.Running);
        Assert.DoesNotContain("allow act? ·", h.Term.Text);
    }

    [Fact]
    public async Task ToolCallsAndResultsAppearInTheTranscript()
    {
        using var h = new Harness(
            new FauxProvider(ToolCallTurn("c1", "echo", "{}"), TextTurn("all done")),
            EchoTool());

        h.Term.Press("use the tool\n");
        await h.Settle();

        var text = h.Term.Text;
        Assert.Contains("✓ echo", text);
        Assert.Contains("↳ echo", text); // EchoTool returns its own name
        Assert.True(text.IndexOf("✓ echo") < text.IndexOf("all done"));
    }

    [Fact]
    public async Task ARunUpdatesTheStatusBar()
    {
        var reads = 0;
        var posted = new ConcurrentQueue<object>();
        var usage = new AssistantMessage([new TextContent("x")]) { StopReason = StopReasons.EndTurn, Usage = new Usage(30000, 2000) };
        var context = new AgentContext();
        var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
        var bar = new StatusBar(new ActiveModel("ollama/m"), new ContextMeter(context), "", "", () => new GitState("main", ++reads));
        var app = new TuiApp((_, _) => new StartedRun(stream, new CancellationTokenSource(), () => context.Messages.Add(usage)), posted.Enqueue, status: bar);
        using var term = new TestTerminal(app, 60, 12, new TerminalOptions());
        Assert.Contains("context 0% of 128k", term.Text);

        term.Press("go\n");
        await stream.EmitAsync(new TurnEndEvent(usage, []), CancellationToken.None);
        await Replay<AgentEventMessage>();
        Assert.True(app.State.Running);
        Assert.Contains("context 25% of 128k", term.Text); // while the run goes on
        Assert.Equal(0, reads);

        stream.SetResult([]);
        stream.Close();
        await app.Drain;
        await Replay<GitStateMessage>();
        Assert.Contains("context 25% of 128k · main (1 changed)", term.Text);

        async Task Replay<T>()
        {
            for (var i = 0; i < 200; i++)
            {
                while (posted.TryDequeue(out var message))
                {
                    term.Post(message);
                    if (message is T)
                    {
                        return;
                    }
                }
                await Task.Delay(10);
            }
            Assert.Fail($"no {typeof(T).Name}");
        }
    }

    [Fact]
    public async Task ResultsCanBeOpenedWhileAQuestionWaits()
    {
        var (h, runs) = Asking();
        using var _ = h;
        await h.Question();

        h.Term.Press('o', Modifiers.Ctrl);

        Assert.Contains("allow act?", h.Term.Text);
        Assert.NotNull(h.App.State.Question);
        Assert.Equal(0, runs());
        h.Term.Press('c', Modifiers.Ctrl);
        await h.Settle();
    }

    [Fact]
    public async Task ASlashCommandShowsWhatWasTypedAndSendsTheTemplate()
    {
        var provider = new FauxProvider(TextTurn("ok"));
        using var h = new Harness(provider);
        h.Slash.AddUser(SlashCommand.ParseUser("review", "Review this file: $ARGUMENTS"));
        Assert.Contains("· a startup notice", h.Term.Text);

        h.Term.Press("/review a.cs\n");
        await h.Settle();

        Assert.Contains("you> /review a.cs", h.Term.Text);
        Assert.Equal(["Review this file: a.cs"], Texts(provider.RequestAt(0).Context.Messages));
    }

    [Fact]
    public async Task AnUnknownSlashCommandRunsNothing()
    {
        var provider = new FauxProvider(TextTurn("ok"));
        using var h = new Harness(provider);

        h.Term.Press("/nope\n");
        await h.Settle();

        Assert.Contains("· unknown command \"/nope\"", h.Term.Text);
        Assert.False(h.App.State.Running);
        Assert.Equal(0, provider.CallCount);

        h.Term.Press("hi\n"); // the UI is not stuck
        await h.Settle();
        Assert.Equal(["hi"], Texts(provider.RequestAt(0).Context.Messages));
    }

    [Fact]
    public async Task ModelShowsAndSwitchesWithoutStartingARun()
    {
        var provider = new FauxProvider(TextTurn("ok"));
        using var h = new Harness(provider);

        h.Term.Press("/model\n");
        Assert.Contains("· model: faux (provider: faux)", h.Term.Text);
        h.Term.Press("/model two words\n");
        Assert.Contains("· model not switched", h.Term.Text);
        Assert.Equal("faux", h.Active.Model);
        h.Term.Press("/model ollama/llama3\n");
        Assert.Contains("· model: ollama/llama3 (provider: ollama) from your next", h.Term.Text);
        await h.Settle();

        Assert.Equal(("ollama/llama3", "ollama"), (h.Active.Model, h.Active.ProviderName));
        Assert.False(h.App.State.Running);
        Assert.Equal(0, provider.CallCount);
        Assert.Empty(h.Store.List()); // the model never hears of it
    }

    [Fact]
    public async Task ModelTypedDuringARunIsForTheNextOne()
    {
        var release = new TaskCompletionSource();
        var provider = new FauxProvider(ToolCallTurn("c1", "wait", "{}"), TextTurn("done"));
        using var h = new Harness(provider, new ExecTool("wait", async _ =>
        {
            await release.Task;
            return new AgentToolResult([new TextContent("waited")]);
        }));
        h.Term.Press("go\n");

        h.Term.Press("/model ollama/llama3\n");
        Assert.True(h.App.State.Running);
        Assert.Contains("provider: ollama", h.Term.Text);
        release.SetResult();
        await h.Settle();

        Assert.Equal(2, provider.CallCount);
        Assert.Equal("faux", provider.RequestAt(1).Model); // the run kept its model
        Assert.DoesNotContain("/model", string.Concat(Texts(provider.RequestAt(1).Context.Messages))); // not steering text
        Assert.Equal(("faux", "faux"), (h.Store.List()[0].Model, h.Store.List()[0].Provider)); // who answered
    }

    [Fact]
    public void HelpListsEveryCommandWithItsDescription()
    {
        using var h = new Harness(new FauxProvider());
        h.Slash.AddUser(SlashCommand.ParseUser("review", "---\ndescription: check a file\n---\nReview $ARGUMENTS"));

        h.Slash.AddUser(SlashCommand.ParseUser("long", $"---\ndescription: >-\n  two\n  {new string('x', 100)}\n---\nbody"));

        h.Term.Resize(60, 40);
        h.Term.Press("/help\n");

        Assert.Contains($"\n/long — two {new string('x', 76)}…\n", h.Slash.Resolve("/help").Status + "\n");
        Assert.Contains("\n/help — list the commands", h.Slash.Resolve("/help").Status);
        Assert.Contains("  /model — show the model, or switch: /model <model-id>", h.Term.Text);
        Assert.Contains("  /review — check a file", h.Term.Text);
    }

    [Fact]
    public void ModelsListsTheCatalogByProvider()
    {
        using var h = new Harness(new FauxProvider());
        h.Term.Press("/models ollama\n");
        Assert.Contains("  ollama (local, no API key)", h.Term.Text);
        Assert.Contains("ollama/llama3.3 — Llama 3.3", h.Term.Text);
        Assert.False(h.App.State.Running);

        var all = SessionCommands.ListPresets("");
        Assert.All(Presets.All, p => Assert.Contains($"  {p.Id} — {p.DisplayName}", all));
        var nvidia = SessionCommands.ListPresets("NVIDIA");
        Assert.Contains("nvidia (API key: NVIDIA_API_KEY)", nvidia);
        Assert.DoesNotContain("openrouter", nvidia);
        Assert.All(ProviderRegistry.All, p => Assert.Contains(p.Name + " (", all));
        Assert.Contains("  groq (API key: GROQ_API_KEY)", all);
        Assert.Contains("  mygw (no API key)", SessionCommands.ListPresets("", new Dictionary<string, ProviderSettings> { ["mygw"] = new("http://x") }));
        Assert.Equal("no provider \"bogus\"; /models lists them", SessionCommands.ListPresets("bogus"));
    }

    [Fact]
    public void SwitchingKeepsTheUsersIdAndTheServersIdApart()
    {
        var active = new ActiveModel("openrouter/free");

        active.Switch("nvidia/z-ai/glm-5.3-flash");

        Assert.Equal(("nvidia/z-ai/glm-5.3-flash", "z-ai/glm-5.3-flash", "nvidia"), (active.Model, active.WireId, active.ProviderName));
    }

    [Theory]
    [InlineData("ollama/llama3", "http://box:8080/v1", "openrouter/free", "openrouter/free", "openrouter", null)] // the key must not go to box
    [InlineData("openrouter/free", "https://gateway/v1", "ollama/llama3", "ollama/llama3", "ollama", null)]
    [InlineData("openrouter/free", "https://gateway/v1", "other/model", "other/model", "openrouter", "https://gateway/v1")]
    [InlineData("llama3", "http://box:11434/v1", "qwen", "ollama:qwen", "ollama", "http://box:11434/v1")]
    [InlineData("llama3", "http://box:11434/v1", "openrouter/free", "openrouter/free", "openrouter", null)]
    [InlineData("groq:x", "", "y", "groq:y", "groq", null)] // OpenRouter has no names without a slash
    [InlineData("groq:x", "", "claude-y", "claude-y", "anthropic", null)]
    public void TheBaseUrlStaysWithItsProvider(string model, string baseUrl, string next, string expectedModel, string provider, string? expected)
    {
        var choice = ModelChoice.For(Configuration.Resolve(new ConfigLayer { Model = model }), baseUrl);
        var active = new ActiveModel(choice.Model, choice.Settings);
        string? Address() => active.Settings.GetValueOrDefault(active.ProviderName)?.BaseUrl;

        active.Switch(next);
        Assert.Equal((expectedModel, provider, expected), (active.Model, active.ProviderName, Address()));

        active.Switch(choice.Model); // and is used again on the way back
        Assert.Equal(baseUrl, Address() ?? "");
        Assert.Equal("\"openai\" is a provider, not a model: write /model openai:MODEL-ID", SessionCommands.SwitchModel(active, "openai"));
        Assert.Equal(choice.Model, active.Model);
    }

    [Fact]
    public async Task AKeyInAToolResultReachesNeitherTheModelNorTheSessionFile()
    {
        var provider = new FauxProvider(ToolCallTurn("c1", "leak", "{}"), TextTurn("ok"));
        using var h = new Harness(provider, new ExecTool("leak",
            _ => Task.FromResult(new AgentToolResult([new TextContent("found " + FakeKey)]))));

        h.Term.Press("go\n");
        await h.Settle();

        var sent = Assert.Single(provider.RequestAt(1).Context.Messages.OfType<ToolResultMessage>());
        Assert.Equal("found [REDACTED:OPENROUTER_API_KEY]", sent.Content.ContentToText());
        Assert.DoesNotContain(FakeKey, File.ReadAllText(Assert.Single(Directory.GetFiles(h.Store.Directory))));
        Assert.DoesNotContain(FakeKey, h.Term.Text);
    }

    [Fact]
    public async Task CjkInputCanBeTypedAndEdited()
    {
        // pigo's first input line appended single-byte keys only.
        var provider = new FauxProvider(TextTurn("ok"));
        using var h = new Harness(provider);

        h.Term.Press("你好吗").Key(KeyCode.Backspace, Modifiers.None).Press("\n");
        await h.Settle();

        Assert.Contains("you> 你好", h.Term.Text);
        var sent = Assert.IsType<UserMessage>(provider.RequestAt(0).Context.Messages[0]);
        Assert.Equal("你好", Assert.IsType<TextContent>(sent.Content[0]).Text);
    }

    [Fact]
    public void CtrlCTwiceWhenIdleQuits()
    {
        using var h = new Harness(new FauxProvider());

        h.Term.Press('c', Modifiers.Ctrl);
        Assert.Contains("press Ctrl+C again to quit", h.Term.Text);
        Assert.True(h.Term.IsRunning);

        h.Term.Press('c', Modifiers.Ctrl);
        Assert.False(h.Term.IsRunning);
    }

    [Fact]
    public void TypingBetweenCtrlCPressesDisarms()
    {
        using var h = new Harness(new FauxProvider());

        h.Term.Press('c', Modifiers.Ctrl).Press("x").Press('c', Modifiers.Ctrl);

        Assert.True(h.Term.IsRunning);
    }

    [Fact]
    public async Task CtrlCDuringARunCancelsTheProvider()
    {
        var provider = new FauxProvider(TextTurn("never finishes")) { Delay = TimeSpan.FromSeconds(30) };
        using var h = new Harness(provider);

        h.Term.Press("slow\n");
        // Interrupt only once the provider is mid-stream; a cancel before the
        // first request would never reach it.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (provider.CallCount == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the provider was never called");
            await Task.Delay(10);
        }
        h.Term.Press('c', Modifiers.Ctrl);
        await provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await h.Settle();

        Assert.True(h.Term.IsRunning); // interrupt is not quit
        Assert.False(h.App.State.Running);
        Assert.Contains("^C interrupt", h.Term.Text);
    }

    // HangingProvider streams a reply up to its first tool call and then waits
    // for the cancel, as a model does while it is still writing the arguments.
    private sealed class HangingProvider(FauxProvider next) : IProvider
    {
        private int _calls;

        public string Name => "faux";

        public IReadOnlyList<Model> Models => [];

        public TaskCompletionSource Streaming { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) > 1)
            {
                return next.StreamCompletionAsync(request, cancellationToken);
            }
            var stream = ProviderStream.Create();
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var ev in ToolCallTurn("c1", "write", "{}")[..2])
                    {
                        await stream.EmitAsync(ev, cancellationToken);
                    }
                    // Unbuffered: a third event is taken only after the loop has
                    // back-filled the tool call.
                    await stream.EmitAsync(ToolCallTurn("c1", "write", "{}")[1], cancellationToken);
                    Streaming.SetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException e)
                {
                    stream.SetError(e);
                }
                finally
                {
                    stream.Close();
                }
            }, CancellationToken.None);
            return Task.FromResult(stream);
        }
    }

    [Fact]
    public async Task AfterInterruptingAToolCallTheConversationGoesOn()
    {
        var next = new FauxProvider(TextTurn("fine"), TextTurn("still fine"));
        var hanging = new HangingProvider(next);
        using var h = new Harness(hanging);

        h.Term.Press("write a file\n");
        await hanging.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.Term.Press('c', Modifiers.Ctrl);
        await h.Settle();
        h.Term.Press("never mind\n");
        await h.Settle();

        Assert.Equal(["write a file", "never mind"], Texts(next.RequestAt(0).Context.Messages));
        // The history on disk still says what happened: the cut-off call is there.
        var saved = h.Store.Load(h.SessionId).Messages;
        Assert.Single(Assert.IsType<AssistantMessage>(saved[1]).ToolCalls());

        // The same holds after resuming from that file.
        using var resumed = new Harness(next, h.Store, h.SessionId, true);
        resumed.Term.Press("hello again\n");
        await resumed.Settle();
        Assert.Equal(["write a file", "never mind", "fine", "hello again"], Texts(next.RequestAt(1).Context.Messages));
    }

    [Fact]
    public async Task SteeringTypedDuringARunReachesTheNextTurn()
    {
        // Turn 1 calls a tool slowly; the text typed meanwhile is drained after
        // the tool runs and sent with turn 2.
        var provider = new FauxProvider(ToolCallTurn("c1", "echo", "{}"), TextTurn("steered")) { Delay = TimeSpan.FromMilliseconds(100) };
        using var h = new Harness(provider, EchoTool());

        h.Term.Press("start\n").Press("also check tests\n");
        await h.Settle();

        Assert.Equal(2, provider.CallCount);
        var turn2 = provider.RequestAt(1).Context.Messages;
        var steering = Assert.IsType<UserMessage>(turn2[^1]);
        Assert.Equal("also check tests", Assert.IsType<TextContent>(steering.Content[0]).Text);
    }

    [Fact]
    public async Task PromptsShareOneConversation()
    {
        var provider = new FauxProvider(TextTurn("one"), TextTurn("two"));
        using var h = new Harness(provider);

        h.Term.Press("first\n");
        await h.Settle();
        h.Term.Press("second\n");
        await h.Settle();

        Assert.Equal(["first", "one", "second"], Texts(provider.RequestAt(1).Context.Messages));
    }

    [Fact]
    public async Task EveryRunIsSavedBeforeTheUiHearsItIsDone()
    {
        using var h = new Harness(new FauxProvider(TextTurn("one"), TextTurn("two")));
        Assert.Empty(h.Store.List()); // opening the TUI alone writes nothing

        h.Term.Press("first\n");
        await h.Settle();
        Assert.Equal(["first", "one"], h.SavedWhenDone!);
        h.Term.Press("second\n");
        await h.Settle();
        var header = Assert.Single(h.Store.List()); // same file, not a second session
        Assert.Equal(["first", "one", "second", "two"], Texts(h.Store.Load(header.Id).Messages));
        Assert.True(header.UpdatedAt > header.CreatedAt);
    }

    [Fact]
    public async Task AResumedSessionShowsAndContinuesTheConversation()
    {
        using var first = new Harness(new FauxProvider(TextTurn("the answer is 42")));
        first.Term.Press("question\n");
        await first.Settle();
        var id = Assert.Single(first.Store.List()).Id;

        var provider = new FauxProvider(TextTurn("still 42"));
        using var second = new Harness(provider, first.Store, id, true);
        Assert.Contains("you> question", second.Term.Text);
        Assert.Contains("the answer is 42", second.Term.Text);
        Assert.False(second.App.State.Running);

        second.Term.Press("sure?\n");
        await second.Settle();

        Assert.Equal(["question", "the answer is 42", "sure?"], Texts(provider.RequestAt(0).Context.Messages));
        Assert.Equal("system", provider.RequestAt(0).Context.SystemPrompt);
        Assert.Equal(4, second.Store.Load(Assert.Single(second.Store.List()).Id).Messages.Count);
    }

    [Fact]
    public async Task AFailedSaveIsShownAndDoesNotEndTheConversation()
    {
        using var h = new Harness(new FauxProvider(TextTurn("answer")));
        // A directory where the temporary file goes makes the save fail.
        Directory.CreateDirectory(Path.Combine(h.Store.Directory, h.SessionId + ".jsonl.tmp"));

        h.Term.Press("hello\n");
        await h.Settle();

        Assert.Contains("answer", h.Term.Text);
        Assert.Contains("· error: session: save", h.Term.Text);
        Assert.False(h.App.State.Running);
    }

    private static string[] Texts(IEnumerable<Message> messages) => [.. messages.Select(m => string.Concat((m switch
    {
        UserMessage user => user.Content,
        AssistantMessage assistant => assistant.Content,
        ToolResultMessage result => result.Content,
        _ => [],
    }).OfType<TextContent>().Select(t => t.Text)))];

    [Fact]
    public async Task ALongTranscriptShowsItsNewestLines()
    {
        var answer = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"line {i}"));
        using var h = new Harness(new FauxProvider(TextTurn(answer)));

        h.Term.Press("long\n");
        await h.Settle();

        Assert.Contains("line 40", h.Term.Text);
        Assert.DoesNotContain("line 1\n", h.Term.Text + "\n");
        Assert.DoesNotContain("you> long", h.Term.Text);
    }

    [Fact]
    public async Task APasteOfTwoLinesIsSentAsTwoLines()
    {
        var provider = new FauxProvider(TextTurn("ok"));
        using var h = new Harness(provider);

        h.Term.Paste("two\r\nlines").Press("\n");
        await h.Settle();

        Assert.Equal(["two\nlines"], Texts(provider.RequestAt(0).Context.Messages));
    }

    [Fact]
    public void ATinyTerminalDoesNotCrash()
    {
        using var h = new Harness(new FauxProvider());

        h.Term.Resize(10, 2);

        Assert.True(h.Term.IsRunning);
    }

    [Fact]
    public async Task ProviderConfigFailureAppearsInTranscript()
    {
        // Real provider early-failure path: missing API key turns into a
        // StopReason=error turn_end rather than throwing from the loop stream.
        using var h = new Harness(Providers.OpenRouter(null, []));

        h.Term.Press("hello\n");
        await h.Settle();

        Assert.Contains("you> hello", h.Term.Text);
        Assert.Contains("· error: openrouter: missing API key", h.Term.Text);
        Assert.False(h.App.State.Running);
    }

    [Fact]
    public async Task TreeOpensAListAndShowsTheConversationThere()
    {
        var wide = new string('w', 78); // just fits, without a scrollbar
        var provider = new FauxProvider(TextTurn(wide), TextTurn(new string('x', 40_000) + "\nthe end"), TextTurn("a3"), TextTurn("a4"));
        using var h = new Harness(provider);
        h.Term.Press("/tree\n");
        Assert.Contains("nothing here yet", h.Term.Text);
        h.Term.Press("q1\n");
        await h.Settle();
        h.Term.Press("q2\n");
        await h.Settle();
        h.Term.Press("/copy\n");
        Assert.EndsWith("\nthe end", Assert.Single(h.Copied));
        h.Term.Resize(80, 12);
        Assert.InRange(Context(h), 5, 10);
        h.Term.Press("/tree 1\n");
        Assert.Contains("● " + wide, h.Term.Text); // the scrollbar's column is free again
        h.Term.Press("/tree 2\n");
        Assert.Contains("the end", h.Term.Text);

        h.Term.Press("/tree\n");
        Assert.StartsWith("go to the end of which part? · type to search", h.Term.Text);
        Assert.Contains("  (the beginning)", h.Term.Text);
        Assert.Contains("▸ ✓ q2", h.Term.Text);
        h.Term.Key(KeyCode.Up, Modifiers.None);
        h.Term.Press("\n");

        Assert.Equal([EntryKind.User, EntryKind.Assistant, EntryKind.System], h.App.State.Transcript.Select(e => e.Kind));
        Assert.Contains("● " + wide, h.Term.Text);
        Assert.Contains("· at the end of 1: q1", h.Term.Text);
        Assert.DoesNotContain("the end\n", h.Term.Text);
        Assert.Equal(0, Context(h));
        h.Term.Press("q3\n");
        await h.Settle();
        Assert.Equal(["q1", wide, "q3"], Texts(provider.RequestAt(2).Context.Messages));

        h.Term.Press("/fork\n");
        Assert.StartsWith("a new session from before which message?", h.Term.Text);
        Assert.DoesNotContain("q2", h.Term.Text);
        h.Term.Key(KeyCode.Down, Modifiers.None);
        h.Term.Press("\n");
        Assert.Contains("· new session ", h.Term.Text);
        h.Term.Press("q4\n");
        await h.Settle();
        Assert.Equal(["q1", wide, "q4"], Texts(provider.RequestAt(3).Context.Messages));
        Assert.Equal(["q1", wide, "q3", "a3"], Texts(h.Store.Load(h.SessionId).Messages));
    }

    // The number in the status bar.
    private static int Context(Harness h) =>
        int.Parse(System.Text.RegularExpressions.Regex.Match(h.Term.Text, @"context (\d+)%").Groups[1].Value);

    [Fact]
    public async Task ACommandThatMovesWaitsForTheRun()
    {
        var gate = new TaskCompletionSource();
        using var h = new Harness(new FauxProvider(TextTurn("a1"), ToolCallTurn("1", "wait", "{}"), TextTurn("done")), new ExecTool("wait", async _ =>
        {
            await gate.Task;
            return new AgentToolResult([]);
        }));
        h.Term.Press("q1\n");
        await h.Settle();
        h.Term.Press("q2\n");

        foreach (var command in new[] { "/tree", " /tree", "/tree 1", "/rewind", "/rewind 1", "/fork", "/clone", "/copy" })
        {
            h.Term.Press(command + "\n");
            Assert.Equal("a run is in progress: press Ctrl+C to stop it, or wait", h.App.State.Transcript[^1].Text);
        }
        h.Term.Press("/model\n"); // this one need not wait
        Assert.StartsWith("model: ", h.App.State.Transcript[^1].Text);
        gate.SetResult();
        await h.Settle();

        Assert.Contains("done", h.Term.Text);
        Assert.Equal("done", Texts(h.Store.Load(h.SessionId).Messages)[^1]);
    }

    [Fact]
    public async Task RewindOpensAListAndUndoes()
    {
        var file = Path.Combine(Path.GetTempPath(), "pinet-rewind-" + Guid.NewGuid().ToString("N"));
        FileHistory? files = null;
        var provider = new FauxProvider(ToolCallTurn("1", "change", "{}"), TextTurn("changed"), TextTurn("a2"));
        using var h = new Harness(provider, new ExecTool("change", _ =>
        {
            files!.Before(file);
            File.WriteAllText(file, "x");
            return Task.FromResult(new AgentToolResult([]));
        }));
        files = h.Files;
        h.Term.Press("q1\n");
        await h.Settle();
        Assert.True(File.Exists(file));

        h.Term.Press("/rewind\n");
        Assert.StartsWith("undo files and conversation to before which message?", h.Term.Text);
        Assert.Contains("▸ q1 (pinet-rewind-", h.Term.Text);
        h.Term.Press("\n");

        Assert.False(File.Exists(file));
        Assert.Equal([EntryKind.System], h.App.State.Transcript.Select(e => e.Kind));
        Assert.Contains("back to before: q1", h.App.State.Transcript[^1].Text);
        h.Term.Press("q2\n");
        await h.Settle();
        Assert.Equal(["q2"], Texts(provider.RequestAt(2).Context.Messages));
    }

    [Fact]
    public async Task ATurnThatCouldNotBeSavedCanBeUndone()
    {
        var file = Path.Combine(Path.GetTempPath(), "pinet-rewind-" + Guid.NewGuid().ToString("N"));
        Harness? h = null;
        using var harness = h = new Harness(new FauxProvider(ToolCallTurn("1", "change", "{}"), TextTurn("changed")), new ExecTool("change", _ =>
        {
            h!.Files.Before(file);
            File.WriteAllText(file, "x");
            Directory.CreateDirectory(h.Store.FileOf(h.SessionId) + ".tmp"); // where it is written first
            return Task.FromResult(new AgentToolResult([]));
        }));
        h.Term.Press("q1\n");
        await h.Settle();
        Assert.Contains("error: session", h.Term.Text);
        h.Term.Press("/rewind 1\n");

        Assert.False(File.Exists(file));
        Assert.StartsWith("back to before: q1\nmoved, but it could not be saved", h.App.State.Transcript[^1].Text);
    }
}
