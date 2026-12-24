// The hooks that are not about a tool call: when the user sends something, when the agent
// is about to stop, when a session begins and ends, when pinet has a question.
//
// As with tool calls, a hook that can say no and fails has said no, with one exception:
// a Stop hook that fails lets the agent stop, or it would never end.

using System.Text.Json.Nodes;

namespace PiNet.AgentTool;

public sealed partial class HookDispatcher
{
    /// <summary>PromptAsync asks whether text may go to the model. Refused says why not; Context is what the hooks add to it.</summary>
    public async ValueTask<(string? Refused, string Context)> PromptAsync(string text, EmitFunc? emit, CancellationToken cancellationToken)
    {
        var context = new List<string>();
        foreach (var hook in Of(HookEvents.UserPromptSubmit))
        {
            var reply = await AtAsync(hook, new() { ["prompt"] = text }, cancellationToken);
            if (reply.Error is { } error)
            {
                return ($"a hook has to allow it, and it failed: {hide(error)}\n(the hook: {hook.Command})", "");
            }
            if (reply.Block)
            {
                return ("blocked by a hook: " + (reply.Reason.Length > 0 ? hide(reply.Reason) : "it gave no reason"), "");
            }
            Add(context, reply);
        }
        return (null, string.Join('\n', context));
    }

    /// <summary>SessionStartAsync returns what the hooks want the model to know. source is "startup" or "resume".</summary>
    public async ValueTask<string> SessionStartAsync(string source, EmitFunc? emit, CancellationToken cancellationToken)
    {
        var context = new List<string>();
        foreach (var hook in Of(HookEvents.SessionStart))
        {
            var reply = await AtAsync(hook, new() { ["source"] = source }, cancellationToken);
            await ReportAsync(emit, hook, reply, cancellationToken);
            Add(context, reply);
        }
        return string.Join('\n', context);
    }

    /// <summary>
    /// StopAsync returns why the agent should go on, or null. moment is Stop or
    /// SubagentStop, answer what the model said last, and stopped how many times in a row
    /// the hooks have sent it on already.
    /// </summary>
    public async ValueTask<string?> StopAsync(string moment, string answer, int stopped, EmitFunc? emit, CancellationToken cancellationToken)
    {
        var reasons = new List<string>();
        foreach (var hook in Of(moment))
        {
            var reply = await AtAsync(hook, new() { ["answer"] = answer, ["sent_on"] = stopped }, cancellationToken);
            await ReportAsync(emit, hook, reply, cancellationToken);
            if (reply.Block)
            {
                reasons.Add(reply.Reason.Length > 0 ? hide(reply.Reason) : "it gave no reason");
            }
        }
        return reasons.Count == 0 ? null : string.Join('\n', reasons);
    }

    /// <summary>NotifyAsync tells the hooks that pinet waits for the user.</summary>
    public async Task NotifyAsync(string message, EmitFunc? emit, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var hook in Of(HookEvents.Notification))
            {
                await ReportAsync(emit, hook, await AtAsync(hook, new() { ["message"] = message }, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>SessionEndAsync runs the last hooks. Those that failed go to emit.</summary>
    public async Task SessionEndAsync(EmitFunc emit)
    {
        foreach (var hook in Of(HookEvents.SessionEnd))
        {
            await ReportAsync(emit, hook, await AtAsync(hook, [], CancellationToken.None), CancellationToken.None);
        }
    }

    private void Add(List<string> context, HookReply reply)
    {
        if (reply.AdditionalContext.Length > 0)
        {
            context.Add(hide(reply.AdditionalContext));
        }
    }

    private async ValueTask ReportAsync(EmitFunc? emit, Hook hook, HookReply reply, CancellationToken cancellationToken)
    {
        if (reply.Error is { } error)
        {
            await TellAsync(emit, hook, "failed: " + hide(error), cancellationToken);
        }
    }

    private IEnumerable<Hook> Of(string moment) => active().Where(h => h.Event == moment);

    private async Task<HookReply> AtAsync(Hook hook, JsonObject its, CancellationToken cancellationToken)
    {
        var input = Header(hook);
        foreach (var (name, value) in its)
        {
            input[name] = value?.DeepClone();
        }
        return Checked(hook, await runner.RunAsync(hook, input, Variables(hook), cancellationToken));
    }
}
