// Tests for the interactive TUI state machine (US-022; Go:
// internal/tui/state_test.go). The first ten are ported from pigo: they
// exercise TuiState directly, with no terminal. The rest are pi-net additions.

using System.Text.Json;
using PiNet.Agent;
using PiNet.Cli.Tui;

namespace PiNet.Agent.Tests;

public class TuiStateTests
{
    internal static MessageUpdateEvent AssistantUpdate(string text) =>
        new(new AssistantMessage([new TextContent(text)]), null);

    internal static TurnEndEvent TurnEnd(string text, params string[] toolNames)
    {
        var content = new List<Content>();
        if (text.Length > 0)
        {
            content.Add(new TextContent(text));
        }
        content.AddRange(toolNames.Select(name => new ToolCallContent("id-" + name, name, JsonSerializer.SerializeToElement(new { }))));
        return new TurnEndEvent(new AssistantMessage(content), []);
    }

    private static TuiState Started(string prompt = "go")
    {
        var state = new TuiState();
        Assert.True(state.Submit(prompt, out _));
        return state;
    }

    // --- ported from pigo ------------------------------------------------------------

    [Fact]
    public void SubmitStartsRunWhenIdle()
    {
        var state = new TuiState();

        var start = state.Submit("hello", out var prompt);

        Assert.True(start);
        Assert.Equal("hello", prompt);
        Assert.True(state.Running);
        Assert.Equal(1, state.RunId);
        Assert.Equal([new TranscriptEntry(EntryKind.User, "hello")], state.Transcript);
    }

    [Fact]
    public void SubmitWhileRunningQueuesSteering()
    {
        var state = Started("first");

        var start = state.Submit("steer me", out var prompt);

        Assert.False(start);
        Assert.Equal("", prompt);
        Assert.Equal(1, state.RunId);
        Assert.Equal(["steer me"], state.DrainSteering());
        Assert.Empty(state.DrainSteering());
    }

    [Fact]
    public void SubmitIgnoresEmptyInput()
    {
        var state = new TuiState();

        Assert.False(state.Submit("   ", out _));
        Assert.Empty(state.Transcript);
    }

    [Fact]
    public void StaleRunIdEventsDropped()
    {
        var state = Started("q1");
        state.FinishRun(1, null);
        state.Submit("q2", out _); // run 2

        Assert.False(state.ApplyEvent(1, AssistantUpdate("stale text")));
        Assert.True(state.ApplyEvent(2, AssistantUpdate("live text")));

        Assert.Contains(state.Transcript, e => e.Text == "live text");
        Assert.DoesNotContain(state.Transcript, e => e.Text == "stale text");
    }

    [Fact]
    public void StreamingAssistantUpsert()
    {
        var state = Started();

        state.ApplyEvent(1, AssistantUpdate("Hel"));
        state.ApplyEvent(1, AssistantUpdate("Hello"));

        var assistant = Assert.Single(state.Transcript, e => e.Kind == EntryKind.Assistant);
        Assert.Equal("Hello", assistant.Text);

        state.ApplyEvent(1, TurnEnd("Hello", "read"));
        Assert.Single(state.Transcript, e => e.Kind == EntryKind.ToolCall);
    }

    [Fact]
    public void TwoPhaseCtrlCQuitWhenIdle()
    {
        var state = new TuiState();

        Assert.Equal(CtrlCAction.Arm, state.PressCtrlC());
        Assert.Equal(CtrlCAction.Quit, state.PressCtrlC());
    }

    [Fact]
    public void CtrlCDisarmedByOtherKey()
    {
        var state = new TuiState();
        state.PressCtrlC();

        state.DisarmCtrlC();

        Assert.Equal(CtrlCAction.Arm, state.PressCtrlC());
    }

    [Fact]
    public void CtrlCInterruptsRun()
    {
        var state = Started("long task");

        Assert.Equal(CtrlCAction.Interrupt, state.PressCtrlC());
        Assert.False(state.CtrlCArmed); // would risk an accidental quit
    }

