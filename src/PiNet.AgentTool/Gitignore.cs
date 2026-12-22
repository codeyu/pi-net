// This file implements a minimal .gitignore matcher for the search tools. Like
// pigo it supports the common subset: blank lines and #-comments are skipped; a
// leading "/" anchors to the root; a trailing "/" matches directories only; "!"
// negation re-includes; patterns with a "/" match the whole relative path,
// others match any single path component. Not supported: "**", nested
// .gitignore files, the global excludes file.

using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>Gitignore decides whether a workspace-relative path is ignored.</summary>
internal sealed class Gitignore
{
    private readonly Rule[] rules;

    private Gitignore(Rule[] rules) => this.rules = rules;

    /// <summary>Empty ignores nothing.</summary>
    public static Gitignore Empty { get; } = new([]);

    // Rule is one parsed pattern line.
    private readonly record struct Rule(Regex Pattern, bool Negate, bool DirOnly, bool MatchWholePath);

    /// <summary>
    /// Load reads root/.gitignore. A missing or unreadable file yields Empty,
    /// never an error.
    /// </summary>
    public static Gitignore Load(string root)
    {
        try
        {
            // ReadAllLines splits on \r\n as well as \n (a .gitignore written on
            // Windows) and drops a UTF-8 BOM.
            return Parse(File.ReadAllLines(Path.Combine(root, ".gitignore")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Empty;
        }
    }

    /// <summary>Parse builds a matcher from .gitignore lines. Malformed patterns are skipped.</summary>
    public static Gitignore Parse(IEnumerable<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd(' ');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            var negate = false;
            var dirOnly = false;
            var anchored = false;
            if (line.StartsWith('!'))
            {
                negate = true;
                line = line[1..];
            }
            if (line.EndsWith('/'))
            {
                dirOnly = true;
                line = line[..^1];
            }
            if (line.StartsWith('/'))
            {
                anchored = true;
                line = line[1..];
            }
            // A malformed pattern never matches in Go (Match returns an error that
            // pigo ignores), so dropping it is equivalent.
            if (line.Length == 0 || !Glob.TryCompile(line, out var regex, out _))
            {
                continue;
            }
            rules.Add(new Rule(regex, negate, dirOnly, anchored || line.Contains('/')));
        }
        return new Gitignore([.. rules]);
    }

    /// <summary>
    /// IsIgnored reports whether relPath ('/'-separated, relative to the root) is
    /// ignored. isDir matters for directory-only rules. Later rules win, so a
    /// negation can re-include.
    /// </summary>
    public bool IsIgnored(string relPath, bool isDir)
    {
        var segments = relPath.Split('/');
        var result = false;
        foreach (var r in rules)
        {
            if (r.DirOnly && !isDir)
            {
                continue;
            }
            // A pattern without '/' matches any component, so an ignored directory
            // name also hides everything beneath it.
            var match = r.MatchWholePath
                ? r.Pattern.IsMatch(relPath)
                : segments.Any(r.Pattern.IsMatch);
            if (match)
            {
                result = !r.Negate;
            }
        }
        return result;
    }
}
