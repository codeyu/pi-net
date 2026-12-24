// pi-net tests for what the two front ends share: what an input line means, what
// of a run is shown and when, and how a run is drained.

using System.Text.Json;
using PiNet.Cli.Tui;

namespace PiNet.Cli.Tests;

public class RunReaderTests
{
    private static readonly ToolCallContent[] TwoCalls =
        [new("a", "read", Json("""{"path":"a.txt"}""")), new("b", "bash", Json("""{"command":"ls"}"""))];

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static AssistantMessage Reply(string text, params ToolCallContent[] calls) =>
        new([new TextContent(text), .. calls]) { StopReason = calls.Length > 0 ? StopReasons.ToolUse : StopReasons.EndTurn };

    private static ToolExecutionStartEvent Start(ToolCallContent call) => new(call.Id, call.Name, call.Arguments);

    private static ToolExecutionEndEvent End(ToolCallContent call, string text) =>
        new(call.Id, call.Name, new AgentToolResult([new TextContent(text)]), false);

    private static ToolResultMessage Result(ToolCallContent call, string text) => new(call.Id, call.Name, [new TextContent(text)]);

    private static TuiState Running()
    {
        var state = new TuiState();
        Assert.True(state.Submit("go", out _));
        return state;
    }

    private static string[] Shown(TuiState state) => [.. state.Transcript.Skip(1).Select(e => $"{e.Kind}: {e.Text}")];

    [Fact]
    public void AToolShowsWhenItStartsAndItsResultWhenItEnds()
    {
        var state = Running();
        var reply = Reply("Looking.", TwoCalls[0]);

        state.ApplyEvent(1, new MessageEndEvent(reply));
        state.ApplyEvent(1, Start(TwoCalls[0]));
        Assert.Equal(["Assistant: Looking.", "ToolCall: read a.txt"], Shown(state));

        state.ApplyEvent(1, End(TwoCalls[0], "text"));
        string[] complete = ["Assistant: Looking.", "ToolCall: read a.txt", "ToolResult: text"];
        Assert.Equal(complete, Shown(state));

        // The end of the turn has it all again and must add nothing.
        state.ApplyEvent(1, new TurnEndEvent(reply, [Result(TwoCalls[0], "text")]));
        Assert.Equal(complete, Shown(state));
    }

    [Fact]
    public void AReminderShowsItsFirstLineLiveAndReplayed()
    {
        var reminder = new ReminderMessage("todo", "Your task list has 1 open task:\n[ ] a\n");
        var live = Running();
        live.ApplyEvent(1, new ReminderEvent(reminder));
        var replayed = new TuiState();
        replayed.Replay([new UserMessage([new TextContent("go")]), reminder]);

        Assert.Equal(["System: told the model: Your task list has 1 open task"], Shown(live));
        Assert.Equal(Shown(live), Shown(replayed));
    }

    [Fact]
    public void AWaitSaysHowLongAndWhoWaits()
    {
        var state = Running();
        var wait = new WaitEvent(TimeSpan.FromSeconds(36.4), "upstream 429: limit\u001b[2J");
        state.ApplyEvent(1, wait);
        state.ApplyEvent(1, new ToolExecutionStartEvent("a", "task", JsonSerializer.SerializeToElement(new { description = "first", prompt = "p" })));
        state.ApplyEvent(1, new ToolExecutionUpdateEvent("a", "task", new AgentToolResult([]) { Details = new SubAgentProgress(wait) }));

        var shown = Shown(state).Where(l => l.StartsWith("System")).ToList();
        Assert.StartsWith("System: trying again in 37 seconds: upstream 429: limit", shown[0]);
        Assert.StartsWith("System: [first] trying again in 37 seconds: upstream 429: limit", shown[1]);
        Assert.DoesNotContain(shown, l => l.Contains('\u001b'));
    }