    [Fact]
    public void FinishRunClearsRunning()
    {
        var state = Started("x");

        Assert.False(state.FinishRun(2, null));
        Assert.True(state.Running);
        Assert.True(state.FinishRun(1, null));
        Assert.False(state.Running);
    }

    [Fact]
    public void FenceBufferClosesDanglingFence()
    {
        const string open = "here:\n```go\nfmt.Println(1)";
        const string balanced = "```go\nx\n```";

        Assert.Equal(open + "\n```", TuiApp.FenceBuffer(open));
        Assert.Equal(balanced, TuiApp.FenceBuffer(balanced));
    }

    // --- pi-net additions ----------------------------------------------------------------

    [Fact]
    public void SecondTurnStartsANewAssistantEntry()
    {
        // turn_end finalizes the entry, so turn 2's text does not overwrite turn 1's.
        var state = Started();
        state.ApplyEvent(1, AssistantUpdate("reading"));
        state.ApplyEvent(1, TurnEnd("reading", "read"));

        state.ApplyEvent(1, AssistantUpdate("done"));

        Assert.Equal(["reading", "done"], state.Transcript.Where(e => e.Kind == EntryKind.Assistant).Select(e => e.Text));
    }

    [Fact]
    public void TextOnlyTurnEndFinalizesTheEntry()
    {
        // With no tool lines after it, only turn_end's finalize keeps a later
        // turn (a follow-up) from overwriting this text.
        var state = Started();
        state.ApplyEvent(1, AssistantUpdate("first"));
        state.ApplyEvent(1, TurnEnd("first"));

        state.ApplyEvent(1, AssistantUpdate("second"));

        Assert.Equal(["first", "second"], state.Transcript.Where(e => e.Kind == EntryKind.Assistant).Select(e => e.Text));
    }

    [Fact]
    public void SlashCommandsAreExpandedWhenTypedDuringARunToo()
    {
        var slash = new SlashRegistry();
        slash.AddUser(SlashCommand.ParseUser("tests", "Run the tests: $ARGUMENTS"));
        var state = Started();

        Assert.False(state.Submit("/tests fast", out _, slash));
        Assert.False(state.Submit("/nope", out _, slash));

        Assert.True(state.Running); // an unknown command does not disturb the run
        Assert.Equal(["Run the tests: fast"], state.DrainSteering());
        Assert.Equal(new TranscriptEntry(EntryKind.System, "unknown command \"/nope\""), state.Transcript[^1]);
    }

    [Fact]
    public void ReplaySeedsTranscript()
    {
        var state = new TuiState();

        state.Replay(SessionTests.SampleMessages());

        Assert.False(state.Running);
        Assert.Equal(0, state.RunId);
        Assert.Equal(
            [
                new TranscriptEntry(EntryKind.User, "read main.go"),
                new TranscriptEntry(EntryKind.Assistant, "Reading it."),
                new TranscriptEntry(EntryKind.ToolCall, "read"),
                new TranscriptEntry(EntryKind.ToolResult, "package main"),
                new TranscriptEntry(EntryKind.Assistant, "It is package main."),
            ],
            state.Transcript);
        // A submit after replay starts a fresh run at runId 1.
        Assert.True(state.Submit("and now?", out _));
        Assert.Equal(1, state.RunId);
    }

    [Fact]
    public void ReplayShowsErrorsLikeALiveRun()
    {
        var failed = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "boom" };
        var live = Started();
        live.ApplyEvent(1, new TurnEndEvent(failed, []));
        var replayed = new TuiState();

        replayed.Replay([failed]);

