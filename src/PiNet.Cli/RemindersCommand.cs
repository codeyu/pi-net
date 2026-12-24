// /reminders: what the model wants to do later by itself, and a way to stop it. pigo has
// only the model's tools for that.

using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

internal static class RemindersCommand
{
    private const string Usage = "usage: /reminders, or /reminders stop <id>";

    internal static void Add(SlashRegistry registry, Schedule schedule) => registry.AddBuiltin(new SlashCommand(
        "reminders", "list what the agent has set itself for later, or stop one: /reminders stop <id>", SlashCommandSource.Builtin,
        args => Run(schedule, args), IsAction: true));

    private static string Run(Schedule schedule, string args) => args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) switch
    {
        [] => schedule.All is { Count: > 0 } all ? string.Join('\n', all.Select(r => RunReader.OneLine(Approvals.Visible(schedule.Describe(r)))))
            : "no reminders. Ask the agent for one: \"look at the build again in 10 minutes\"",
        ["stop", var id] => schedule.Remove(id) ? $"stopped {id}" : $"no reminder \"{id}\"",
        _ => Usage,
    };
}
