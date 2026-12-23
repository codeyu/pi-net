// The diff in a tool result, for both front ends (#560; Go: internal/cli/ui/diffrender.go).

namespace PiNet.Cli;

internal enum DiffLineKind
{
    Context,
    Added,
    Removed,

    /// <summary>Where a hunk is, or how much was left out.</summary>
    Place,
}

internal static class DiffText
{
    /// <summary>
    /// Split takes a result apart: what it says, and the lines of its diff, without the
    /// two header lines, which repeat the path of the call. isDiff is whether the tool
    /// says there is one: "- item" in some output is no deletion.
    /// </summary>
    internal static (string Text, IReadOnlyList<string> Lines) Split(string text, bool isDiff)
    {
        text = text.ReplaceLineEndings("\n").TrimEnd('\n');
        var at = isDiff ? text.IndexOf("\n--- a/", StringComparison.Ordinal) : -1;
        return at < 0 ? (text, []) : (text[..at], [.. text[(at + 1)..].Split('\n').Skip(2)]);
    }

    internal static DiffLineKind KindOf(string line) => line switch
    {
        ['+', ..] => DiffLineKind.Added,
        ['-', ..] => DiffLineKind.Removed,
        ['@' or '…', ..] => DiffLineKind.Place,
        _ => DiffLineKind.Context,
    };
}
