// Package tui implements the interactive terminal interface (US-022; Go:
// internal/tui), built on Tuinet. The design splits into two layers, as pigo's
// does:
//
//   - TuiState (this file) is a pure state machine with no dependency on Tuinet
//     or on a terminal. Its transitions — the runId stale-guard, the steering
//     queue, the two-phase Ctrl+C — are unit-tested directly.
//   - TuiApp wraps it in a Tuinet IApp and bridges the agent loop's event stream
//     into the UI thread with Terminal.Post.

using PiNet.AgentCore;
using PiNet.Runtime;

namespace PiNet.Cli.Tui;

/// <summary>EntryKind classifies a transcript line for rendering.</summary>
internal enum EntryKind
{
    User,
    Assistant,
    ToolCall,
    ToolResult,
    System,

    /// <summary>The logo, with the welcome beside it.</summary>
    Logo,

    /// <summary>The answer to a question on the side.</summary>
    Aside,
}

/// <summary>
/// TranscriptEntry is one line of the conversation. A streaming assistant entry
/// is replaced in place by each message_update.
/// </summary>
internal sealed record TranscriptEntry(EntryKind Kind, string Text, bool Streaming = false)
{
    /// <summary>How a tool call is doing.</summary>
    public ToolStatus Status { get; init; }

    /// <summary>A tool call's arguments in full; what stands beside the logo.</summary>
    public string Detail { get; init; } = "";

    /// <summary>How many tools the call's sub-agent has used.</summary>
    public int SubCalls { get; init; }

    /// <summary>The last of them, on one line.</summary>
    public string SubCall { get; init; } = "";

    /// <summary>Whether a tool result ends with a diff.</summary>
    public bool IsDiff { get; init; }

    /// <summary>Whether a tool result is for the user, and is never folded: the task list.</summary>
    public bool IsWhole { get; init; }
}

/// <summary>ToolStatus is how a tool call is doing.</summary>
internal enum ToolStatus
{
    Running,
    Done,

    /// <summary>It failed, was refused, or never ended.</summary>
    Failed,
}

/// <summary>
/// ToolQuestion asks whether a tool call may run. It starts on "No": Enter may
/// already be on its way, meant for a line that was being typed.
/// </summary>
internal sealed record ToolQuestion(string Tool, TaskCompletionSource<ToolApproval> Answer)
{
    public SelectList<(ToolApproval Value, string Label)> Choices { get; } = new(
    [
        (ToolApproval.No, "No"),
        (ToolApproval.Once, "Yes, this once"),
        (ToolApproval.Session, "Yes, and do not ask again in this session"),
    ]);
}

/// <summary>CtrlCAction is what the caller must do after a Ctrl+C.</summary>
internal enum CtrlCAction
{
    /// <summary>A run is in flight: cancel it (the program keeps running).</summary>
    Interrupt,

    /// <summary>Only a question on the side is being answered: cancel that.</summary>
    InterruptAside,

    /// <summary>Idle and the second consecutive press: exit.</summary>
    Quit,

    /// <summary>Idle and the first press: show a hint, nothing else.</summary>
    Arm,
}

/// <summary>
/// TuiState is the interactive state. Everything except the steering queue is
/// touched only on the UI thread; the queue is also drained by the agent loop's
/// thread (GetSteeringMessages), so it is guarded by a lock.
/// </summary>
internal sealed class TuiState : IRunView
{
    private readonly RunReader _reader;

    // Tool calls shown without a result yet.
    private readonly List<(string Id, TranscriptEntry Entry)> _pending = [];

    private readonly List<TranscriptEntry> _transcript = [];
    private readonly List<Prompt> _steering = [];
    private readonly Lock _steeringLock = new();

    public TuiState() => _reader = new(this);

    /// <summary>The conversation so far, oldest first.</summary>
    public IReadOnlyList<TranscriptEntry> Transcript => _transcript;

    /// <summary>Whether a run is in flight; input submitted meanwhile is steering.</summary>
    public bool Running { get; private set; }

