// /goal: the agent works until it says that the goal is reached (#278; Go:
// internal/cli/goal/goal.go). In pigo only the REPL has it.
//
// Whenever the model stops, it is told to go on, until it calls the goal tool. Limits end
// that: a model that only talks, one that never finishes, and the tokens the user allows.

using System.Globalization;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

internal enum GoalStatus
{
    None,
    Active,
    Paused,
    Complete,
    Blocked,
}

/// <summary>
/// Goals has the goal of a session. The commands change it while no run is in progress and
/// a run changes it meanwhile, so it needs no lock. It is not saved.
/// </summary>
internal sealed class Goals
{
    // How often the model is told to go on, and how often in a row it can answer without
    // using a tool.
    internal const int MaxSentOn = 25;
    internal const int MaxIdle = 3;

    private const string How =
        "The user may not be there, so decide for yourself instead of asking. Check your work, by running it where you can. " +
        "When everything is done and checked, call the goal tool with \"complete\". " +
        "If you cannot go on without the user, call it with \"blocked\". Until you do, you will be told to go on.";

    private const string Usage = "usage: /goal <what to reach>, /goal --tokens 200k <what to reach>, /goal resume, /goal clear, or /goal to see how it stands";

    private readonly GoalTool _tool;

    // The prompt of the command, until its run begins. It can fail to: an image in it
    // cannot be read, for example.
    private string? _prompt;

    private int _sentOn;
    private int _idle;
    private bool _worked;
    private long _tokens;
    private AssistantMessage? _counted;

    public Goals() => _tool = new(Report);

    public string Objective { get; private set; } = "";

    public GoalStatus Status { get; private set; }

    /// <summary>What the model said at the end, or why it was paused.</summary>
    public string Reason { get; private set; } = "";

    /// <summary>How many tokens it may use, 0 for any number.</summary>
    public long Limit { get; private set; }

    /// <summary>What its runs have used since /goal or /goal resume, with their sub-agents and summaries.</summary>
    public long Tokens => Interlocked.Read(ref _tokens);

    /// <summary>
    /// ToolsWith is tools and, from the first goal on, the goal tool. It stays when the
    /// goal is done: the tools come first in every request, and another list would make
    /// the provider's cache of all that follows useless.
    /// </summary>
    public IReadOnlyList<IAgentTool> ToolsWith(IReadOnlyList<IAgentTool> tools) => Status == GoalStatus.None ? tools : [.. tools, _tool];

    /// <summary>Begin says whether question is the one of /goal, so that its run is on the goal.</summary>
    public bool Begin(UserMessage question)
    {
        var mine = _prompt is not null && RunReader.ContentText(question.Content).Contains(_prompt, StringComparison.Ordinal);
        if (mine)
        {
            (Status, Reason, _sentOn, _idle, _worked) = (GoalStatus.Active, "", 0, 0, false);
            Interlocked.Exchange(ref _tokens, 0);
        }
        return mine;
    }

    /// <summary>Settle is called at the end of a run. A goal that is still active was interrupted, or a request failed.</summary>
    public void Settle()
    {
        if (Status == GoalStatus.Active)
        {
            (Status, Reason) = (GoalStatus.Paused, "the run was interrupted or failed");
        }
    }

    /// <summary>Observe counts what the messages of the run do not say: sub-agents and summaries.</summary>
    public void Observe(AgentEvent ev)
    {
        var usage = ev switch
        {
            ToolExecutionUpdateEvent { PartialResult.Details: SubAgentProgress { Event: TurnEndEvent turn } } => turn.Message.Usage,
            ToolExecutionUpdateEvent { PartialResult.Details: SubAgentProgress { Event: CompactionEndEvent end } } => end.Usage,
            CompactionEndEvent end => end.Usage,
            _ => null,
        };
        Count(usage);
    }

    /// <summary>What the user is told when a run on the goal begins.</summary>
    public string Started(bool asks) =>
        $"working on the goal{(Limit > 0 ? $", with up to {Number(Limit)} tokens" : "")}. Ctrl+C pauses it, /goal resume goes on"
        + (asks ? ". pinet still asks before it runs a command or changes a file; /trust on stops that for this folder" : "");

    /// <summary>
    /// AfterTurnAsync is the run's ShouldStopAfterTurn. pigo looks at the limit only when the
    /// model stops, so a model that keeps using tools goes on far beyond it.
    /// </summary>
    public async ValueTask<bool> AfterTurnAsync(AgentContext context, EmitFunc emit, CancellationToken ct)
    {
        if (CountLast(context) is not { } reply)
        {
            return false;
        }
        _worked |= reply.ToolCalls().Any();
        if (Status != GoalStatus.Active || Limit == 0)
        {
            return false;
        }
        var why = reply.Usage is null or { InputTokens: 0, OutputTokens: 0 }
            ? "the provider does not say how many tokens a request takes, so the limit cannot be kept. /goal without --tokens has none"
            : Tokens >= Limit ? $"it has used {Number(Tokens)} tokens, and the limit is {Number(Limit)}. /goal resume allows as many again" : null;
        if (why is null)
        {
            return false;
        }
        await PauseAsync(why, emit, ct);
        return true;
    }

