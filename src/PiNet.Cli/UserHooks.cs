// The hooks of this run: the user's own from config.toml, and those that came with the
// folder in .pinet/hooks.toml, which run only where the user trusts the folder.
// pigo shows nowhere which hooks there are.

using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>UserHooks are read once, when pinet starts: what the agent writes to the files counts from the next start.</summary>
internal sealed class UserHooks(IReadOnlyList<Hook> own, IReadOnlyList<Hook> project, Approvals approvals, string cwd, IReadOnlyCollection<string> hiddenVariables)
{
    internal static string ProjectFile(string cwd) => Path.Combine(cwd, ".pinet", "hooks.toml");

    // How often in a row a Stop hook can send the agent on. One that is never content
    // would cost money without end.
    internal const int MaxSentOn = 5;

    private bool _started;

    // What SessionStart said, until a request takes it along.
    private string _greeting = "";

    /// <summary>Whether the session is an earlier one, for SessionStart.</summary>
    public bool Resumed { get; set; }

    private bool Any => own.Count + project.Count > 0;

    /// <summary>Why the hooks of the folder could not be read.</summary>
    public string? Unusable { get; init; }

    /// <summary>What the front end calls the session; it can change.</summary>
    public Func<string?> SessionId { get; set; } = () => null;

    private IReadOnlyList<Hook> Active() => project.Count > 0 && approvals.IsTrusted ? [.. own, .. project] : own;

    /// <summary>For is the hooks for one run, or null when there are none.</summary>
    public HookDispatcher? For(SecretRegistry secrets) => !Any ? null
        : new(new HookRunner { Dir = cwd, HiddenEnvironment = hiddenVariables }, Active, text => SecretRedactor.Scrub(text, secrets)) { SessionId = SessionId() };

    /// <summary>
    /// Before is what comes before the first request of a run: SessionStart, if this is
    /// the first run, and UserPromptSubmit. A question that a hook refuses is taken out
    /// of the conversation again.
    /// </summary>
    public Func<AgentContext, EmitFunc, CancellationToken, ValueTask<IReadOnlyList<Message>>>? Before(SecretRegistry secrets, UserMessage question) =>
        For(secrets) is not { } hooks ? null : async (context, emit, ct) =>
        {
            string more;
            try
            {
                if (!_started)
                {
                    _greeting = await hooks.SessionStartAsync(Resumed ? "resume" : "startup", emit, ct);
                    _started = true;
                }
                (var refused, more) = await hooks.PromptAsync(RunReader.ContentText(question.Content), emit, ct);
                if (refused is not null)
                {
                    throw new InvalidOperationException("your message was not sent: " + refused);
                }
            }
            catch
            {
                // Also after Ctrl+C: no hook has allowed it, and in the conversation it
                // would go out with the next message.
                context.Messages.RemoveAll(m => ReferenceEquals(m, question));
                throw;
            }
            var said = new List<Message>();
            if (_greeting.Length > 0)
            {
                said.Add(new ReminderMessage("hook", "From a hook of the user, for this session: " + _greeting));
                _greeting = "";
            }
            if (more.Length > 0)
            {
                said.Add(Context(more));
            }
            return said;
        };

    private static ReminderMessage Context(string text) => new("hook", "From a hook of the user, about the message above: " + text);

    /// <summary>Steering is what of the user's messages during a run may go to the model, with what the hooks add.</summary>
    public async ValueTask<IReadOnlyList<Message>> SteeringAsync(SecretRegistry secrets, IReadOnlyList<UserMessage> messages, EmitFunc emit, CancellationToken ct)
    {
        if (messages.Count == 0 || For(secrets) is not { } hooks)
        {
            return messages;
        }
        var passed = new List<Message>();
        foreach (var message in messages)
        {
            var (refused, more) = await hooks.PromptAsync(RunReader.ContentText(message.Content), emit, ct);
            if (refused is not null)
            {
                await emit(new HookEvent(HookEvents.UserPromptSubmit, "your message", "it was not sent: " + refused), ct);
                continue;
            }
            passed.Add(message);
            if (more.Length > 0)
            {
                passed.Add(Context(more));
            }
        }
        return passed;
    }

