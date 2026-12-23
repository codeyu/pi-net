// /jobs: what the agent left running on the user's computer, and a way to stop it
// without asking the model. pigo has nothing like it.

using System.Globalization;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

internal static class JobsCommand
{
    private const string Usage = "usage: /jobs, or /jobs stop <id>";

    internal static void Add(SlashRegistry registry, BashJobs jobs) => registry.AddBuiltin(new SlashCommand(
        "jobs", "list the commands that run in the background, or stop one: /jobs stop <id>", SlashCommandSource.Builtin,
        args => Run(jobs, args), IsAction: true));

    private static string Run(BashJobs jobs, string args) => args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) switch
    {
        [] => jobs.All.Count == 0 ? "no commands in the background" : string.Join('\n', jobs.All.Select(Line)),
        ["stop", var id] => jobs.All.FirstOrDefault(j => j.Id == id) is not { } job ? $"no background command \"{id}\""
            : job.Stop() ? $"stopped {id}" : $"{id} had ended already",
        _ => Usage,
    };

    private static string Line(BashJob job) =>
        $"{job.Id}  {job.Status}, since {job.StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture)}: {RunReader.OneLine(Approvals.Visible(job.Command))}";
}