    /// <summary>
    /// Identifies the in-flight run. Every event is tagged with the runId it was
    /// produced under; one whose tag differs is from an interrupted or
    /// superseded run and is dropped (the stale-guard).
    /// </summary>
    public int RunId { get; private set; }

    /// <summary>Whether the next idle Ctrl+C quits.</summary>
    public bool CtrlCArmed { get; private set; }

    /// <summary>What the run in flight is waiting for the user to decide; null for nothing.</summary>
    public ToolQuestion? Question { get; private set; }

    /// <summary>AnswerQuestion lets the run go on.</summary>
    public void AnswerQuestion(ToolApproval answer)
    {
        Question?.Answer.TrySetResult(answer);
        Question = null;
    }

    /// <summary>Whether the user asked to leave with /exit.</summary>
    public bool ExitRequested { get; private set; }

    /// <summary>
    /// Replay seeds the transcript from a resumed session's messages, in the
    /// shapes ApplyEvent produces for a live run. It does not touch RunId or
    /// Running: a resumed session starts idle.
    /// </summary>
    public void Replay(IEnumerable<Message> history)
    {
        foreach (var message in history)
        {
            switch (message)
            {
                case UserMessage user when RunReader.ContentText(user.Content) is { Length: > 0 } text:
                    _transcript.Add(new TranscriptEntry(EntryKind.User, text));
                    break;
                default:
                    _reader.Replay(message);
                    break;
            }
        }
        StopPending();
    }

    /// <summary>
    /// Submit handles Enter. Idle: starts a run (returns the prompt and true;
    /// the caller launches the loop under the new RunId). Running: queues the
    /// text as steering, echoes it, and returns false. Blank input is ignored.
    /// Any submit disarms Ctrl+C. The prompt of /compact is null.
    ///
    /// slash, when given, expands a "/name" line first: the transcript shows what
    /// was typed, and the expanded text is what runs or is queued. An unknown
    /// command shows its error and nothing runs. An action such as /model has been
    /// carried out by then, also during a run, and shows its status. pigo starts the run and then
    /// aborts it (abortStartedRun), and sends "/name" typed during a run to the
    /// model unexpanded.
    /// </summary>
    public bool Submit(string input, out Prompt? prompt, SlashRegistry? slash = null, PromptImages? images = null)
    {
        CtrlCArmed = false;
        prompt = "";
        Aside = null;
        input = input.Trim();
        if (input.Length == 0)
        {
            return false;
        }
        _transcript.Add(new TranscriptEntry(EntryKind.User, input));
        var line = Running && slash?.NeedsIdle(input) == true
            ? new(UserLineKind.Notice, "a run is in progress: press Ctrl+C to stop it, or wait")
            : UserLine.Read(input, slash, images);
        prompt = line.Kind == UserLineKind.Compact ? null : line.Prompt;
        if (Running && line.Kind == UserLineKind.Compact)
        {
            line = new(UserLineKind.Notice, "a run is in progress: it summarizes older messages itself when it needs room");
        }
        if (line.Kind == UserLineKind.Aside)
        {
            if (AsideRunning)
            {
                AddNotice("your last question on the side is still being answered; ask again after that");
            }
            else
            {
                (Aside, AsideRunning) = (line.Prompt, true);
            }
            prompt = "";
            return false;
        }
        if (line.Kind is not (UserLineKind.Prompt or UserLineKind.Compact))
        {
            if (line.Kind == UserLineKind.Notice)
            {
                AddNotice(line.Text);
            }
            else if (Running)
            {
                // Leaving now would lose the turn: it is saved when the run ends.
                AddNotice("a run is in progress: press Ctrl+C to stop it, then /exit");
            }
            else
            {
                ExitRequested = true;
            }
            prompt = "";
            return false;
        }
        if (Running)
        {
            lock (_steeringLock)
            {
                _steering.Add(line.Prompt!);
            }
            prompt = "";
            return false;
        }
        Begin();
        return true;
    }

    /// <summary>Begin starts a run that the user has not asked for: a reminder is due. Only while none is in flight.</summary>
    public void Begin()
    {
        _reader.Reset();
        _pending.Clear();
        RunId++;
        Running = true;
    }

