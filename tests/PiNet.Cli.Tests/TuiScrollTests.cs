// Tests for scrolling the transcript (#92; Go: internal/tui/viewport_test.go).

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class TuiScrollTests
{
    // A 40x6 screen: 4 transcript rows, the hint, the input. The transcript is
    // 50 one-line replies, "line 1" to "line 50".
    private sealed class Screen : IDisposable
    {
        public Screen(int lines = 50, string suffix = "", int width = 40)
        {
            App = new TuiApp((_, _) =>
            {
                var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
                stream.SetResult([]);
                stream.Close();
                return new StartedRun(stream, new CancellationTokenSource(), () => { });
            }, _ => { });
            Add(1, lines, suffix);
            Term = new TestTerminal(App, width, 6, Interactive.TerminalOptions);
        }

        public TuiApp App { get; }

        public TestTerminal Term { get; }

        public void Add(int from, int to, string suffix = "")
        {
            App.State.Replay(Enumerable.Range(from, to - from + 1).Select(i => new AssistantMessage([new TextContent($"line {i}{suffix}")])));
            Term?.Render();
        }

        // Without the marker or indentation of a reply (TuiRoleTests cover those).
        public string[] Rows => [.. Term.Text.Split('\n').Take(Term.Screen.Height - 2).Select(r => r.TrimStart('●', ' ').TrimEnd())];

        public string First => Rows[0];

        public string Last => Rows[^1];

        public bool Scrolled => Term.Text.Contains(TuiApp.ScrolledHint.TrimEnd());

        public void Dispose() => Term.Dispose();
    }

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void TheTranscriptLeavesRoomForTheInput()
    {
        using var s = new Screen();

        Assert.Equal(["line 47", "line 48", "line 49", "line 50"], s.Rows);
        Assert.StartsWith("> ", s.Term.Text.Split('\n')[5]);
    }

    [Fact]
    public void NewContentIsFollowedAtTheBottom()
    {
        using var s = new Screen();

        s.Add(51, 60);

        Assert.Equal("line 60", s.Last);
        Assert.False(s.Scrolled);
    }

    [Fact]
    public void NewContentDoesNotMoveAReaderWhoScrolledUp()
    {
        using var s = new Screen();
        s.Term.Key(KeyCode.PageUp, Modifiers.None);
        Assert.Equal("line 43", s.First);

        s.Add(51, 60);

        Assert.Equal("line 43", s.First);
        Assert.True(s.Scrolled);
    }

    [Fact]
    public void ReturningToTheBottomFollowsAgain()
    {
        using var s = new Screen();
        s.Term.Key(KeyCode.PageUp, Modifiers.None);
        s.Term.Key(KeyCode.PageDown, Modifiers.None);

        s.Add(51, 60);

        Assert.Equal("line 60", s.Last);
        Assert.False(s.Scrolled);
    }

    [Fact]
    public void ATallerWindowShowsMoreAndEndsAtTheNewestLine()
    {
        using var s = new Screen();

        s.Term.Resize(40, 12);

        Assert.Equal(10, s.Rows.Length);
        Assert.Equal("line 50", s.Last);
    }

    // --- pi-net -------------------------------------------------------------

    [Fact]
    public void CtrlArrowsMoveOneRowAndStopAtBothEnds()
    {
        using var s = new Screen(lines: 6);
        s.Term.Key(KeyCode.Up, Modifiers.Ctrl);
        Assert.Equal("line 2", s.First);
        for (var i = 0; i < 5; i++)
        {
            s.Term.Key(KeyCode.Up, Modifiers.Ctrl);
        }
        Assert.Equal("line 1", s.First);

        s.Term.Key(KeyCode.Down, Modifiers.Ctrl); // one press is enough: the extra ups were not counted
        Assert.Equal("line 2", s.First);
        s.Term.Key(KeyCode.PageDown, Modifiers.None);
        Assert.Equal("line 6", s.Last);
        Assert.False(s.Scrolled);
    }

    [Fact]
    public void AShortTranscriptDoesNotScroll()
    {
        using var s = new Screen(lines: 4);

        s.Term.Key(KeyCode.PageUp, Modifiers.None);

        Assert.Equal("line 1", s.First);
        Assert.False(s.Scrolled);
    }

    [Fact]
    public void SendingAMessageShowsIt()
    {
        using var s = new Screen();
        s.Term.Key(KeyCode.PageUp, Modifiers.None);

        s.Term.Press("hello\n");

        Assert.Equal("you> hello", s.Last);
    }

    [Fact]
    public void TheReadersPlaceSurvivesANarrowerWindow()
    {
        using var s = new Screen(suffix: " " + new string('x', 25));
        s.Term.Key(KeyCode.PageUp, Modifiers.None);
        Assert.StartsWith("line 43 ", s.First);

        s.Term.Resize(20, 6); // every line now takes two rows or more

        Assert.StartsWith("line 43", s.First);
    }

    [Fact]
    public void ALongReplyScrollsInsideItself()
    {
        using var s = new Screen(lines: 0);
        s.App.State.Replay([new AssistantMessage([new TextContent(string.Join('\n', Enumerable.Range(1, 30).Select(i => $"row {i}")))])]);
        s.Term.Render();

        s.Term.Key(KeyCode.PageUp, Modifiers.None);
        s.Term.Key(KeyCode.Up, Modifiers.Ctrl);

        Assert.Equal(["row 22", "row 23", "row 24", "row 25"], s.Rows);
    }

    [Fact]
    public void ScrollingKeepsTheDraftAndAnArmedCtrlC()
    {
        using var s = new Screen();
        s.Term.Press("draft");
        s.Term.Press('c', Modifiers.Ctrl);
        Assert.True(s.App.State.CtrlCArmed);

        s.Term.Key(KeyCode.PageUp, Modifiers.None);

        Assert.True(s.App.State.CtrlCArmed);
        Assert.Contains("> draft", s.Term.Text);
        s.Term.Press('u', Modifiers.Ctrl); // still edits the input
        Assert.DoesNotContain("draft", s.Term.Text);
        Assert.Equal("line 43", s.First);
    }

    [Fact]
    public void RandomScrollingMatchesAPlainListOfRows()
    {
        var random = new Random(42);
        for (var round = 0; round < 300; round++)
        {
            var entries = Enumerable.Range(0, random.Next(0, 12)).Select(e => Enumerable.Range(0, random.Next(1, 7)).Select(r => (e, r)).ToArray()).ToList();
            var height = random.Next(1, 9);
            var scroll = new TranscriptScroll();
            int? top = null; // the model: a row count from the top, null while following
            for (var step = 0; step < 40; step++)
            {
                var all = entries.SelectMany(e => e).ToArray();
                var max = Math.Max(0, all.Length - height);
                if (random.Next(5) == 0)
                {
                    entries.Add([.. Enumerable.Range(0, random.Next(1, 7)).Select(r => (entries.Count, r))]);
                    all = [.. entries.SelectMany(e => e)];
                }
                else
                {
                    var delta = random.Next(-10, 11);
                    var next = Math.Clamp((top ?? max) + delta, 0, max);
                    top = next == max ? null : next;
                    scroll.Scroll(delta, entries.Count, height, i => entries[i]);
                }

                if (random.Next(3) == 0)
                {
                    continue; // several keys, or keys and output, within one frame
                }
                var from = top ?? Math.Max(0, all.Length - height);
                Assert.Equal(all.Skip(from).Take(height), scroll.Visible(entries.Count, height, i => entries[i]));
                Assert.Equal(top is null, scroll.Following);
            }
        }
    }
}
