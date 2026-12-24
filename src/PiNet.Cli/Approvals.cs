// Approvals decides which tool calls need the user's yes (US-018, #134; Go:
// internal/trust/interactive.go), for every front end. The question travels as an
// event of the run, so a front end shows it after everything that came before,
// on the thread it draws on.

using System.Globalization;
using System.Text;
using System.Text.Json;
using PiNet.AgentCore;
using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>Approvals holds the trust in cwd. approved is --approve: trusted for this session.</summary>
internal sealed class Approvals(TrustStore store, string cwd, bool approved = false)
{
    /// <summary>
    /// Tools that change nothing and run without asking. kill_bash ends only what the
    /// user has allowed bash to start. task starts a sub-agent, whose calls are checked
    /// here one by one. Any other tool asks, also
    /// one that is added later. webfetch asks: what is in the address goes to
    /// whoever runs that site, and a page or file can talk the model into putting your
    /// data there. memory_save asks: what is saved is believed in every later conversation. A search goes only to the search engine. (pigo lists the tools that ask, so the tools of its
    /// plugins never do.)
    /// </summary>
    internal static readonly string[] FreeTools = ["read", "grep", "find", "todo", "bash_output", "kill_bash", "websearch", "skill", "task", "goal", "schedule_create", "schedule_list", "schedule_delete", "memory_search", "session_search"];

    /// <summary>Tools of MCP servers that the user lets run without asking, in config.toml.</summary>
    internal IReadOnlyList<string> AlsoFree { get; set; } = [];

    internal const string Refused =
        "the user did not allow this tool call, so it did not run. Do not try to get the same effect another way; ask the user how to go on";

    private const int MaxContentLines = 30;

    // Tools can run in parallel, but the user is asked one question at a time.
    private readonly SemaphoreSlim _asking = new(1, 1);

    // Set by the user's answer on the loop's thread and by /trust on the front end's.
    private volatile bool _session = approved;

    /// <summary>
    /// IsTrusted reports whether tools run without asking. A trust file that cannot
    /// be read trusts nothing (pigo then turns the whole check off).
    /// </summary>
    public bool IsTrusted
    {
        get
        {
            try
            {
                return _session || store.Find(cwd) is { Trusted: true };
            }
            catch (TrustException)
            {
                return false;
            }
        }
    }

    /// <summary>StartNotice tells the user that pinet will ask; null when it will not.</summary>
    public string? StartNotice
    {
        get
        {
            try
            {
                return _session || store.Find(cwd) is { Trusted: true } ? null
                    : "pinet asks before it runs a command, changes a file or opens a web page here; /trust on stops that for this folder";
            }
            catch (TrustException e)
            {
                return $"pinet asks before it runs a command, changes a file or opens a web page: the trust file is damaged ({e.Message})";
            }
        }
    }

    /// <summary>
    /// CheckAsync blocks a call unless it needs no approval or the user gives it.
    /// ask puts the question to the front end; an interrupted question is a no.
    /// </summary>
    public async ValueTask<BeforeToolCallDecision?> CheckAsync(
        AgentToolCall call, Func<ToolApprovalEvent, ValueTask> ask, CancellationToken cancellationToken)
    {
        if (FreeTools.Contains(call.Name) || AlsoFree.Contains(call.Name) || IsTrusted)
        {
            return null;
        }
        try
        {
            await _asking.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Refusal;
        }
        var answer = ToolApproval.No;
        try
        {
            if (IsTrusted)
            {
                return null; // the answer to the question before this one
            }
            var question = new ToolApprovalEvent(call.Id, call.Name, call.Arguments, new(TaskCreationOptions.RunContinuationsAsynchronously));
            await ask(question);
            answer = await question.Answer.Task.WaitAsync(cancellationToken);
            if (answer == ToolApproval.Session)
            {
                _session = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _asking.Release();
        }
        return answer == ToolApproval.No ? Refusal : null;
    }

    private static BeforeToolCallDecision Refusal => new() { Block = true, Content = [new TextContent(Refused)] };

    /// <summary>Command is /trust. Without arguments it only reports (pigo: it trusts the folder).</summary>
    public string Command(string args)
    {
        try
        {
            switch (args.ToLowerInvariant())
            {
                case "":
                    return Status();
                case "on":
                    store.Set(cwd, true);
                    return $"trusted from now on, with everything below it: {cwd}";
                case "once":
                    _session = true;
                    return $"trusted for this session: {cwd}";
                case "off":
                    // First, so that the session's trust is gone even if saving fails.
                    _session = false;
                    store.Set(cwd, false);
                    return $"not trusted, pinet will ask: {cwd}";
                default:
                    return "usage: /trust [on|once|off]";
            }
        }
        catch (TrustException e)
        {
            return "trust not saved: " + e.Message;
        }
    }

    /// <summary>Status says whether pinet asks here.</summary>
    internal string Status()
    {
        try
        {
            return (_session, store.Find(cwd)) switch
            {
                (true, _) => $"trusted for this session: {cwd}",
                (_, { } found) => $"{(found.Trusted ? "trusted" : "not trusted, pinet asks")}: {cwd} (decided for {found.Directory})",
                _ => $"not decided, pinet asks: {cwd}",
            };
        }
        catch (TrustException e)
        {
            return $"{(_session ? "trusted for this session" : "not trusted, pinet asks")}; the trust file is damaged: {e.Message}";
        }
    }

    /// <summary>
    /// Describe is what the user is asked to allow. A command is shown in full: what
    /// is left out could be the part that does harm (pigo shows 200 characters).
    /// File contents are cut, and it says by how much.
    /// </summary>
    internal static string Describe(string tool, JsonElement args)
    {
        string? Text(string name) => Approvals.Text(args, name);
        var what = tool switch
        {
            "bash" when Text("command") is { } command =>
                (args.TryGetProperty("run_in_background", out var on) && on.ValueKind == JsonValueKind.True ? "(goes on in the background until pinet ends)\n" : "") + command,
            "write" when Text("path") is { } path => path + "\n" + Cut(Text("content") ?? "", "  "),
            "edit" when Text("path") is { } path => path + "\n" + Cut(Text("old_string") ?? "", "- ") + "\n" + Cut(Text("new_string") ?? "", "+ "),
            // In full, as a command: it speaks to the agent in all later conversations.
            "memory_save" when Text("name") is { } name =>
                $"{name}, for {MemoryStore.Scope(args.TryGetProperty("all_projects", out var all) && all.ValueKind == JsonValueKind.True)}\n{Text("description")}{(Text("text") is { Length: > 0 } text ? "\n\n" + text : "")}",
            // Not the address alone: the part before the first "/" says whose page it is.
            "webfetch" when Text("url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var address) => $"{url}\n(a page of {address.IdnHost})",
            _ => args.ValueKind == JsonValueKind.Undefined ? "" : RunReader.ReadableJson(args),
        };
        return Visible(what);
    }

    internal static string? Text(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string Cut(string text, string prefix)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return string.Join('\n', lines.Take(MaxContentLines).Select(l => prefix + l))
            + (lines.Length > MaxContentLines ? $"\n{prefix}… {lines.Length - MaxContentLines} more lines" : "");
    }

    // Visible writes out the characters that would make the text look like
    // something else: control characters, and those that hide or reorder text.
    internal static string Visible(string text)
    {
        var shown = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\t' || !(char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            {
                shown.Append(c);
            }
            else
            {
                shown.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
        }
        return shown.ToString();
    }
}

/// <summary>
/// ToolPolicy is --allowed-tools and --disallowed-tools (#555; Go:
/// internal/cli/run/toolpolicy.go). It takes tools out of the set the model gets,
/// so no approval can bring one back.
/// </summary>
internal static class ToolPolicy
{
    private static IEnumerable<string> Split(IEnumerable<string> values) =>
        values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    // Whether name is a tool of the MCP server, or all of them.
    private static bool IsOf(string server, string name) =>
        (name + "__").StartsWith(McpTool.PrefixFor(server), StringComparison.OrdinalIgnoreCase);

