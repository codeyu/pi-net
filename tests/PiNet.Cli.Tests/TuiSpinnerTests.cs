// Tests for the running status and the tool cards (#93; Go:
// internal/tui/spinner_test.go). TuiThemeTests cover the cards' colors and the
// prefixes that carry the meaning without them.

using PiNet.Cli.Tui;
using Tuinet.Testing;
using Tuinet.Widgets;

namespace PiNet.Cli.Tests;

public class TuiSpinnerTests : IDisposable
{
    private readonly TuiApp _app;
    private readonly TestTerminal _term;

    public TuiSpinnerTests()
    {
        // The run's messages are not delivered (post does nothing), so it is in
        // flight until a test posts RunDoneMessage.
        _app = new TuiApp((_, _) =>
        {
            var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
            stream.SetResult([]);
            stream.Close();
            return new StartedRun(stream, new CancellationTokenSource(), () => { });
        }, _ => { });
        _term = new TestTerminal(_app, 60, 8, Interactive.TerminalOptions);
    }

    public void Dispose()
    {
        _term.Dispose();
        GC.SuppressFinalize(this);
    }

    // The status line's first character: the spinner, while running.
    private char Glyph => _term.Text.Split('\n')[6][0];

    private void Finish() => _term.Post(new RunDoneMessage(_app.State.RunId, null));

    [Fact]
    public void ARunShowsTheSpinnerAndHowToInterrupt()
    {
        _term.Press("hi\n");

        var status = _term.Text.Split('\n')[6];
        Assert.Contains(status[0], Spinner.Dots.ToString());
        Assert.Contains("running — type to steer, Ctrl+C to interrupt", status);
    }

    [Fact]
    public void TheSpinnerGoesThroughEveryFrameWithNoInput()
    {
        _term.Press("hi\n");

        var seen = "";
        for (var i = 0; i < Spinner.Dots.Length; i++)
        {
            seen += Glyph;
            _term.Advance(_app.NextDueMs(_term.NowMs) - _term.NowMs); // sleep as long as the loop would
        }

        Assert.Equal(Spinner.Dots.ToString().Order(), seen.Order());
    }

    [Fact]
    public void AnIdleTuiDrawsNothing()
    {
        Assert.Equal(long.MaxValue, _app.NextDueMs(_term.NowMs));
        Assert.False(_app.IsAnimating(_term.NowMs));

        _term.Press("hi\n");
        Assert.InRange(_app.NextDueMs(_term.NowMs) - _term.NowMs, 1, TuiApp.SpinnerMs); // in the future: 0 would never sleep
        Assert.False(_app.IsAnimating(_term.NowMs)); // not at the full frame rate
        Finish();

        Assert.Equal(long.MaxValue, _app.NextDueMs(_term.NowMs));
        Assert.DoesNotContain("running", _term.Text);
        var writes = _term.Tty.WriteCount;
        _term.Advance(10_000);
        Assert.Equal(writes, _term.Tty.WriteCount);
    }

    [Fact]
    public void ASpinnerFrameRepaintsOnlyItself()
    {
        _term.Press("a question\n");
        var before = _term.Tty.Written.Length;

        for (var i = 0; i < 100; i++)
        {
            _term.Advance(TuiApp.SpinnerMs);
        }

        var perFrame = (_term.Tty.Written.Length - before) / 100;
        Assert.InRange(perFrame, 1, 80); // the whole status line alone is longer
    }

    [Fact]
    public void TheSpinnerDoesNotDisturbTyping()
    {
        _term.Press("hi\n");
        _term.Press("draft");
        Assert.Equal((7, 7), (_term.Screen.CursorX, _term.Screen.CursorY));

        _term.Advance(TuiApp.SpinnerMs * 3);

        Assert.Equal((7, 7), (_term.Screen.CursorX, _term.Screen.CursorY));
        Assert.Contains("> draft", _term.Text);
    }
}
