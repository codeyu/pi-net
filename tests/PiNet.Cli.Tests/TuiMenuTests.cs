// Tests for the slash-command menu and the model picker (Go:
// internal/tui/menu_test.go and picker_test.go). Keys go in and the screen is
// read back. Other test classes register global built-ins, so nothing here
// depends on how many commands there are in all.

using PiNet.Cli.Tui;
using Tuinet;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class TuiMenuTests : IDisposable
{
    private readonly List<string> _prompts = [];
    private readonly List<string> _switched = [];
    private readonly SlashRegistry _slash = new();
    private readonly List<PickerItem> _models = [new("a/one", "one"), new("b/two", "two"), new("c/three", "three")];
    private EventStream<AgentEvent, IReadOnlyList<Message>>? _stream;
    private readonly TuiApp _app;
    private TestTerminal _term;

    public TuiMenuTests()
    {
        foreach (var name in new[] { "review", "refactor", "summarize" })
        {
            _slash.AddUser(new SlashCommand(name, name + " code", SlashCommandSource.User, args => $"{name}! {args}"));
        }
        _app = new TuiApp((prompt, _) =>
        {
            _prompts.Add(prompt!.Text);
            return new StartedRun(_stream = new(0), new CancellationTokenSource(), () => { });
        }, _ => { }, _slash, pickers: new Dictionary<string, Picker> { ["/models"] = new("choose a model", () => [.. _models], () => "b/two", id =>
        {
            _switched.Add(id);
            return "switched to " + id;
        }) });
        _term = new TestTerminal(_app, 50, 14, Interactive.TerminalOptions);
    }

    public void Dispose()
    {
        _stream?.SetResult([]);
        _stream?.Close();
        _term.Dispose();
    }

    private string[] Rows => _term.Text.Split('\n').Select(r => r.TrimEnd('\r', ' ')).ToArray();

    private string Input => Rows[^1][1..].TrimStart(' ');

    // The rows of the menu or picker: each begins with the marker or its space.
    private string[] Listed => Rows.Where(r => r.StartsWith("▸ ") || r.StartsWith("  ")).Select(r => r.Trim()).ToArray();

    private void Key(KeyCode code) => _term.Key(code, Modifiers.None);

    [Fact]
    public void TheArgumentsOfACommandAreShown()
    {
        _slash.AddUser(new SlashCommand("review", "check", SlashCommandSource.Project, _ => "") { ArgumentHint = "<file>" });

        _term.Press("/rev");
        Assert.Equal(["▸ /review <file> (project) — check"], Listed);
        Key(KeyCode.Tab);
        Assert.Contains("/review <file>", Rows); // the menu is closed now
        _term.Press("a");
        Assert.DoesNotContain("/review <file>", Rows);
    }

    [Fact]
    public void ACommandWithoutArgumentsShowsTheUsualHint()
    {
        _term.Press("/review ");
        Assert.Contains("Enter to send", _term.Text);
    }

    // --- the menu, ported from pigo -------------------------------------------

    [Fact]
    public void SlashOpensTheMenu()
    {
        _term.Press("/");
        Assert.Contains("▸ /", _term.Text);
        Assert.Contains("Tab to complete", _term.Text);
    }

    [Fact]
    public void TypingFiltersByPrefix()
    {
        _term.Press("/RE"); // pigo ignores case too
        Assert.Equal(["▸ /refactor — refactor code", "/review — review code"], Listed);
        _term.Key(KeyCode.Backspace, Modifiers.None).Press("EV");
        Assert.Equal(["▸ /review — review code"], Listed);
    }

    [Theory]
    [InlineData("/review ")]
    [InlineData("/zzz")]
    [InlineData("hi")]
    [InlineData("see /re")]
    public void OtherInputHasNoMenu(string text)
    {
        _term.Press(text);
        Assert.Empty(Listed);
        Assert.Contains("Enter to send", _term.Text);
    }

    [Fact]
    public void ArrowsMoveTheHighlightAndStopAtBothEnds()
    {
        _term.Press("/re");
        Key(KeyCode.Down);
        Key(KeyCode.Down);
        Assert.Equal(["/refactor — refactor code", "▸ /review — review code"], Listed);
        _term.Press('p', Modifiers.Ctrl);
        Key(KeyCode.Up);
        Assert.StartsWith("▸ /refactor", Listed[0]);
    }

    [Theory]
    [InlineData(KeyCode.Tab)]
    [InlineData(KeyCode.Enter)]
    public void TabAndEnterCompleteAPartialName(KeyCode key)
    {
        _term.Press("/ref");
        Key(key);
        Assert.Empty(_prompts);
        Assert.Empty(Listed);
        _term.Press("a.cs\n");
        Assert.Equal(["refactor! a.cs"], _prompts);
    }

    [Fact]
    public void EscClosesTheMenuAndKeepsTheInput()
    {
        _term.Press("/re");
        Key(KeyCode.Escape);
        Key(KeyCode.Left); // not an edit: the menu stays closed (pigo opens it)
        Assert.Empty(Listed);
        Assert.Equal("/re", Input);
        _term.Press("v");
        Assert.Empty(Listed); // "/rve"
    }

    [Fact]
    public void EnterSendsANameTypedInFull()
    {
        _term.Press("/review\n");
        Assert.Equal(["review! "], _prompts);
        Assert.Equal("", Input);
        Assert.Empty(Listed);
    }

    [Theory]
    [InlineData("/mod", "mod")]
    [InlineData("/", "")]
    [InlineData("/model x", null)]
    [InlineData("hi", null)]
    [InlineData("", null)]
    public void CommandPrefix(string line, string? expected) => Assert.Equal(expected, TuiApp.CommandPrefix(line));

    // --- the menu, pi-net additions -------------------------------------------

    [Fact]
    public void AChosenRowBeatsANameTypedInFull()
    {
        _slash.AddUser(new SlashCommand("review-all", "", SlashCommandSource.User, _ => "all"));
        _term.Press("/review");
        Assert.StartsWith("▸ /review —", Listed[0]);
        Key(KeyCode.Down);
        Key(KeyCode.Enter); // pigo sends /review
        Assert.Empty(_prompts);
        Assert.Equal("/review-all", Input);
    }

    [Fact]
    public void FilteringKeepsTheChosenCommandNotTheRowNumber()
    {
        foreach (var name in new[] { "xa1", "xb1", "xb2" })
        {
            _slash.AddUser(new SlashCommand(name, "", SlashCommandSource.User, _ => name));
        }
        _term.Press("/x");
        Key(KeyCode.Down); // xb1, the second row
        _term.Press("b");
        Assert.Equal(["▸ /xb1", "/xb2"], Listed); // pigo: xb2, the second row
    }

    [Fact]
    public void EveryMatchCanBeReached()
    {
        for (var i = 1; i <= 12; i++) // more than the 8 rows shown; pigo drops the rest
        {
            _slash.AddUser(new SlashCommand($"x{i:00}", "", SlashCommandSource.User, _ => ""));
        }
        _term.Press("/x");
        Assert.Equal(8, Listed.Length);
        Assert.Contains("1/12", _term.Text);
        for (var i = 1; i < 12; i++)
        {
            Key(KeyCode.Down);
            Assert.Contains($"▸ /x{i + 1:00}", _term.Text);
        }
        Assert.Equal("/x05", Listed[0]);
    }

    [Fact]
    public void TheMenuTakesRowsFromTheTranscriptAndGivesThemBack()
    {
        for (var i = 0; i < 20; i++)
        {
            _app.State.AddNotice($"line {i}");
        }
        _term.Press("/re");
        Assert.Contains("line 19", Rows[^5]);
        Assert.StartsWith("▸ /refactor", Rows[^4]);
        Key(KeyCode.Escape);
        Assert.Contains("line 19", Rows[^3]);
    }

    [Fact]
    public void ALongDescriptionStaysOnOneRow()
    {
        _slash.AddUser(new SlashCommand("xlong", "第一行\n" + new string('长', 60), SlashCommandSource.User, _ => ""));
        _term.Press("/xl");
        Assert.StartsWith("▸ /xlong — 第一行 长长", Assert.Single(Listed));
        Assert.Equal("/xl", Input);
    }

    [Fact]
    public void APastedCommandOpensTheMenuToo()
    {
        _term.Paste("/ref");
        Assert.StartsWith("▸ /refactor", Assert.Single(Listed));
    }

    [Fact]
    public void AFoldedPasteThatStartsWithASlashIsNoCommand()
    {
        var log = "/review of the log\n" + string.Join('\n', Enumerable.Range(1, 20));
        _term.Paste(log);
        Key(KeyCode.Enter);
        Assert.Equal([log], _prompts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ATinyWindowDoesNotFail(int height)
    {
        _term.Dispose();
        _term = new TestTerminal(_app, 5, height, Interactive.TerminalOptions);
        _term.Press("/re");
        Key(KeyCode.PageUp);
        Key(KeyCode.Down);
        Key(KeyCode.Escape);
        for (var i = 0; i < 3; i++)
        {
            Key(KeyCode.Backspace);
        }
        _term.Press("/models\n");
        Key(KeyCode.Down);
        Key(KeyCode.Enter);
        Assert.Equal(["c/three"], _switched);
    }

    // --- the picker, ported from pigo -----------------------------------------

    [Theory]
    [InlineData("/models\n")]
    [InlineData("  /models  \n")]
    public void ModelsOpensThePicker(string typed)
    {
        _term.Press(typed);
        Assert.StartsWith("choose a model", Rows[0]);
        Assert.Equal(["one", "▸ ✓ two", "three"], Listed); // pigo starts at the first
        Assert.Empty(_app.State.Transcript);
        Assert.False(_app.State.Running);
    }

    [Fact]
    public void EnterSwitchesToTheHighlightedModel()
    {
        _term.Press("/models\n");
        Key(KeyCode.Down);
        Key(KeyCode.Enter);
        Assert.Equal(["c/three"], _switched);
        Assert.Equal(new TranscriptEntry(EntryKind.System, "switched to c/three"), Assert.Single(_app.State.Transcript));
        Assert.Contains("Enter to send", _term.Text);
    }

    [Fact]
    public void EveryPickerKeyMoves()
    {
        _models.AddRange(Enumerable.Range(4, 30).Select(i => new PickerItem($"m{i}", $"m{i}")));
        _term.Press("/models\n");
        void Moves(string to)
        {
            Assert.Contains($"▸ {to}", _term.Text);
        }
        Key(KeyCode.Up); Moves("one");
        Key(KeyCode.Up); Moves("one");
        _term.Press('n', Modifiers.Ctrl);
        _term.Press('n', Modifiers.Ctrl); Moves("three");
        _term.Press('n', Modifiers.Ctrl); Moves("m4");
        Key(KeyCode.PageDown); Moves("m14");
        Key(KeyCode.End); Moves("m33");
        Key(KeyCode.PageUp); Moves("m23");
        Key(KeyCode.Home); Moves("one");
    }

    [Theory]
    [InlineData("esc")]
    [InlineData("ctrl+c")]
    public void ThePickerCanBeLeftWithoutSwitching(string how)
    {
        _term.Press("/models\nxyz"); // finds nothing
        _term.Paste("text");
        if (how == "esc")
        {
            Key(KeyCode.Escape);
        }
        else
        {
            _term.Press('c', Modifiers.Ctrl);
        }
        Assert.Empty(_switched);
        Assert.Equal("", Input);
        Assert.False(_app.State.CtrlCArmed);
        Assert.Contains("Enter to send", _term.Text);
    }

    // --- the picker, pi-net additions -----------------------------------------

    [Fact]
    public void ThePickerOpensDuringARun()
    {
        _term.Press("hello\n/models\n");
        Assert.StartsWith("choose a model", Rows[0]);
        Assert.Empty(_app.State.DrainSteering()); // pigo sends "/models" to the model
        Key(KeyCode.Escape);
        Assert.True(_app.State.Running);
    }

    [Fact]
    public void LettersSearchInThePicker()
    {
        _term.Press("/models\nq");
        Assert.Contains("search: q", _term.Text);
        Assert.Contains("nothing found", _term.Text);
        Key(KeyCode.Enter); // nothing to choose
        Key(KeyCode.Down);
        Assert.StartsWith("choose a model", Rows[0]);

        Key(KeyCode.Backspace);
        _term.Paste("thr");
        Assert.Equal(["▸ three"], Listed);
        Key(KeyCode.Enter);
        Assert.Equal(["c/three"], _switched);
        Assert.Equal("", Input);
    }

    [Fact]
    public void AListThatArrivesShowsInTheOpenPicker()
    {
        _term.Press("/models\n");
        _models.Add(new("d/four", "four"));
        _term.Post(new ModelsMessage());
        _term.Post(new NoticeMessage("found out"));
        _term.Press("four");
        Assert.Equal(["▸ four"], Listed);
        Assert.Equal("found out", Assert.Single(_app.State.Transcript).Text);
    }

    [Fact]
    public void TheRealPickerOffersTheCatalogAndSwitches()
    {
        var active = new ActiveModel("openrouter/free");
        var picker = Interactive.NewModelPicker(active);

        Assert.Equal(Presets.All.Select(p => p.Id), picker.Items().Select(i => i.Id));
        Assert.Contains(picker.Items(), i => i.Id == picker.Current());
        Assert.Equal("model: ollama/llama3.3 (provider: ollama) from your next message", picker.Choose("ollama/llama3.3"));
        Assert.Equal(("ollama/llama3.3", "ollama"), (picker.Current(), active.ProviderName));
    }

    [Fact]
    public void EveryRowOfAListIsVisibleWhenHighlighted()
    {
        for (var count = 1; count <= 12; count++)
        {
            for (var height = 1; height <= 12; height++)
            {
                for (var index = 0; index < count; index++)
                {
                    var first = new SelectList<int>([.. Enumerable.Range(0, count)], index).First(height);
                    Assert.InRange(index, first, first + height - 1);
                    Assert.True(first == 0 || first + height <= count, "blank rows");
                }
            }
        }
    }
}
