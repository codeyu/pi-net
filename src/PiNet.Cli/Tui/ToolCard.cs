// How a tool call and its result look in the transcript (US-006, #389, #403,
// #569; Go: internal/cli/tui/toolcard.go). pigo draws a box around each and
// repeats all arguments in it. Here the call is one line and the result is
// indented under it: no rows lost to borders, nothing to clean from copied text,
// and no box characters, which are two columns wide in some CJK consoles.

using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>ToolCard lays out tool calls and results.</summary>
internal static class ToolCard
{
    // Rows shown of a result, and of a diff, before Ctrl+O. pigo counts lines, so
    // one long line can fill the screen.
    internal const int ResultRows = 5;
    internal const int DiffRows = 12;

    // And of a message the user sent, which can hold a long paste.
    internal const int UserRows = 10;

    // Unchanged lines shown around a change.
    private const int DiffContext = 2;

    /// <summary>Marker shows how a call is doing, without color too.</summary>
    internal static string Marker(ToolStatus status) => status switch
    {
        ToolStatus.Running => "⚙ ",
        ToolStatus.Done => "✓ ",
        _ => "! ",
    };

    internal static Style MarkerStyle(ToolStatus status, TuiTheme theme) => status switch
    {
        ToolStatus.Running => theme.ToolCall,
        ToolStatus.Done => theme.Added,
        _ => theme.Error,
    };

    /// <summary>Call is the call on one line; expanded, its arguments in full follow.</summary>
    public static List<Span[]> Call(TranscriptEntry entry, bool expanded, int width, TuiTheme theme)
    {
        var rows = MarkdownView.Wrap([new Span(entry.Text, theme.ToolCall)], width);
        if (expanded && entry.Detail.Length > 0)
        {
            rows.AddRange(MarkdownView.Wrap([new Span(entry.Detail, theme.ToolResult)], width));
        }
        return rows;
    }

    /// <summary>Result is the beginning of a result, or all of it when expanded.</summary>
    public static List<Span[]> Result(TranscriptEntry entry, bool expanded, int width, TuiTheme theme)
    {
        var text = entry.Text.ReplaceLineEndings("\n").TrimEnd();
        if (text.Length == 0)
        {
            return [[new Span("(no output)", theme.ToolResult)]];
        }
        // Only a tool that says so has a diff: "- item" in a file is no deletion.
        var diffAt = entry.IsDiff ? text.IndexOf("\n--- a/", StringComparison.Ordinal) : -1;
        if (diffAt < 0)
        {
            return Cut(MarkdownView.Wrap([new Span(text, theme.ToolResult)], width), ResultRows, expanded, theme, width);
        }
        var rows = MarkdownView.Wrap([new Span(text[..diffAt], theme.ToolResult)], width);
        // The two header lines repeat the path of the call.
        IEnumerable<string> lines = text[(diffAt + 1)..].Split('\n').Skip(2);
        var diff = (expanded ? lines : Changes([.. lines]))
            .SelectMany(line => MarkdownView.Wrap([new Span(line, LineStyle(line, theme))], width)).ToList();
        return [.. rows, .. Cut(diff, DiffRows, expanded, theme, width)];
    }

    // Changes leaves out what is far from any change: the edit tool returns the
    // whole file, and the first rows of that seldom hold the change.
    internal static IEnumerable<string> Changes(string[] lines)
    {
        var last = -1; // the last line returned
        for (var i = 0; i < lines.Length; i++)
        {
            var near = false;
            for (var j = Math.Max(0, i - DiffContext); j <= Math.Min(lines.Length - 1, i + DiffContext); j++)
            {
                near |= lines[j].StartsWith('+') || lines[j].StartsWith('-');
            }
            if (!near)
            {
                continue;
            }
            if (i > last + 1)
            {
                yield return $"… {i - last - 1} unchanged";
            }
            yield return lines[i];
            last = i;
        }
    }

    private static Style LineStyle(string line, TuiTheme theme) =>
        line.StartsWith('+') ? theme.Added : line.StartsWith('-') ? theme.Removed : theme.ToolResult;

    internal static List<Span[]> Cut(List<Span[]> rows, int max, bool expanded, TuiTheme theme, int width) =>
        // The hint takes a row, so leaving out a single one would gain nothing.
        expanded || rows.Count <= max + 1 ? rows
            : [.. rows.Take(max), [new Span(TextLayout.Truncate($"… {rows.Count - max} more rows · Ctrl+O", width), theme.Accent)]];
}
