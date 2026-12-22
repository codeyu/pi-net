// Markdown rendering for the model's replies (#94; Go: internal/tui/markdown.go).
//
// pigo hands the text to glamour, which wraps and colors it by itself. Here
// Markdig (the counterpart of goldmark, the parser inside glamour) only parses,
// and this file turns the tree into rows, so replies keep the theme (#89) and the
// line breaking (#91) of the rest of the screen.

using System.Globalization;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>Span is a piece of text in one style.</summary>
internal readonly record struct Span(string Text, Style Style);

/// <summary>MarkdownView turns Markdown into styled rows of a given width.</summary>
internal sealed class MarkdownView
{
    // Below this, indentation costs more room than it is worth.
    private const int MinInner = 8;

    private static readonly MarkdownPipeline Pipeline = NewPipeline();

    private readonly TuiTheme _theme;
    private readonly string _source;
    private readonly string[] _lines;

    private MarkdownView(string source, TuiTheme theme)
    {
        _source = source;
        _lines = source.Split('\n');
        _theme = theme;
    }

    /// <summary>
    /// Render returns the rows of source, at least one. Only the marks
    /// themselves (and a code block's language or a link's title) go away: what has no rendering
    /// here, such as HTML, is shown as it is.
    /// </summary>
    public static List<Span[]> Render(string source, int width, TuiTheme theme)
    {
        source = source.ReplaceLineEndings("\n");
        List<Span[]> rows;
        try
        {
            rows = new MarkdownView(source, theme).Blocks(Markdown.Parse(source, Pipeline), Math.Max(width, 1));
        }
        catch (ArgumentException)
        {
            // Markdig refuses input nested too deeply. The text comes from a model,
            // so that must not take the screen down.
            rows = Wrap([new Span(source, theme.Assistant)], width);
        }
        return rows.Count > 0 ? rows : [[]];
    }

    private static MarkdownPipeline NewPipeline()
    {
        // Without the CJK rule "**重点：**内容" is not bold: the standard wants a
        // space or punctuation after a "**" that follows punctuation.
        var builder = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
            .UseCjkFriendlyEmphasis();
        // "text\n-" is a heading underlined with one dash. While a reply streams
        // in, that is a list whose first item has not arrived, and the text above
        // it would flash as a heading. "# " headings are the ones models write.
        builder.BlockParsers.Find<ParagraphBlockParser>()!.ParseSetextHeadings = false;
        return builder.Build();
    }

    // --- blocks -------------------------------------------------------------

    private List<Span[]> Blocks(IEnumerable<Block> blocks, int width)
    {
        var rows = new List<Span[]>();
        foreach (var block in blocks)
        {
            // Blank lines are the author's: a tight list stays tight.
            if (rows.Count > 0 && block.Line > 0 && block.Line <= _lines.Length && _lines[block.Line - 1].Trim(' ', '\t', '>').Length == 0)
            {
                rows.Add([]);
            }
            rows.AddRange(Render(block, width));
        }
        return rows;
    }

    private List<Span[]> Render(Block block, int width) => block switch
    {
        HeadingBlock heading => Wrap(Heading(heading), width),
        ParagraphBlock paragraph => Wrap(Inlines(paragraph.Inline, _theme.Assistant), width),
        CodeBlock code => Indent(Code(code, Inner(width, 2)), "  ", "  ", width),
        ListBlock list => List(list, width),
        QuoteBlock quote => Indent(Blocks(quote, Inner(width, 2)), "│ ", "│ ", width),
        ThematicBreakBlock => [[new Span(new string('─', Math.Min(width, 40)), _theme.ToolResult)]],
        Table table => Table(table, width),
        _ => Wrap([new Span(Source(block.Span), _theme.Assistant)], width),
    };

    // Everything after the opening ``` counts as the language. A plain name is left
    // out; anything else is text a model put there by mistake, and is shown.
    private List<Span[]> Code(CodeBlock code, int width)
    {
        var rows = Wrap([new Span(code.Lines.ToString().TrimEnd('\n'), _theme.Code)], width);
        var info = code is FencedCodeBlock fenced ? $"{fenced.Info} {fenced.Arguments}".Trim() : "";
        return info.All(c => char.IsAsciiLetterOrDigit(c) || "+#-_.".Contains(c))
            ? rows
            : [.. Wrap([new Span(info, _theme.ToolResult)], width), .. rows];
    }