    [Fact]
    public void AResultGoesUnderItsOwnCallLiveAndReplayed()
    {
        var reply = Reply("Both.", TwoCalls);
        ToolResultMessage[] results = [Result(TwoCalls[0], "A"), Result(TwoCalls[1], "B")];
        var live = Running();
        live.ApplyEvent(1, new MessageEndEvent(reply));
        live.ApplyEvent(1, Start(TwoCalls[0]));
        live.ApplyEvent(1, Start(TwoCalls[1]));
        live.ApplyEvent(1, End(TwoCalls[1], "B")); // the second is faster
        live.ApplyEvent(1, End(TwoCalls[0], "A"));
        live.ApplyEvent(1, new TurnEndEvent(reply, results));
        var replayed = new TuiState();

        replayed.Replay([new UserMessage([new TextContent("go")]), reply, .. results]);

        Assert.Equal(
            ["Assistant: Both.", "ToolCall: read a.txt", "ToolResult: A", "ToolCall: bash ls", "ToolResult: B"],
            Shown(live));
        Assert.Equal(live.Transcript, replayed.Transcript);
    }

    [Fact]
    public void ACallThatWasRefusedStillShowsWithItsReason()
    {
        // An unknown tool ends without having started.
        var state = Running();
        var reply = Reply("", TwoCalls[0]);

        state.ApplyEvent(1, End(TwoCalls[0], "unknown tool"));
        Assert.Empty(Shown(state));
        state.ApplyEvent(1, new TurnEndEvent(reply, [Result(TwoCalls[0], "unknown tool")]));

        Assert.Equal(["ToolCall: read a.txt", "ToolResult: unknown tool"], Shown(state));
    }

    [Fact]
    public void AnIdUsedAgainInALaterTurnIsAnotherCall()
    {
        // Some servers number the calls of every reply from 0.
        var state = Running();
        foreach (var text in new[] { "one", "two" })
        {
            var reply = Reply("", TwoCalls[0]);
            state.ApplyEvent(1, Start(TwoCalls[0]));
            state.ApplyEvent(1, End(TwoCalls[0], text));
            state.ApplyEvent(1, new TurnEndEvent(reply, [Result(TwoCalls[0], text)]));
        }

        Assert.Equal(["ToolResult: one", "ToolResult: two"], Shown(state).Where(s => s.StartsWith("ToolResult", StringComparison.Ordinal)));
        Assert.Equal(4, Shown(state).Length);
    }

    [Fact]
    public void AnInterruptedTurnDoesNotHideTheNextOne()
    {
        var state = Running();
        state.ApplyEvent(1, Start(TwoCalls[0]));
        state.FinishRun(1, null); // no TurnEndEvent
        state.Submit("again", out _);

        state.ApplyEvent(2, new TurnEndEvent(Reply("", TwoCalls[0]), [Result(TwoCalls[0], "new")]));

        Assert.Equal(["User: again", "ToolCall: read a.txt", "ToolResult: new"], Shown(state)[1..]);
    }

    [Fact]
    public void SteeringWhileAReplyStreamsDoesNotRepeatTheReply()
    {
        var state = Running();
        state.ApplyEvent(1, new MessageUpdateEvent(Reply("Hel"), null));
        state.Submit("wait", out _);

        state.ApplyEvent(1, new MessageUpdateEvent(Reply("Hello"), null));
        state.ApplyEvent(1, new TurnEndEvent(Reply("Hello"), []));

        Assert.Equal(["Assistant: Hello", "User: wait"], Shown(state));
    }

    [Fact]
    public void AnEmptyReplySaysSo()
    {
        var state = Running();

        state.ApplyEvent(1, new TurnEndEvent(new AssistantMessage([]) { StopReason = StopReasons.EndTurn }, []));

        Assert.Equal(["System: " + RunReader.NoTextNotice], Shown(state));
    }

    [Theory]
    [InlineData("{}", "read")]
    [InlineData("""{"path":"a"}""", "read a")]
    [InlineData("""{"limit":5,"path":"a"}""", """read a {"limit":5}""")]
    [InlineData("""{"path":3}""", """read {"path":3}""")]
    [InlineData("{\n \"path\": \"\\u4f60\\u597d\"}", "read 你好")]
    [InlineData("""{"path":"a\nb"}""", "read a …")]
    public void ALabelIsOneLine(string arguments, string expected) => Assert.Equal(expected, RunReader.Label("read", Json(arguments)));

