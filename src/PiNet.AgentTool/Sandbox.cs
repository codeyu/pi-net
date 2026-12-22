// This file implements the sandbox permission policy engine (US-026): a pure
// function Evaluate(request) returning allow / prompt / deny. It backs the
// beforeToolCall hook (see SandboxGate) and enforces a read-all / write-jail
// posture: reads are broadly permitted, writes are confined to the workspace
// jail, .git is protected, and links are resolved before the boundary check so
// a link cannot escape the jail. The gate never fails open: on any ambiguity it
// denies (or prompts) rather than allowing.

namespace PiNet.AgentTool;

/// <summary>
/// SandboxDecision is the outcome of a policy evaluation. Deny is 0, the
/// default value, so a code path that forgets to set an outcome fails closed.
/// </summary>
public enum SandboxDecision
{
    /// <summary>Block the operation outright.</summary>
    Deny = 0,

    /// <summary>Require per-operation human approval.</summary>
    Prompt,

    /// <summary>Permit the operation.</summary>
    Allow,
}

/// <summary>AccessKind classifies what a request wants to do.</summary>
public enum AccessKind
{
    /// <summary>A read-only operation (broadly allowed).</summary>
    Read,

    /// <summary>A filesystem mutation (confined to the jail).</summary>
    Write,

    /// <summary>A shell command (classified by risk).</summary>
    Exec,

    /// <summary>Network I/O (allow-list only).</summary>
    Network,
}

/// <summary>
/// SandboxRequest is the input to Evaluate: a plain value, so the same request
/// always yields the same decision under a policy. Go: Request.
/// </summary>
public sealed record SandboxRequest
{
    /// <summary>Kind is what the request wants to do.</summary>
    public AccessKind Kind { get; init; }

    /// <summary>Path is the target of a read/write request (may be relative to Root).</summary>
    public string Path { get; init; } = "";

    /// <summary>Command is the shell command line of an exec request.</summary>
    public string Command { get; init; } = "";

    /// <summary>Host is the target host of a network request.</summary>
    public string Host { get; init; } = "";
}

/// <summary>
/// SandboxPolicy is the declarative permission configuration. Every list is
/// optional; with all of them empty the built-in posture applies (read-all,
/// write-jail to Root, protect .git, classify commands by risk, deny network).
/// Go needs NewPolicy to turn on ProtectGit and PromptOnRiskyExec because its
/// zero values are false; here they simply default to true.
/// </summary>
public sealed record SandboxPolicy
{
    /// <summary>
    /// PathComparison compares paths the way the file system does: NTFS and
    /// APFS are case-insensitive by default, so "SECRETS/key.pem" is the same
    /// file as "secrets/key.pem" there, and a deny rule must catch both. (Go
    /// compares bytes on every platform.)
    /// </summary>
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Root is the write jail. Empty = the current directory at evaluation time.</summary>
    public string Root { get; init; } = "";

    /// <summary>DenyPaths are path prefixes (relative to Root or absolute) denied for every access kind, overriding any allow.</summary>
    public IReadOnlyList<string> DenyPaths { get; init; } = [];

    /// <summary>AllowWritePaths are extra writable prefixes outside the jail (an escape hatch, e.g. a temp dir).</summary>
    public IReadOnlyList<string> AllowWritePaths { get; init; } = [];

    /// <summary>AllowCommands, when not empty, is the only set of command names exec may run.</summary>
    public IReadOnlyList<string> AllowCommands { get; init; } = [];

    /// <summary>DenyCommands are command names always denied, overriding classification.</summary>
    public IReadOnlyList<string> DenyCommands { get; init; } = [];

    /// <summary>AllowHosts are the hosts network access may reach; empty denies all network.</summary>
    public IReadOnlyList<string> AllowHosts { get; init; } = [];

    /// <summary>ProtectGit denies writes anywhere under a .git directory.</summary>
    public bool ProtectGit { get; init; } = true;

    /// <summary>PromptOnRiskyExec prompts (instead of denying) for risky-but-not-dangerous commands.</summary>
    public bool PromptOnRiskyExec { get; init; } = true;

    /// <summary>Evaluate is the pure policy gate. It never allows an ambiguous request.</summary>
    public SandboxDecision Evaluate(SandboxRequest request) => request.Kind switch
    {
        AccessKind.Read => EvaluateRead(request),
        AccessKind.Write => EvaluateWrite(request),
        AccessKind.Exec => EvaluateExec(request),
        AccessKind.Network => EvaluateNetwork(request),
        _ => SandboxDecision.Deny,
    };

    // Read-all: allowed unless the path is explicitly denied.
    private SandboxDecision EvaluateRead(SandboxRequest request)
    {
        if (!TryResolve(request.Path, out var full) || IsDenied(full))
        {
            return SandboxDecision.Deny;
        }
        return SandboxDecision.Allow;
    }

    // Write-jail: allowed only within Root or an AllowWritePaths prefix, not
    // denied, and not inside a protected .git.
    private SandboxDecision EvaluateWrite(SandboxRequest request)
    {
        if (!TryResolve(request.Path, out var full) || IsDenied(full))
        {
            return SandboxDecision.Deny;
        }
        if (ProtectGit && IsUnderGit(full))
        {
            return SandboxDecision.Deny;
        }
        if (RootAbs() is { } root && HasPathPrefix(full, root))
        {
            return SandboxDecision.Allow;
        }
        foreach (var allowed in AllowWritePaths)
        {
            if (TryResolve(allowed, out var abs) && HasPathPrefix(full, abs))
            {
                return SandboxDecision.Allow;
            }
        }
        return SandboxDecision.Deny;
    }