    // The first level is recognizable by its style; the others keep their marks,
    // so the level can still be told (glamour does the same).
    private List<Span> Heading(HeadingBlock heading)
    {
        var style = _theme.Accent.Patch(new Style(default, default, Attr.Bold));
        var spans = Inlines(heading.Inline, style);
        if (heading.Level > 1)
        {
            spans.Insert(0, new Span(new string('#', heading.Level) + " ", style));
        }
        return spans;
    }

    private List<Span[]> List(ListBlock list, int width)
    {
        var rows = new List<Span[]>();
        var number = int.TryParse(list.OrderedStart, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.Cast<ListItemBlock>())
        {
            var marker = list.IsOrdered ? $"{number++}{list.OrderedDelimiter} " : "• ";
            var body = Blocks(item, Inner(width, marker.Length));
            if (rows.Count > 0 && item.Line > 0 && _lines[item.Line - 1].Trim(' ', '\t', '>').Length == 0)
            {
                rows.Add([]);
            }
            rows.AddRange(Indent(body.Count > 0 ? body : [[]], marker, new string(' ', marker.Length), width));
        }
        return rows;
    }

    private List<Span[]> Indent(List<Span[]> rows, string first, string rest, int width) =>
        Indent(rows, new Span(first, _theme.ToolResult), new Span(rest, _theme.ToolResult), width);

    /// <summary>
    /// Inner is the room left inside an indentation, or all of it when that would
    /// leave too little; Indent then puts the marker on a row of its own.
    /// </summary>
    public static int Inner(int width, int indent) => width - indent >= MinInner ? width - indent : width;

    /// <summary>Indent puts first before the first of rows, which are Inner wide, and rest before the others.</summary>
    public static List<Span[]> Indent(List<Span[]> rows, Span first, Span rest, int width) =>
        Inner(width, first.Text.Length) == width
            ? first.Text.Trim().Length > 0 ? [[first with { Text = first.Text.Trim() }], .. rows] : rows
            : [.. rows.Select((row, i) => (Span[])[i == 0 ? first : rest, .. row])];

    // --- tables -------------------------------------------------------------

    private List<Span[]> Table(Table table, int width)
    {
        var cells = table.Cast<TableRow>()
            .Select(row => row.Cast<TableCell>().Select(cell => CellSpans(cell, row.IsHeader)).ToList()).ToList();
        var columns = cells.Max(row => row.Count);
        var widths = Enumerable.Range(0, columns)
            .Select(c => Math.Max(1, cells.Max(row => c < row.Count ? row[c].Sum(s => TextLayout.Width(s.Text)) : 0))).ToArray();
        var room = width - (columns - 1) * 3;
        // The source is shown when there is no room for columns, or when Markdig
        // lost a row, which it does for some malformed tables.
        var source = Source(table.Span);
        if ((room < columns * 4 && widths.Sum() > room)
            || Letters(source) > cells.Sum(row => row.Sum(cell => cell.Sum(s => Letters(s.Text)))))
        {
            return Wrap([new Span(source, _theme.Assistant)], width);
        }
        while (widths.Sum() > room)
        {
            widths[Array.IndexOf(widths, widths.Max())]--; // the widest column wraps first
        }

        var rows = new List<Span[]>();
        for (var r = 0; r < cells.Count; r++)
        {
            var wrapped = Enumerable.Range(0, columns).Select(c => c < cells[r].Count ? Wrap(cells[r][c], widths[c]) : [[]]).ToList();
            for (var line = 0; line < wrapped.Max(w => w.Count); line++)
            {
                var row = new List<Span>();
                for (var c = 0; c < columns; c++)
                {
                    if (c > 0)
                    {
                        row.Add(new Span(" │ ", _theme.ToolResult));
                    }
                    Span[] cell = line < wrapped[c].Count ? wrapped[c][line] : [];
                    var pad = widths[c] - cell.Sum(s => TextLayout.Width(s.Text));
                    var right = c < table.ColumnDefinitions.Count && table.ColumnDefinitions[c].Alignment == TableColumnAlign.Right;
                    row.AddRange(right ? [new Span(new string(' ', pad), default), .. cell] : [.. cell, new Span(new string(' ', pad), default)]);
                }
                rows.Add([.. row]);
            }
            if (table[r] is TableRow { IsHeader: true })
            {
                rows.Add([new Span(string.Join("─┼─", widths.Select(w => new string('─', w))), _theme.ToolResult)]);
            }
        }
        return rows;
    }