    /// <summary>The question on the side that the last Submit was, for the caller to start.</summary>
    public Prompt? Aside { get; private set; }

    /// <summary>Whether one is being answered.</summary>
    public bool AsideRunning { get; private set; }

    /// <summary>NewAside returns what shows the answer to a question on the side, beside a run that goes on.</summary>
    public RunReader NewAside() => new(new AsideView(this));

    /// <summary>FinishAside is called when the answer is complete, or there will be none.</summary>
    public void FinishAside(Exception? error)
    {
        AsideRunning = false;
        if (error is not null)
        {
            AddNotice("error: /btw: " + error.Message);
        }
    }

    // AsideView keeps its own place in the transcript: what the run writes meanwhile
    // comes before and after it.
    private sealed class AsideView(TuiState state) : IRunView
    {
        private TranscriptEntry? _entry;

        public void Reply(string text)
        {
            var at = _entry is null ? -1 : state._transcript.FindLastIndex(e => ReferenceEquals(e, _entry));
            _entry = new TranscriptEntry(EntryKind.Aside, text);
            if (at < 0)
            {
                state._transcript.Add(_entry);
            }
            else
            {
                state._transcript[at] = _entry;
            }
        }

        public void ReplyDone() => _entry = null;

        public void ToolStarted(string id, string label, string detail) => state.AddNotice("btw: " + label);

        public void ToolEnded(string id, string name, string text, bool isError, bool isDiff)
        {
            if (isError)
            {
                state.AddNotice($"btw: {name} failed: {RunReader.OneLine(text)}");
            }
        }

        public void SubAgentCall(string id, string task, int calls, string label)
        {
        }

        public void Ask(string tool, string what, TaskCompletionSource<ToolApproval> answer) => answer.TrySetResult(ToolApproval.No);

        public void Notice(string text) =>
            state.AddNotice(text.StartsWith("error: ", StringComparison.Ordinal) ? "error: /btw: " + text["error: ".Length..] : "btw: " + text);
    }

    /// <summary>Clear empties the transcript. Only while no run is in flight.</summary>
    public void Clear() => _transcript.Clear();

    /// <summary>The inputs of the conversation so far, for the history of a resumed one.</summary>
    public IEnumerable<string> Inputs => _transcript.Where(e => e.Kind == EntryKind.User).Select(e => e.Text);

    /// <summary>AddNotice shows a local message; it is never sent to the model.</summary>
    public void AddNotice(string text) => _transcript.Add(new TranscriptEntry(EntryKind.System, text));

    /// <summary>AddLogo shows the logo with two lines beside it, or text alone where there is no room.</summary>
    public void AddLogo(string text, string first, string second) => _transcript.Add(new TranscriptEntry(EntryKind.Logo, text) { Detail = first + "\n" + second });

    /// <summary>
    /// DrainSteering returns and clears the queued steering messages. The loop
    /// calls it from its own thread between turns, hence the lock: Go's version
    /// reads the slice from the loop goroutine while Update appends to it.
    /// </summary>
    public IReadOnlyList<Prompt> DrainSteering()
    {
        lock (_steeringLock)
        {
            if (_steering.Count == 0)
            {
                return [];
            }
            var drained = _steering.ToArray();
            _steering.Clear();
            return drained;
        }
    }

    /// <summary>
    /// PressCtrlC implements the two-phase interrupt/quit: during a run the
    /// first press interrupts it; idle, the first press arms and the second
    /// quits.
    /// </summary>
    public CtrlCAction PressCtrlC()
    {
        if (Running)
        {
            CtrlCArmed = false;
            Question = null; // cancelling the run answers it
            _transcript.Add(new TranscriptEntry(EntryKind.System, "^C interrupt — stopping run"));
            return CtrlCAction.Interrupt;
        }
        if (AsideRunning)
        {
            AddNotice("^C — /btw stopped");
            return CtrlCAction.InterruptAside;
        }
        if (CtrlCArmed)
        {
            return CtrlCAction.Quit;
        }
        CtrlCArmed = true;
        return CtrlCAction.Arm;
    }

