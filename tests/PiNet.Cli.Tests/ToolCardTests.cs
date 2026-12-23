// Tests for tool calls and results on screen (#389, #403, #569; Go:
// internal/cli/tui/toolcard_test.go), and for the scrollbar.

using System.Text.Json;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class ToolCardTests
{
    private static readonly TuiTheme Theme = TuiTheme.Build(ThemeMode.Dark);

    private static TuiApp App(params Message[] history) =>
        new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { }, theme: Theme).WithHistory(history);

    private static TestTerminal Screen(int width, int height, params Message[] history) =>
        new(App(history), width, height, Interactive.TerminalOptions);

    private static string[] Rows(TestTerminal term) =>
        [.. term.Text.Split('\n').Take(term.Screen.Height - 2).Select(r => r.TrimEnd()).Where(r => r.Length > 0)];

    private static AssistantMessage Call(string id, string name, object args) =>
        new([new ToolCallContent(id, name, JsonSerializer.SerializeToElement(args))]) { StopReason = StopReasons.ToolUse };

    private static ToolResultMessage Result(string id, string text, bool isError = false, object? details = null) =>
        new(id, "tool", [new TextContent(text)]) { IsError = isError, Details = details };

    private static string Lines(int count) => string.Join('\n', Enumerable.Range(1, count).Select(i => $"row {i}"));

    private static Style StyleAt(TestTerminal term, string text) => term.FindText(text) is var at ? term.Screen[at.X, at.Y].Style : default;

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void ALongResultIsCutUntilCtrlO()
    {
        using var term = Screen(40, 20, Call("1", "bash", new { command = "seq 8" }), Result("1", Lines(8)));

        string[] cut = ["✓ bash seq 8", "  ↳ row 1", "    row 2", "    row 3", "    row 4", "    row 5", "    … 3 more rows · Ctrl+O"];
        Assert.Equal(cut, Rows(term));

        term.Press('o', Modifiers.Ctrl);
        Assert.Equal(["✓ bash seq 8", "  command: seq 8", "  ↳ row 1", .. Enumerable.Range(2, 7).Select(i => $"    row {i}")], Rows(term));

        term.Press('o', Modifiers.Ctrl);
        Assert.Equal(cut, Rows(term));
    }

    [Fact]
    public void TheMarkerShowsHowTheCallWent()
    {
        using var term = Screen(40, 20,
            Call("1", "bash", new { command = "good" }), Result("1", "fine"),
            Call("2", "bash", new { command = "bad" }), Result("2", "exit 1", isError: true),
            Call("3", "bash", new { command = "stopped" }));

        Assert.Equal(["✓ bash good", "  ↳ fine", "! bash bad", "  ↳ exit 1", "! bash stopped"], Rows(term));
        Assert.Equal(Theme.Added, StyleAt(term, "✓"));
        Assert.Equal(Theme.Error, StyleAt(term, "! bash bad"));
    }

    [Fact]
    public void ADiffIsColoredWhetherLiveOrStored()
    {
        const string text = "Edited a (1 replacement(s))\n--- a/a\n+++ b/a\n same\n-old\n+new\n";
        object[] details = [new EditDetails("a", 1, "x"), JsonSerializer.SerializeToElement(new { path = "a", diff = "x" })];

        Assert.All(details, d =>
        {
            using var term = Screen(40, 20, Call("1", "edit", new { path = "a" }), Result("1", text, details: d));
            Assert.Equal(["✓ edit a", "  ↳ Edited a (1 replacement(s))", "     same", "    -old", "    +new"], Rows(term));
            Assert.Equal(Theme.Removed, StyleAt(term, "-old"));
            Assert.Equal(Theme.Added, StyleAt(term, "+new"));
        });
    }

    [Fact]
    public void OutputThatOnlyLooksLikeADiffIsShownAsItIs()
    {
        using var term = Screen(40, 20, Call("1", "bash", new { command = "git diff" }), Result("1", "x\n--- a/f\n+++ b/f\n-old"));

        Assert.Equal(["✓ bash git diff", "  ↳ x", "    --- a/f", "    +++ b/f", "    -old"], Rows(term));
        Assert.Equal(Theme.ToolResult, StyleAt(term, "-old"));
    }

    // --- pi-net -------------------------------------------------------------

    [Fact]
    public void ARunningCallHasItsOwnMarkerAndAnInterruptedOneDoesNotKeepIt()
    {
        var app = App();
        using var term = new TestTerminal(app, 40, 20, Interactive.TerminalOptions);
        app.State.Submit("go", out _);
        app.State.ApplyEvent(1, new ToolExecutionStartEvent("1", "bash", JsonSerializer.SerializeToElement(new { command = "sleep" })));
        term.Render();
        Assert.Contains("⚙ bash sleep", term.Text);

        app.State.FinishRun(1, null);
        term.Render();
        Assert.Contains("! bash sleep", term.Text);
    }

    [Fact]
    public void ALongDiffIsCutAndUnfolds()
    {
        var text = "Edited a (1 replacement(s))\n--- a/a\n+++ b/a\n@@ -1,0 +1,20 @@\n" + string.Join('\n', Enumerable.Range(1, 20).Select(i => $"+n{i}"));
        using var term = Screen(40, 30, Call("1", "edit", new { path = "a" }), Result("1", text, details: new EditDetails("a", 1, "x")));

        Assert.Equal(["✓ edit a", "  ↳ Edited a (1 replacement(s))", "    @@ -1,0 +1,20 @@", "    +n1"], Rows(term).Take(4));
        Assert.Equal(["    +n11", "    … 9 more rows · Ctrl+O"], Rows(term).TakeLast(2));
        Assert.Equal(Theme.Accent, StyleAt(term, "@@"));
        term.Press('o', Modifiers.Ctrl);
        Assert.Equal("    +n20", Rows(term)[^1]);
    }

    [Fact]
    public void TheTaskListIsNeverFolded()
    {
        using var term = Screen(40, 20, Call("1", "todo", new { todos = new[] { "x" } }), new ToolResultMessage("1", "todo", [new TextContent(Lines(9))]));

        Assert.Equal("✓ todo", Rows(term)[0]);
        Assert.Equal("    row 9", Rows(term)[^1]);
    }

    [Fact]
    public void OneRowTooManyIsShownInsteadOfCounted()
    {
        using var six = Screen(40, 20, Result("1", Lines(6)));
        using var seven = Screen(40, 20, Result("1", Lines(7)));

        Assert.Equal("    row 6", Rows(six)[^1]);
        Assert.Equal("    … 2 more rows · Ctrl+O", Rows(seven)[^1]);
    }

    [Fact]
    public void AResultWithoutTextSaysSo()
    {
        using var term = Screen(40, 20, Result("1", "\n"));

        Assert.Equal(["  ↳ (no output)"], Rows(term));
    }

    [Fact]
    public void ABlankRowBeginsEveryTurnButTheFirst()
    {
        using var term = Screen(40, 20, new UserMessage([new TextContent("one")]), new AssistantMessage([new TextContent("a")]), new UserMessage([new TextContent("two")]));

        Assert.Equal(["you> one", "● a", "", "you> two"], term.Text.Split('\n').Take(4).Select(r => r.TrimEnd()));
    }

    // --- the scrollbar ------------------------------------------------------

    // The rows of the last column that are part of the thumb.
    private static int[] ThumbRows(TestTerminal term) =>
        [.. Enumerable.Range(0, term.Screen.Height).Where(y => term.Screen[term.Screen.Width - 1, y].Style == Theme.Thumb)];

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]);

    [Fact]
    public void TheScrollbarShowsOnlyWhenThereIsMoreAndFollowsThePlace()
    {
        using var fits = Screen(20, 12, [.. Enumerable.Range(1, 10).Select(i => Reply($"line {i}"))]);
        Assert.Empty(ThumbRows(fits));

        using var term = Screen(20, 12, [.. Enumerable.Range(1, 50).Select(i => Reply($"line {i}"))]);
        Assert.Equal([8, 9], ThumbRows(term));
        term.Key(KeyCode.Up, Modifiers.Ctrl);
        Assert.Equal([7, 8], ThumbRows(term)); // one row away already shows
        for (var i = 0; i < 10; i++)
        {
            term.Key(KeyCode.PageUp, Modifiers.None);
        }
        Assert.Equal([0, 1], ThumbRows(term));
    }

    [Fact]
    public void TextStaysClearOfTheScrollbar()
    {
        using var term = Screen(20, 12, [.. Enumerable.Range(1, 9).Select(_ => Reply(new string('x', 60)))]);

        Assert.All(Enumerable.Range(0, 10), y => Assert.NotEqual('x', term.Text.Split('\n')[y][^1]));
        Assert.NotEmpty(ThumbRows(term));
    }

    [Fact]
    public void TheThumbTouchesAnEndOnlyWhenTheViewDoes()
    {
        for (var height = 1; height < 30; height++)
        {
            for (var total = height + 1; total < 200; total += 7)
            {
                for (var above = 0; above <= total - height; above++)
                {
                    var (start, size) = TuiApp.Thumb(height, total, above);
                    Assert.InRange(size, 1, height);
                    Assert.InRange(start, 0, height - size);
                    if (height - size >= 2)
                    {
                        Assert.Equal(above == 0, start == 0);
                        Assert.Equal(above == total - height, start == height - size);
                    }
                }
            }
        }
    }

    [Fact]
    public void ScrollingAndOpeningShowTheSameAsAFreshScreen()
    {
        // The kept layouts must not show through after any change.
        var app = App();
        using var term = new TestTerminal(app, 30, 14, Interactive.TerminalOptions);
        var history = new List<Message>();
        for (var i = 0; i < 12; i++)
        {
            Message[] turn = [new UserMessage([new TextContent($"question {i}")]), Call($"{i}", "bash", new { command = $"run {i}" }), Result($"{i}", Lines(i))];
            history.AddRange(turn);
            app.State.Replay(turn);
            term.Render();
            if (i % 3 == 0)
            {
                term.Press('o', Modifiers.Ctrl);
            }
            if (i % 4 == 0)
            {
                term.Resize(30 + i, 14);
            }
            using var fresh = Screen(term.Screen.Width, 14, [.. history]);
            if (i / 3 % 2 == 0)
            {
                fresh.Press('o', Modifiers.Ctrl);
            }
            Assert.Equal(fresh.Text, term.Text);
        }
    }

    [Theory]
    [InlineData("+a", DiffLineKind.Added)]
    [InlineData("-a", DiffLineKind.Removed)]
    [InlineData(" +a", DiffLineKind.Context)]
    [InlineData("", DiffLineKind.Context)]
    [InlineData("@@ -1,1 +1,1 @@", DiffLineKind.Place)]
    [InlineData("… 3 more lines of this diff", DiffLineKind.Place)]
    internal void DiffLinesAreToldApart(string line, DiffLineKind kind) => Assert.Equal(kind, DiffText.KindOf(line));
}
