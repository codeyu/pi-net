// Tests for the theme layer (#89; Go: internal/tui/theme_test.go). pigo checks
// that a style renders with or without ANSI codes; pi-net checks what reaches
// the terminal, since its theme is already used by the screen.

using System.Text.RegularExpressions;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class TuiThemeTests
{
    private static Style[] Styles(TuiTheme t) => [t.User, t.Assistant, t.ToolCall, t.ToolResult, t.System, t.Accent, t.Error];

    // Screen shows one line of every kind and returns the terminal.
    private static TestTerminal Screen(TuiTheme theme, ColorMode color)
    {
        var app = new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { }, theme: theme);
        app.WithHistory(
        [
            new UserMessage([new TextContent("question")]),
            new AssistantMessage([new TextContent("answer"), new ToolCallContent("c1", "read", default)]) { StopReason = StopReasons.ToolUse },
            new ToolResultMessage("c1", "read", [new TextContent("contents")]),
        ]);
        app.State.AddNotice("status");
        app.State.AddNotice("error: broken");
        return new TestTerminal(app, 60, 12, new TerminalOptions { ColorMode = color });
    }

    private static Style StyleAt(TestTerminal term, string text)
    {
        var at = term.FindText(text);
        return term.Screen[at.X, at.Y].Style;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryKindOfLineHasItsThemeStyle(bool light)
    {
        var theme = TuiTheme.Build(light ? ThemeMode.Light : ThemeMode.Dark);
        using var term = Screen(theme, ColorMode.TrueColor);

        Assert.Equal(theme.User, StyleAt(term, "you>"));
        Assert.Equal(theme.Assistant, StyleAt(term, "answer"));
        Assert.Equal(theme.Added, StyleAt(term, "✓ read"));
        Assert.Equal(theme.ToolCall, StyleAt(term, "read"));
        Assert.Equal(theme.ToolResult, StyleAt(term, "↳ contents"));
        Assert.Equal(theme.System, StyleAt(term, "· status"));
        Assert.Equal(theme.Error, StyleAt(term, "· error: broken"));
        Assert.Equal(theme.Accent, StyleAt(term, "Enter to send"));
    }

    [Fact]
    public void PalettesTellRolesApartAndLeaveRepliesInTheTerminalsColor()
    {
        var dark = TuiTheme.Build(ThemeMode.Dark);
        var light = TuiTheme.Build(ThemeMode.Light);

        Assert.All([dark, light], t =>
        {
            Assert.Equal(7, Styles(t).Distinct().Count());
            Assert.Equal(Style.Default, t.Assistant); // readable on any background
            Assert.All(Styles(t), s => Assert.True(s.Bg.IsDefault));
        });
        Assert.NotEqual(dark, light);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutColorTheTerminalGetsNoColorCodesAndTheSameText(bool color)
    {
        // ColorMode.None is what Tuinet picks when NO_COLOR is set.
        using var term = Screen(TuiTheme.Build(ThemeMode.Dark), color ? ColorMode.Basic16 : ColorMode.None);

        var codes = Regex.Matches(term.Tty.WrittenText, @"\x1b\[([0-9;]*)m")
            .SelectMany(m => m.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries)).Select(int.Parse);
        Assert.Equal(color, codes.Any(c => c is >= 30 and <= 38 or >= 40 and <= 48 or >= 90 and <= 107));
        foreach (var prefix in new[] { "you> question", "✓ read", "↳ contents", "· status", "· error: broken" })
        {
            Assert.Contains(prefix, term.Text); // the role shows without color
        }
    }
}
