// This file turns a web page into Markdown for the webfetch tool (US-012, #128; Go:
// htmlmarkdown.go, which leaves the work to a library). AngleSharp reads the HTML,
// as forgiving as a browser; what to keep of it is decided here: headings, lists,
// links, code and tables. Bold and italics say little to a model and cost tokens.

using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace PiNet.AgentTool;

/// <summary>HtmlMarkdown converts one page.</summary>
internal sealed partial class HtmlMarkdown
{
    // Not text, or not for reading.
    private static readonly HashSet<string> Dropped =
    [
        "head", "script", "style", "link", "meta", "iframe", "noscript", "template", "svg", "math", "canvas", "audio", "video", "object",
        "nav", "aside", "dialog", "input", "button", "select", "textarea",
    ];

    // Elements that start on a line of their own.
    private static readonly HashSet<string> Blocks =
    [
        "p", "div", "section", "article", "main", "header", "footer", "address", "figure", "figcaption", "details", "summary",
        "form", "fieldset", "dl", "dt", "dd", "table", "tr", "ul", "ol", "center", "hgroup",
    ];

    // A page can be nested without end, on purpose or not, and the program must not
    // run out of stack. No page people read comes close.
    private const int MaxDepth = 500;

    // Each level of a list or a quote repeats its indentation on every line.
    private const int MaxIndent = 12;

    private readonly Uri _base;

    private HtmlMarkdown(Uri address) => _base = address;

    /// <summary>Convert returns the title and the text of a page. address resolves its relative links.</summary>
    public static (string Title, string Text) Convert(string html, Uri address)
    {
        using var document = new HtmlParser().ParseDocument(html);
        if (document.QuerySelector("base[href]")?.GetAttribute("href") is { } href && Uri.TryCreate(address, href, out var other))
        {
            address = other;
        }
        var converter = new HtmlMarkdown(address);
        var text = "";
        // Where a page says what its main part is, the rest is menus.
        if (document.QuerySelector("main, [role=main]") is { } main)
        {
            text = converter.Render(main, 0, 0);
        }
        if (text.Length == 0 && document.Body is { } body)
        {
            text = converter.Render(body, 0, 0);
        }
        return (OneLine(document.Title ?? ""), text);
    }

    private string Render(INode node, int depth, int indent)
    {
        var writer = new Writer();
        Children(node, writer, depth, indent);
        return writer.ToString();
    }

