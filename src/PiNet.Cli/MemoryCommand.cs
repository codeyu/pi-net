// /memory: what pinet remembers, for the user to see and to delete (Go:
// internal/cli/memstatus). pigo shows only how many there are; what its /memory says
// about the context is in /status here.

using PiNet.Runtime;

namespace PiNet.Cli;

internal static class MemoryCommand
{
    private const string Usage = "usage: /memory, /memory show <name> or /memory delete <name>";

    internal static void Add(SlashRegistry registry, MemoryStore store) => registry.AddBuiltin(new SlashCommand(
        "memory", "list what the agent remembers from earlier conversations; /memory show <name>, /memory delete <name>", SlashCommandSource.Builtin,
        args => Approvals.Visible(Run(store, args)), IsAction: true));

    private static string Run(MemoryStore store, string args)
    {
        try
        {
            return args.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) switch
            {
                [] => List(store),
                ["show", var name] => store.Find(name) is { } m ? $"{Line(m)}{(m.Text.Length > 0 ? "\n\n" + m.Text : "")}\n\n{m.Path}" : None(name),
                ["delete", var name] => Delete(store, name),
                _ => Usage,
            };
        }
        catch (MemoryException e)
        {
            return e.Message;
        }
    }

    private static string Delete(MemoryStore store, string name)
    {
        if (store.Delete(name) is not { } gone)
        {
            return None(name);
        }
        store.TellAgain();
        return $"deleted {gone.Name}. In this conversation the agent may have seen it already";
    }

    private static string None(string name) => $"no memory \"{name}\"; /memory lists them";

    private static string List(MemoryStore store)
    {
        var (all, errors) = store.Load();
        List<string> lines = [];
        foreach (var (forAll, folder) in new[] { (false, store.ProjectFolder), (true, store.GlobalFolder) })
        {
            if (all.Where(m => m.ForAll == forAll).ToList() is { Count: > 0 } part)
            {
                lines.Add($"for {MemoryStore.Scope(forAll)}, in {folder}:");
                lines.AddRange(part.Select(m => "  " + Line(m)));
            }
        }
        lines.AddRange(errors.Select(e => "cannot be used: " + e));
        return lines.Count > 0 ? string.Join('\n', lines) : "no memories. Tell the agent what to remember: \"remember that the tests need Docker\"";
    }

    private static string Line(Memory m) => $"{m.Name}  {m.SavedAt.ToLocalTime():yyyy-MM-dd}  {RunReader.OneLine(m.Description)}{(m.Text.Length > 0 ? "  (has details)" : "")}";
}
