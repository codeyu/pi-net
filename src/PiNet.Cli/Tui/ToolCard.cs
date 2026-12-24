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
        if (entry.SubCalls > 0)
        {
            var count = $"{entry.SubCalls} tool {(entry.SubCalls == 1 ? "call" : "calls")}";
            rows.Add([new Span(TextLayout.Truncate(entry.Status == ToolStatus.Running ? $"{count} · {entry.SubCall}" : count, width), theme.ToolResult)]);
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
        var (says, lines) = DiffText.Split(text, entry.IsDiff);
        var rows = MarkdownView.Wrap([new Span(says, theme.ToolResult)], width);
        if (lines.Count == 0)
        {
            return Cut(rows, ResultRows, expanded || entry.IsWhole, theme, width);
        }
        var diff = lines.SelectMany(line => MarkdownView.Wrap([new Span(line, LineStyle(line, theme))], width)).ToList();
        return [.. rows, .. Cut(diff, DiffRows, expanded, theme, width)];
    }

    private static Style LineStyle(string line, TuiTheme theme) => DiffText.KindOf(line) switch
    {
        DiffLineKind.Added => theme.Added,
        DiffLineKind.Removed => theme.Removed,
        DiffLineKind.Place => theme.Accent,
        _ => theme.ToolResult,
    };

    internal static List<Span[]> Cut(List<Span[]> rows, int max, bool expanded, TuiTheme theme, int width) =>
        // The hint takes a row, so leaving out a single one would gain nothing.
        expanded || rows.Count <= max + 1 ? rows
            : [.. rows.Take(max), [new Span(TextLayout.Truncate($"… {rows.Count - max} more rows · Ctrl+O", width), theme.Accent)]];
}
