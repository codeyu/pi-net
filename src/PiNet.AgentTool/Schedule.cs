// Reminders that the model sets for itself: "look at the build again in ten minutes"
// (#565, #573; Go: schedule_tool.go). They live as long as this pinet does.
//
// pigo looks at them only when a run is about to end. One that is due later waits until
// the user writes something, so "in ten minutes" never comes by itself. Here the front
// end looks at them while nothing runs, and starts a run.

using System.Globalization;
using System.Text.Json;

namespace PiNet.AgentTool;

/// <summary>ScheduledReminder is one reminder. Every is null for one that comes once.</summary>
public sealed record ScheduledReminder(string Id, string Text, DateTimeOffset SetAt, DateTimeOffset DueAt, TimeSpan? Every);

/// <summary>Schedule holds the reminders. The loop's thread sets them, the front end's looks for them.</summary>
public sealed class Schedule(TimeProvider? time = null)
{
    public const int LeastMinutes = 5;

    /// <summary>
    /// How often repeating reminders come without a word from the user. Each costs a
    /// request with the whole conversation, and the user may have gone home.
    /// </summary>
    public const int MostAlone = 10;

    internal const int MostReminders = 20;

    private readonly Lock _lock = new();
    private readonly List<ScheduledReminder> _reminders = [];
    private int _last;
    private int _alone;

    internal TimeProvider Time { get; } = time ?? TimeProvider.System;

    /// <summary>The time here, for the user and the model.</summary>
    public DateTimeOffset Now => Time.GetLocalNow();

    /// <summary>All that are still to come, in the order they were set.</summary>
    public IReadOnlyList<ScheduledReminder> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _reminders];
            }
        }
    }

    /// <summary>Whether repeating reminders wait until the user writes again.</summary>
    public bool Waits
    {
        get
        {
            lock (_lock)
            {
                return _alone >= MostAlone;
            }
        }
    }

    /// <summary>Whether TakeDue would return something.</summary>
    public bool IsDue
    {
        get
        {
            lock (_lock)
            {
                return Due().Any();
            }
        }
    }

    internal ScheduledReminder Add(string text, DateTimeOffset dueAt, TimeSpan? every)
    {
        lock (_lock)
        {
            if (_reminders.Count == MostReminders)
            {
                throw new ArgumentException($"there are {MostReminders} reminders already; delete one first");
            }
            var reminder = new ScheduledReminder($"reminder-{++_last}", text, Now, dueAt, every);
            _reminders.Add(reminder);
            return reminder;
        }
    }

    /// <summary>Remove deletes a reminder; false when there is none with this id.</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            return _reminders.RemoveAll(r => r.Id == id) > 0;
        }
    }

    /// <summary>
    /// TakeDue returns the reminders that are due. One that comes once is gone then. A
    /// repeating one comes again after its interval, counted from now: after a night with
    /// the computer asleep it comes once, not for every time it missed.
    /// </summary>
    public IReadOnlyList<ScheduledReminder> TakeDue()
    {
        lock (_lock)
        {
            List<ScheduledReminder> due = [.. Due()];
            foreach (var reminder in due)
            {
                var at = _reminders.IndexOf(reminder);
                if (reminder.Every is { } every)
                {
                    _reminders[at] = reminder with { DueAt = Now + every };
                }
                else
                {
                    _reminders.RemoveAt(at);
                }
            }
            _alone += due.Any(r => r.Every is not null) ? 1 : 0;
            return due;
        }
    }

    /// <summary>UserWrote says that somebody is there.</summary>
    public void UserWrote()
    {
        lock (_lock)
        {
            _alone = 0;
        }
    }

    private IEnumerable<ScheduledReminder> Due() => _reminders.Where(r => r.DueAt <= Now && (r.Every is null || _alone < MostAlone));

    /// <summary>Tools are the tools that set, list and delete reminders.</summary>
    public IReadOnlyList<IAgentTool> Tools() => [new ScheduleCreateTool(this), new ScheduleListTool(this), new ScheduleDeleteTool(this)];

    /// <summary>When is a time as the user and the model read it.</summary>
    public static string When(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Describe is a reminder on one line.</summary>
    public string Describe(ScheduledReminder r) =>
        $"{r.Id}  {(r.Every is null || !Waits ? When(r.DueAt.ToOffset(Now.Offset)) : "waits until the user writes")}{(r.Every is { } every ? $", every {every.TotalMinutes:0} minutes" : "")}: {r.Text}";
}

/// <summary>ScheduleTool is what the three tools share; -p has none of them, because it ends when the answer is there.</summary>
public abstract class ScheduleTool(string schema) : IAgentTool
{
    /// <inheritdoc/>
    public abstract string Name { get; }

    /// <inheritdoc/>
    public abstract string Description { get; }

    /// <inheritdoc/>
    public JsonElement Schema { get; } = JsonSerializer.Deserialize<JsonElement>(schema);