    // Exec: DenyCommands always deny; a non-empty AllowCommands is an allow-list;
    // otherwise the risk classifier decides.
    private SandboxDecision EvaluateExec(SandboxRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return SandboxDecision.Deny;
        }
        var parsed = ShellCommands.Parse(request.Command);
        var names = parsed?.Names ?? [];
        if (names.Any(n => DenyCommands.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            return SandboxDecision.Deny;
        }
        if (AllowCommands.Count > 0)
        {
            // An allow-list must see every command. An unparseable line or a
            // dynamic name ($x) could be anything; All() over an empty list is
            // true, which is how pigo ends up allowing them (pi-net 17.1).
            if (parsed is null || parsed.HasDynamicName)
            {
                return SandboxDecision.Deny;
            }
            return names.All(n => AllowCommands.Contains(n, StringComparer.OrdinalIgnoreCase))
                ? SandboxDecision.Allow
                : SandboxDecision.Deny;
        }
        return ShellCommands.ClassifyRisk(request.Command) switch
        {
            RiskLevel.Dangerous => SandboxDecision.Deny,
            RiskLevel.Risky => PromptOnRiskyExec ? SandboxDecision.Prompt : SandboxDecision.Deny,
            _ => SandboxDecision.Allow,
        };
    }

    // Network: only allow-listed hosts (fail closed on an empty list).
    private SandboxDecision EvaluateNetwork(SandboxRequest request)
    {
        if (request.Host.Length == 0 || AllowHosts.Count == 0)
        {
            return SandboxDecision.Deny;
        }
        return AllowHosts.Contains(request.Host, StringComparer.OrdinalIgnoreCase)
            ? SandboxDecision.Allow
            : SandboxDecision.Deny;
    }

    // TryResolve turns path into an absolute, link-resolved path. Any failure
    // returns false so callers fail closed.
    private bool TryResolve(string path, out string full)
    {
        full = "";
        if (RootAbs() is not { } root)
        {
            return false;
        }
        try
        {
            // Combine returns path itself when it is absolute.
            full = SandboxPaths.ResolveLinksLenient(Path.GetFullPath(Path.Combine(root, path)));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // RootAbs is the absolute, link-resolved jail root (null if it cannot be determined).
    private string? RootAbs()
    {
        try
        {
            var root = Root.Length > 0 ? Root : Directory.GetCurrentDirectory();
            return SandboxPaths.ResolveLinksLenient(Path.GetFullPath(root));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsDenied(string full)
    {
        foreach (var denied in DenyPaths)
        {
            if (TryResolve(denied, out var abs) && HasPathPrefix(full, abs))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// HasPathPrefix reports whether path is prefix itself or lies beneath it,
    /// comparing whole segments so "/a/bc" is not under "/a/b".
    /// </summary>
    internal static bool HasPathPrefix(string path, string prefix)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        prefix = Path.TrimEndingDirectorySeparator(prefix);
        if (string.Equals(path, prefix, PathComparison))
        {
            return true;
        }
        // A drive root ("C:\") keeps its separator after trimming.
        var withSeparator = Path.EndsInDirectorySeparator(prefix) ? prefix : prefix + Path.DirectorySeparatorChar;
        return path.StartsWith(withSeparator, PathComparison);
    }

    /// <summary>IsUnderGit reports whether full has a .git segment (a .git dir or file).</summary>
    internal static bool IsUnderGit(string full) =>
        full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar])
            .Any(seg => string.Equals(seg, ".git", PathComparison));
}

/// <summary>SandboxPaths resolves links in paths for the sandbox boundary checks.</summary>
internal static class SandboxPaths
{
    // MaxLinkDepth bounds link chains (and loops): Linux gives up after 40 too.
    private const int MaxLinkDepth = 40;

    /// <summary>
    /// ResolveLinksLenient resolves symbolic links and junctions in every
    /// component of the absolute path full (Go: filepath.EvalSymlinks). When the
    /// path does not exist yet (a write target), the existing part is resolved
    /// and the rest appended, so a linked parent directory still cannot smuggle
    /// a write outside the jail. .NET resolves only the last component of a path
    /// (ResolveLinkTarget), so the components are walked one by one.
    /// </summary>
    public static string ResolveLinksLenient(string full) => Resolve(full, 0);

    private static string Resolve(string full, int depth)
    {
        var root = Path.GetPathRoot(full) ?? "";
        var parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var k = 0; k < parts.Length; k++)
        {
            var next = Path.Combine(current, parts[k]);
            // Ask about the link before asking whether the path exists: Exists
            // follows links, so a link whose target is missing looks like "nothing
            // here yet", while writing to it creates the target — outside the
            // jail (pi-net 17.1). LinkTarget reads the link itself.
            var probe = new FileInfo(next);
            if (probe.LinkTarget is not null)
            {
                if (depth >= MaxLinkDepth)
                {
                    // Too many links: refuse rather than treat the link as a plain
                    // directory (the caller turns this into Deny).
                    throw new IOException("too many levels of links");
                }
                var target = probe.ResolveLinkTarget(returnFinalTarget: false)
                    ?? throw new IOException("unreadable link");
                // The target may itself be a link, or have links among its parents.
                current = Resolve(target.FullName, depth + 1);
                continue;
            }
            if (!Directory.Exists(next) && !File.Exists(next))
            {
                // Does not exist (yet): keep the rest as written.
                return Path.Combine([current, .. parts[k..]]);
            }
            current = next;
        }
        return current;
    }
}