    /// <summary>
    /// OnStop wraps the OnStop of a run on a goal. A Stop hook runs when the model says
    /// that the goal is reached, and if it is not content the goal is not. (pigo: the
    /// hook does not run then.)
    /// </summary>
    public Func<AgentContext, EmitFunc, CancellationToken, ValueTask<Message?>> OnStop(
        Func<AgentContext, EmitFunc, CancellationToken, ValueTask<Message?>>? hook) => async (context, emit, ct) =>
    {
        CountLast(context); // the reply with the goal tool is not followed by AfterTurnAsync
        if (Status == GoalStatus.Complete && hook is not null && await hook(context, emit, ct) is { } more)
        {
            (Status, Reason, _idle, _worked) = (GoalStatus.Active, "", 0, false);
            return more is ReminderMessage reminder ? reminder with { Text = reminder.Text + "\n\nWhen it is corrected, call the goal tool again." } : more;
        }
        if (Status != GoalStatus.Active)
        {
            if (Status is GoalStatus.Complete or GoalStatus.Blocked)
            {
                await emit(new GoalEvent(Name(Status), Reason), ct);
            }
            return null;
        }
        _idle = _worked ? 0 : _idle + 1;
        _worked = false;
        if (_idle == MaxIdle)
        {
            await PauseAsync($"the model answered {MaxIdle} times without doing anything. Perhaps it needs an answer from you; then /goal resume", emit, ct);
            return null;
        }
        if (_sentOn == MaxSentOn)
        {
            await PauseAsync($"the model stopped {MaxSentOn} times without reaching it. /goal resume goes on", emit, ct);
            return null;
        }
        _sentOn++;
        return Again("You stopped before the goal is reached.");
    };

    /// <summary>Remind repeats the goal when it was summarized away.</summary>
    public ReminderMessage? Remind(AgentContext context)
    {
        if (Status != GoalStatus.Active)
        {
            return null;
        }
        var messages = context.Messages;
        var marker = messages.FindLastIndex(m => m is CompactionMessage);
        var seen = messages.FindLastIndex(m => m switch
        {
            ReminderMessage reminder => reminder.About == Reminders.Goal,
            UserMessage user => RunReader.ContentText(user.Content).Contains(Objective, StringComparison.Ordinal),
            _ => false,
        });
        return seen > marker ? null : Again("Older messages were summarized. You are working on a goal.");
    }

    /// <summary>Add adds /goal. A goal is reached with tools.</summary>
    public void Add(SlashRegistry registry, bool hasTools) => registry.AddBuiltin(new SlashCommand(
        "goal", "work until a goal is reached: /goal <what to reach>", SlashCommandSource.Builtin, _ => "", IsAction: true, NeedsIdle: true)
    {
        ArgumentHint = "[--tokens 200k] <goal> | resume | clear",
        Ask = args => Run(args, hasTools),
    });

    // Run returns a prompt or a notice.
    private (string? Prompt, string Notice) Run(string args, bool hasTools)
    {
        switch (args)
        {
            case "":
                return (null, Describe());
            case "clear":
                (Objective, Status, _prompt) = ("", Status == GoalStatus.None ? GoalStatus.None : GoalStatus.Paused, null);
                return (null, "there is no goal now");
            case "pause" or "stop":
                return (null, "Ctrl+C pauses a goal while the agent works on it");
            case "resume" when Objective.Length == 0 || Status == GoalStatus.Complete:
                return (null, "there is no goal to go on with: " + Usage);
            case "resume":
                return (_prompt = $"Go on with this goal:\n\n{Objective}\n\n{How}", "");
        }
        if (!hasTools)
        {
            return (null, "a goal needs tools, and there are none (--no-tools)");
        }
        var (objective, limit) = (args, 0L);
        if (args.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries) is ["--tokens", ..])
        {
            var parts = args.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || ParseTokens(parts[1]) is not { } tokens)
            {
                return (null, Usage);
            }
            (objective, limit) = (parts[2], tokens);
        }
        else if (args.StartsWith("--", StringComparison.Ordinal))
        {
            return (null, Usage);
        }
        (Objective, Limit, Status, Reason) = (objective, limit, GoalStatus.Paused, "it has not begun");
        return (_prompt = $"Work on this goal until it is reached:\n\n{Objective}\n\n{How}", "");
    }

    internal static long? ParseTokens(string text)
    {
        var factor = char.ToLowerInvariant(text[^1]) switch { 'k' => 1_000, 'm' => 1_000_000, _ => 1 };
        return long.TryParse(factor == 1 ? text : text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 1_000_000_000 ? n * factor : null;
    }

    private string? Report(bool complete, string summary)
    {
        if (Status != GoalStatus.Active)
        {
            return "you are not working on a goal now";
        }
        (Status, Reason) = (complete ? GoalStatus.Complete : GoalStatus.Blocked, summary);
        return null;
    }

    private ReminderMessage Again(string why) => new(Reminders.Goal, $"{why} Go on with it:\n\n{Objective}\n\n{How}");

    private async ValueTask PauseAsync(string why, EmitFunc emit, CancellationToken ct)
    {
        (Status, Reason) = (GoalStatus.Paused, why);
        await emit(new GoalEvent(Name(Status), why), ct);
    }

    private AssistantMessage? CountLast(AgentContext context)
    {
        var reply = context.Messages.OfType<AssistantMessage>().LastOrDefault();
        if (!ReferenceEquals(reply, _counted))
        {
            _counted = reply;
            Count(reply?.Usage);
        }
        return reply;
    }

    private void Count(Usage? usage)
    {
        if (usage is not null)
        {
            Interlocked.Add(ref _tokens, (long)usage.InputTokens + usage.OutputTokens);
        }
    }

    private string Describe() => Objective.Length == 0 ? "there is no goal. " + Usage
        : $"goal: {Approvals.Visible(Objective)}\nstatus: {Name(Status)}{(Reason.Length > 0 ? ": " + Approvals.Visible(Reason) : "")}"
        + $"\ntokens: {Number(Tokens)}{(Limit > 0 ? $" of {Number(Limit)}" : "")}\ntold to go on: {Number(_sentOn)} times";

    private static string Name(GoalStatus status) => status.ToString().ToLowerInvariant();

    private static string Number(long number) => number.ToString("N0", CultureInfo.InvariantCulture);
}