    private void Children(INode node, Writer writer, int depth, int indent)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    writer.Text(text.Data);
                    break;
                case IElement element when depth < MaxDepth:
                    Element(element, writer, depth + 1, indent);
                    break;
            }
        }
    }

    private void Element(IElement element, Writer writer, int depth, int indent)
    {
        var name = element.LocalName;
        if (Dropped.Contains(name) || IsHidden(element) || IsPageFrame(element))
        {
            return;
        }
        switch (name)
        {
            case "br":
                writer.Break(1);
                break;
            case "hr":
                Block("---");
                break;
            case "img":
                if (OneLine(element.GetAttribute("alt") ?? "") is { Length: > 0 } alt)
                {
                    writer.Raw($"[image: {alt}]");
                }
                break;
            case ['h', >= '1' and <= '6']:
                if (Flat() is { Length: > 0 } heading)
                {
                    // In a link or a cell it is only large text.
                    Block(element.Closest("a, td, th") is null ? new string('#', name[1] - '0') + " " + heading : heading);
                }
                break;
            case "a":
                Link(element, Flat(), writer);
                break;
            case "code" or "kbd" or "samp" when OneLine(element.TextContent) is { Length: > 0 } code:
                writer.Raw(code.Contains('`') ? $"`` {code} ``" : $"`{code}`");
                break;
            case "pre":
                var source = Source(element);
                if (!string.IsNullOrWhiteSpace(source))
                {
                    var fence = new string('`', Math.Max(3, Ticks().Matches(source).Select(m => m.Length + 1).DefaultIfEmpty().Max()));
                    Block($"{fence}{Language(element)}\n{source}\n{fence}");
                }
                break;
            case "blockquote" when indent < MaxIndent:
                if (Render(element, depth, indent + 1) is { Length: > 0 } quote)
                {
                    Block("> " + quote.Replace("\n", "\n> "));
                }
                break;
            case "li":
                var item = Render(element, depth, indent + 1);
                if (item.Length > 0)
                {
                    var mark = Mark(element);
                    writer.Break(1);
                    writer.Raw(mark + (indent < MaxIndent ? LineStart().Replace(item, new string(' ', mark.Length)) : item));
                    writer.Break(1);
                }
                break;
            case "table" when element.QuerySelector("table, pre, ul, ol, h1, h2, h3, h4, h5, h6, p + p") is null:
                Block(Table(element, depth, indent));
                break;
            case "td" or "th": // of a table that only arranges the page
                writer.Break(1);
                Children(element, writer, depth, indent);
                writer.Break(1);
                break;
            default:
                // A list inside an item follows it closely; everything else stands apart.
                var lines = !Blocks.Contains(name) ? 0 : name is "tr" || (name is "ul" or "ol" && element.ParentElement?.LocalName == "li") ? 1 : 2;
                writer.Break(lines);
                Children(element, writer, depth, indent);
                writer.Break(lines);
                break;
        }

        string Flat() => OneLine(Render(element, depth, indent));

        void Block(string text)
        {
            writer.Break(2);
            writer.Raw(text);
            writer.Break(2);
        }
    }

    // What people do not see is noise, or text meant only for a model.
    private static bool IsHidden(IElement element) =>
        element.HasAttribute("hidden") || (element.GetAttribute("style") is { } style && Hidden().IsMatch(style));

    // The header of a page is a menu; that of an article is its title.
    private static bool IsPageFrame(IElement element) =>
        element.LocalName is "header" or "footer" && element.Closest("article, main, [role=main]") is null;

    private void Link(IElement element, string text, Writer writer)
    {
        if (text.Length == 0)
        {
            return;
        }
        var href = element.GetAttribute("href")?.Trim();
        // "#part" leads to the same page. Others, such as javascript:, lead nowhere.
        writer.Raw(!string.IsNullOrEmpty(href) && href[0] != '#' && Uri.TryCreate(_base, href, out var target) && target.Scheme is "http" or "https" or "mailto"
            ? $"[{text}]({target.AbsoluteUri})" : text);
    }

    private static string Mark(IElement item)
    {
        if (item.ParentElement is not { LocalName: "ol" } list)
        {
            return "- ";
        }
        var first = int.TryParse(list.GetAttribute("start"), out var start) ? start : 1;
        var before = 0;
        for (var other = item.PreviousElementSibling; other is not null; other = other.PreviousElementSibling)
        {
            before += other.LocalName == "li" ? 1 : 0;
        }
        return $"{first + before}. ";
    }

    private static string Source(IElement pre)
    {
        foreach (var line in pre.QuerySelectorAll("br").ToArray())
        {
            line.TextContent = "\n";
        }
        return pre.TextContent.ReplaceLineEndings("\n").Trim('\n').TrimEnd();
    }

    private static string Language(IElement pre) =>
        LanguageClass().Match($"{pre.QuerySelector("code")?.ClassName} {pre.ClassName} {pre.ParentElement?.ClassName}") is { Success: true } match
            ? match.Groups[1].Value : "";

    private string Table(IElement table, int depth, int indent)
    {
        var lines = new StringBuilder();
        foreach (var row in table.QuerySelectorAll("tr").Where(r => !IsHidden(r)))
        {
            var cells = row.Children.Where(c => c.LocalName is "td" or "th").Select(c => OneLine(Render(c, depth, indent)).Replace("|", "\\|")).ToArray();
            if (cells.All(c => c.Length == 0))
            {
                continue;
            }
            var first = lines.Length == 0;
            lines.Append(first ? "" : "\n").Append("| ").AppendJoin(" | ", cells).Append(" |");
            if (first)
            {
                lines.Append("\n|").Insert(lines.Length, " --- |", cells.Length);
            }
        }
        return lines.ToString();
    }

    private static string OneLine(string text) => Spaces().Replace(text, " ").Trim();

    // Writer collapses white space as a browser does, and never leaves more than one
    // blank line.
    private sealed class Writer
    {
        private readonly StringBuilder _text = new();
        private bool _space;
        private int _lines;

        public void Break(int lines) => _lines = Math.Max(_lines, lines);

        public void Text(string text)
        {
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    _space = true;
                }
                else
                {
                    Begin();
                    _text.Append(c);
                }
            }
        }

        public void Raw(string text)
        {
            if (text.Length > 0)
            {
                Begin();
                _text.Append(text);
            }
        }

        private void Begin()
        {
            if (_text.Length > 0)
            {
                _text.Append('\n', _lines).Append(_space && _lines == 0 ? " " : "");
            }
            (_space, _lines) = (false, 0);
        }

        public override string ToString() => _text.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // After every line break, unless the line is blank.
    [GeneratedRegex(@"(?<=\n)(?!\n)")]
    private static partial Regex LineStart();

    [GeneratedRegex("`+")]
    private static partial Regex Ticks();

    [GeneratedRegex(@"display\s*:\s*none|visibility\s*:\s*hidden", RegexOptions.IgnoreCase)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"\b(?:language|lang|highlight-source)-([\w+#-]+)")]
    private static partial Regex LanguageClass();
}
