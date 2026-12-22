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

/// <summary>PickerItem is one model to choose: the id to switch to, and what the row says.</summary>
internal sealed record PickerItem(string Id, string Label);

/// <summary>
/// ModelPicker is what the TUI needs to let the user choose a model, injected so
/// that the TUI knows nothing of providers: the models, the id in use, and the
/// switch, which returns the status to show.
/// </summary>
internal sealed record ModelPicker(Func<IReadOnlyList<PickerItem>> Items, Func<string> Current, Func<string, string> Switch);