    /// <summary>Stop is a run's OnStop for moment, which is Stop or SubagentStop.</summary>
    public Func<AgentContext, EmitFunc, CancellationToken, ValueTask<Message?>>? Stop(SecretRegistry secrets, string moment)
    {
        if (For(secrets) is not { } hooks)
        {
            return null;
        }
        var sentOn = 0;
        return async (context, emit, ct) =>
        {
            var answer = context.Messages.OfType<AssistantMessage>().LastOrDefault()?.Content.ContentToText() ?? "";
            if (await hooks.StopAsync(moment, answer, sentOn, emit, ct) is not { } reason)
            {
                return null;
            }
            if (sentOn == MaxSentOn)
            {
                await emit(new HookEvent(moment, "not content", $"it has sent the agent on {MaxSentOn} times, that is enough. It still says: {reason}"), ct);
                return null;
            }
            sentOn++;
            return new ReminderMessage(Reminders.NotDone, "The check says: " + reason);
        };
    }

    /// <summary>Asks tells the Notification hooks about a question. It does not hold up the question.</summary>
    public void Asks(SecretRegistry secrets, string tool, EmitFunc emit, CancellationToken ct) =>
        _ = For(secrets)?.NotifyAsync($"pinet asks whether it may use {tool}", emit, ct);

    /// <summary>EndAsync runs the SessionEnd hooks, if the session has begun.</summary>
    public async Task EndAsync(SecretRegistry secrets, Action<HookEvent> report)
    {
        if (_started && For(secrets) is { } hooks)
        {
            await hooks.SessionEndAsync((ev, _) =>
            {
                report((HookEvent)ev);
                return ValueTask.CompletedTask;
            });
        }
    }

    /// <summary>Notices tell at the start what would else be a surprise: hooks that do not run, and those that never will.</summary>
    public IReadOnlyList<string> Notices(IReadOnlyList<string> tools)
    {
        var notices = new List<string>();
        if (Unusable is not null)
        {
            notices.Add("the hooks of this folder cannot be used: " + Approvals.Visible(Unusable));
        }
        if (project.Count > 0 && !approvals.IsTrusted)
        {
            notices.Add($"this folder came with {Count(project.Count)}, which can run any command. They do not run, because you have not trusted the folder: /hooks lists them, {ProjectFile(cwd)} has them; then /trust on");
        }
        foreach (var hook in own.Concat(project).Where(h => tools.Count > 0 && !tools.Any(h.Matches)))
        {
            notices.Add($"a {hook.Event} hook is for \"{Approvals.Visible(hook.Matcher)}\", and there is no such tool, so it never runs (tools: {string.Join(", ", tools)})");
        }
        return notices;
    }

    private static string Count(int hooks) => hooks == 1 ? "1 hook" : $"{hooks} hooks";

    /// <summary>Add adds /hooks.</summary>
    public void Add(SlashRegistry registry) => registry.AddBuiltin(new SlashCommand(
        "hooks", "list your commands that run by themselves, before a tool call for example", SlashCommandSource.Builtin, _ => List(), IsAction: true));

    private string List()
    {
        if (!Any)
        {
            return $"no hooks. They are commands of yours that run by themselves, before a tool call for example: write them into config.toml, or for this folder into {ProjectFile(cwd)}";
        }
        var lines = new List<string>();
        lines.AddRange(own.Select(Line));
        if (project.Count > 0)
        {
            lines.Add(approvals.IsTrusted ? "from this folder:" : "from this folder, NOT running, because it is not trusted:");
            lines.AddRange(project.Select(Line));
        }
        return string.Join('\n', lines);
    }

    // The command in full: the user decides about trust with it.
    private static string Line(Hook hook) =>
        $"{hook.Event}{(!HookEvents.HasTool(hook.Event) ? "" : "  " + (hook.Matcher.Trim() is { Length: > 0 } matcher ? Approvals.Visible(matcher) : "*"))}: {Approvals.Visible(hook.Command.Trim())}";
}
