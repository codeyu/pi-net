// The scroll position of the transcript (#92; Go: the viewport in
// internal/tui/model.go).

namespace PiNet.Cli.Tui;

/// <summary>
/// TranscriptScroll decides which rows are on screen. It either follows the
/// newest output or holds the place the user scrolled up to. The place is an
/// entry and a row in it, not a count of rows from the top: a count would point
/// at other text once a narrower window wraps the entries above differently or
/// Ctrl+O opens one of them.
/// </summary>
internal sealed class TranscriptScroll
{
    // The row at the top of the screen; null while following.
    private (int Entry, int Row)? _top;

    /// <summary>Following is true while the newest output stays in view.</summary>
    public bool Following => _top is null;

    /// <summary>The place scrolled up to; null while following.</summary>
    public (int Entry, int Row)? Top => _top;

    /// <summary>MoveTo puts a row at the top of the screen.</summary>
    public void MoveTo(int entry, int row) => _top = (entry, row);

    /// <summary>Follow goes back to the newest output.</summary>
    public void Follow() => _top = null;

    /// <summary>
    /// Visible returns the rows that fill height. layout gives the rows of one
    /// entry (at least one). Reaching the end of the transcript resumes following.
    /// </summary>
    public List<T> Visible<T>(int count, int height, Func<int, IReadOnlyList<T>> layout)
    {
        if (_top is var (entry, row) && entry < count)
        {
            var rows = new List<T>();
            for (var i = entry; i < count && rows.Count <= height; i++)
            {
                var lines = layout(i);
                rows.AddRange(i == entry ? lines.Skip(Math.Min(row, lines.Count - 1)) : lines);
            }
            if (rows.Count > height) // more below: not at the end yet
            {
                return rows[..height];
            }
        }
        _top = null;
        var tail = new List<T>();
        for (var i = count - 1; i >= 0 && tail.Count < height; i--)
        {
            tail.InsertRange(0, layout(i));
        }
        return tail.Count > height ? tail[^height..] : tail;
    }

    /// <summary>Scroll moves by rows: up when negative, down when positive.</summary>
    public void Scroll<T>(int rows, int count, int height, Func<int, IReadOnlyList<T>> layout)
    {
        if ((_top ?? TailTop(count, height, layout)) is not var (entry, row) || entry >= count)
        {
            return; // everything fits
        }
        row = Math.Min(row, layout(entry).Count - 1) + rows;
        while (row < 0 && entry > 0)
        {
            row += layout(--entry).Count;
        }
        while (entry < count && row >= layout(entry).Count)
        {
            row -= layout(entry++).Count;
        }
        _top = (entry, Math.Max(row, 0));
        Visible(count, height, layout); // resume following when that is the end
    }

    // TailTop is the row at the top of the screen while following, or null when
    // there is nothing to scroll.
    private static (int Entry, int Row)? TailTop<T>(int count, int height, Func<int, IReadOnlyList<T>> layout)
    {
        var total = 0;
        for (var i = count - 1; i >= 0; i--)
        {
            total += layout(i).Count;
            if (total >= height)
            {
                return (i, total - height);
            }
        }
        return null;
    }
}
