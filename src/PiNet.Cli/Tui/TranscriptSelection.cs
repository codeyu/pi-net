// Selecting text in the transcript with the mouse (Go:
// internal/cli/tui/selection.go). pigo keeps the place on the screen, so when new
// output moves the text, the mark stays and Ctrl+C copies something else. Here the
// place is in the transcript.

using System.Globalization;
using System.Text;

namespace PiNet.Cli.Tui;

/// <summary>TextPlace is a column in a row of an entry. Places compare in reading order.</summary>
internal readonly record struct TextPlace(int Entry, int Row, int Column) : IComparable<TextPlace>
{
    public int CompareTo(TextPlace other) => (Entry, Row, Column).CompareTo((other.Entry, other.Row, other.Column));
}

/// <summary>TranscriptSelection is the text between two places, both included.</summary>
internal sealed class TranscriptSelection(TextPlace start)
{
    private readonly TextPlace _anchor = start;
    private TextPlace _to = start;

    /// <summary>What is selected, as it was when the mouse last moved; "" for a mere click.</summary>
    public string Text { get; private set; } = "";

    public TextPlace First => _to.CompareTo(_anchor) < 0 ? _to : _anchor;

    public TextPlace Last => _to.CompareTo(_anchor) < 0 ? _anchor : _to;

    /// <summary>Extend moves the end that follows the mouse. rows gives the rows of an entry.</summary>
    public void Extend(TextPlace to, Func<int, (List<Span[]> Rows, int Indent)> rows)
    {
        _to = to;
        Text = to == _anchor ? "" : Read(rows);
    }

    /// <summary>Holds reports whether the same text is still there: a result can come in above it.</summary>
    public bool Holds(int entries, Func<int, (List<Span[]> Rows, int Indent)> rows) => Last.Entry < entries && Read(rows) == Text;

    /// <summary>Columns is the selected part of a row: from From up to but not including To.</summary>
    public (int From, int To) Columns(int entry, int row)
    {
        var (first, last) = (First, Last);
        var before = (entry, row).CompareTo((first.Entry, first.Row));
        var after = (entry, row).CompareTo((last.Entry, last.Row));
        return before < 0 || after > 0 ? (0, 0) : (before == 0 ? first.Column : 0, after == 0 ? last.Column + 1 : int.MaxValue);
    }

    // Read leaves out markers and indentation, which are not part of the text.
    private string Read(Func<int, (List<Span[]> Rows, int Indent)> layout)
    {
        var text = new StringBuilder();
        for (var entry = First.Entry; entry <= Last.Entry; entry++)
        {
            var (rows, indent) = layout(entry);
            for (var row = entry == First.Entry ? First.Row : 0; row < rows.Count && (entry < Last.Entry || row <= Last.Row); row++)
            {
                var (from, to) = Columns(entry, row);
                text.Append(Cut(string.Concat(rows[row].Select(s => s.Text)), Math.Max(from, indent), to).TrimEnd()).Append('\n');
            }
        }
        return text.ToString().Trim('\n');
    }

    /// <summary>Cut returns the characters of row that begin in columns from up to to.</summary>
    internal static string Cut(string row, int from, int to)
    {
        var cut = new StringBuilder();
        for (int i = 0, column = 0; i < row.Length && column < to;)
        {
            var cluster = row.AsSpan(i, StringInfo.GetNextTextElementLength(row, i));
            if (column >= from)
            {
                cut.Append(cluster);
            }
            column += TextLayout.Width(cluster);
            i += cluster.Length;
        }
        return cut.ToString();
    }
}
