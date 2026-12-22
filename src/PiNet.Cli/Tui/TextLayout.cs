// Width-aware text helpers (#91; Go: internal/tui/rendering.go). Widths are
// terminal columns: a CJK character or an emoji takes two. Text is only ever cut
// between grapheme clusters, never inside one.

using System.Globalization;
using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>TextLayout measures, cuts and wraps text by its width on screen.</summary>
internal static class TextLayout
{
    // Punctuation that must not begin a line, or end one (Chinese and Japanese
    // typesetting rules, in short form).
    private const string NoStart = "，。、；：！？）》」』】〉〕”’…—～·,.;:!?)]}%";
    private const string NoEnd = "（《「『【〈〔“‘([{";

    /// <summary>Width is the number of columns text takes.</summary>
    public static int Width(ReadOnlySpan<char> text) => TextWidth.Of(text);

    /// <summary>
    /// Truncate returns text if it fits in width columns, otherwise as much of it
    /// as fits before an ellipsis.
    /// </summary>
    public static string Truncate(string text, int width)
    {
        if (Width(text) <= width)
        {
            return text;
        }
        if (width <= 0)
        {
            return "";
        }
        var end = 0;
        for (var used = 1; end < text.Length;) // 1: the ellipsis
        {
            var length = StringInfo.GetNextTextElementLength(text, end);
            used += Width(text.AsSpan(end, length));
            if (used > width)
            {
                break;
            }
            end += length;
        }
        return text[..end] + "…";
    }

    /// <summary>
    /// Wrap splits text into lines of at most width columns, at its own line
    /// breaks and then at spaces or next to a wide character: Chinese has no
    /// spaces, so breaking only there would leave lines half empty (pigo cuts at
    /// the edge, through English words too). A word longer than a line is cut. A
    /// width of zero or less only splits at line breaks.
    /// </summary>
    public static List<string> Wrap(string text, int width) =>
        [.. WrapRanges(text, width).Select(range => text.Substring(range.Start, range.Length))];

    /// <summary>WrapRanges is Wrap, giving where each line is in text.</summary>
    public static List<(int Start, int Length)> WrapRanges(string text, int width)
    {
        var ranges = new List<(int, int)>();
        var offset = 0;
        foreach (var line in text.Split('\n'))
        {
            WrapLine(line.TrimEnd('\r'), offset, width, ranges);
            offset += line.Length + 1;
        }
        return ranges;
    }

    /// <summary>
    /// ExpandTabs replaces tabs with four spaces. The screen drops control
    /// characters, so indented code would otherwise lose its indentation.
    /// </summary>
    public static string ExpandTabs(string text) => text.Replace("\t", "    ");

    private static void WrapLine(string line, int offset, int width, List<(int Start, int Length)> lines)
    {
        if (width <= 0 || Width(line) <= width)
        {
            lines.Add((offset, line.Length));
            return;
        }
        var start = 0;        // where the current line begins
        var column = 0;       // its width so far
        var breakAt = 0;      // the last place it may break; start when there is none
        var sawWord = false;  // it holds more than indentation
        var previous = ReadOnlySpan<char>.Empty;
        for (var i = 0; i < line.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(line, i);
            var cluster = line.AsSpan(i, length);
            var space = cluster is " ";
            if (sawWord && !space && MayBreak(previous, cluster))
            {
                breakAt = i;
            }
            var columns = Width(cluster);
            // A space at the edge hangs over it: it is trimmed, not carried on.
            if (column + columns > width && !space && i > start)
            {
                var end = breakAt > start ? breakAt : i;
                lines.Add((offset + start, line.AsSpan(start, end - start).TrimEnd(' ').Length));
                start = breakAt = end;
                column = Width(line.AsSpan(start, i - start));
                sawWord = i > start;
                if (column + columns > width && i > start)
                {
                    continue; // still too long: cut again
                }
            }
            column += columns;
            sawWord |= !space;
            previous = cluster;
            i += length;
        }
        lines.Add((offset + start, line.AsSpan(start).TrimEnd(' ').Length));
    }

    private static bool MayBreak(ReadOnlySpan<char> before, ReadOnlySpan<char> after) =>
        before is " "
        || ((Width(before) == 2 || Width(after) == 2)
            && !NoStart.AsSpan().Contains(after[0]) && !NoEnd.AsSpan().Contains(before[^1]));
}
