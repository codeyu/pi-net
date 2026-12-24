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
using PiNet.AgentTool;
using PiNet.Runtime;
using Tuinet.Widgets;
using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>AgentEventMessage carries one loop event to the UI thread, tagged with its run.</summary>
internal sealed record AgentEventMessage(int RunId, AgentEvent Event);

/// <summary>RunDoneMessage signals that a run finished, tagged with its run.</summary>
internal sealed record RunDoneMessage(int RunId, Exception? Error);

/// <summary>AsideEventMessage carries one event of a question on the side; there is one at a time.</summary>
internal sealed record AsideEventMessage(AgentEvent Event);

/// <summary>AsideDoneMessage says that it is answered, or will not be.</summary>
internal sealed record AsideDoneMessage(Exception? Error);

/// <summary>DueMessage says that a reminder of the agent is due. It comes again until one was taken.</summary>
internal sealed record DueMessage;

/// <summary>GitStateMessage carries the git state, read in the background, to the UI thread.</summary>
internal sealed record GitStateMessage(GitState? State);

/// <summary>NoticeMessage carries what a command found out in the background.</summary>
internal sealed record NoticeMessage(string Text);

/// <summary>ModelsMessage says that a provider's list of models has arrived.</summary>
internal sealed record ModelsMessage;

