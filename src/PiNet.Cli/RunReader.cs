// RunReader decides what a user sees of a run. The TUI and the REPL both show
// runs through it and only choose how it looks; pigo has the same decisions once
// per front end, and they differ: its REPL shows a tool call after the tool has
// finished, its TUI when it starts.

using System.Text.Json;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>IRunView is what a front end draws. All calls come from one thread at a time.</summary>
internal interface IRunView
{
    /// <summary>The reply's text so far: always the whole text, not what was added to it.</summary>
    void Reply(string text);

    /// <summary>The reply is complete; the next Reply belongs to another one.</summary>
    void ReplyDone();

    /// <summary>A tool starts. label is the call on one line, detail its arguments in full.</summary>
    void ToolStarted(string id, string label, string detail);

    /// <summary>
    /// The sub-agent of a tool that is still running starts its calls-th tool. task is
    /// what it works on, label that call on one line.
    /// </summary>
    void SubAgentCall(string id, string task, int calls, string label);

    /// <summary>
    /// A tool finished. Tools can run side by side, so this may not be the one
    /// started last; the name of a sub-agent's tool has its task. isDiff: text ends with a diff.
    /// </summary>
    void ToolEnded(string id, string name, string text, bool isError, bool isDiff);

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

    // What the tools that have sub-agents are about, and how many calls those made.
    private readonly Dictionary<string, (string Task, int Calls)> _subAgents = [];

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
            case HookEvent hook:
                view.Notice(HookLine(hook));
                break;
            case GoalEvent goal:
                view.Notice($"goal {goal.Status}: {Approvals.Visible(goal.Text)}");
                break;
            case WaitEvent wait:
                view.Notice(WaitLine(wait));
                break;
            case ReminderEvent reminder:
                ShowReminder(reminder.Message);
                break;
            case ToolApprovalEvent question:
                view.Ask(question.ToolName, Approvals.Describe(question.ToolName, question.Args), question.Answer);
                break;
            case ToolExecutionStartEvent start:
                _started.Add(start.ToolCallId);
                _subAgents.Remove(start.ToolCallId);
                if (start.ToolName == "task")
                {
                    _subAgents[start.ToolCallId] = (OneLine(Approvals.Visible(Approvals.Text(start.Args as JsonElement? ?? default, "description") ?? "")), 0);
                }
                ShowCall(start.ToolCallId, start.ToolName, start.Args as JsonElement? ?? default);
                break;
            case ToolExecutionUpdateEvent { PartialResult.Details: SubAgentProgress of } update:
                ShowSubAgent(update.ToolCallId, of.Event);
                break;
            // A call that is refused (unknown tool, bad arguments) ends without
            // having started. It waits for the end of the turn, which has the call.
            case ToolExecutionEndEvent end when _started.Contains(end.ToolCallId):
                _ended.Add(end.ToolCallId);
                view.ToolEnded(end.ToolCallId, _subAgents.TryGetValue(end.ToolCallId, out var sub) ? $"{end.ToolName} [{sub.Task}]" : end.ToolName, ContentText(end.Result.Content), end.IsError, HasDiff(end.Result.Details));
                break;
            case TurnEndEvent turn:
                ShowText(turn.Message);
                view.ReplyDone();
                ShowOutcome(turn.Message);
                foreach (var call in turn.Message.ToolCalls())
                {
                    if (!_started.Remove(call.Id))
                    {
                        ShowCall(call.Id, call.Name, call.Arguments);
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

    // Of a sub-agent the user sees which tools it uses, and its questions. What it
    // writes meanwhile is not for the user; its report is the result of the call.
    private void ShowSubAgent(string id, AgentEvent ev)
    {
        var (task, calls) = _subAgents.GetValueOrDefault(id, ("", 0));
        switch (ev)
        {
            case HookEvent hook:
                view.Notice($"[{task}] {HookLine(hook)}");
                break;
            case WaitEvent wait:
                view.Notice($"[{task}] {WaitLine(wait)}");
                break;
            case ToolApprovalEvent question:
                view.Ask(question.ToolName, $"(sub-agent: {task})\n{Approvals.Describe(question.ToolName, question.Args)}", question.Answer);
                break;
            case ToolExecutionStartEvent start:
                _subAgents[id] = (task, calls + 1);
                view.SubAgentCall(id, task, calls + 1, Label(start.ToolName, start.Args as JsonElement? ?? default));
                break;
        }
    }

    /// <summary>Replay shows a stored assistant message, tool result, reminder or compaction as a live run would have.</summary>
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
                    ShowCall(call.Id, call.Name, call.Arguments);
                }
                break;
            case ToolResultMessage result:
                ShowResult(result);
                break;
            case ReminderMessage reminder:
                ShowReminder(reminder);
                break;
            case CompactionMessage:
                view.Notice("the model has only a summary of the messages above");
                break;
        }
    }

    // The first line says what it is about; the rest is for the model.
    private void ShowReminder(ReminderMessage reminder) => view.Notice(
        // In full: nobody has typed what the agent begins to work on.
        reminder.About == Reminders.Scheduled ? "due now: " + Approvals.Visible(reminder.Text) : ReminderLine(reminder));

    internal static string ReminderLine(ReminderMessage reminder) => "told the model: " + OneLine(Approvals.Visible(reminder.Text)).TrimEnd(' ', '…', ':');

    /// <summary>HookLine is what a hook says: its first lines, for the model has them all.</summary>
    internal static string HookLine(HookEvent hook)
    {
        const int Lines = 5;
        var lines = Approvals.Visible(hook.Text).ReplaceLineEndings("\n").Split('\n');
        return $"{hook.Hook} hook ({OneLine(Approvals.Visible(hook.Command))}): {string.Join('\n', lines.Take(Lines))}" + (lines.Length > Lines ? $"\n… {lines.Length - Lines} more lines" : "");
    }

    private static string WaitLine(WaitEvent wait) =>
        $"trying again in {Math.Ceiling(wait.Wait.TotalSeconds)} seconds: {OneLine(Approvals.Visible(wait.Reason))}";

    private void ShowText(AssistantMessage message)
    {
        if (ContentText(message.Content) is { Length: > 0 } text)
        {
            view.Reply(text);
        }
    }

    private void ShowResult(ToolResultMessage result) =>
        view.ToolEnded(result.ToolCallId, result.ToolName, ContentText(result.Content), result.IsError, HasDiff(result.Details));

    private void ShowCall(string id, string name, JsonElement arguments) => view.ToolStarted(id, Label(name, arguments), Detail(arguments));

    // Details are an object in a live run and JSON in a stored one.
    private static bool HasDiff(object? details) =>
        details is EditDetails || (details is JsonElement { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("diff", out _));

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

    // The argument that says what a call is about, as text: "read a.txt" (Go: primaryArg).
    private static readonly Dictionary<string, string> MainArgument = new()
    {
        ["bash"] = "command", ["read"] = "path", ["write"] = "path", ["edit"] = "path", ["grep"] = "pattern", ["find"] = "glob",
        ["bash_output"] = "bash_id", ["kill_bash"] = "bash_id",
        ["webfetch"] = "url", ["websearch"] = "query", ["skill"] = "name", ["task"] = "description", ["goal"] = "status", ["schedule_create"] = "text", ["schedule_delete"] = "id",
        ["memory_search"] = "query", ["session_search"] = "query", ["memory_save"] = "name", ["memory_delete"] = "name",
    };

    // Too long for one line; Detail has them, and an edit's result shows its diff.
    private static readonly string[] LongArguments = ["content", "old_string", "new_string", "prompt", "summary", "text"];

    /// <summary>
    /// Label is a tool call on one line: its name, its main argument and the others
    /// as JSON (Go: ToolCallLabel). A tool not known here has them all as JSON.
    /// </summary>
    internal static string Label(string name, JsonElement arguments)
    {
        if (name == "todo")
        {
            return name; // the result shows the list
        }
        if (arguments.ValueKind == JsonValueKind.Object && MainArgument.TryGetValue(name, out var main)
            && arguments.TryGetProperty(main, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var rest = arguments.EnumerateObject().Where(p => p.Name != main && !LongArguments.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value);
            return $"{name} {OneLine(Approvals.Visible(value.GetString()!))}"
                + (rest.Count > 0 ? " " + OneLine(Approvals.Visible(JsonSerializer.Serialize(rest, Readable))) : "");
        }
        var args = arguments.ValueKind == JsonValueKind.Undefined ? "" : Approvals.Visible(ReadableJson(arguments));
        return args is "" or "{}" or "null" ? name : name + " " + OneLine(args);
    }

    /// <summary>Detail is the arguments in full, one per line; text of several lines starts on its own.</summary>
    internal static string Detail(JsonElement arguments) => arguments.ValueKind != JsonValueKind.Object ? ""
        : Approvals.Visible(string.Join('\n', arguments.EnumerateObject().Select(p =>
        {
            var text = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()!.ReplaceLineEndings("\n") : ReadableJson(p.Value);
            return $"{p.Name}:{(text.Contains('\n') ? "\n" : " ")}{text}";
        })));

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
