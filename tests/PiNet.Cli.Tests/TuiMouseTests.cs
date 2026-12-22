// Tests for the mouse in the TUI: the wheel, the scrollbar, selecting and copying
// (#404, 9eec320; Go: internal/cli/tui/selection_test.go and model_test.go).

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class TuiMouseTests : IDisposable
{
    private readonly List<string> _copied = [];
    private readonly TuiApp _app;
    private readonly TestTerminal _term;
    private string? _onClipboard = "from the clipboard";
    private bool _cancelled;

    public TuiMouseTests()
    {
        _app = new TuiApp((_, _) =>
        {
            var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
            stream.SetResult([]);
            stream.Close();
            var cancel = new CancellationTokenSource();
            cancel.Token.Register(() => _cancelled = true);
            return new StartedRun(stream, cancel, () => { });
        }, _ => { }, clipboard: new Clipboard(text => { _copied.Add(text); return true; }, () => _onClipboard));
        _term = new TestTerminal(_app, 40, 12, Interactive.TerminalOptions);
    }

    public void Dispose() => _term.Dispose();

    private void Show(params string[] replies)
    {
        _app.State.Replay(replies.Select(r => new AssistantMessage([new TextContent(r)])));
        _term.Render();
    }

    private void ShowLines(int count) => Show([.. Enumerable.Range(1, count).Select(i => $"line {i}")]);

    private void Select(int x1, int y1, int x2, int y2)
    {
        _term.Mouse(MouseKind.Down, x1, y1, MouseButton.Left, Modifiers.None);
        _term.Mouse(MouseKind.Drag, x2, y2, MouseButton.Left, Modifiers.None);
        _term.Mouse(MouseKind.Up, x2, y2, MouseButton.Left, Modifiers.None);
    }

    private void CtrlC() => _term.Press('c', Modifiers.Ctrl);

    private string Row(int y) => _term.Text.Split('\n')[y].TrimEnd();

    private bool Marked(int x, int y) => _term.Screen[x, y].Style.Attrs.HasFlag(Attr.Reverse);

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void TheWheelScrollsAndLeavesTheHistoryAlone()
    {
        ShowLines(50);
        _term.Press("draft");

        _term.Wheel(5, 5, -1);
        Assert.Equal("● line 38", Row(0));
        Assert.Contains("> draft", _term.Text);
        _term.Wheel(5, 5, 1);
        Assert.Equal("● line 41", Row(0));
    }

    [Fact]
    public void CtrlCCopiesTheSelectionOnceAndThenMeansWhatItDid()
    {
        Show("hello world");
        Select(2, 0, 6, 0);
        Assert.Contains("Ctrl+C to copy", _term.Text);
        Assert.True(Marked(2, 0) && Marked(6, 0) && !Marked(7, 0));

        CtrlC();
        Assert.Equal(["hello"], _copied);
        Assert.Contains("copied 5 characters", _term.Text);
        Assert.False(_app.State.CtrlCArmed);
        Assert.False(Marked(2, 0));

        CtrlC();
        Assert.True(_app.State.CtrlCArmed);
    }

    [Fact]
    public void CopyingDoesNotStopARun()
    {
        Show("hello world");
        _term.Press("go\n");
        Select(2, 0, 6, 0);

        CtrlC();
        Assert.False(_cancelled);
        CtrlC();
        Assert.True(_cancelled);
        Assert.Equal(["hello"], _copied);
    }

    [Fact]
    public void AClickSelectsNothing()
    {
        Show("hello");
        Select(2, 0, 2, 0);
        CtrlC();
        Assert.Empty(_copied);
        Assert.True(_app.State.CtrlCArmed);
    }

    [Fact]
    public void ASelectionBackwardsAndOfWideCharactersIsWhole()
    {
        Show("你好世界");
        Select(7, 0, 4, 0); // from the second half of 世 back to 好
        CtrlC();
        Assert.Equal(["好世"], _copied);
    }

    [Fact]
    public void TheTerminalIsAskedForTheMouse()
    {
        // The other tests hand mouse events to the app directly.
        Assert.Contains("\x1b[?1002h", _term.Tty.WrittenText);
        ShowLines(50);
        _term.Input("\x1b[<64;5;5M");
        Assert.Equal("● line 38", Row(0));
    }

    // --- pi-net -------------------------------------------------------------

    [Fact]
    public void MarkersAndIndentationAreNotCopied()
    {
        Show("one", "two\n\nthree");
        Select(0, 0, 39, 3);
        CtrlC();
        Assert.Equal(["one\ntwo\n\nthree"], _copied);
    }

    [Fact]
    public void NewOutputMovesTheMarkWithTheText()
    {
        // pigo marks a place on the screen, where other text is by then.
        ShowLines(20);
        Select(2, 9, 8, 9); // the last row
        ShowLines(3);

        Assert.Equal("● line 20", Row(6));
        Assert.True(Marked(2, 6));
        Assert.False(Marked(2, 9));
        CtrlC();
        Assert.Equal(["line 20"], _copied);
    }

    [Fact]
    public void AMarkOnTextThatChangedGoesAway()
    {
        Show("hello world");
        Select(2, 0, 6, 0);
        _term.Resize(10, 12); // "hello" and "world" are now two rows, still the same text
        Assert.True(Marked(2, 0));

        Select(2, 0, 6, 1);
        _term.Resize(40, 12);
        Assert.DoesNotContain("Ctrl+C to copy", _term.Text);
        CtrlC();
        Assert.Empty(_copied);
    }

    [Fact]
    public void DraggingOverTheEdgeSelectsMoreThanAScreen()
    {
        ShowLines(50);
        _term.Mouse(MouseKind.Down, 38, 9, MouseButton.Left, Modifiers.None);
        for (var i = 0; i < 20; i++)
        {
            _term.Mouse(MouseKind.Drag, 2, 0, MouseButton.Left, Modifiers.None);
        }
        _term.Mouse(MouseKind.Up, 2, 0, MouseButton.Left, Modifiers.None);
        CtrlC();

        Assert.Equal(string.Join('\n', Enumerable.Range(21, 30).Select(i => $"line {i}")), Assert.Single(_copied));
    }

    [Fact]
    public void TheScrollbarCanBeDragged()
    {
        ShowLines(50);
        _term.Mouse(MouseKind.Down, 39, 0, MouseButton.Left, Modifiers.None);
        Assert.Equal("● line 1", Row(0));
        _term.Mouse(MouseKind.Drag, 39, 5, MouseButton.Left, Modifiers.None);
        Assert.Equal("● line 23", Row(0));
        _term.Mouse(MouseKind.Drag, 39, 30, MouseButton.Left, Modifiers.None); // past the end
        Assert.Equal("● line 41", Row(0));
        Assert.DoesNotContain(TuiApp.ScrolledHint, _term.Text);
    }

    [Fact]
    public void TheInputBoxHasItsOwnSelection()
    {
        _term.Press("one two");
        Select(6, 11, 9, 11);
        CtrlC();
        Assert.Equal(["two"], _copied.Select(t => t.Trim()));
        CtrlC();
        Assert.True(_app.State.CtrlCArmed);
        Assert.Single(_copied);

        Select(6, 11, 9, 11);
        _term.Press("2");
        Assert.StartsWith("> one", Row(11));
        Assert.DoesNotContain("two", Row(11));
    }

    [Fact]
    public void ARightClickAndCtrlVPaste()
    {
        _term.Mouse(MouseKind.Down, 5, 5, MouseButton.Right, Modifiers.None);
        Assert.Equal("> from the clipboard", Row(11));

        _onClipboard = null; // over SSH, for example
        _term.Press('v', Modifiers.Ctrl);
        Assert.Equal("> from the clipboard", Row(11));
        Assert.Contains("your terminal's own key", _term.Text);
    }

    [Fact]
    public void ALongMessageOfTheUserIsCutUntilCtrlO()
    {
        _term.Resize(40, 40);
        _app.State.Replay([new UserMessage([new TextContent(string.Join('\n', Enumerable.Range(1, 30).Select(i => $"line {i}")))])]);
        _term.Render();
        Assert.Equal("     … 20 more rows · Ctrl+O", Row(10));

        _term.Press('o', Modifiers.Ctrl);
        Assert.Equal("     line 30", Row(29));
    }
}