        Assert.Equal(new TranscriptEntry(EntryKind.System, "error: boom"), Assert.Single(replayed.Transcript));
        Assert.Equal(live.Transcript[^1], replayed.Transcript[^1]);
    }

    [Fact]
    public void ToolResultsShowAfterTheirCalls()
    {
        var state = Started();
        var turnEnd = TurnEnd("", "read") with
        {
            ToolResults = [new ToolResultMessage("id-read", "read", [new TextContent("line 1\nline 2")])],
        };

        state.ApplyEvent(1, turnEnd);

        Assert.Equal(
            [EntryKind.User, EntryKind.ToolCall, EntryKind.ToolResult],
            state.Transcript.Select(e => e.Kind));
        Assert.Equal("line 1\nline 2", state.Transcript[^1].Text);
    }

    [Fact]
    public void FinishRunWithErrorAddsASystemLine()
    {
        var state = Started();

        state.FinishRun(1, new InvalidOperationException("boom"));

        Assert.Equal(new TranscriptEntry(EntryKind.System, "error: boom"), state.Transcript[^1]);
    }

    [Fact]
    public void FinishRunFinalizesAStreamingEntry()
    {
        // An interrupted run ends with no turn_end: the next run's text must not
        // overwrite this entry.
        var state = Started("q1");
        state.ApplyEvent(1, AssistantUpdate("partial"));
        state.FinishRun(1, null);
        state.Submit("q2", out _);

        state.ApplyEvent(2, AssistantUpdate("fresh"));

        Assert.Equal(["partial", "fresh"], state.Transcript.Where(e => e.Kind == EntryKind.Assistant).Select(e => e.Text));
    }

    [Fact]
    public void SubmitDisarmsCtrlC()
    {
        var state = new TuiState();
        state.PressCtrlC();

        state.Submit("hi", out _);
        state.FinishRun(1, null);

        Assert.Equal(CtrlCAction.Arm, state.PressCtrlC());
    }

    [Fact]
    public void InterruptAddsANoticeAndKeepsRunningUntilDone()
    {
        // Running clears only when the run reports done; the notice is immediate.
        var state = Started();

        state.PressCtrlC();

        Assert.True(state.Running);
        Assert.Equal("^C interrupt — stopping run", state.Transcript[^1].Text);
    }

    [Fact]
    public async Task SteeringQueueIsSafeAcrossThreads()
    {
        // The loop drains from its own thread while the UI thread submits. Go's
        // version is a data race; here every message comes out exactly once.
        const int count = 200_000;
        var state = Started();
        var drained = new List<string>(count);
        var submitting = true;
        var drainer = Task.Run(() =>
        {
            // Spin without yielding, so drains overlap the submits as often as possible.
            while (true)
            {
                var done = !Volatile.Read(ref submitting); // read before draining
                var batch = state.DrainSteering();
                drained.AddRange(batch);
                if (done && batch.Count == 0)
                {
                    break; // submits finished and the queue is empty: anything missing was lost
                }
            }
        });

        for (var i = 0; i < count; i++)
        {
            state.Submit("s" + i, out _);
        }
        Volatile.Write(ref submitting, false);
        await drainer.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(count, drained.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => "s" + i), drained);
    }

    [Fact]
    public void EmptyAssistantUpdatesAddNothing()
    {
        // A tool-only turn streams no text: no empty assistant line appears.
        var state = Started();

        state.ApplyEvent(1, AssistantUpdate(""));
        state.ApplyEvent(1, TurnEnd("", "read"));

        Assert.DoesNotContain(state.Transcript, e => e.Kind == EntryKind.Assistant);
    }

    [Fact]
    public void ErrorTurnEndAddsASystemLine()
    {
        var state = Started();
        var failed = new AssistantMessage([])
        {
            StopReason = StopReasons.Error,
            ErrorMessage = "openrouter: missing API key",
        };

        state.ApplyEvent(1, new TurnEndEvent(failed, []));

        Assert.Equal(new TranscriptEntry(EntryKind.System, "error: openrouter: missing API key"), state.Transcript[^1]);
    }

    [Fact]
    public void ErrorOrAbortedTurnEndFallsBackToStopReasonWhenMessageIsEmpty()
    {
        var state = Started();
        state.ApplyEvent(1, new TurnEndEvent(new AssistantMessage([]) { StopReason = StopReasons.Error }, []));
        state.ApplyEvent(1, new TurnEndEvent(new AssistantMessage([]) { StopReason = StopReasons.Aborted }, []));

        Assert.Equal(
            ["error: error", "error: aborted"],
            state.Transcript.Where(e => e.Kind == EntryKind.System).Select(e => e.Text));
    }
}
