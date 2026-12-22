// Tests for Markdown replies (#94; Go: internal/tui/markdown_test.go).

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class MarkdownViewTests
{
    private static readonly TuiTheme Theme = TuiTheme.Build(ThemeMode.Dark);

    private static List<Span[]> Render(string source, int width = 40) => MarkdownView.Render(source, width, Theme);

    private static string Text(Span[] row) => string.Concat(row.Select(s => s.Text));

    private static string[] Rows(string source, int width = 40) => [.. Render(source, width).Select(r => Text(r).TrimEnd())];

    // The style of the span that holds text.
    private static Style StyleOf(string source, string text) => Render(source).SelectMany(r => r).First(s => s.Text.Contains(text)).Style;

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void MarksBecomeStyles()
    {
        const string source = "# Title\n\nsome **bold** text\n\n```go\nfmt.Println(1)\n```";

        Assert.Equal(["Title", "", "some bold text", "", "  fmt.Println(1)"], Rows(source));
        Assert.Equal(Attr.Bold, StyleOf(source, "Title").Attrs);
        Assert.Equal(Attr.Bold, StyleOf(source, "bold").Attrs);
        Assert.Equal(Theme.Code, StyleOf(source, "Println"));
        Assert.Equal(Theme.Assistant, StyleOf(source, "some"));
    }

    [Fact]
    public void ChineseStaysInsideTheWidth()
    {
        var rows = Rows("这是一段很长的中文文本用来测试自动折行是否遵守视口宽度限制不会超出边界", 20);

        Assert.All(rows, row => Assert.InRange(TextLayout.Width(row), 1, 20));
    }

    [Fact]
    public void AnOpenCodeBlockIsAlreadyCode()
    {
        // Also when it holds a ``` of its own; counting them (pigo's fenceBuffer)
        // would add a mark that is not there.
        Assert.Equal(["here is code:", "  fmt.Println(1)"], Rows("here is code:\n```go\nfmt.Println(1)"));
        Assert.Equal(["  ```", "  x"], Rows("````\n```\nx"));
    }

    [Fact]
    public void OnlyRepliesAreMarkdown()
    {
        var app = new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { })
            .WithHistory([new UserMessage([new TextContent("# not a **heading**")]), new AssistantMessage([new TextContent("# heading")])]);
        using var term = new TestTerminal(app, 40, 8, Interactive.TerminalOptions);

        Assert.Equal(["you> # not a **heading**", "● heading"], term.Text.Split('\n').Take(2).Select(r => r.TrimEnd()));
    }

    // --- pi-net -------------------------------------------------------------

    [Theory]
    [InlineData("## Two\n### Three", "## Two|### Three")]                          // the level stays visible
    [InlineData("- a\n- b\n  - c\n    more", "• a|• b|  • c|    more")]
    [InlineData("- a\n\n- b", "• a||• b")]                                          // the author's blank lines
    [InlineData("3. a\n4. b", "3. a|4. b")]
    [InlineData("- [ ] todo\n- [x] done", "• [ ] todo|• [x] done")]
    [InlineData("> a\n> b", "│ a|│ b")]
    [InlineData("第一行\n第二行", "第一行|第二行")]                                 // not joined with a space
    [InlineData("**重点：**内容", "重点：内容")]                                     // not bold by the standard
    [InlineData("snake_case_name * 2", "snake_case_name * 2")]
    [InlineData("a &lt; b \\* c", "a < b * c")]
    [InlineData("<div>\nx <b>y</b>\n</div>", "<div>|x <b>y</b>|</div>")]            // HTML is not dropped
    [InlineData("[docs](http://x.y) <http://z.w>", "docs (http://x.y) http://z.w")] // where a link goes
    [InlineData("[http://x.y](http://x.y)", "http://x.y")]
    [InlineData("![photo](a.png)", "photo (a.png)")]
    [InlineData("Items:\n-", "Items:|-")]                                             // not a heading while streaming
    [InlineData("```c++\nx\n```", "  x")]
    [InlineData("```rm -rf build\n```", "  rm -rf build|")]                          // not a language: shown
    [InlineData("", "")]
    public void BlocksAndInlines(string source, string expected) => Assert.Equal(expected.Split('|'), Rows(source));

    [Fact]
    public void ChineseEmphasisNextToPunctuationIsBold() =>
        Assert.Equal(Attr.Bold, StyleOf("**重点：**内容", "重点").Attrs);

    [Fact]
    public void StylesCombineAndSurviveWrapping()
    {
        var rows = Render("**one *two three* four**", 8);

        Assert.Equal(["one two", "three", "four"], rows.Select(Text));
        Assert.Equal(Attr.Bold | Attr.Italic, rows[1][0].Style.Attrs);
        Assert.Equal(Attr.Bold, rows[2][^1].Style.Attrs);
    }

    [Fact]
    public void AWrappedListItemStaysIndented() =>
        Assert.Equal(["1. 这是很长的", "   一段内容"], Rows("1. 这是很长的一段内容", 13));

    [Fact]
    public void TablesLineUp()
    {
        const string source = "| 文件 | n |\n|---|--:|\n| a.go | 1 |\n| 很长.go | 1200 |";

        Assert.Equal(["文件    │    n", "────────┼─────", "a.go    │    1", "很长.go │ 1200"], Rows(source));
        Assert.Equal(["a.go    │ 说明", "────────┼──────────────", "很长.go │ 入口文件负责", "        │ 解析"],
            Rows("| a.go | 说明 |\n|---|---|\n| 很长.go | 入口文件负责解析 |", 23));
        Assert.StartsWith("| a", Rows("| aaaa | bbbb | cccc |\n|---|---|---|\n| 1 | 2 | 3 |", 12)[0]); // no room: the source
    }

    [Fact]
    public void ATableTheParserLosesARowOfIsShownAsItsSource() =>
        Assert.Equal(["|", "E<b>-|"], Rows("|\nE<b>-|")); // Markdig returns a table without the E

    [Fact]
    public void NestingTooDeepForTheParserIsShownAsText()
    {
        var rows = Rows(new string('>', 5000), 50);

        Assert.Equal(100, rows.Length);
    }

    [Fact]
    public void AnyMixtureFitsTheWidthAndKeepsItsWords()
    {
        string[] marks = ["\n", "\n\n", " ", "  ", "    ", "- ", "1. ", "> ", "# ", "**", "*", "_", "~~", "`", "```", "```\n", "|", "|---|---|\n", "---\n", "[", "](", ")", "!", "<b>", "\\", "&amp;", "\t"];
        var random = new Random(44);
        for (var n = 0; n < 4000; n++)
        {
            // Every word is a different Chinese character, so none can hide a loss.
            var word = '一';
            var source = string.Concat(Enumerable.Range(0, random.Next(1, 40)).Select(_ => random.Next(3) == 0 ? (word++).ToString() : marks[random.Next(marks.Length)]));
            var width = random.Next(12, 60);

            var rows = Render(source, width);

            Assert.All(rows, row => Assert.True(TextLayout.Width(Text(row)) <= width, $"too wide for {width}: {source}"));
            var shown = string.Concat(rows.Select(Text));
            Assert.All(Enumerable.Range('一', word - '一'), c => Assert.True(shown.Contains((char)c), $"lost {(char)c}: {source.Replace("\n", "\\n")}"));
        }
    }
}
