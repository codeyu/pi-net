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

/// <summary>
/// RunFn starts an agent run for prompt and returns its event stream plus a
/// source the TUI cancels on Ctrl+C. steering is consulted by the loop between
/// turns and returns (and clears) the queued steering text. Injected so the app
/// is testable without a real provider.
/// </summary>
internal delegate StartedRun RunFn(string prompt, Func<IReadOnlyList<string>> steering);

/// <summary>
/// StartedRun is one run in flight. Settled is called once the stream has ended
/// and before the UI is told the run is done, so whatever it does (saving the
/// session) finishes before the user can submit again or quit.
/// </summary>
internal sealed record StartedRun(
    EventStream<AgentEvent, IReadOnlyList<Message>> Stream, CancellationTokenSource Cancel, Action Settled);

/// <summary>AgentEventMessage carries one loop event to the UI thread, tagged with its run.</summary>
internal sealed record AgentEventMessage(int RunId, AgentEvent Event);

/// <summary>RunDoneMessage signals that a run finished, tagged with its run.</summary>
internal sealed record RunDoneMessage(int RunId, Exception? Error);

/// <summary>TuiApp is the interactive UI: a transcript above, an input line and a hint below.</summary>
internal sealed class TuiApp(RunFn run, Action<object> post, SlashRegistry? slash = null, TuiTheme? theme = null) : IApp
{
    private readonly TuiTheme _theme = theme ?? TuiTheme.Build(ThemeMode.Dark);

    // Not readonly: Tuinet's Render takes widget state by ref.
    private TextInputState _input = new("", null);
    private CancellationTokenSource? _cancel;
    private readonly TranscriptScroll _scroll = new();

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
                State.ApplyEvent(message.RunId, message.Event);
                return true;
            case EventKind.Message when ev.Message is RunDoneMessage done:
                if (State.FinishRun(done.RunId, done.Error))
                {
                    _cancel?.Dispose();
                    _cancel = null;
                }
                return true;
            case EventKind.Paste:
                State.DisarmCtrlC();
                // The input drops control characters, which would glue the words
                // around a line break or a tab together. Tuinet sends every line
                // break as '\n'.
                _input.Insert((ev.Paste ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\t', ' '));
                return true;
            case EventKind.Key:
                return HandleKey(ev.Key);
            default:
                return true;
        }
    }

    private bool HandleKey(KeyEvent key)
    {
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
            _scroll.Follow(); // show what was just sent
            if (State.Submit(text, out var prompt, slash))
            {
                StartRun(prompt);
            }
            return true;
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
        _input.Handle(key);
        return true;
    }

    // StartRun launches the run and drains its stream on a background task. The
    // stream is unbuffered, so it must be read to the end — the producer would
    // otherwise block forever.
    private void StartRun(string prompt)
    {
        var runId = State.RunId;
        var (stream, cancel, settled) = run(prompt, State.DrainSteering);
        _cancel = cancel;
        Drain = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await foreach (var ev in stream.Events(CancellationToken.None))
                {
                    post(new AgentEventMessage(runId, ev));
                }
                await stream.ResultAsync(CancellationToken.None);
            }
            catch (Exception e)
            {
                error = e;
            }
            try
            {
                settled();
            }
            catch (Exception e)
            {
                error ??= e;
            }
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
        var transcriptArea = new Rect(area.X, area.Y, area.Width, area.Height - 2);
        var hintRow = area.Y + area.Height - 2;
        var inputRow = area.Y + area.Height - 1;

        _view = (transcriptArea.Width, transcriptArea.Height);
        var rows = _scroll.Visible(State.Transcript.Count, _view.Height, i => Layout(State.Transcript[i], _view.Width));
        for (var y = 0; y < rows.Count; y++)
        {
            var (text, style, prefix) = rows[y];
            var x = area.X;
            if (prefix.Length > 0)
            {
                x = frame.SetString(x, area.Y + y, prefix, _theme.User, area.Width, default);
            }
            frame.SetString(x, area.Y + y, text, style, area.X + area.Width - x, default);
        }

        frame.SetString(area.X, hintRow, (_scroll.Following ? "" : ScrolledHint) + Hint(State, nowMs), _theme.Accent, area.Width, default);
        frame.SetString(area.X, inputRow, "> ", _theme.User, area.Width, default);
        new TextInput { Focused = true }.Render(new Rect(area.X + 2, inputRow, Math.Max(0, area.Width - 2), 1), frame, ref _input);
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

    // A Row is one line on screen. Prefix, when there is one, is drawn before Text
    // in the user's style.
    private readonly record struct Row(string Text, Style Style, string Prefix = "");

    // Layout turns one entry into rows. The style comes from the entry's kind,
    // not from what a line looks like, so a reply that lists its points with "·"
    // is not mistaken for a status line, and wrapped lines keep their color.
    private List<Row> Layout(TranscriptEntry entry, int width)
    {
        var style = entry.Kind switch
        {
            EntryKind.ToolCall => _theme.ToolCall,
            EntryKind.ToolResult => _theme.ToolResult,
            EntryKind.System => entry.Text.StartsWith("error: ", StringComparison.Ordinal) ? _theme.Error : _theme.System,
            _ => _theme.Assistant,
        };
        var lines = TextLayout.Wrap(TextLayout.ExpandTabs(RenderEntry(entry, width)), width);
        return [.. lines.Select((line, i) => i == 0 && entry.Kind == EntryKind.User && line.StartsWith(UserPrefix, StringComparison.Ordinal)
            ? new Row(line[UserPrefix.Length..], style, UserPrefix)
            : new Row(line, style))];
    }

    private const string UserPrefix = "you>";
    private const string ResultPrefix = "  ↳ ";

    /// <summary>
    /// RenderEntry formats one entry with a role prefix (Go: renderEntry). A tool
    /// result is a one-line gist, cut to width when that is known (above zero).
    /// </summary>
    internal static string RenderEntry(TranscriptEntry entry, int width = 0) => entry.Kind switch
    {
        EntryKind.User => UserPrefix + " " + entry.Text,
        EntryKind.Assistant => FenceBuffer(entry.Text),
        EntryKind.ToolCall => "⚙ " + entry.Text,
        EntryKind.ToolResult => ResultPrefix + Gist(entry.Text, width),
        EntryKind.System => "· " + entry.Text,
        _ => entry.Text,
    };

    /// <summary>
    /// FenceBuffer closes a dangling code fence: while a code block is still
    /// streaming, an odd number of ``` fences would leave it half open.
    /// </summary>
    internal static string FenceBuffer(string text)
    {
        if (CountFences(text) % 2 == 1)
        {
            if (!text.EndsWith('\n'))
            {
                text += "\n";
            }
            text += "```";
        }
        return text;
    }

    private static int CountFences(string text)
    {
        var count = 0;
        for (var i = text.IndexOf("```", StringComparison.Ordinal); i >= 0; i = text.IndexOf("```", i + 3, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    /// <summary>FirstLine returns a tool result's first line: results can be long, the transcript shows a gist.</summary>
    internal static string FirstLine(string text) => text.IndexOf('\n') is var i and >= 0 ? text[..i] : text;

    private static string Gist(string text, int width)
    {
        var line = TextLayout.ExpandTabs(FirstLine(text).TrimEnd('\r'));
        return width > 0 ? TextLayout.Truncate(line, width - TextLayout.Width(ResultPrefix)) : line;
    }
}
