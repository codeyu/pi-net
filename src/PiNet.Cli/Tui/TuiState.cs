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
}

/// <summary>
/// TranscriptEntry is one line of the conversation. A streaming assistant entry
/// is replaced in place by each message_update.
/// </summary>
internal sealed record TranscriptEntry(EntryKind Kind, string Text, bool Streaming = false);

/// <summary>CtrlCAction is what the caller must do after a Ctrl+C.</summary>
internal enum CtrlCAction
{
    /// <summary>A run is in flight: cancel it (the program keeps running).</summary>
    Interrupt,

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
internal sealed class TuiState
{
    private readonly List<TranscriptEntry> _transcript = [];
    private readonly List<string> _steering = [];
    private readonly Lock _steeringLock = new();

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
                case UserMessage user when ContentText(user.Content) is { Length: > 0 } text:
                    _transcript.Add(new TranscriptEntry(EntryKind.User, text));
                    break;
                case AssistantMessage assistant:
                    if (AssistantText(assistant) is { Length: > 0 } reply)
                    {
                        _transcript.Add(new TranscriptEntry(EntryKind.Assistant, reply));
                    }
                    AddOutcome(assistant);
                    break;
                case ToolResultMessage result:
                    AddResult(result);
                    break;
            }
        }
    }

    /// <summary>
    /// Submit handles Enter. Idle: starts a run (returns the prompt and true;
    /// the caller launches the loop under the new RunId). Running: queues the
    /// text as steering, echoes it, and returns false. Blank input is ignored.
    /// Any submit disarms Ctrl+C.
    ///
    /// slash, when given, expands a "/name" line first: the transcript shows what
    /// was typed, and the expanded text is what runs or is queued. An unknown
    /// command shows its error and nothing runs. An action such as /model has been
    /// carried out by then, also during a run, and shows its status. pigo starts the run and then
    /// aborts it (abortStartedRun), and sends "/name" typed during a run to the
    /// model unexpanded.
    /// </summary>
    public bool Submit(string input, out string prompt, SlashRegistry? slash = null)
    {
        CtrlCArmed = false;
        prompt = input.Trim();
        if (prompt.Length == 0)
        {
            return false;
        }
        _transcript.Add(new TranscriptEntry(EntryKind.User, prompt));
        if (slash?.Resolve(prompt) is { } resolved)
        {
            if ((resolved.Error ?? resolved.Status) is { } notice)
            {
                AddNotice(notice);
                prompt = "";
                return false;
            }
            prompt = resolved.Prompt;
        }
        if (Running)
        {
            lock (_steeringLock)
            {
                _steering.Add(prompt);
            }
            prompt = "";
            return false;
        }
        RunId++;
        Running = true;
        return true;
    }

    /// <summary>AddNotice shows a local message; it is never sent to the model.</summary>
    public void AddNotice(string text) => _transcript.Add(new TranscriptEntry(EntryKind.System, text));

    /// <summary>
    /// DrainSteering returns and clears the queued steering messages. The loop
    /// calls it from its own thread between turns, hence the lock: Go's version
    /// reads the slice from the loop goroutine while Update appends to it.
    /// </summary>
    public IReadOnlyList<string> DrainSteering()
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
            _transcript.Add(new TranscriptEntry(EntryKind.System, "^C interrupt — stopping run"));
            return CtrlCAction.Interrupt;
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
        switch (ev)
        {
            case MessageUpdateEvent { Message: AssistantMessage assistant }:
                UpsertStreamingAssistant(AssistantText(assistant));
                break;
            case TurnEndEvent turnEnd:
                // Finalize the streaming text, then surface any terminal error
                // and tool activity.
                UpsertStreamingAssistant(AssistantText(turnEnd.Message));
                FinalizeStreaming();
                AddOutcome(turnEnd.Message);
                foreach (var result in turnEnd.ToolResults)
                {
                    AddResult(result);
                }
                break;
        }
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
        FinalizeStreaming();
        Running = false;
        if (error is not null)
        {
            _transcript.Add(new TranscriptEntry(EntryKind.System, "error: " + error.Message));
        }
        return true;
    }

    // AddOutcome adds what follows a finished reply's text: its error, if it
    // failed, then its tool calls. Shared by live runs and Replay.
    private void AddOutcome(AssistantMessage message)
    {
        if (message.StopReason is StopReasons.Error or StopReasons.Aborted)
        {
            // Provider and transport failures ride turn_end as a terminal
            // message rather than failing the stream (FR-13), so surface
            // ErrorMessage here instead of silently returning to idle.
            var reason = message.ErrorMessage is { Length: > 0 } error ? error : message.StopReason;
            _transcript.Add(new TranscriptEntry(EntryKind.System, "error: " + reason));
        }
        foreach (var call in message.ToolCalls())
        {
            _transcript.Add(new TranscriptEntry(EntryKind.ToolCall, call.Name));
        }
    }

    private void AddResult(ToolResultMessage result) =>
        _transcript.Add(new TranscriptEntry(EntryKind.ToolResult, ContentText(result.Content)));

    private void UpsertStreamingAssistant(string text)
    {
        if (text.Length == 0)
        {
            return;
        }
        if (_transcript is [.., { Streaming: true } last])
        {
            _transcript[^1] = last with { Text = text };
            return;
        }
        _transcript.Add(new TranscriptEntry(EntryKind.Assistant, text, Streaming: true));
    }

    // FinalizeStreaming clears the flag so the next turn starts a new entry
    // rather than overwriting this one.
    private void FinalizeStreaming()
    {
        if (_transcript is [.., { Streaming: true } last])
        {
            _transcript[^1] = last with { Streaming = false };
        }
    }

    private static string AssistantText(AssistantMessage message) => ContentText(message.Content);

    private static string ContentText(IEnumerable<Content> content) =>
        string.Concat(content.OfType<TextContent>().Select(t => t.Text));
}
