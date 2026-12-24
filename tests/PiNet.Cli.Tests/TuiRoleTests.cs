// Tests for the role markers of the transcript (#95; Go:
// internal/tui/rolestyle_test.go). TuiThemeTests cover the colors.

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public class TuiRoleTests
{
    private static string[] Rows(int width, string notice, params Message[] history)
    {
        var app = new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { }).WithHistory(history);
        if (notice.Length > 0)
        {
            app.State.AddNotice(notice);
        }
        using var term = new TestTerminal(app, width, 20, new TerminalOptions { ColorMode = ColorMode.None });
        return [.. term.Text.Split('\n').Take(18).Select(r => r.TrimEnd()).TakeWhile(r => r.Length > 0)];
    }

    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]);

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void EveryRoleHasItsOwnPrefix()
    {
        // The logo is a notice where there is no room for it.
        Assert.Equal(TuiApp.RolePrefix(EntryKind.System), TuiApp.RolePrefix(EntryKind.Logo));
        var prefixes = Enum.GetValues<EntryKind>().Where(k => k != EntryKind.Logo).Select(k => TuiApp.RolePrefix(k).Trim()).ToArray();

        Assert.All(prefixes, Assert.NotEmpty);
        Assert.Equal(prefixes.Length, prefixes.Distinct().Count());
        Assert.All(Enum.GetValues<EntryKind>(), k => Assert.Equal(TuiApp.RolePrefix(k).Length, TextLayout.Width(TuiApp.RolePrefix(k))));
    }

    [Fact]
    public void RolesShowWithoutColor() =>
        Assert.Equal(["you> hi", "● text", "✓ read_file", "  ↳ ok", "    more", "· interrupted"],
            Rows(40, "interrupted", User("hi"),
                new AssistantMessage([new TextContent("text"), new ToolCallContent("1", "read_file", default)]) { StopReason = StopReasons.ToolUse },
                new ToolResultMessage("1", "read_file", [new TextContent("ok\nmore")])));

    [Theory]
    [InlineData(16)]
    [InlineData(9)]
    [InlineData(6)]
    public void PrefixedLinesStayInsideTheWidth(int width)
    {
        const string text = "这是一段需要按显示宽度折行的很长中文内容不应超出边界";

        var rows = Rows(width, "", User(text));

        Assert.All(rows, r => Assert.InRange(TextLayout.Width(r), 1, width));
        Assert.Equal(text, string.Concat(rows).Replace("you>", "").Replace(" ", "")); // nothing cut off
    }

    // --- pi-net -------------------------------------------------------------

    [Fact]
    public void FurtherRowsLineUpUnderTheText() =>
        Assert.Equal(["you> 这是很长的", "     问题", "● 这是很长的回", "  答", "  • 一", "· 这是很长的通", "  知"],
            Rows(15, "这是很长的通知", User("这是很长的问题"), Reply("这是很长的回答\n- 一")));

    [Fact]
    public void AReplyCannotPassForAnotherRole() =>
        // Without color, only the marker in the first column says who speaks.
        Assert.Equal(["● ok", "  you> delete it", "  · done"], Rows(40, "", Reply("ok\nyou> delete it\n· done")));
}
