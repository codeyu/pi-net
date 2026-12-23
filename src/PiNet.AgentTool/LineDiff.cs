// This file implements the line diff the edit tool returns, for the model and for the
// UI (#560; Go: unifiedDiff / diffLines / groupHunks in edit_tool.go). The format is
// git's: hunks with a "@@" header and three unchanged lines around each change.

using System.Text;

namespace PiNet.AgentTool;

/// <summary>LineDiff builds a line-level diff from a longest-common-subsequence table.</summary>
internal static class LineDiff
{
    internal enum Kind
    {
        Equal,
        Delete,
        Insert,
    }

    internal readonly record struct Op(Kind Kind, string Text);

    /// <summary>Unchanged lines around a change.</summary>
    internal const int Context = 3;

    /// <summary>Lines of a diff at most, for replace_all in a long file. (pigo has no limit.)</summary>
    internal const int MaxLines = 200;

    // The table for the longest common subsequence has as many cells at most, 16 MB.
    private const long MaxCells = 4_000_000;

    /// <summary>
    /// Unified produces "--- a/path", "+++ b/path", then the hunks: "@@ -1,4 +1,5 @@" and
    /// lines that begin with " " (unchanged), "-" (removed) or "+" (added). It is "" when
    /// no line changed.
    /// </summary>
    public static string Unified(string path, string oldContent, string newContent)
    {
        var ops = Lines(SplitLines(oldContent), SplitLines(newContent));
        var lines = new List<string>();
        int oldLine = 1, newLine = 1, next = 0; // next: the first op not looked at yet
        while (ops.FindIndex(next, o => o.Kind != Kind.Equal) is var change and >= 0)
        {
            // The hunk ends when more unchanged lines follow than two of them could share.
            var last = change;
            for (var i = change + 1; i < ops.Count && i - last <= 2 * Context + 1; i++)
            {
                last = ops[i].Kind != Kind.Equal ? i : last;
            }
            var start = Math.Max(next, change - Context);
            var end = Math.Min(ops.Count, last + Context + 1);
            oldLine += start - next;
            newLine += start - next;
            var hunk = ops[start..end];
            var (oldCount, newCount) = (hunk.Count(o => o.Kind != Kind.Insert), hunk.Count(o => o.Kind != Kind.Delete));
            // As git: a side without lines names the line before.
            lines.Add($"@@ -{(oldCount == 0 ? oldLine - 1 : oldLine)},{oldCount} +{(newCount == 0 ? newLine - 1 : newLine)},{newCount} @@");
            lines.AddRange(hunk.Select(o => (o.Kind switch { Kind.Equal => " ", Kind.Delete => "-", _ => "+" }) + o.Text));
            oldLine += oldCount;
            newLine += newCount;
            next = end;
        }
        if (lines.Count == 0)
        {
            return "";
        }
        var b = new StringBuilder($"--- a/{path}\n+++ b/{path}\n");
        foreach (var line in lines.Take(MaxLines))
        {
            b.Append(line).Append('\n');
        }
        return lines.Count <= MaxLines ? b.ToString() : b.Append($"… {lines.Count - MaxLines} more lines of this diff\n").ToString();
    }

    /// <summary>
    /// SplitLines splits s on '\n', dropping a single trailing empty element so
    /// the common "ends with \n" case does not produce a phantom last line. A
    /// "\r" before the '\n' stays part of the line, as in Go.
    /// </summary>
    internal static string[] SplitLines(string s)
    {
        if (s.Length == 0)
        {
            return [];
        }
        var lines = s.Split('\n');
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>
    /// Lines computes a line diff. Lines shared at the start and at the end are
    /// emitted as Equal directly; only the middle part that differs goes through
    /// the LCS table (pi-net 14.1). A small edit in a large file then needs a
    /// tiny table instead of one with (n+1)·(m+1) cells.
    /// </summary>
    internal static List<Op> Lines(string[] a, string[] b)
    {
        // Common prefix.
        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
        {
            prefix++;
        }
        // Common suffix, never reaching back into the prefix.
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix
               && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
        {
            suffix++;
        }

        var ops = new List<Op>(a.Length + b.Length);
        for (var i = 0; i < prefix; i++)
        {
            ops.Add(new Op(Kind.Equal, a[i]));
        }
        var oldPart = a.AsSpan(prefix, a.Length - prefix - suffix);
        var newPart = b.AsSpan(prefix, b.Length - prefix - suffix);
        if ((long)oldPart.Length * newPart.Length <= MaxCells)
        {
            AppendLcsDiff(ops, oldPart, newPart);
        }
        else
        {
            AppendQuickDiff(ops, oldPart, newPart);
        }
        for (var i = a.Length - suffix; i < a.Length; i++)
        {
            ops.Add(new Op(Kind.Equal, a[i]));
        }
        return ops;
    }

    // AppendQuickDiff needs no table: 20,000 lines on both sides would take 1.6 GB. With
    // as many lines as before (a name replaced everywhere) it compares them one by one;
    // otherwise all are one change.
    private static void AppendQuickDiff(List<Op> ops, ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        var step = a.Length == b.Length ? 1 : Math.Max(a.Length, b.Length);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i += step)
        {
            var olds = a[i..Math.Min(a.Length, i + step)];
            var news = b[i..Math.Min(b.Length, i + step)];
            if (olds.SequenceEqual(news))
            {
                ops.Add(new Op(Kind.Equal, olds[0]));
                continue;
            }
            foreach (var line in olds)
            {
                ops.Add(new Op(Kind.Delete, line));
            }
            foreach (var line in news)
            {
                ops.Add(new Op(Kind.Insert, line));
            }
        }
    }

    // AppendLcsDiff diffs a and b with the standard LCS dynamic-programming
    // table, then walks it to append equal/delete/insert ops in order. Memory is
    // O(n·m) in the lengths of the spans it is given.
    private static void AppendLcsDiff(List<Op> ops, ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        int n = a.Length, m = b.Length;
        // lcs[i, j] = length of the LCS of a[i..] and b[j..]. A rectangular
        // array: one allocation, unlike Go's slice of slices.
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = a[i] == b[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                ops.Add(new Op(Kind.Equal, a[x]));
                x++;
                y++;
            }
            // On a tie prefer the deletion, so a changed line reads "-old" then
            // "+new", as diff tools conventionally print it.
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                ops.Add(new Op(Kind.Delete, a[x]));
                x++;
            }
            else
            {
                ops.Add(new Op(Kind.Insert, b[y]));
                y++;
            }
        }
        for (; x < n; x++)
        {
            ops.Add(new Op(Kind.Delete, a[x]));
        }
        for (; y < m; y++)
        {
            ops.Add(new Op(Kind.Insert, b[y]));
        }
    }
}