    private static int Letters(string text) => text.Count(char.IsLetterOrDigit);

    private List<Span> CellSpans(TableCell cell, bool header)
    {
        var style = header ? _theme.Assistant.Patch(new Style(default, default, Attr.Bold)) : _theme.Assistant;
        return [.. cell.OfType<LeafBlock>().SelectMany(leaf => Inlines(leaf.Inline, style))];
    }

    // --- inlines ------------------------------------------------------------

    private List<Span> Inlines(ContainerInline? container, Style style)
    {
        var spans = new List<Span>();
        foreach (var inline in container ?? [])
        {
            switch (inline)
            {
                case LiteralInline literal:
                    spans.Add(new Span(literal.Content.ToString(), style));
                    break;
                case CodeInline code:
                    spans.Add(new Span(code.Content, style.Patch(_theme.Code)));
                    break;
                case LineBreakInline:
                    // The standard joins the lines with a space. Models break lines
                    // on purpose, and Chinese has no spaces to join with.
                    spans.Add(new Span("\n", style));
                    break;
                case EmphasisInline emphasis:
                    var attribute = emphasis.DelimiterChar == '~' ? Attr.Strike : emphasis.DelimiterCount >= 2 ? Attr.Bold : Attr.Italic;
                    spans.AddRange(Inlines(emphasis, style.Patch(new Style(default, default, attribute))));
                    break;
                case LinkInline link:
                    AddLink(spans, link, style);
                    break;
                case AutolinkInline auto:
                    spans.Add(new Span(auto.Url, style.Patch(new Style(default, default, Attr.Underline))));
                    break;
                case HtmlInline html:
                    spans.Add(new Span(html.Tag, style));
                    break;
                case HtmlEntityInline entity:
                    spans.Add(new Span(entity.Transcoded.ToString(), style));
                    break;
                case ContainerInline other:
                    spans.AddRange(Inlines(other, style));
                    break;
                default:
                    spans.Add(new Span(Source(inline.Span), style));
                    break;
            }
        }
        return spans;
    }

    // The address is shown: a terminal has nothing to hover over, and a label
    // alone could claim to lead somewhere else.
    private void AddLink(List<Span> spans, LinkInline link, Style style)
    {
        var label = Inlines(link, style.Patch(new Style(default, default, Attr.Underline)));
        spans.AddRange(label);
        if (link.Url is { Length: > 0 } url && url != string.Concat(label.Select(s => s.Text)))
        {
            spans.Add(new Span(label.Count > 0 ? $" ({url})" : url, style));
        }
    }

    private string Source(SourceSpan span) =>
        span.Start >= 0 && span.Start < _source.Length && span.Length > 0
            ? _source.Substring(span.Start, Math.Min(span.Length, _source.Length - span.Start))
            : "";

    // --- wrapping -----------------------------------------------------------

    /// <summary>Wrap breaks styled text into rows, as TextLayout.Wrap does for plain text.</summary>
    public static List<Span[]> Wrap(IReadOnlyList<Span> spans, int width)
    {
        spans = [.. spans.Select(s => s with { Text = TextLayout.ExpandTabs(s.Text) })];
        var text = string.Concat(spans.Select(s => s.Text));
        var rows = new List<Span[]>();
        var index = 0; // the span that holds the current position
        var offset = 0; // where that span begins in text
        foreach (var (start, length) in TextLayout.WrapRanges(text, width))
        {
            var row = new List<Span>();
            for (var at = start; at < start + length;)
            {
                while (at >= offset + spans[index].Text.Length)
                {
                    offset += spans[index++].Text.Length;
                }
                var take = Math.Min(start + length, offset + spans[index].Text.Length) - at;
                row.Add(new Span(text.Substring(at, take), spans[index].Style));
                at += take;
            }
            rows.Add([.. row]);
        }
        return rows;
    }
}