    /// <inheritdoc/>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    /// <inheritdoc/>
    public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentToolResult([new TextContent(Run(args))]));

    private protected abstract string Run(JsonElement args);
}

internal sealed class ScheduleCreateTool(Schedule schedule) : ScheduleTool($$"""
    {
      "type": "object",
      "properties": {
        "text": {"type": "string", "description": "What to do then. Write it so that it can be understood without this conversation."},
        "in_minutes": {"type": "integer", "description": "Once, so many minutes from now."},
        "at": {"type": "string", "description": "Once, at this time of the user's computer: 2026-09-30 15:00. With an offset (2026-09-30T15:00:00+09:00) or Z, the time there."},
        "every_minutes": {"type": "integer", "description": "Again and again, at least {{Schedule.LeastMinutes}} minutes apart."}
      },
      "required": ["text"],
      "additionalProperties": false
    }
    """)
{
    private const int MostMinutes = 60 * 24 * 31;

    private static readonly string[] Local = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"];

    private static readonly string[] WithOffset = ["yyyy-MM-dd HH:mmK", "yyyy-MM-dd HH:mm:ssK", "yyyy-MM-ddTHH:mmK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"];

    public override string Name => "schedule_create";

    public override string Description =>
        "Set a reminder for yourself, for when the user wants something done later or again and again. When it is due and nothing else is going on, you get its text and can work. " +
        "Give exactly one of in_minutes, at and every_minutes. It is not for waiting on a background command: you are told when one ends. " +
        "Reminders are gone when the user closes pinet; tell the user so.";

    private protected override string Run(JsonElement args)
    {
        var text = args.GetProperty("text").GetString()!.Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("text is empty");
        }
        string? at = null;
        int? minutes = null, every = null;
        foreach (var p in args.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null))
        {
            switch (p.Name)
            {
                case "at": at = p.Value.GetString()!.Trim(); break;
                case "in_minutes": minutes = p.Value.GetInt32(); break;
                case "every_minutes": every = p.Value.GetInt32(); break;
            }
        }
        var now = schedule.Now;
        ScheduledReminder reminder;
        switch (at, minutes, every)
        {
            case (null, { } m, null):
                reminder = schedule.Add(text, now.AddMinutes(InRange("in_minutes", m, 1)), null);
                break;
            case (null, null, { } m):
                var interval = TimeSpan.FromMinutes(InRange("every_minutes", m, Schedule.LeastMinutes));
                reminder = schedule.Add(text, now + interval, interval);
                break;
            case ({ } time, null, null):
                var due = Parse(time, schedule.Time.LocalTimeZone);
                if (due <= now)
                {
                    throw new ArgumentException($"{time} is over: it is {Schedule.When(now)} now");
                }
                reminder = schedule.Add(text, due, null);
                break;
            default:
                throw new ArgumentException("give exactly one of in_minutes, at and every_minutes");
        }
        return $"It is {Schedule.When(now)} now. Set: {schedule.Describe(reminder)}";
    }

    private static int InRange(string name, int minutes, int least) => minutes >= least && minutes <= MostMinutes ? minutes
        : throw new ArgumentException($"{name} must be from {least} to {MostMinutes}");

    private static DateTimeOffset Parse(string text, TimeZoneInfo here)
    {
        if (DateTime.TryParseExact(text, Local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            // The clocks go forward: this time does not exist. They go back: it comes twice, and the first is meant.
            return here.IsInvalidTime(local) ? throw new ArgumentException($"{text} does not exist: the clocks are put forward then")
                : new DateTimeOffset(local, here.IsAmbiguousTime(local) ? here.GetAmbiguousTimeOffsets(local).Max() : here.GetUtcOffset(local));
        }
        return DateTimeOffset.TryParseExact(text, WithOffset, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time
            : throw new ArgumentException($"at must look like 2026-09-30 15:00, not \"{text}\"");
    }
}

internal sealed class ScheduleListTool(Schedule schedule) : ScheduleTool("""{"type": "object", "properties": {}, "additionalProperties": false}""")
{
    public override string Name => "schedule_list";

    public override string Description => "List your reminders, with the time now.";

    private protected override string Run(JsonElement args) =>
        $"It is {Schedule.When(schedule.Now)} now. " + (schedule.All is { Count: > 0 } all ? string.Join('\n', all.Select(schedule.Describe).Prepend("Reminders:")) : "There are no reminders.");
}

internal sealed class ScheduleDeleteTool(Schedule schedule) : ScheduleTool("""
    {"type": "object", "properties": {"id": {"type": "string", "description": "reminder-1, for example."}}, "required": ["id"], "additionalProperties": false}
    """)
{
    public override string Name => "schedule_delete";

    public override string Description => "Delete one of your reminders, for example a repeating one that has done its work. One that comes once is deleted by itself when it is due.";

    private protected override string Run(JsonElement args)
    {
        var id = args.GetProperty("id").GetString()!;
        return schedule.Remove(id) ? $"deleted {id}" : throw new ArgumentException($"there is no reminder \"{id}\"; schedule_list lists them");
    }
}
