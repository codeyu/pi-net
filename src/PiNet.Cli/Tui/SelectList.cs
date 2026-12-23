// The highlighted row of a list, shared by the slash-command menu and the model
// picker (Go: slashMenu and picker in internal/tui/state.go, which repeat it).

namespace PiNet.Cli.Tui;

/// <summary>SelectList is a non-empty list with one highlighted item. It does not know how it is drawn.</summary>
internal sealed class SelectList<T>(IReadOnlyList<T> items, int index = 0)
{
    public IReadOnlyList<T> Items { get; } = items.Count > 0 ? items : throw new ArgumentException("empty list", nameof(items));

    public int Index { get; private set; } = Math.Clamp(index, 0, items.Count - 1);

    public T Current => Items[Index];

    /// <summary>Move changes the highlight by delta and stops at both ends.</summary>
    public void Move(int delta) => Index = (int)Math.Clamp((long)Index + delta, 0, Items.Count - 1);

    /// <summary>
    /// First is the item on the first of height rows. The highlight stays in the
    /// middle where it can, so it is always on screen with its neighbors. (pigo
    /// cuts the menu at 8 items, and draws the picker past the end of the screen.)
    /// </summary>
    public int First(int height) => Math.Clamp(Index - height / 2, 0, Math.Max(0, Items.Count - height));
}

/// <summary>PickerItem is one row to choose, such as a model: its id, and what the row says.</summary>
internal sealed record PickerItem(string Id, string Label);

/// <summary>
/// Picker is a full-screen list that a command opens, injected so that the TUI knows
/// nothing of providers and sessions: what to choose, the rows, the id in use, and the
/// choice, which returns the status to show.
/// </summary>
internal sealed record Picker(string Title, Func<IReadOnlyList<PickerItem>> Items, Func<string> Current, Func<string, string> Choose);

/// <summary>PickerList is a picker's rows, narrowed by the words typed so far.</summary>
internal sealed class PickerList
{
    private IReadOnlyList<PickerItem> _all;

    /// <summary>The list starts at the item in use, if it is there.</summary>
    public PickerList(IReadOnlyList<PickerItem> items, string current)
    {
        _all = items;
        Refresh(current);
    }

    public string Search { get; private set; } = "";

    /// <summary>What matches; null when nothing does.</summary>
    public SelectList<PickerItem>? Shown { get; private set; }

    public void Type(string text) => Narrow(Search + string.Join(' ', text.Split((char[]?)['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)));

    public void Erase() => Narrow(Search.Length == 0 ? "" : Search[..System.Globalization.StringInfo.ParseCombiningCharacters(Search)[^1]]);

    /// <summary>Replace puts in a longer list and keeps the search and the highlight.</summary>
    public void Replace(IReadOnlyList<PickerItem> items)
    {
        _all = items;
        Refresh(Shown?.Current.Id);
    }

    private void Narrow(string search)
    {
        Search = search;
        Refresh(null); // the first is the best guess now
    }

    private void Refresh(string? highlight)
    {
        var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = _all.Where(item => words.All(w => item.Label.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        Shown = found.Count == 0 ? null : new(found, found.FindIndex(item => item.Id == highlight));
    }
}
