// RunReader decides what a user sees of a run. The TUI and the REPL both show
// runs through it and only choose how it looks; pigo has the same decisions once
// per front end, and they differ: its REPL shows a tool call after the tool has
// finished, its TUI when it starts.

using System.Text.Json;
using PiNet.AgentCore;

namespace PiNet.Cli;

/// <summary>IRunView is what a front end draws. All calls come from one thread at a time.</summary>
internal interface IRunView
{
    /// <summary>The reply's text so far: always the whole text, not what was added to it.</summary>
    void Reply(string text);

    /// <summary>The reply is complete; the next Reply belongs to another one.</summary>
    void ReplyDone();

    void ToolStarted(string id, string label);

    /// <summary>A tool finished. Tools can run side by side, so this may not be the one started last.</summary>
    void ToolEnded(string id, string name, string text, bool isError);

    /// <summary>
    /// The user must decide whether a tool call may run. what is the call in full.
    /// The run waits until answer is set, or until it is cancelled.
    /// </summary>
    void Ask(string tool, string what, TaskCompletionSource<ToolApproval> answer);

    /// <summary>A line from pinet itself, such as "error: …".</summary>
    void Notice(string text);
}

/// <summary>RunReader turns the events of a run, or the messages of a stored one, into calls on a view.</summary>
internal sealed class RunReader(IRunView view)
{
    internal const string NoTextNotice = "the model sent an empty reply; check that --model and --base-url belong together";

    private const int MaxLabel = 120;

    // Some models escape every character that is not ASCII; the user wants to read them.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The tool calls of the current turn already shown as started and as ended.
    private readonly List<string> _started = [];
    private readonly List<string> _ended = [];

    /// <summary>Apply shows one event of a live run.</summary>
    public void Apply(AgentEvent ev)
    {
        switch (ev)
        {
            case MessageUpdateEvent { Message: AssistantMessage partial }:
                ShowText(partial);
                break;
            case MessageEndEvent { Message: AssistantMessage message }:
                ShowText(message); // before its tools start
                break;
            case CompactionStartEvent start:
                view.Notice($"summarizing older messages to make room (~{start.Tokens} tokens in use) …");
                break;
            case CompactionEndEvent { Error: { } error }:
                view.Notice("error: older messages were not summarized, nothing has changed: " + error);
                break;
            case CompactionEndEvent { Summarized: 0 } end:
                view.Notice($"nothing to summarize: all messages are recent (~{end.TokensBefore} tokens in use)");
                break;
            case CompactionEndEvent end:
                view.Notice($"{end.Summarized} messages summarized, the last {end.Kept} kept: ~{end.TokensBefore} → ~{end.TokensAfter} tokens");
                break;
            case ToolApprovalEvent question:
                view.Ask(question.ToolName, Approvals.Describe(question.ToolName, question.Args), question.Answer);
                break;
            case ToolExecutionStartEvent start:
                _started.Add(start.ToolCallId);
                view.ToolStarted(start.ToolCallId, Label(start.ToolName, start.Args as JsonElement? ?? default));
                break;
            // A call that is refused (unknown tool, bad arguments) ends without
            // having started. It waits for the end of the turn, which has the call.
            case ToolExecutionEndEvent end when _started.Contains(end.ToolCallId):
                _ended.Add(end.ToolCallId);
                view.ToolEnded(end.ToolCallId, end.ToolName, ContentText(end.Result.Content), end.IsError);
                break;
            case TurnEndEvent turn:
                ShowText(turn.Message);
                view.ReplyDone();
                ShowOutcome(turn.Message);
                foreach (var call in turn.Message.ToolCalls())
                {
                    if (!_started.Remove(call.Id))
                    {
                        view.ToolStarted(call.Id, Label(call.Name, call.Arguments));
                    }
                }
                foreach (var result in turn.ToolResults)
                {
                    if (!_ended.Remove(result.ToolCallId))
                    {
                        ShowResult(result);
                    }
                }
                break;
        }
    }

    /// <summary>Reset forgets an unfinished turn: an interrupted run has no last TurnEndEvent.</summary>
    public void Reset()
    {
        _started.Clear();
        _ended.Clear();
    }

    /// <summary>Replay shows a stored assistant message, tool result or compaction as a live run would have.</summary>
    public void Replay(Message message)
    {
        switch (message)
        {
            case AssistantMessage assistant:
                ShowText(assistant);
                view.ReplyDone();
                ShowOutcome(assistant);
                foreach (var call in assistant.ToolCalls())
                {
                    view.ToolStarted(call.Id, Label(call.Name, call.Arguments));
                }
                break;
            case ToolResultMessage result:
                ShowResult(result);
                break;
            case CompactionMessage:
                view.Notice("the model has only a summary of the messages above");
                break;
        }
    }

    private void ShowText(AssistantMessage message)
    {
        if (ContentText(message.Content) is { Length: > 0 } text)
        {
            view.Reply(text);
        }
    }

    private void ShowResult(ToolResultMessage result) =>
        view.ToolEnded(result.ToolCallId, result.ToolName, ContentText(result.Content), result.IsError);

    // Provider and transport failures ride turn_end as a terminal message rather
    // than failing the stream (FR-13). Without this, the user would be back at the
    // prompt with no word of what happened.
    private void ShowOutcome(AssistantMessage message)
    {
        if (message.StopReason is StopReasons.Error or StopReasons.Aborted)
        {
            view.Notice("error: " + (message.ErrorMessage is { Length: > 0 } error ? error : message.StopReason));
        }
        else if (message.StopReason == StopReasons.EndTurn && message.Content.Count == 0)
        {
            view.Notice(NoTextNotice);
        }
    }

    /// <summary>Label is a tool call on one line: its name and its arguments (Go: ToolCallLabel).</summary>
    internal static string Label(string name, JsonElement arguments)
    {
        var args = arguments.ValueKind == JsonValueKind.Undefined ? "" : Approvals.Visible(ReadableJson(arguments));
        return args is "" or "{}" or "null" ? name : name + " " + OneLine(args);
    }

    internal static string ReadableJson(JsonElement json) => JsonSerializer.Serialize(json, Readable);

    /// <summary>OneLine is the first line of text, at most 120 characters, with "…" when there is more.</summary>
    internal static string OneLine(string text)
    {
        var line = text.Trim();
        var end = line.IndexOf('\n') is var i and >= 0 ? i : line.Length;
        if (end > MaxLabel)
        {
            // Not between the halves of an emoji (pigo cuts bytes, also inside a
            // Chinese character).
            end = char.IsHighSurrogate(line[MaxLabel - 1]) ? MaxLabel - 1 : MaxLabel;
        }
        return end == line.Length ? line : line[..end].TrimEnd() + " …";
    }

    internal static string ContentText(IEnumerable<Content> content) =>
        string.Concat(content.OfType<TextContent>().Select(t => t.Text));
}
