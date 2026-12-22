// Tests for the input line (#90; Go: internal/tui/model_test.go). The first
// five are ported from pigo, which fixed its byte-wise input here; pi-net has
// used Tuinet's TextInput since article 25. Keys go in as a terminal sends them
// and what is typed is read back from the screen.

using System.Text;
using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class TuiInputTests : IDisposable
{
    private readonly List<string> _prompts = [];
    private readonly TuiApp _app;
    private readonly TestTerminal _term;

    public TuiInputTests()
    {
        _app = new TuiApp((prompt, _) =>
        {
            _prompts.Add(prompt!);
            var stream = new EventStream<AgentEvent, IReadOnlyList<Message>>(0);
            stream.SetResult([]);
            stream.Close();
            return new StartedRun(stream, new CancellationTokenSource(), () => { });
        }, _ => { });
        _term = new TestTerminal(_app, 40, 8, Interactive.TerminalOptions);
    }

    public void Dispose() => _term.Dispose();

    // Input is the text of the input line as the screen shows it.
    private string Input => _term.Text.Split('\n')[7].TrimEnd('\r', ' ')[1..].TrimStart();

    // --- ported from pigo ---------------------------------------------------

    [Theory]
    [InlineData("你好世界")]
    [InlineData("abc中文🌍")]
    public void TypedTextShowsVerbatim(string text)
    {
        _term.Press(text);
        Assert.Equal(text, Input);
    }

    [Fact]
    public void BackspaceDeletesWholeCharacters()
    {
        _term.Press("你好世界").Key(KeyCode.Backspace, Modifiers.None);
        Assert.Equal("你好世", Input);
        _term.Key(KeyCode.Backspace, Modifiers.None);
        Assert.Equal("你好", Input);
    }

    [Fact]
    public void EnterSendsTheExactTextAndClearsTheLine()
    {
        _term.Press("你好，帮我读 README\n");

        Assert.Equal(["你好，帮我读 README"], _prompts);
        Assert.Equal("", Input);
        Assert.Contains("you> 你好，帮我读 README", _term.Text);
    }

    [Fact]
    public void TypingDisarmsCtrlC()
    {
        _term.Press('c', Modifiers.Ctrl);
        Assert.True(_app.State.CtrlCArmed);
        _term.Press("中");
        Assert.False(_app.State.CtrlCArmed);
    }

    // --- pi-net additions -----------------------------------------------------

    [Theory]
    [InlineData("👨‍👩‍👧")]  // three emoji and two joiners
    [InlineData("e\u0301")] // a letter and a combining accent
    [InlineData("🇨🇳")]      // two regional indicators
    [InlineData("𠮷")]      // one code point, two UTF-16 units
    public void OneBackspaceDeletesWhatLooksLikeOneCharacter(string character)
    {
        // pigo's text input deletes one code point, which leaves half of these.
        _term.Press("a" + character).Key(KeyCode.Backspace, Modifiers.None).Press("b\n");
        Assert.Equal(["ab"], _prompts);
    }

    [Fact]
    public void TextCanBeEditedInTheMiddle()
    {
        _term.Press("读文件").Key(KeyCode.Left, Modifiers.None).Key(KeyCode.Left, Modifiers.None).Press("取")
            .Key(KeyCode.Home, Modifiers.None).Press("请").Key(KeyCode.End, Modifiers.None).Press("。\n");
        Assert.Equal(["请读取文件。"], _prompts);
    }

    [Fact]
    public void TheTerminalCursorFollowsWideCharacters()
    {
        // An input method opens its candidate window at the terminal's cursor.
        _term.Press("你好");
        Assert.Equal((6, 7), (_term.Screen.CursorX, _term.Screen.CursorY)); // "> " and two characters of two columns
        _term.Key(KeyCode.Left, Modifiers.None);
        Assert.Equal((4, 7), (_term.Screen.CursorX, _term.Screen.CursorY));
    }

    [Fact]
    public void Utf8SplitAcrossReadsIsPutTogether()
    {
        foreach (var b in Encoding.UTF8.GetBytes("中文🌍"))
        {
            _term.Tty.Enqueue([b]); // one read each
        }
        _term.Input([]);
        Assert.Equal("中文🌍", Input);
    }

    [Fact]
    public void ALongLineScrollsToKeepTheCaretVisible()
    {
        _term.Press(string.Concat(Enumerable.Repeat("很长的输入", 10)) + "末尾");

        Assert.EndsWith("末尾", Input);
        _term.Key(KeyCode.Home, Modifiers.None);
        Assert.StartsWith("很长的输入", Input);
    }

    [Theory]
    [InlineData("第一行\r\n第二行")]
    [InlineData("第一行\n第二行")]
    [InlineData("第一行\r第二行")] // what many terminals send for a pasted line break
    [InlineData("第一行\t第二行")]
    public void PastedLineBreaksAndTabsBecomeSpaces(string pasted)
    {
        // Raw bytes, so that this depends on the options the TUI really runs with.
        _term.Input("\x1b[200~" + pasted + "\x1b[201~");
        Assert.Equal("第一行 第二行", Input);
        Assert.Empty(_prompts); // a pasted line break does not send
    }
}
