// Tests for width-aware rendering (#91; Go: internal/tui/rendering_test.go).

using System.Globalization;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class TextLayoutTests
{
    private const string Family = "👨‍👩‍👧";

    // --- ported from pigo ---------------------------------------------------

    [Theory]
    [InlineData("abc中文", 7)]
    [InlineData("", 0)]
    [InlineData(Family, 2)] // one cluster (pigo adds up its code points)
    public void WidthCountsColumns(string text, int columns) => Assert.Equal(columns, TextLayout.Width(text));

    [Theory]
    [InlineData(100, "abc中文def")]
    [InlineData(10, "abc中文def")] // exactly fits
    [InlineData(6, "abc中…")]
    [InlineData(5, "abc…")] // 中 would leave no room for the ellipsis; pigo has none
    [InlineData(1, "…")]
    [InlineData(0, "")]
    [InlineData(-3, "")]
    public void TruncateNeverSplitsAWideCharacter(int width, string expected) =>
        Assert.Equal(expected, TextLayout.Truncate("abc中文def", width));

    [Theory]
    [InlineData("abc中文def", 4, "abc|中文|def")]
    [InlineData("ab\ncd", 10, "ab|cd")]
    [InlineData("ab\r\n\ncd", 10, "ab||cd")]
    [InlineData("abc中文def", 0, "abc中文def")] // unknown width: line breaks only
    // --- pi-net: breaking at words and between Chinese characters -----------
    [InlineData("the quick brown", 10, "the quick|brown")]
    [InlineData("the quick     brown", 10, "the quick|brown")] // spaces at the edge are dropped
    [InlineData("abcdefghijkl", 5, "abcde|fghij|kl")]          // a word longer than a line
    [InlineData("读 README 文件", 7, "读|README|文件")]
    [InlineData("你好世界，再见", 8, "你好世|界，再见")]       // a comma does not begin a line
    [InlineData("你好世（界）", 8, "你好世|（界）")]           // an opening bracket does not end one
    [InlineData("    indented words", 12, "    indented|words")]
    [InlineData("中中", 1, "中|中")]                           // wider than the line: still ends
    public void WrapBreaksWhereAReaderWould(string text, int width, string expected) =>
        Assert.Equal(expected.Split('|'), TextLayout.Wrap(text, width));

    [Fact]
    public void WrapKeepsEveryLineInsideTheWidthAndLosesNothing()
    {
        string[] parts = ["a", "word", " ", "  ", "中", "，", "（", "e\u0301", Family, "🇨🇳", "𠮷", "-", "\n", "http://x.y/z"];
        var random = new Random(41);
        for (var n = 0; n < 5000; n++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 40)).Select(_ => parts[random.Next(parts.Length)]));
            var width = random.Next(2, 20);

            var lines = TextLayout.Wrap(text, width);

            Assert.All(lines, line => Assert.True(TextLayout.Width(line) <= width || line.Trim().Length == 0, $"\"{line}\" is wider than {width}"));
            Assert.Equal(Clusters(text), lines.SelectMany(Clusters)); // in order, none split
        }
    }

    private static IEnumerable<string> Clusters(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var cluster = StringInfo.GetNextTextElement(text, i);
            i += cluster.Length;
            if (cluster is not (" " or "\n"))
            {
                yield return cluster;
            }
        }
    }

    // --- on screen ----------------------------------------------------------

    private static TestTerminal Screen(int width, params Message[] history) =>
        new(new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { }).WithHistory(history),
            width, 12, Interactive.TerminalOptions);

    private static string[] Rows(TestTerminal term) => [.. term.Text.Split('\n').Select(r => r.TrimEnd())];

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]);

    [Fact]
    public void AToolResultIsWrappedAndCut()
    {
        using var term = Screen(20, new ToolResultMessage("1", "read", [new TextContent("1:\t" + new string('中', 60) + "\r\nmore")]), Reply("done"));

        Assert.Equal(["  ↳ 1:    中中中中中", "    中中中中中中中中", "    中中中中中中中中", "    中中中中中中中中", "    中中中中中中中中", "    … 4 more rows ·…", "● done"], Rows(term)[..7]);
    }

    [Fact]
    public void IndentedCodeKeepsItsIndentation()
    {
        using var term = Screen(40, Reply("```\nif x {\n\treturn\n}\n```"));

        Assert.Equal(["●   if x {", "        return", "    }"], Rows(term)[..3]);
    }

    [Fact]
    public void ColorsFollowTheEntryNotTheTextOfALine()
    {
        var theme = TuiTheme.Build(ThemeMode.Dark);
        using var term = Screen(20, new UserMessage([new TextContent("question")]), Reply("· point\nyou> quoted"));
        ((TuiApp)term.App).State.AddNotice("error: a message that wraps");
        term.Render();
        Style At(string text) => term.FindText(text) is var at ? term.Screen[at.X, at.Y].Style : default;

        Assert.Equal(theme.User, At("you> question"));
        Assert.Equal(theme.Assistant, At("question"));
        Assert.Equal(theme.Assistant, At("· point"));
        Assert.Equal(theme.Assistant, At("you> quoted"));
        Assert.Equal(theme.Error, At("· error: a message"));
        Assert.Equal(theme.Error, At("that wraps")); // the second line too
    }
}
