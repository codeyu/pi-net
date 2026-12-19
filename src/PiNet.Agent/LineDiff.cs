// This file implements the minimal line-based diff the edit tool returns for UI
// rendering (Go: unifiedDiff / diffLines in edit_tool.go). It is not a full
// unified diff: there are no @@ hunk headers and no context trimming, only a
// header plus one line per old/new line marked " ", "-" or "+".

using System.Text;

namespace PiNet.Agent;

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

    /// <summary>
    /// Unified produces "--- a/path", "+++ b/path", then every line prefixed with
    /// " " (unchanged), "-" (removed) or "+" (added).
    /// </summary>
    public static string Unified(string path, string oldContent, string newContent)
    {
        var b = new StringBuilder();
        b.Append($"--- a/{path}\n+++ b/{path}\n");
        foreach (var op in Lines(SplitLines(oldContent), SplitLines(newContent)))
        {
            var marker = op.Kind switch
            {
                Kind.Equal => ' ',
                Kind.Delete => '-',
                _ => '+',
            };
            b.Append(marker).Append(op.Text).Append('\n');
        }
        return b.ToString();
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
    /// Lines computes a line diff via the standard LCS dynamic-programming table,
    /// then walks it to emit equal/delete/insert ops in order. Memory is
    /// O(n·m): see docs/issue-0036.html.
    /// </summary>
    internal static List<Op> Lines(string[] a, string[] b)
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

        var ops = new List<Op>(n + m);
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
        return ops;
    }
}