    /// <summary>DisarmCtrlC clears the armed state (any other key).</summary>
    public void DisarmCtrlC() => CtrlCArmed = false;

    /// <summary>
    /// ApplyEvent folds one agent event into the transcript. It returns false
    /// (and changes nothing) when the event is from a stale run.
    /// </summary>
    public bool ApplyEvent(int runId, AgentEvent ev)
    {
        if (runId != RunId)
        {
            return false;
        }
        _reader.Apply(ev);
        return true;
    }

    /// <summary>
    /// FinishRun marks the run complete. A stale runId is ignored, so a late
    /// completion of a superseded run cannot clear a newer run's Running flag.
    /// </summary>
    public bool FinishRun(int runId, Exception? error)
    {
        if (runId != RunId)
        {
            return false;
        }
        ReplyDone();
        StopPending();
        Question = null;
        Running = false;
        if (error is not null)
        {
            _transcript.Add(new TranscriptEntry(EntryKind.System, "error: " + error.Message));
        }
        return true;
    }

    // The entry of the reply being streamed. It is not always the last one: what
    // the user types meanwhile, and the tools it starts, come after it.
    void IRunView.Reply(string text)
    {
        var index = _transcript.FindLastIndex(e => e.Streaming);
        if (index >= 0)
        {
            _transcript[index] = _transcript[index] with { Text = text };
            return;
        }
        _transcript.Add(new TranscriptEntry(EntryKind.Assistant, text, Streaming: true));
    }

    void IRunView.ReplyDone() => ReplyDone();

    // ReplyDone clears the flag so the next turn starts a new entry rather than
    // overwriting this one.
    private void ReplyDone()
    {
        if (_transcript.FindLastIndex(e => e.Streaming) is var index and >= 0)
        {
            _transcript[index] = _transcript[index] with { Streaming = false };
        }
    }

    // StopPending: a call that is still without a result will not get one.
    private void StopPending()
    {
        foreach (var (_, entry) in _pending)
        {
            SetStatus(entry, ToolStatus.Failed);
        }
        _pending.Clear();
    }

    // SetStatus replaces a call's entry and returns its place.
    private int SetStatus(TranscriptEntry entry, ToolStatus status)
    {
        var at = _transcript.FindLastIndex(e => ReferenceEquals(e, entry));
        _transcript[at] = entry with { Status = status };
        return at;
    }

    void IRunView.ToolStarted(string id, string label, string detail)
    {
        var entry = new TranscriptEntry(EntryKind.ToolCall, label) { Detail = detail };
        _transcript.Add(entry);
        _pending.Add((id, entry));
    }

    void IRunView.SubAgentCall(string id, string task, int calls, string label)
    {
        if (_pending.FindLastIndex(p => p.Id == id) is var pending and >= 0)
        {
            var old = _pending[pending].Entry;
            var entry = old with { SubCalls = calls, SubCall = label };
            _transcript[_transcript.FindLastIndex(e => ReferenceEquals(e, old))] = entry;
            _pending[pending] = (id, entry);
        }
    }

    // A result goes under its own call, also when several tools run side by side.
    void IRunView.ToolEnded(string id, string name, string text, bool isError, bool isDiff)
    {
        var at = _transcript.Count;
        if (_pending.FindLastIndex(p => p.Id == id) is var pending and >= 0)
        {
            at = SetStatus(_pending[pending].Entry, isError ? ToolStatus.Failed : ToolStatus.Done) + 1;
            _pending.RemoveAt(pending);
        }
        _transcript.Insert(at, new TranscriptEntry(EntryKind.ToolResult, text) { IsDiff = isDiff, IsWhole = name == "todo" });
    }

    // The call goes into the transcript in full, where it can be scrolled.
    void IRunView.Ask(string tool, string what, TaskCompletionSource<ToolApproval> answer)
    {
        AddNotice($"allow {tool}?\n{what}");
        Question = new(tool, answer);
    }

    void IRunView.Notice(string text) => AddNotice(text);
}
