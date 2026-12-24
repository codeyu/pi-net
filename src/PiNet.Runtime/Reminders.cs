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

    private const string SkillsAbout = "skills";

    /// <summary>What a reminder is about that wants the model to go on; see <see cref="AsUserMessage"/>.</summary>
    public const string NotDone = "not-done";

    /// <summary>What a reminder is about that repeats the user's goal.</summary>
    public const string Goal = "goal";

    /// <summary>What a reminder is about that the model has set for itself.</summary>
    public const string Scheduled = "schedule";

    /// <summary>AsUserMessage is how the model sees a reminder. All protocols have user messages; system messages in the middle, only some.</summary>
    internal static UserMessage AsUserMessage(ReminderMessage reminder) => new([new TextContent(
        "<system-reminder>\nThis is from pinet, the program you run in, not from the user. " +
        (reminder.About == Goal ? "It is about the goal that the user has set.\n\n"
            : reminder.About == NotDone
            // It must know when the check runs: told to "go on until it passes", a model
            // rewrote one file again and again and waited for a result.
            ? "The user has set up a check of your work. It runs each time you finish, and just now it did not pass. " +
              "Correct what it says, once, and then finish with a short answer: the check runs again by itself. If you cannot correct it, say why.\n\n"
            : reminder.About == Scheduled ? "You have set this for yourself earlier, with schedule_create, and now it is due. The user has not written anything and may not be there. Do what it says.\n\n"
            : "It tells you about a change; it is not a request, and needs no answer.\n\n") + reminder.Text + "\n</system-reminder>")]);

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

    /// <summary>Due takes the reminders of the model that are due, as one message; null when there are none.</summary>
    public static ReminderMessage? Due(Schedule schedule)
    {
        if (schedule.TakeDue() is not { Count: > 0 } due)
        {
            return null;
        }
        var lines = due.Select(r => $"{r.Id}, set at {Schedule.When(r.SetAt)}{(r.Every is { } every ? $", every {every.TotalMinutes:0} minutes" : "")}: {r.Text}");
        return new(Scheduled, string.Join('\n', lines) + $"\nIt is {Schedule.When(schedule.Now)} now."
            + (schedule.Waits ? $" The user has written nothing for {Schedule.MostAlone} times, so repeating reminders now wait until the user writes again." : ""));
    }

    /// <summary>
    /// Skills lists the skills the model can load: at the beginning, when the list is
    /// another one (a resumed session), and when it was summarized away. Then it also
    /// names the skills whose instructions went with it.
    /// </summary>
    public static ReminderSource Skills(SkillTool tool) => context =>
    {
        var messages = context.Messages;
        if (tool.Offered.Count == 0 || !context.Tools.Any(t => t.Name == SkillTool.ToolName))
        {
            return null;
        }
        var marker = Compaction.LastMarker(messages);
        var shown = messages.FindLastIndex(m => m is ReminderMessage { About: SkillsAbout });
        if (shown > marker && ((ReminderMessage)messages[shown]).Text.StartsWith(tool.List, StringComparison.Ordinal))
        {
            return null;
        }
        // Those of an earlier summary were named then.
        var before = marker < 0 ? [] : Loaded(messages.Take(marker).Skip(Compaction.LastMarker(messages[..marker]) + 1));
        var lost = before.Except(Loaded(messages.Skip(marker + 1))).ToList();
        return new(SkillsAbout, tool.List + (lost.Count == 0 ? "" :
            $"\nYou had loaded {string.Join(", ", lost)}. The instructions were in the messages that are now summarized; if you still need them, load them again."));
    };

    private static List<string> Loaded(IEnumerable<Message> messages) =>
        [.. messages.OfType<ToolResultMessage>().Where(r => r is { ToolName: SkillTool.ToolName, IsError: false })
            .Select(r => Details<SkillDetails>(r)?.Name).OfType<string>()];

    private static int Unfinished(ToolResultMessage result) => Details<TodoDetails>(result)?.Todos?.Count(t => t.IsOpen) ?? 0;

    // Details are an object in a live run and JSON in a stored one.
    private static T? Details<T>(ToolResultMessage result) where T : class
    {
        try
        {
            return result.Details is JsonElement json ? json.Deserialize<T>() : result.Details as T;
        }
        catch (JsonException)
        {
            return null; // a damaged file
        }
    }

    private static string OneLine(string command)
    {
        const int Most = 200;
        var line = command.Trim().ReplaceLineEndings(" ");
        return line.Length <= Most ? line : line[..Most] + "…";
    }
}