    [Theory]
    [InlineData("bash", """{"command":"ls -l","timeout_ms":5}""", """bash ls -l {"timeout_ms":5}""")]
    [InlineData("grep", """{"pattern":"x","path":"src"}""", """grep x {"path":"src"}""")]
    [InlineData("find", """{"glob":"*.cs"}""", "find *.cs")]
    [InlineData("write", """{"path":"a","content":"long"}""", "write a")]
    [InlineData("edit", """{"path":"a","old_string":"x","new_string":"y","replace_all":true}""", """edit a {"replace_all":true}""")]
    [InlineData("webfetch", """{"url":"https://a.example/x"}""", "webfetch https://a.example/x")]
    [InlineData("websearch", """{"query":"tea","count":3}""", """websearch tea {"count":3}""")]
    [InlineData("bash_output", """{"bash_id":"bash_1","wait_ms":5}""", """bash_output bash_1 {"wait_ms":5}""")]
    [InlineData("kill_bash", """{"bash_id":"bash_1"}""", "kill_bash bash_1")]
    [InlineData("todo", """{"todos":[]}""", "todo")]
    [InlineData("task", """{"description":"find it","prompt":"long"}""", "task find it")]
    [InlineData("other", """{"path":"a"}""", """other {"path":"a"}""")]
    public void ALabelBeginsWithWhatTheCallIsAbout(string tool, string arguments, string expected) =>
        Assert.Equal(expected, RunReader.Label(tool, Json(arguments)));

    [Fact]
    public void TheDetailHasEveryArgumentInFull()
    {
        Assert.Equal("path: a\ncontent:\none\ntwo\nlimit: 5", RunReader.Detail(Json("""{"path":"a","content":"one\r\ntwo","limit":5}""")));
        Assert.Equal("command: a\\u001b[8m", RunReader.Detail(Json("""{"command":"a\u001b[8m"}""")));
        Assert.Equal("", RunReader.Detail(default));
    }

    [Fact]
    public void ALongLineIsCutBetweenCharacters()
    {
        Assert.Equal(new string('字', 120), RunReader.OneLine(new string('字', 120)));
        Assert.Equal(new string('字', 120) + " …", RunReader.OneLine(new string('字', 121)));
        Assert.Equal(new string('a', 119) + " …", RunReader.OneLine(new string('a', 119) + "😀😀"));
    }

    [Fact]
    public void AnInputLineMeansTheSameEverywhere()
    {
        var slash = new SlashRegistry();
        SessionCommands.Add(slash, new ActiveModel("m"), new Approvals(new TrustStore("none"), "."));
        slash.AddUser(new SlashCommand("review", "", SlashCommandSource.User, args => "review " + args));
        slash.AddUser(new SlashCommand("exit", "", SlashCommandSource.User, _ => "mine"));

        Assert.Equal(new UserLine(UserLineKind.Blank, ""), UserLine.Read("  ", slash));
        Assert.Equal(new UserLine(UserLineKind.Exit, ""), UserLine.Read(" /exit ", slash));
        Assert.Equal(new UserLine(UserLineKind.Exit, ""), UserLine.Read("/quit", null));
        Assert.Equal((UserLineKind.Prompt, "review it"), Read("/review it"));
        Assert.Equal((UserLineKind.Prompt, "exit"), Read("exit"));
        Assert.Equal(new UserLine(UserLineKind.Notice, "unknown command \"/exits\""), UserLine.Read("/exits", slash));
        Assert.Equal(UserLineKind.Notice, UserLine.Read("/model", slash).Kind);
        Assert.Contains("exit", slash.Shadowed);
        Assert.Contains("/quit — leave pinet", UserLine.Read("/help", slash).Text);

        (UserLineKind, string?) Read(string line) => UserLine.Read(line, slash) is var read ? (read.Kind, read.Prompt?.Text) : default;
    }

    [Fact]
    public async Task AFailingViewCancelsTheRunAndTheRunStillSettles()
    {
        // The producer must not stay blocked on a stream nobody reads.
        var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
        var settled = false;
        var run = new StartedRun(stream, new CancellationTokenSource(), () => settled = true);
        var producer = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                await stream.EmitAsync(new TurnStartEvent(), CancellationToken.None);
            }
            stream.SetResult([]);
            stream.Close();
        });
        var seen = 0;

        var error = await run.DrainAsync(_ => { seen++; throw new IOException("closed"); }).WaitAsync(TimeSpan.FromSeconds(10));

        await producer.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("closed", error?.Message);
        Assert.Equal(1, seen);
        Assert.True(run.Cancel.IsCancellationRequested);
        Assert.True(settled);
    }
}
