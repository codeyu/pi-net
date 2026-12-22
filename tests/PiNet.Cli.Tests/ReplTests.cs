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

    private Repl NewRepl(IProvider provider, TextReader input, string resume = "", Action<ConsoleColor?>? color = null, params IAgentTool[] tools)
    {
        var session = resume.Length > 0
            ? InteractiveSession.Resume(_store, resume, "system", tools)
            : InteractiveSession.Create(_store, "faux", "faux", "system", tools);
        var active = new ActiveModel("faux", "faux", provider);
        var slash = new SlashRegistry();
        SessionCommands.Add(slash, active);
        slash.AddUser(new SlashCommand("twice", "", SlashCommandSource.User, args => $"{args} {args}"));
        var setup = new InteractiveSetup(active, tools, new CredentialStore(getEnvironmentVariable: _ => null), session, slash, ["a startup notice"]);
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
            InteractiveSession.Create(_store, "faux", "faux", "s", []), new SlashRegistry(), []);

        Assert.Equal(CliApp.ExitFailure, await new Repl(setup, Conversation.NewRunFn(setup), new StringReader("hi\n"), new ClosedWriter()).RunAsync());
    }
}