    /// <summary>MayUse says whether any tool of an MCP server can be left, so that one that nobody can use is not started.</summary>
    public static bool MayUse(string server, IReadOnlyList<string>? allowed, IReadOnlyList<string>? disallowed) =>
        (allowed is null || Split(allowed).Any(n => IsOf(server, n)))
        && !Split(disallowed ?? []).Contains(McpTool.PrefixFor(server)[..^2], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Apply returns the tools left. Names are compared without case; a name on
    /// both lists is out. Null for allowed means all tools. mcp__NAME stands for all tools of that
    /// MCP server. The tools of those in missing are not known, so that nothing said about them is wrong.
    /// </summary>
    /// <exception cref="ArgumentException">A name is not a tool, or nothing is left: a boundary the user believes in must exist.</exception>
    public static IReadOnlyList<IAgentTool> Apply(IReadOnlyList<IAgentTool> tools, IReadOnlyList<string>? allowed, IReadOnlyList<string>? disallowed, IReadOnlyList<string>? missing = null)
    {
        if (allowed is null && disallowed is null)
        {
            return tools;
        }
        var errors = new List<string>();
        var allow = Names("--allowed-tools", allowed);
        var deny = Names("--disallowed-tools", disallowed);
        if (errors.Count > 0)
        {
            throw new ArgumentException($"{string.Join("; ", errors)} (tools: {string.Join(", ", tools.Select(t => t.Name))})");
        }
        // Of no use without bash, and bash is only half of itself without them.
        string[] companions = ["bash_output", "kill_bash"];
        if (allow?.Contains("bash") == true)
        {
            allow.UnionWith(companions);
        }
        bool Left(string name) => (allow is null || allow.Contains(name)) && deny?.Contains(name) != true;
        IReadOnlyList<IAgentTool> left = [.. tools.Where(t => Left(t.Name) && (Left("bash") || !companions.Contains(t.Name)))];
        return left.Count > 0 ? left : throw new ArgumentException("--allowed-tools and --disallowed-tools leave no tool; use --no-tools to run without any");

        HashSet<string>? Names(string flag, IReadOnlyList<string>? values)
        {
            if (values is null)
            {
                return null;
            }
            var names = Split(values)
                .SelectMany(n => n.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) && tools.Where(t => t.Name.StartsWith(n + "__", StringComparison.OrdinalIgnoreCase)).Select(t => t.Name).ToArray() is { Length: > 0 } all ? all : [n])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0)
            {
                errors.Add(flag + ": no tool named");
            }
            if (names.Except(tools.Select(t => t.Name), StringComparer.OrdinalIgnoreCase).Where(n => !(missing ?? []).Any(s => IsOf(s, n))).ToArray() is { Length: > 0 } unknown)
            {
                errors.Add($"{flag}: unknown tool {string.Join(", ", unknown.Select(n => $"\"{n}\""))}");
            }
            return names;
        }
    }
}