/// <summary>TuiApp is the interactive UI: a transcript above; a hint, the input line and the status bar below.</summary>
internal sealed class TuiApp(
    RunFn run, Action<object> post, SlashRegistry? slash = null, TuiTheme? theme = null, IReadOnlyDictionary<string, Picker>? pickers = null,
    StatusBar? status = null, Clipboard? clipboard = null, PromptImages? images = null,
    Func<Prompt, StartedRun>? aside = null, Schedule? schedule = null) : IApp, IDisposable
{
    private readonly TuiTheme _theme = theme ?? TuiTheme.Build(ThemeMode.Dark);

    private readonly InputBox _input = new();
    private readonly PastedImages _pasted = new();
    private CancellationTokenSource? _cancel;
    private CancellationTokenSource? _cancelAside;
    private RunReader? _aside;
    private readonly TranscriptScroll _scroll = new();

    // The slash commands that match what is being typed; null when closed.
    private SelectList<SlashCommand>? _menu;

    // The rows to choose from; while open, they take all keys and the screen.
    private PickerList? _picker;

    // What they are of. Set whenever _picker is.
    private Picker? _choosing;

    // The transcript's size in the last frame, without the scrollbar: how far a page is.
    private (int Width, int Height) _view;

    // Whether tool calls and results show in full (Ctrl+O). It is one switch for
    // all: pigo opens the last call only, so the other one of two that ran side by
    // side, or any earlier one, cannot be read.
    private bool _expanded;

    // The rows of every entry as last laid out. The scrollbar needs the height of
    // the whole transcript in every frame.
    private readonly List<(TranscriptEntry Entry, int Width, bool Expanded, List<Span[]> Rows)> _layouts = [];

    // The size at which the transcript was last found not to fit. It only grows,
    // so it still does not.
    private (int Width, int Height, bool Expanded)? _overflows;

    private Task _gitRead = Task.CompletedTask;

    // Where the last frame put things, for the mouse: the transcript and the input
    // box, whether there is a scrollbar, and how many rows are above the screen.
    private (Rect Transcript, Rect Input, bool Bar, int Above) _shown;

    // What the button that is down began to drag.
    private enum Drag { None, Text, Scrollbar, Input }

    private Drag _drag;
    private TranscriptSelection? _selection;

    // A word on the last key, such as "copied"; the next key or click removes it.
    private string _flash = "";

    /// <summary>The state, exposed for tests.</summary>
    public TuiState State { get; } = new();

    /// <summary>The background drain of the current run, exposed so tests can await it.</summary>
    public Task Drain { get; private set; } = Task.CompletedTask;

    /// <summary>The same of a question on the side.</summary>
    public Task AsideDrain { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// WithHistory pre-seeds the transcript from a resumed session, so the prior
    /// conversation shows before any new input (Go: NewModelWithHistory).
    /// </summary>
    public TuiApp WithHistory(IEnumerable<Message> history)
    {
        State.Replay(history);
        foreach (var input in State.Inputs)
        {
            _input.Remember(input);
        }
        return this;
    }

    /// <summary>ShowConversation shows other messages than before, when a command went elsewhere.</summary>
    public void ShowConversation(IEnumerable<Message> messages)
    {
        State.Clear();
        State.Replay(messages);
        _layouts.Clear();
        _overflows = null;
        status?.Meter.Refresh();
    }

    /// <summary>Handle applies one event; returning false quits.</summary>
    public bool Handle(Event ev, long nowMs)
    {
        switch (ev.Kind)
        {
            case EventKind.Message when ev.Message is AgentEventMessage message:
                var asked = State.Question;
                if (State.ApplyEvent(message.RunId, message.Event))
                {
                    status?.Meter.Apply(message.Event);
                }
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
                    status?.Meter.Refresh();
                    RefreshGit(); // the run may have changed files
                }
                return true;
            case EventKind.Message when ev.Message is AsideEventMessage said:
                _aside?.Apply(said.Event);
                return true;
            case EventKind.Message when ev.Message is AsideDoneMessage said:
                State.FinishAside(said.Error);
                _cancelAside?.Dispose();
                _cancelAside = null;
                return true;
            // During a run, or while the user chooses from a list, it waits for the next message.
            case EventKind.Message when ev.Message is DueMessage:
                if (!State.Running && _picker is null && schedule is not null && Reminders.Due(schedule) is { } due)
                {
                    State.Begin();
                    StartRun(Prompt.For(due));
                }
                return true;
            case EventKind.Message when ev.Message is GitStateMessage git:
                if (status is not null)
                {
                    status.Git = git.State;
                }
                return true;
            case EventKind.Message when ev.Message is NoticeMessage notice:
                State.AddNotice(notice.Text);
                return true;
            case EventKind.Message when ev.Message is ModelsMessage:
                _picker?.Replace(_choosing!.Items());
                return true;
            case EventKind.Paste:
                // Some terminals send an empty paste when the clipboard has an image.
                if (string.IsNullOrEmpty(ev.Paste))
                {
                    PasteFromClipboard();
                }
                else
                {
                    Paste(ev.Paste);
                }
                return true;
            case EventKind.Mouse:
                HandleMouse(ev.Mouse);
                return true;
            case EventKind.Key:
                _flash = "";
                return HandleKey(ev.Key);
            default:
                return true;
        }
    }

    private void Paste(string text)
    {
        if (_picker is not null)
        {
            _picker.Type(text);
            return;
        }
        State.DisarmCtrlC();
        var before = _input.Text;
        _input.Paste(text);
        RefreshMenu(before);
    }

    // PasteFromClipboard is for keys and buttons the terminal did not turn into a
    // paste itself. With the mouse on, a right click comes here.
    private void PasteFromClipboard()
    {
        var text = clipboard?.Read();
        if (string.IsNullOrEmpty(text) && _picker is null && clipboard?.ReadImage?.Invoke() is { } image)
        {
            PasteImage(image);
        }
        else if (text is not null)
        {
            Paste(text);
        }
        else
        {
            _flash = "to paste, use your terminal's own key, often Ctrl+Shift+V";
        }
    }

    private void PasteImage(byte[] image)
    {
        State.DisarmCtrlC();
        try
        {
            _input.PasteImage(_pasted.Save(image));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _flash = "image not pasted: " + e.Message;
        }
    }

    /// <summary>Dispose deletes the images that were pasted; the session has its own copies.</summary>
    public void Dispose()
    {
        _cancelAside?.Cancel();
        _pasted.Dispose();
    }

    private void Copy(string text) =>
        _flash = clipboard?.Write(text) == true ? $"copied {new System.Globalization.StringInfo(text).LengthInTextElements} characters" : "not copied: the clipboard is not available";

    private bool HandleKey(KeyEvent key)
    {
        if (_picker is not null)
        {
            HandlePickerKey(_picker, key);
            return true;
        }
        // Also while a question is open: the answer may depend on what was found.
        if (key.IsCtrl('o'))
        {
            _expanded = !_expanded;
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
            // Copying must not stop a run.
            if (Selected is { Length: > 0 } selected)
            {
                Copy(selected);
                _selection = null;
                _input.Unselect(); // so the next Ctrl+C interrupts or quits
                return true;
            }
            switch (State.PressCtrlC())
            {
                case CtrlCAction.Interrupt:
                    _cancel?.Cancel();
                    return true;
                case CtrlCAction.InterruptAside:
                    _cancelAside?.Cancel();
                    return true;
                case CtrlCAction.Quit:
                    return false;
                default:
                    return true;
            }
        }
        // Windows Terminal keeps Ctrl+V for itself, and pastes nothing when the
        // clipboard has an image.
        if (key.IsCtrl('v') || (key.Code == KeyCode.Char && key.Modifiers == Modifiers.Alt && key.Rune.Value == 'v'))
        {
            PasteFromClipboard();
            return true;
        }
        if (_selection is not null && key.Is(KeyCode.Escape, Modifiers.None))
        {
            _selection = null;
            return true;
        }
        if (key.Is(KeyCode.Enter, Modifiers.None))
        {
            if (_input.ContinueLine())
            {
                return true;
            }
            var (text, prompt) = (_input.Text, _input.Prompt);
            _input.Remember(text);
            _input.Clear();
            _selection = null;
            _menu = null;
            _scroll.Follow(); // show what was just sent
            // "/models nvidia" still lists as text. Checked before Submit, so it
            // leaves no trace in the transcript and works during a run (pigo sends
            // "/models" to the model then).
            if (pickers?.GetValueOrDefault(text.Trim()) is { } picker
                && !(State.Running && slash?.NeedsIdle(text) == true) && picker.Items() is { Count: > 0 } choices)
            {
                State.DisarmCtrlC();
                _choosing = picker;
                _picker = new(choices, picker.Current());
                return true;
            }
            // What was typed decides, not a paste: "/usr/bin …" in one is no command.
            if (State.Submit(prompt, out var run, text.TrimStart().StartsWith('/') ? slash : null, images))
            {
                StartRun(run);
            }
            if (State.Aside is { } onTheSide && aside is not null)
            {
                StartAside(aside(onTheSide));
            }
            return !State.ExitRequested;
        }
        // Scrolling is not an edit, so it leaves an armed Ctrl+C alone.
        int? rows = (key.Code, key.Modifiers) switch
        {
            (KeyCode.PageUp, Modifiers.None) => -_view.Height,
            (KeyCode.PageDown, Modifiers.None) => _view.Height,
            (KeyCode.Up, Modifiers.Ctrl) => -1,
            (KeyCode.Down, Modifiers.Ctrl) => 1,
            _ => null,
        };
        if (rows is not null)
        {
            Scroll(rows.Value);
            return true;
        }
        // Everything else is for the input box: typing (CJK included), cursor keys,
        // Backspace, Ctrl+W…
        State.DisarmCtrlC();
        var before = _input.Text;
        _input.Handle(key);
        RefreshMenu(before);
        return true;
    }

    private string Selected => _selection is { Text.Length: > 0 } selection ? selection.Text : _input.Selection;

    private void Scroll(int rows) => _scroll.Scroll(rows, State.Transcript.Count, _view.Height, i => Layout(i, _view.Width));

    // Rows a notch of the wheel moves.
    internal const int WheelRows = 3;

    private void HandleMouse(MouseEvent mouse)
    {
        if (mouse.IsWheel)
        {
            if (_picker is not null)
            {
                _picker.Shown?.Move(Math.Sign(mouse.WheelDelta));
            }
            else
            {
                Scroll(Math.Sign(mouse.WheelDelta) * WheelRows);
            }
            return;
        }
        if (_picker is not null)
        {
            return;
        }
        var area = _shown.Transcript;
        switch (mouse.Kind)
        {
            case MouseKind.Down when mouse.Button == MouseButton.Right:
                PasteFromClipboard();
                break;
            case MouseKind.Down when mouse.Button == MouseButton.Left:
                _flash = "";
                _selection = null;
                _drag = mouse.IsIn(_shown.Input) ? Drag.Input
                    : !mouse.IsIn(area) ? Drag.None
                    : _shown.Bar && mouse.X == area.X + area.Width - 1 ? Drag.Scrollbar
                    : Drag.Text;
                if (_drag == Drag.Text && PlaceAt(mouse) is { } start)
                {
                    _selection = new(start);
                }
                break;
            case MouseKind.Drag when _drag == Drag.Text && _selection is not null:
                // Dragging over an edge scrolls, so more than one screen can be selected.
                if (mouse.Y <= area.Y || mouse.Y >= area.Y + area.Height - 1)
                {
                    Scroll(mouse.Y <= area.Y ? -1 : 1);
                    _shown.Above = RowsAbove();
                }
                if (PlaceAt(mouse) is { } place)
                {
                    _selection.Extend(place, RowsForSelection);
                }
                break;
        }
        if (_drag == Drag.Input)
        {
            _input.HandleMouse(mouse);
        }
        else if (_drag == Drag.Scrollbar && mouse.Kind is MouseKind.Down or MouseKind.Drag)
        {
            DragScrollbar(mouse.Y - area.Y);
        }
        if (mouse.Kind == MouseKind.Up)
        {
            _drag = Drag.None;
        }
    }

    // DragScrollbar shows the part of the transcript that row y of the track stands for.
    private void DragScrollbar(int y)
    {
        var height = _view.Height;
        var hidden = Heights().Sum() - height;
        var above = (int)Math.Round((double)hidden * Math.Clamp(y, 0, height - 1) / Math.Max(1, height - 1));
        if (above >= hidden || Locate(above) is not var (entry, row))
        {
            _scroll.Follow();
            return;
        }
        _scroll.MoveTo(entry, row);
    }

    // PlaceAt is the text under the mouse; outside the transcript, the nearest.
    private TextPlace? PlaceAt(MouseEvent mouse)
    {
        var area = _shown.Transcript;
        var y = Math.Clamp(mouse.Y - area.Y, 0, Math.Max(0, area.Height - 1));
        return Locate(_shown.Above + y) is var (entry, row) ? new TextPlace(entry, row, Math.Max(0, mouse.X - area.X))
            // Below the last row: the end of it.
            : State.Transcript.Count > 0 ? new TextPlace(State.Transcript.Count - 1, Layout(State.Transcript.Count - 1, _view.Width).Count - 1, area.Width)
            : null;
    }

    private int[] Heights() => [.. Enumerable.Range(0, State.Transcript.Count).Select(i => Layout(i, _view.Width).Count)];

    // Locate finds the row that has count rows before it.
    private (int Entry, int Row)? Locate(int count)
    {
        for (var i = 0; i < State.Transcript.Count; i++)
        {
            var height = Layout(i, _view.Width).Count;
            if (count < height)
            {
                return (i, count);
            }
            count -= height;
        }
        return null;
    }

    // RowsAbove is how many rows are above the screen.
    private int RowsAbove()
    {
        var heights = Heights();
        return _scroll.Top is var (entry, row) && entry < heights.Length ? heights.Take(entry).Sum() + Math.Min(row, heights[entry] - 1)
            : Math.Max(0, heights.Sum() - _view.Height);
    }

    // The rows of an entry and how many columns its marker takes.
    private (List<Span[]> Rows, int Indent) RowsForSelection(int index)
    {
        var indent = RolePrefix(State.Transcript[index].Kind).Length;
        return (Layout(index, _view.Width), MarkdownView.Inner(_view.Width, indent) == _view.Width ? 0 : indent);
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
            _input.Set($"/{menu.Current.Name} ");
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

    // Letters search. pigo has j, k and q for keys here, but a list of 400 models
    // needs the search more.
    private void HandlePickerKey(PickerList list, KeyEvent key)
    {
        var move = ListMove(key) is var one and not 0 ? one
            : key.Modifiers != Modifiers.None ? 0
            : key.Code switch
            {
                KeyCode.PageUp => -10,
                KeyCode.PageDown => 10,
                KeyCode.Home => int.MinValue,
                KeyCode.End => int.MaxValue,
                _ => 0,
            };
        if (move != 0)
        {
            list.Shown?.Move(move);
        }
        else if (key.Is(KeyCode.Enter, Modifiers.None))
        {
            if (list.Shown is { } shown)
            {
                _picker = null;
                State.AddNotice(_choosing!.Choose(shown.Current.Id));
            }
        }
        else if (key.Is(KeyCode.Escape, Modifiers.None) || key.IsCtrl('c'))
        {
            _picker = null;
        }
        else if (key.Is(KeyCode.Backspace, Modifiers.None))
        {
            list.Erase();
        }
        else if (key.Code == KeyCode.Char && (key.Modifiers & ~Modifiers.Shift) == Modifiers.None)
        {
            list.Type(key.Rune.ToString());
        }
    }

    // ListMove is the step of the keys that move a highlight. Most terminals turn
    // the mouse wheel into Up and Down.
    private static int ListMove(KeyEvent key) =>
        key.Is(KeyCode.Up, Modifiers.None) || key.IsCtrl('p') ? -1
        : key.Is(KeyCode.Down, Modifiers.None) || key.IsCtrl('n') ? 1
        : 0;

    /// <summary>RefreshGit reads the git state in the background, one read after the other.</summary>
    public void RefreshGit()
    {
        if (status is not null)
        {
            _gitRead = _gitRead.ContinueWith(_ => post(new GitStateMessage(status.ReadGit())), TaskScheduler.Default);
        }
    }

    // StartRun launches the run and drains its stream on a background task.
    private void StartRun(Prompt? prompt)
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

    private void StartAside(StartedRun started)
    {
        _aside = State.NewAside();
        _cancelAside = started.Cancel;
        AsideDrain = Task.Run(async () =>
        {
            var error = await started.DrainAsync(ev => post(new AsideEventMessage(ev)));
            post(new AsideDoneMessage(error));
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
            frame.SetString(area.X, area.Y, TextLayout.Truncate(_choosing!.Title + PickerKeys, area.Width), _theme.Accent, area.Width, default);
            var current = _choosing.Current();
            frame.SetString(area.X, area.Y + 1, TextLayout.Truncate("search: " + _picker.Search, area.Width), _theme.System, area.Width, default);
            if (_picker.Shown is not { } shown)
            {
                frame.SetString(area.X, area.Y + 2, "nothing found · Backspace to widen the search", Style.Default, area.Width, default);
                return;
            }
            RenderList(frame, new Rect(area.X, area.Y + 2, area.Width, area.Height - 2), shown,
                item => (item.Id == current ? "✓ " : "") + item.Label, Style.Default);
            return;
        }
        // The menu takes its rows from the transcript, so it covers nothing.
        var question = State.Question;
        var inputArea = new Rect(area.X + 2, 0, Math.Max(1, area.Width - 2), 0);
        var statusRows = status is not null && area.Height >= MinStatusHeight ? 1 : 0;
        var inputRows = Math.Min(_input.Rows(inputArea.Width), Math.Max(1, area.Height / 3));
        var footer = 1 + inputRows + statusRows;
        var menuRows = Math.Min(Math.Min(question?.Choices.Items.Count ?? _menu?.Items.Count ?? 0, MaxMenuRows), area.Height - footer);
        var transcriptArea = new Rect(area.X, area.Y, area.Width, area.Height - footer - menuRows);
        var hintRow = area.Y + area.Height - footer;
        var inputRow = hintRow + 1;

        var bar = Overflows(transcriptArea.Width, transcriptArea.Height);
        _view = (transcriptArea.Width - (bar ? 1 : 0), transcriptArea.Height);
        var rows = _scroll.Visible(State.Transcript.Count, _view.Height, i => Layout(i, _view.Width));
        _shown = (transcriptArea, new Rect(inputArea.X, inputRow, inputArea.Width, inputRows), bar, bar ? RowsAbove() : 0);
        for (var y = 0; y < rows.Count; y++)
        {
            var x = area.X;
            foreach (var span in rows[y])
            {
                x = frame.SetString(x, area.Y + y, span.Text, span.Style, area.X + area.Width - x, default);
            }
        }

        RenderSelection(frame);
        if (bar)
        {
            RenderScrollbar(frame, area.X + area.Width - 1, area.Y);
        }

        var menuArea = new Rect(area.X, hintRow - menuRows, area.Width, menuRows);
        if (question is not null)
        {
            RenderList(frame, menuArea, question.Choices, c => c.Label, _theme.System);
        }
        else if (_menu is not null)
        {
            RenderList(frame, menuArea, _menu,
                c => c.Label + (c.Description.Length > 0 ? " — " + c.Description : ""), _theme.System);
        }
        var hint = question is not null ? $"allow {question.Tool}? · ↑↓ to choose · Enter to answer · Esc for no"
            : _flash.Length > 0 ? _flash
            : Selected.Length > 0 ? "Ctrl+C to copy the selected text"
            : ArgumentsWanted() is { } usage ? usage
            : _menu is null ? (_scroll.Following ? "" : ScrolledHint) + Hint(State, nowMs)
            : $"{_menu.Index + 1}/{_menu.Items.Count} · ↑↓ to choose · Tab to complete · Esc to close";
        frame.SetString(area.X, hintRow, hint, _theme.Accent, area.Width, default);
        if (statusRows > 0)
        {
            frame.SetString(area.X, inputRow + inputRows, status!.Render(area.Width), _theme.ToolResult, area.Width, default);
        }
        frame.SetString(area.X, inputRow, "> ", _theme.User, area.Width, default);
        _input.Render(frame, _shown.Input);
    }

    // ArgumentsWanted is how the command in the input line goes on, while nothing
    // has been typed after its name: the menu that showed it is closed by then.
    private string? ArgumentsWanted() =>
        _input.Text is ['/', .. var name, ' '] && slash?.TryGet(name, out var command) == true && command.ArgumentHint.Length > 0 ? command.Usage : null;

    private void RenderSelection(CellBuffer frame)
    {
        if (_selection is not { Text.Length: > 0 } selection)
        {
            return;
        }
        if (!selection.Holds(State.Transcript.Count, RowsForSelection))
        {
            _selection = null; // the mark would be on other text than Ctrl+C copies
            return;
        }
        var area = _shown.Transcript;
        for (var y = 0; y < area.Height; y++)
        {
            if (Locate(_shown.Above + y) is not var (entry, row))
            {
                break;
            }
            var (rows, indent) = RowsForSelection(entry);
            var (from, to) = selection.Columns(entry, row);
            (from, to) = (Math.Max(from, indent), Math.Min(to, rows[row].Sum(s => TextLayout.Width(s.Text))));
            if (from < to)
            {
                frame.SetStyle(new Rect(area.X + from, area.Y + y, to - from, 1), new Style(default, default, Attr.Reverse));
            }
        }
    }

    private const int MaxMenuRows = 8;

    // On a lower screen the transcript needs the row more than the status bar does.
    internal const int MinStatusHeight = 8;

    // Overflows reports whether the transcript is higher than height at the full
    // width. Then one column goes to the scrollbar.
    private bool Overflows(int width, int height)
    {
        if (width < 2 || height < 1)
        {
            return false;
        }
        if (_overflows == (width, height, _expanded))
        {
            return true;
        }
        _overflows = null;
        for (int i = 0, rows = 0; i < State.Transcript.Count; i++)
        {
            rows += Layout(i, width).Count;
            if (rows > height)
            {
                _overflows = (width, height, _expanded);
                return true;
            }
        }
        return false;
    }

    private void RenderScrollbar(CellBuffer frame, int x, int y)
    {
        var total = Heights().Sum();
        if (total <= _view.Height)
        {
            return;
        }
        var (start, size) = Thumb(_view.Height, total, _shown.Above);
        for (var i = start; i < start + size; i++)
        {
            frame.SetString(x, y + i, " ", _theme.Thumb, 1, default);
        }
    }

    /// <summary>
    /// Thumb is where the scrollbar's thumb begins and how long it is, for a view of
    /// height rows into total with above rows before it. It touches an end only when
    /// the view does: a place near the end must not look like the end.
    /// </summary>
    internal static (int Start, int Size) Thumb(int height, int total, int above)
    {
        var size = Math.Max(1, (int)((long)height * height / total));
        var (room, hidden) = (height - size, total - height);
        if (above <= 0)
        {
            return (0, size);
        }
        return above >= hidden || room < 2 ? (room, size)
            : (Math.Clamp((int)((long)above * room / hidden), 1, room - 1), size);
    }

    private const string PickerKeys = " · type to search · ↑↓ to move · Enter to choose · Esc to cancel";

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
    public long NextDueMs(long nowMs) => State.Running || State.AsideRunning ? (nowMs / SpinnerMs + 1) * SpinnerMs : long.MaxValue;

    // Shown while scrolled up, since new output then arrives out of sight.
    internal const string ScrolledHint = "↑ history, PgDn for newest · ";

    internal static string Hint(TuiState state, long nowMs) =>
        state.Running ? $"{Spinner.Frame(Spinner.Dots, nowMs, SpinnerMs)} running — type to steer, Ctrl+C to interrupt"
        : state.AsideRunning ? $"{Spinner.Frame(Spinner.Dots, nowMs, SpinnerMs)} answering /btw — Ctrl+C to stop it"
        : state.CtrlCArmed ? "press Ctrl+C again to quit"
        : "Enter to send · \\ and Enter for a new line · Ctrl+C twice to quit";

    // Layout is the rows of the entry at index, laid out again only when something
    // changed: entries are replaced, never modified. A blank row begins each turn
    // (#416).
    private List<Span[]> Layout(int index, int width)
    {
        var entry = State.Transcript[index];
        if (index < _layouts.Count && _layouts[index] is var kept && ReferenceEquals(kept.Entry, entry)
            && kept.Width == width && kept.Expanded == _expanded)
        {
            return kept.Rows;
        }
        var rows = Layout(entry, width);
        if (index > 0 && entry.Kind == EntryKind.User)
        {
            rows.Insert(0, []);
        }
        var laidOut = (entry, width, _expanded, rows);
        if (index < _layouts.Count)
        {
            _layouts[index] = laidOut;
        }
        else if (index == _layouts.Count)
        {
            _layouts.Add(laidOut);
        }
        return rows;
    }

    // Layout turns one entry into rows: its role's marker, then the text, with
    // every further row indented to match. The indentation and the style come from
    // the entry's kind, not from what a line looks like, so a line in a reply that
    // begins with "you>" or "·" cannot pass for another role's.
    private List<Span[]> Layout(TranscriptEntry entry, int width)
    {
        if (entry.Kind == EntryKind.Logo && Logo.Rows(entry.Detail.Split('\n'), width - RolePrefix(entry.Kind).Length, _theme) is { } logo)
        {
            var margin = new Span(new string(' ', RolePrefix(entry.Kind).Length), default);
            return MarkdownView.Indent(logo, margin, margin, width);
        }
        var prefix = entry.Kind == EntryKind.ToolCall ? ToolCard.Marker(entry.Status) : RolePrefix(entry.Kind);
        var style = entry.Kind switch
        {
            EntryKind.User => _theme.User,
            EntryKind.Assistant or EntryKind.Aside => _theme.Accent,
            EntryKind.ToolCall => ToolCard.MarkerStyle(entry.Status, _theme),
            EntryKind.ToolResult => _theme.ToolResult,
            _ => entry.Text.StartsWith("error: ", StringComparison.Ordinal) ? _theme.Error : _theme.System,
        };
        var inner = MarkdownView.Inner(width, prefix.Length);
        var rows = entry.Kind switch
        {
            // Only replies are Markdown: "# " typed by the user is no heading.
            EntryKind.Assistant or EntryKind.Aside => MarkdownView.Render(entry.Text, inner, _theme),
            EntryKind.User => ToolCard.Cut(MarkdownView.Wrap([new Span(entry.Text, Style.Default)], inner), ToolCard.UserRows, _expanded, _theme, inner),
            EntryKind.ToolCall => ToolCard.Call(entry, _expanded, inner, _theme),
            EntryKind.ToolResult => ToolCard.Result(entry, _expanded, inner, _theme),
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
        EntryKind.System or EntryKind.Logo => "· ",
        EntryKind.Aside => "btw> ",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
