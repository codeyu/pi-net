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

    private bool Any => own.Count + project.Count > 0;

    /// <summary>Why the hooks of the folder could not be read.</summary>
    public string? Unusable { get; init; }

    /// <summary>What the front end calls the session; it can change.</summary>
    public Func<string?> SessionId { get; set; } = () => null;

    private IReadOnlyList<Hook> Active() => project.Count > 0 && approvals.IsTrusted ? [.. own, .. project] : own;

    /// <summary>For is the hooks for one run, or null when there are none.</summary>
    public ToolHooks? For(SecretRegistry secrets) => !Any ? null
        : new(new HookRunner { Dir = cwd, HiddenEnvironment = hiddenVariables }, Active, text => SecretRedactor.Scrub(text, secrets)) { SessionId = SessionId() };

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
        foreach (var hook in own.Concat(project).Where(h => !tools.Any(h.Matches)))
        {
            notices.Add($"a {hook.Event} hook is for \"{Approvals.Visible(hook.Matcher)}\", and there is no such tool, so it never runs (tools: {string.Join(", ", tools)})");
        }
        return notices;
    }

    private static string Count(int hooks) => hooks == 1 ? "1 hook" : $"{hooks} hooks";

    /// <summary>Add adds /hooks.</summary>
    public void Add(SlashRegistry registry) => registry.AddBuiltin(new SlashCommand(
        "hooks", "list the commands that run before and after tool calls", SlashCommandSource.Builtin, _ => List(), IsAction: true));

    private string List()
    {
        if (!Any)
        {
            return $"no hooks. They are commands of yours that run before and after tool calls: write them into config.toml, or for this folder into {ProjectFile(cwd)}";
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
        $"{hook.Event}  {(hook.Matcher.Trim() is { Length: > 0 } matcher ? Approvals.Visible(matcher) : "*")}: {Approvals.Visible(hook.Command.Trim())}";
}
