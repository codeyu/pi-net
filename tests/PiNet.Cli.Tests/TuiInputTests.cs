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
            _prompts.Add(prompt!.Text);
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

    // The rows of the input box: from "> " to the end of the screen.
    private string[] Box => [.. _term.Text.Split('\n').SkipWhile(r => !r.StartsWith('>')).Select(r => r.TrimEnd()[Math.Min(2, r.TrimEnd().Length)..])];

    private void Key(KeyCode code, int times = 1, Modifiers modifiers = Modifiers.None)
    {
        for (var i = 0; i < times; i++)
        {
            _term.Key(code, modifiers);
        }
    }

    // Send ends the run at once, so that the next Enter starts another.
    private void Send(string text)
    {
        _term.Press(text + "\n");
        _term.Post(new RunDoneMessage(_app.State.RunId, null));
    }

    // Raw bytes, so that this depends on the options the TUI really runs with.
    private void Paste(string text) => _term.Input("\x1b[200~" + text + "\x1b[201~");

    // --- several lines (#401, #411) ------------------------------------------

    [Theory]
    [InlineData("\x1b\r")] // Alt+Enter
    [InlineData("\x1b[13;2u")] // Shift+Enter in a terminal that tells it from Enter
    [InlineData("\\\r")] // a backslash, then Enter: everywhere
    public void ANewLineGrowsTheBox(string key)
    {
        _term.Press("第一行");
        _term.Input(key);
        _term.Press("第二行");

        Assert.Equal(["第一行", "第二行"], Box);
        Assert.Empty(_prompts);
        _term.Press("\n");
        Assert.Equal(["第一行\n第二行"], _prompts);
        Assert.Equal([""], Box);
    }

    [Theory]
    [InlineData(@"看一下 C:\src\")]
    [InlineData(@"dir a\b\")]
    public void APathThatEndsInABackslashIsSent(string text)
    {
        _term.Press(text + "\n");
        Assert.Equal([text], _prompts);
    }

    [Fact]
    public void TheTerminalIsAskedForTheFirstKeyboardLevelOnly()
    {
        // pigo #408 asked for more and input methods stopped working (#411).
        Assert.Contains("\x1b[>1u", _term.Tty.WrittenText);
    }

    [Fact]
    public void ALongLineWrapsAndTheBoxLeavesRoomForTheTranscript()
    {
        _term.Resize(40, 12);
        _term.Press(string.Concat(Enumerable.Repeat("很长的输入", 40)) + "末尾");

        Assert.Equal(4, Box.Length); // a third of the screen
        Assert.EndsWith("末尾", Box[^1]);
        _term.Resize(40, 40);
        Assert.Equal(InputBox.MaxRows, Box.Length);
    }

    [Theory]
    [InlineData('a', 'X', "one\nXtwo three")]
    [InlineData('e', 'X', "one\ntwo threeX")]
    [InlineData('u', 'X', "one\nXthree")]
    [InlineData('k', 'X', "one\ntwo X")]
    [InlineData('w', 'X', "one\nXthree")]
    public void ShellKeysWorkOnTheLineOfTheCaret(char key, char typed, string expected)
    {
        Paste("one\ntwo three");
        Key(KeyCode.Left, 5);
        _term.Press(key, Modifiers.Ctrl).Press(typed + "\n");
        Assert.Equal([expected], _prompts);
    }

    [Fact]
    public void CtrlUAndCtrlKJoinLinesAtTheirEnds()
    {
        Paste("one\ntwo");
        _term.Press('u', Modifiers.Ctrl).Press('u', Modifiers.Ctrl).Press('u', Modifiers.Ctrl).Press("x\n");
        Assert.Equal(["x"], _prompts);
    }

    [Fact]
    public void EnterOnAnEmptyBoxSendsNothing()
    {
        // Article 57: until then it sent the last message again.
        Send("hello");
        Send("");
        Assert.Equal(["hello"], _prompts);
    }

    // --- the history (#274, #275) ---------------------------------------------

    [Fact]
    public void UpAndDownWalkThroughEarlierInputsAndBackToTheDraft()
    {
        Send("one");
        Send("two");
        Send("two");
        _term.Press("draft");

        Key(KeyCode.Up);
        Assert.Equal("two", Input);
        Key(KeyCode.Up);
        Assert.Equal("one", Input);
        Key(KeyCode.Up);
        Assert.Equal("one", Input); // the oldest
        Key(KeyCode.Down, 2);
        Assert.Equal("draft", Input);
        Key(KeyCode.Down);
        Assert.Equal("draft", Input);
    }

    [Fact]
    public void AnEditedInputIsNotLostToTheNextArrow()
    {
        Send("one");
        Key(KeyCode.Up);
        _term.Press(" edited");

        Key(KeyCode.Up);
        Assert.Equal("one", Input);
        Key(KeyCode.Down);
        Assert.Equal("one edited", Input);
    }

    [Fact]
    public void ArrowsMoveInsideSeveralLinesFirst()
    {
        Send("earlier");
        Paste("one\ntwo");

        Key(KeyCode.Up);
        _term.Press("X");
        Assert.Equal(["oneX", "two"], Box);
        Key(KeyCode.Up);
        Assert.Equal(["earlier"], Box);
        Key(KeyCode.Down);
        Assert.Equal(["oneX", "two"], Box);
    }

    [Fact]
    public void ArrowsMoveInsideAWrappedLineToo()
    {
        // pigo looks at the lines of the text: here it would show "earlier" at once.
        Send("earlier");
        _term.Press(new string('a', 50));

        Key(KeyCode.Up);
        Assert.Equal(2, Box.Length);
        Key(KeyCode.Up);
        Assert.Equal(["earlier"], Box);
    }

    [Fact]
    public void AResumedConversationHasItsInputs()
    {
        var app = new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { })
            .WithHistory([new UserMessage([new TextContent("from before")])]);
        using var term = new TestTerminal(app, 40, 8, Interactive.TerminalOptions);

        term.Key(KeyCode.Up, Modifiers.None);

        Assert.Contains("> from before", term.Text.Split('\n')[^1]);
    }

    // --- pastes (f8fb0a9) -----------------------------------------------------

    [Theory]
    [InlineData("第一行\r\n第二行")]
    [InlineData("第一行\n第二行")]
    [InlineData("第一行\r第二行")] // what many terminals send for a pasted line break
    public void AShortPasteKeepsItsLines(string pasted)
    {
        Paste(pasted);
        Assert.Equal(["第一行", "第二行"], Box);
        Assert.Empty(_prompts); // a pasted line break does not send
    }

    private static string Lines(int count) => string.Join('\n', Enumerable.Range(1, count).Select(i => $"line {i}"));

    [Fact]
    public void ALongPasteIsFoldedAndSentInFull()
    {
        _term.Press("看: ");
        Paste(Lines(30));
        _term.Press(" 谢谢");
        Assert.Equal("看: [Pasted text #1 +30 lines] 谢谢", Input);

        _term.Press("\n");
        Assert.Equal([$"看: {Lines(30)} 谢谢"], _prompts);
    }

    [Fact]
    public void AFoldedPasteFromTheHistoryIsStillSentInFull()
    {
        // In pigo the second one is sent as "[Pasted text #1 +30 lines]".
        Paste(Lines(30));
        Send("");
        Key(KeyCode.Up);
        Assert.Equal("[Pasted text #1 +30 lines]", Input);
        Send("");

        Assert.Equal([Lines(30), Lines(30)], _prompts);
    }

    [Fact]
    public void APasteWithTabsKeepsThem()
    {
        Paste("all:\n\tmake x");
        Send("");
        Assert.Equal(["all:\n\tmake x"], _prompts);
    }

    [Fact]
    public void AFoldedPasteIsDeletedWhole()
    {
        _term.Press("a");
        Paste(Lines(30));
        Key(KeyCode.Backspace);
        Assert.Equal("a", Input);

        Paste(Lines(30));
        Key(KeyCode.Home);
        Key(KeyCode.Right);
        Key(KeyCode.Delete);
        Assert.Equal("a", Input);
    }

    [Fact]
    public void WhatLooksLikeAPlaceholderButIsNoneIsSentAsItIs()
    {
        Send("[Pasted text #7 +3 lines]");
        Assert.Equal(["[Pasted text #7 +3 lines]"], _prompts);
    }
}
