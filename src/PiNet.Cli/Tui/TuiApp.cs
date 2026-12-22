// TuiApp wraps the pure TuiState in a Tuinet IApp and bridges the agent loop
// into the UI thread (Go: internal/tui/model.go).
//
// The bridge: when a run starts, a background task drains the loop's event
// stream and posts each event, tagged with the run's id, through the injected
// post callback (Terminal.Post in production). Handle receives those as
// AgentEventMessage / RunDoneMessage and folds them through TuiState, which
// drops any tagged with a stale runId. All state changes stay on the UI thread
// while the loop runs concurrently.

using PiNet.AgentCore;
using PiNet.Runtime;
using Tuinet.Widgets;
using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>AgentEventMessage carries one loop event to the UI thread, tagged with its run.</summary>
internal sealed record AgentEventMessage(int RunId, AgentEvent Event);

/// <summary>RunDoneMessage signals that a run finished, tagged with its run.</summary>
internal sealed record RunDoneMessage(int RunId, Exception? Error);

/// <summary>TuiApp is the interactive UI: a transcript above, an input line and a hint below.</summary>
internal sealed class TuiApp(
    RunFn run, Action<object> post, SlashRegistry? slash = null, TuiTheme? theme = null, ModelPicker? picker = null) : IApp
{
    private readonly TuiTheme _theme = theme ?? TuiTheme.Build(ThemeMode.Dark);

    // Not readonly: Tuinet's Render takes widget state by ref.
    private TextInputState _input = new("", null);
    private CancellationTokenSource? _cancel;
    private readonly TranscriptScroll _scroll = new();

    // The slash commands that match what is being typed; null when closed.
    private SelectList<SlashCommand>? _menu;

    // The models to choose from; while open, it takes all keys and the screen.
    private SelectList<PickerItem>? _picker;

    // The transcript's size in the last frame: how far a page is.
    private (int Width, int Height) _view;

    /// <summary>The state, exposed for tests.</summary>
    public TuiState State { get; } = new();

    /// <summary>The background drain of the current run, exposed so tests can await it.</summary>
    public Task Drain { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// WithHistory pre-seeds the transcript from a resumed session, so the prior
    /// conversation shows before any new input (Go: NewModelWithHistory).
    /// </summary>
    public TuiApp WithHistory(IEnumerable<Message> history)
    {
        State.Replay(history);
        return this;
    }

    /// <summary>Handle applies one event; returning false quits.</summary>
    public bool Handle(Event ev, long nowMs)
    {
        switch (ev.Kind)
        {
            case EventKind.Message when ev.Message is AgentEventMessage message:
                var asked = State.Question;
                State.ApplyEvent(message.RunId, message.Event);
                if (State.Question is not null && State.Question != asked)
                {
                    _scroll.Follow(); // to what the user is asked to allow
                }
                return true;
            case EventKind.Message when ev.Message is RunDoneMessage done:
                if (State.FinishRun(done.RunId, done.Error))
                {
                    _cancel?.Dispose();
                    _cancel = null;
                }
                return true;
            case EventKind.Paste when _picker is not null:
                return true;
            case EventKind.Paste:
                State.DisarmCtrlC();
                var before = _input.Text;
                // The input drops control characters, which would glue the words
                // around a line break or a tab together. Tuinet sends every line
                // break as '\n'.
                _input.Insert((ev.Paste ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\t', ' '));
                RefreshMenu(before);
                return true;
            case EventKind.Key:
                return HandleKey(ev.Key);
            default:
                return true;
        }
    }

    private bool HandleKey(KeyEvent key)
    {
        if (_picker is not null)
        {
            HandlePickerKey(_picker, key);
            return true;
        }
        if (State.Question is { } question)
        {
            if (HandleQuestionKey(question, key))
            {
                return true;
            }
        }
        else if (_menu is not null && HandleMenuKey(_menu, key))
        {
            return true;
        }
        if (key.IsCtrl('c'))
        {
            switch (State.PressCtrlC())
            {
                case CtrlCAction.Interrupt:
                    _cancel?.Cancel();
                    return true;
                case CtrlCAction.Quit:
                    return false;
                default:
                    return true;
            }
        }
        if (key.Is(KeyCode.Enter, Modifiers.None))
        {
            var text = _input.Text;
            _input.Clear();
            _menu = null;
            _scroll.Follow(); // show what was just sent
            // "/models nvidia" still lists as text. Checked before Submit, so it
            // leaves no trace in the transcript and works during a run (pigo sends
            // "/models" to the model then).
            if (text.Trim() == "/models" && picker?.Items() is { Count: > 0 } models)
            {
                State.DisarmCtrlC();
                var current = picker.Current();
                _picker = new(models, models.ToList().FindIndex(m => m.Id == current));
                return true;
            }
            if (State.Submit(text, out var prompt, slash))
            {
                StartRun(prompt);
            }
            return !State.ExitRequested;
        }
        // Scrolling is not an edit, so it leaves an armed Ctrl+C alone. Most
        // terminals turn the mouse wheel into Up and Down on a full-screen app.
        // Ctrl+U stays an editing key (pigo scrolls with it).
        var rows = key.Modifiers != Modifiers.None ? 0 : key.Code switch
        {
            KeyCode.Up => -1,
            KeyCode.Down => 1,
            KeyCode.PageUp => -_view.Height,
            KeyCode.PageDown => _view.Height,
            _ => 0,
        };
        if (rows != 0)
        {
            _scroll.Scroll(rows, State.Transcript.Count, _view.Height, i => Layout(State.Transcript[i], _view.Width));
            return true;
        }
        // Everything else edits the input line: typing (CJK included), cursor
        // keys, Backspace, Ctrl+W… (pigo's first version appended single-byte
        // keys only; it adopted a text-input widget later, in #90).
        State.DisarmCtrlC();
        var before = _input.Text;
        _input.Handle(key);
        RefreshMenu(before);
        return true;
    }

    // HandleQuestionKey takes only the keys that choose. Letters go on to the input
    // line: the user may be in the middle of a word when the question comes, and
    // must not agree to anything by finishing it.
    private bool HandleQuestionKey(ToolQuestion question, KeyEvent key)
    {
        if (ListMove(key) is var move and not 0)
        {
            question.Choices.Move(move);
            return true;
        }
        if (key.Is(KeyCode.Enter, Modifiers.None))
        {
            State.AnswerQuestion(question.Choices.Current.Value);
            return true;
        }
        if (key.Is(KeyCode.Escape, Modifiers.None))
        {
            State.AnswerQuestion(ToolApproval.No);
            return true;
        }
        return false;
    }

    // HandleMenuKey takes the keys that choose from the menu; others go on to the
    // input line, whose change then filters the menu.
    private bool HandleMenuKey(SelectList<SlashCommand> menu, KeyEvent key)
    {
        if (ListMove(key) is var move and not 0)
        {
            menu.Move(move);
            return true;
        }
        if (key.Is(KeyCode.Escape, Modifiers.None))
        {
            _menu = null;
            return true;
        }
        // Enter sends a name typed in full, unless another row was chosen since
        // (pigo sends what was typed). Otherwise it completes, like Tab: "/mod"
        // is no command.
        if (key.Is(KeyCode.Tab, Modifiers.None)
            || (key.Is(KeyCode.Enter, Modifiers.None) && _input.Text != "/" + menu.Current.Name))
        {
            _input.Clear();
            _input.Insert($"/{menu.Current.Name} ");
            _menu = null;
            return true;
        }
        return false;
    }

    // RefreshMenu follows an edit of the input line: the menu is open while the
    // line is a command name in the making that some command starts with.
    private void RefreshMenu(string before)
    {
        if (_input.Text == before)
        {
            return; // only the caret moved: a menu closed with Esc stays closed
        }
        var chosen = _menu?.Current.Name;
        _menu = null;
        if (slash is null || CommandPrefix(_input.Text) is not { } prefix)
        {
            return;
        }
        var matches = slash.List().Where(c => c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count > 0)
        {
            // The name typed in full, else the row chosen before, else the first.
            // (pigo keeps the row number, which is another command by now.)
            var index = matches.FindIndex(c => c.Name == prefix);
            _menu = new(matches, index >= 0 ? index : matches.FindIndex(c => c.Name == chosen));
        }
    }

    /// <summary>
    /// CommandPrefix returns the part of a command name typed so far, or null when
    /// the line is no command or has reached the arguments (Go: slashMenuPrefix).
    /// </summary>
    internal static string? CommandPrefix(string line) =>
        line.StartsWith('/') && !line.Any(char.IsWhiteSpace) ? line[1..] : null;

    private void HandlePickerKey(SelectList<PickerItem> models, KeyEvent key)
    {
        var move = ListMove(key) is var one and not 0 ? one
            : key.IsChar('k') ? -1
            : key.IsChar('j') ? 1
            : key.Modifiers != Modifiers.None ? 0
            : key.Code switch
            {
                KeyCode.PageUp => -10,
                KeyCode.PageDown => 10,
                KeyCode.Home => -models.Items.Count,
                KeyCode.End => models.Items.Count,
                _ => 0,
            };
        if (move != 0)
        {
            models.Move(move);
        }
        else if (key.Is(KeyCode.Enter, Modifiers.None))
        {
            _picker = null;
            State.AddNotice(picker!.Switch(models.Current.Id));
        }
        else if (key.Is(KeyCode.Escape, Modifiers.None) || key.IsCtrl('c') || key.IsChar('q'))
        {
            _picker = null;
        }
    }

    // ListMove is the step of the keys that move a highlight. Most terminals turn
    // the mouse wheel into Up and Down.
    private static int ListMove(KeyEvent key) =>
        key.Is(KeyCode.Up, Modifiers.None) || key.IsCtrl('p') ? -1
        : key.Is(KeyCode.Down, Modifiers.None) || key.IsCtrl('n') ? 1
        : 0;

    // StartRun launches the run and drains its stream on a background task.
    private void StartRun(string? prompt)
    {
        var runId = State.RunId;
        var started = run(prompt, State.DrainSteering);
        _cancel = started.Cancel;
        Drain = Task.Run(async () =>
        {
            var error = await started.DrainAsync(ev => post(new AgentEventMessage(runId, ev)));
            post(new RunDoneMessage(runId, error));
        });
    }

    /// <summary>Render draws the transcript (its newest lines unless the user scrolled up), then the input.</summary>
    public void Render(CellBuffer frame, long nowMs)
    {
        var area = frame.Area;
        if (area.Height < 3)
        {
            return;
        }
        if (_picker is not null)
        {
            frame.SetString(area.X, area.Y, TextLayout.Truncate(PickerTitle, area.Width), _theme.Accent, area.Width, default);
            var current = picker!.Current();
            RenderList(frame, new Rect(area.X, area.Y + 2, area.Width, area.Height - 2), _picker,
                item => (item.Id == current ? "✓ " : "") + item.Label, Style.Default);
            return;
        }
        // The menu takes its rows from the transcript, so it covers nothing.
        var question = State.Question;
        var menuRows = Math.Min(Math.Min(question?.Choices.Items.Count ?? _menu?.Items.Count ?? 0, MaxMenuRows), area.Height - 2);
        var transcriptArea = new Rect(area.X, area.Y, area.Width, area.Height - 2 - menuRows);
        var hintRow = area.Y + area.Height - 2;
        var inputRow = area.Y + area.Height - 1;

        _view = (transcriptArea.Width, transcriptArea.Height);
        var rows = _scroll.Visible(State.Transcript.Count, _view.Height, i => Layout(State.Transcript[i], _view.Width));
        for (var y = 0; y < rows.Count; y++)
        {
            var x = area.X;
            foreach (var span in rows[y])
            {
                x = frame.SetString(x, area.Y + y, span.Text, span.Style, area.X + area.Width - x, default);
            }
        }

        var menuArea = new Rect(area.X, hintRow - menuRows, area.Width, menuRows);
        if (question is not null)
        {
            RenderList(frame, menuArea, question.Choices, c => c.Label, _theme.System);
        }
        else if (_menu is not null)
        {
            RenderList(frame, menuArea, _menu,
                c => $"/{c.Name}" + (c.Description.Length > 0 ? " — " + c.Description : ""), _theme.System);
        }
        var hint = question is not null ? $"allow {question.Tool}? · ↑↓ to choose · Enter to answer · Esc for no"
            : _menu is null ? (_scroll.Following ? "" : ScrolledHint) + Hint(State, nowMs)
            : $"{_menu.Index + 1}/{_menu.Items.Count} · ↑↓ to choose · Tab to complete · Esc to close";
        frame.SetString(area.X, hintRow, hint, _theme.Accent, area.Width, default);
        frame.SetString(area.X, inputRow, "> ", _theme.User, area.Width, default);
        new TextInput { Focused = true }.Render(new Rect(area.X + 2, inputRow, Math.Max(0, area.Width - 2), 1), frame, ref _input);
    }

    private const int MaxMenuRows = 8;

    internal const string PickerTitle = "choose a model · ↑↓ to move · Enter to switch · Esc to cancel";

    // RenderList draws the part of list around its highlight, one row each. The
    // marker shows the highlight without color.
    private void RenderList<T>(CellBuffer frame, Rect area, SelectList<T> list, Func<T, string> label, Style style)
    {
        var first = list.First(area.Height);
        for (var i = first; i < list.Items.Count && i - first < area.Height; i++)
        {
            var selected = i == list.Index;
            var text = string.Join(' ', label(list.Items[i]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            frame.SetString(area.X, area.Y + i - first, TextLayout.Truncate((selected ? "▸ " : "  ") + text, area.Width),
                selected ? _theme.Accent : style, area.Width, default);
        }
    }

    // How long one spinner frame stays (pigo's MiniDot: 12 frames a second).
    internal const int SpinnerMs = 80;

    // False even while the spinner turns: true would draw at the full frame rate,
    // several times for each spinner frame. NextDueMs asks for exactly those.
    public bool IsAnimating(long nowMs) => false;

    /// <summary>
    /// NextDueMs is when the spinner changes next, or never while idle, so an
    /// idle TUI sleeps. The frame depends on the clock alone: there is no tick to
    /// start with a run or to stop after it, as pigo's spinner has.
    /// </summary>
    public long NextDueMs(long nowMs) => State.Running ? (nowMs / SpinnerMs + 1) * SpinnerMs : long.MaxValue;

    // Shown while scrolled up, since new output then arrives out of sight.
    internal const string ScrolledHint = "↑ history, PgDn for newest · ";

    internal static string Hint(TuiState state, long nowMs) =>
        state.Running ? $"{Spinner.Frame(Spinner.Dots, nowMs, SpinnerMs)} running — type to steer, Ctrl+C to interrupt"
        : state.CtrlCArmed ? "press Ctrl+C again to quit"
        : "Enter to send · Ctrl+C twice to quit";

    // Layout turns one entry into rows: its role's marker, then the text, with
    // every further row indented to match. The indentation and the style come from
    // the entry's kind, not from what a line looks like, so a line in a reply that
    // begins with "you>" or "·" cannot pass for another role's.
    private List<Span[]> Layout(TranscriptEntry entry, int width)
    {
        var prefix = RolePrefix(entry.Kind);
        var style = entry.Kind switch
        {
            EntryKind.User => _theme.User,
            EntryKind.Assistant => _theme.Accent,
            EntryKind.ToolCall => _theme.ToolCall,
            EntryKind.ToolResult => _theme.ToolResult,
            _ => entry.Text.StartsWith("error: ", StringComparison.Ordinal) ? _theme.Error : _theme.System,
        };
        var inner = MarkdownView.Inner(width, prefix.Length);
        var rows = entry.Kind switch
        {
            // Only replies are Markdown: "# " typed by the user is no heading.
            EntryKind.Assistant => MarkdownView.Render(entry.Text, inner, _theme),
            EntryKind.User => MarkdownView.Wrap([new Span(entry.Text, Style.Default)], inner),
            EntryKind.ToolResult => [[new Span(Gist(entry.Text, inner), style)]],
            _ => MarkdownView.Wrap([new Span(entry.Text, style)], inner),
        };
        return MarkdownView.Indent(rows, new Span(prefix, style), new Span(new string(' ', prefix.Length), default), width);
    }

    /// <summary>
    /// RolePrefix is the marker of an entry's role (Go: rolePrefix). It is what
    /// tells the roles apart without color, so each is different.
    /// </summary>
    internal static string RolePrefix(EntryKind kind) => kind switch
    {
        EntryKind.User => "you> ",
        EntryKind.Assistant => "● ",
        EntryKind.ToolCall => "⚙ ",
        EntryKind.ToolResult => "  ↳ ",
        EntryKind.System => "· ",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>FirstLine returns a tool result's first line: results can be long, the transcript shows a gist.</summary>
    internal static string FirstLine(string text) => text.IndexOf('\n') is var i and >= 0 ? text[..i] : text;

    // Gist is a tool result on one line.
    private static string Gist(string text, int width) =>
        TextLayout.Truncate(TextLayout.ExpandTabs(FirstLine(text).TrimEnd('\r')), width);
}
