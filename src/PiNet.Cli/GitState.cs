// The git branch and its state, for the status bar (US-003, #386; Go:
// internal/cli/tui/gitinfo.go).
//
// Running git in a folder is not harmless: "git status" starts the programs that
// the repository's own .git/config names (core.fsmonitor, filter.*.clean). A
// downloaded archive can contain such a config. So git runs only in a folder the
// user trusts; elsewhere the branch is read from .git/HEAD. pigo runs git as soon
// as it starts.

using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PiNet.Cli;

/// <summary>GitState is the branch, how many files changed and how many commits are not pushed.</summary>
internal sealed partial record GitState(string Branch, int Changed = 0, int Unpushed = 0)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Read returns the state of the repository that holds directory, or null when
    /// there is none. It never throws: a status bar is not worth an error.
    /// </summary>
    public static GitState? Read(string directory, bool trusted)
    {
        try
        {
            if (Head(directory) is not { } head)
            {
                return null;
            }
            return trusted && RunStatus(directory) is { } status ? Parse(status, head) : new GitState(head);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Head is the branch, or the start of the commit when no branch is checked out.
    private static string? Head(string directory)
    {
        for (var at = new DirectoryInfo(directory); at is not null; at = at.Parent)
        {
            var git = Path.Combine(at.FullName, ".git");
            if (File.Exists(git) && File.ReadLines(git).FirstOrDefault() is { } link && link.StartsWith("gitdir: ", StringComparison.Ordinal))
            {
                git = Path.Combine(at.FullName, link["gitdir: ".Length..].Trim()); // a worktree or a submodule
            }
            var head = Path.Combine(git, "HEAD");
            if (File.Exists(head))
            {
                const string branch = "ref: refs/heads/";
                var line = File.ReadLines(head).FirstOrDefault() ?? "";
                return line.StartsWith(branch, StringComparison.Ordinal) ? line[branch.Length..]
                    : line.Length >= 7 ? line[..7] : null;
            }
        }
        return null;
    }

    private static string? RunStatus(string directory)
    {
        // Without --no-optional-locks it could get in the way of a git command the
        // model runs at the same moment.
        var start = new ProcessStartInfo(GitProgram())
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--no-optional-locks", "status", "--porcelain", "-b" },
        };
        using var process = Process.Start(start);
        if (process is null)
        {
            return null;
        }
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!Task.WhenAll(output, process.WaitForExitAsync()).Wait(Timeout))
        {
            process.Kill(entireProcessTree: true);
            return null;
        }
        return process.ExitCode == 0 ? output.Result : null;
    }

    // Windows would look for a bare "git" in the current folder first, where the
    // project could have put one.
    private static string GitProgram() => !OperatingSystem.IsWindows() ? "git"
        : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(d => Path.Combine(d, "git.exe")).FirstOrDefault(File.Exists)
            ?? throw new NotSupportedException("git is not on PATH");

    /// <summary>Parse reads the output of "git status --porcelain -b": a line about the branch, then one per file.</summary>
    internal static GitState Parse(string status, string branch)
    {
        var lines = status.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var ahead = lines is [var first, ..] && first.StartsWith("## ", StringComparison.Ordinal) ? Ahead().Match(first) : Match.Empty;
        return new(branch, lines.Count(l => !l.StartsWith("## ", StringComparison.Ordinal)),
            ahead.Success && int.TryParse(ahead.Groups[1].Value, out var count) ? count : 0);
    }

    [GeneratedRegex(@" \[ahead (\d+)(, behind \d+)?\]\r?$")]
    private static partial Regex Ahead();

    /// <summary>The state in words: "main (3 changed, 2 not pushed)".</summary>
    public string Text()
    {
        string[] notes = [.. new[] { Changed > 0 ? $"{Changed} changed" : "", Unpushed > 0 ? $"{Unpushed} not pushed" : "" }.Where(n => n.Length > 0)];
        return Branch + (notes.Length > 0 ? $" ({string.Join(", ", notes)})" : "");
    }
}
