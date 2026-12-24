// Tells the model what has changed without anybody saying so (US-002, #248; Go:
// internal/runtime/reminder.go): a background command has ended, the task list is no
// longer in sight.
//
// pigo adds its reminders to a copy of the messages, for one request, and does so
// before every request. Here a reminder is sent once, when there is something new, and
// stays in the conversation. Claude's models since Opus 5.5 refuse thinking when what
// came before it has changed, and a reminder that disappears is such a change.

using System.Text.Json;

namespace PiNet.Runtime;

/// <summary>
/// ReminderSource is asked before every request, and answers null when it has nothing
/// new. What it returns is added to the conversation.
/// </summary>
public delegate ReminderMessage? ReminderSource(AgentContext context);

/// <summary>Reminders are the sources that pinet has.</summary>
public static class Reminders
{
    // Replies without a word about the task list, after which it is shown again.
    internal const int TodoSilence = 10;

    private const string TodoName = "todo";

    /// <summary>AsUserMessage is how the model sees a reminder. All protocols have user messages; system messages in the middle, only some.</summary>
    internal static UserMessage AsUserMessage(ReminderMessage reminder) => new([new TextContent(
        "<system-reminder>\nThis is from pinet, the program you run in, not from the user. " +
        "It tells you about a change; it is not a request, and needs no answer.\n\n" + reminder.Text + "\n</system-reminder>")]);

    /// <summary>
    /// Todo shows the model its task list again, when tasks are open and it was
    /// summarized away or has not been touched for a while. (pigo: before every
    /// request.) The list is taken from the conversation, there is no other copy.
    /// </summary>
    public static ReminderMessage? Todo(AgentContext context)
    {
        var messages = context.Messages;
        var last = messages.FindLastIndex(m => m is ToolResultMessage { ToolName: TodoName, IsError: false });
        if (last < 0 || !context.Tools.Any(t => t.Name == TodoName) || Unfinished((ToolResultMessage)messages[last]) is not (> 0 and var open))
        {
            return null;
        }
        var seen = Math.Max(last, messages.FindLastIndex(m => m is ReminderMessage { About: TodoName }));
        if (seen > Compaction.LastMarker(messages) && messages.Skip(seen).Count(m => m is AssistantMessage) < TodoSilence)
        {
            return null;
        }
        return new(TodoName, $"Your task list has {open} open {(open == 1 ? "task" : "tasks")}:\n{((ToolResultMessage)messages[last]).Content.ContentToText()}\n"
            + "Keep it up to date with the todo tool. If it no longer matters, send an empty list.");
    }

    /// <summary>Jobs says which background commands have ended, unless the model has seen it.</summary>
    public static ReminderSource Jobs(BashJobs jobs) => _ =>
        jobs.All.Where(j => j.TakeEnd()).Select(j => $"The background command {j.Id} has ended ({j.Status}): {OneLine(j.Command)}").ToList() is { Count: > 0 } ended
            ? new("jobs", string.Join('\n', ended) + "\nbash_output returns what it wrote.") : null;

    // Details are an object in a live run and JSON in a stored one.
    private static int Unfinished(ToolResultMessage result)
    {
        try
        {
            var details = result.Details is JsonElement json ? json.Deserialize<TodoDetails>() : result.Details as TodoDetails;
            return details?.Todos?.Count(t => t.IsOpen) ?? 0;
        }
        catch (JsonException)
        {
            return 0; // a damaged file
        }
    }

    private static string OneLine(string command)
    {
        const int Most = 200;
        var line = command.Trim().ReplaceLineEndings(" ");
        return line.Length <= Most ? line : line[..Most] + "…";
    }
}
