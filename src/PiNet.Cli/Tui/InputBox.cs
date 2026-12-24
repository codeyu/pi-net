// The input box (#390, #401, #403, #411 and "collapse multi-line pastes"; Go:
// internal/cli/tui/input.go and the paste and history parts of model.go): several
// lines, earlier inputs, and long pastes folded into a placeholder. Editing itself
// is Tuinet's TextArea, as it is a textarea widget in pigo.

using System.Globalization;
using System.Text.RegularExpressions;
using Tuinet;
using Tuinet.Widgets;

namespace PiNet.Cli.Tui;

/// <summary>InputBox is what the user is typing.</summary>
internal sealed partial class InputBox
{
    /// <summary>The box grows to this many rows, then it scrolls.</summary>
    internal const int MaxRows = 6;

    // A paste beyond this is folded. pigo folds every paste of two lines or more;
    // a few lines are better seen, and they can still be edited.
    internal const int MaxPasteLines = 5;
    internal const int MaxPasteChars = 1000;

    // Not readonly: Tuinet's Render takes widget state by ref.
    private TextAreaState _text = new("");

    // The folded pastes, by number. They are kept as long as pinet runs: an input
    // taken from the history can still name them. (pigo drops them when the input is
    // sent; the same input sent again has only the placeholder.)
    private readonly List<string> _pastes = [];

    private readonly List<string> _history = [];

    // While an earlier input is shown: which one, its text, and what was being
    // typed before. An edit ends that, so it cannot be lost by another arrow key.
    private (int Index, string Shown, string Draft)? _browsing;

    private (string Text, int Width, int Rows) _measured = ("", 0, 1);

    public string Text => _text.Text;

    /// <summary>What to send: Text with every folded paste in full.</summary>
    public string Prompt => Placeholder().Replace(Text, m =>
        int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= _pastes.Count
            ? _pastes[number - 1] : m.Value);

    /// <summary>The part selected with the mouse or Shift, or "".</summary>
    public string Selection => _text.Selection.ToString();

    /// <summary>Unselect leaves the text as it is.</summary>
    public void Unselect() => _text.MoveCaret(_text.Caret, false);

    public void Clear() => Set("");

    public void Set(string text)
    {
        // Not _text.Set or Clear: in Tuinet 0.1.0, Text still returns the old text
        // after the box was emptied that way.
        _text = new(text);
        _text.MoveCaret(_text.Length, false);
    }

    /// <summary>Remember adds an input to the history, unless it repeats the last one.</summary>
    public void Remember(string text)
    {
        _browsing = null;
        text = text.Trim();
        if (text.Length > 0 && (_history.Count == 0 || _history[^1] != text))
        {
            _history.Add(text);
        }
    }

    /// <summary>Paste inserts text, or a placeholder for it when it is long.</summary>
    public void Paste(string text)
    {
        text = text.ReplaceLineEndings("\n");
        var lines = text.TrimEnd('\n').Count(c => c == '\n') + 1;
        // The box turns tabs into spaces, which would break a pasted Makefile.
        if (lines > MaxPasteLines || text.Length > MaxPasteChars || (lines > 1 && text.Contains('\t')))
        {
            _pastes.Add(text);
            text = $"[Pasted text #{_pastes.Count} +{lines} lines]";
        }
        _text.Insert(text);
    }

    /// <summary>PasteImage inserts a placeholder for the image in a file.</summary>
    public void PasteImage(string path)
    {
        _pastes.Add($"@image:\"{path}\"");
        _text.Insert($"[Image #{_pastes.Count}]");
    }

    /// <summary>
    /// ContinueLine turns a backslash at the end into a line break and reports
    /// whether it did. It is the way to a new line that works in every terminal:
    /// many send the same for Enter and Shift+Enter, and on Windows Alt+Enter
    /// switches to full screen. A path that ends in a backslash is not one.
    /// </summary>
    public bool ContinueLine()
    {
        var text = Text;
        if (_text.Caret != text.Length || !text.EndsWith('\\'))
        {
            return false;
        }
        var word = text[(text.LastIndexOfAny([' ', '\n']) + 1)..^1];
        if (word.Contains('\\') || word.Contains(':'))
        {
            return false;
        }
        Delete(text.Length - 1, text.Length);
        _text.Insert("\n");
        return true;
    }

    /// <summary>Handle applies an editing key.</summary>
    public void Handle(KeyEvent key)
    {
        // Some terminals tell these from Enter.
        if (key.Code == KeyCode.Enter || key.IsCtrl('j'))
        {
            _text.Insert("\n");
        }
        else if (key.Is(KeyCode.Up, Modifiers.None) || key.Is(KeyCode.Down, Modifiers.None))
        {
            // At the first row the widget would go to its start, and the history would
            // take two presses for every step.
            var up = key.Code == KeyCode.Up;
            if (RowOf(_text.Caret, seenFrom: up ? 0 : _text.Length) == RowOf(up ? 0 : _text.Length, seenFrom: up ? 0 : _text.Length))
            {
                Browse(up ? -1 : 1);
            }
            else
            {
                _text.Handle(key);
            }
        }
        else if (!_text.HasSelection && key.Is(KeyCode.Backspace, Modifiers.None) && PlaceholderAt(_text.Caret, atEnd: true) is { } before)
        {
            Delete(before.Index, _text.Caret);
        }
        else if (!_text.HasSelection && key.Is(KeyCode.Delete, Modifiers.None) && PlaceholderAt(_text.Caret, atEnd: false) is { } after)
        {
            Delete(_text.Caret, _text.Caret + after.Length);
        }
        else if (!HandleShellKey(key))
        {
            _text.Handle(key);
        }
    }

    // The keys of a shell's line editor that the widget does not have, or uses for
    // something else.
    private bool HandleShellKey(KeyEvent key)
    {
        var caret = _text.Caret;
        var start = caret - _text.CaretColumn;
        if (key.IsCtrl('a'))
        {
            _text.MoveCaret(start, false);
        }
        else if (key.IsCtrl('e'))
        {
            _text.MoveCaret(start + _text.Line(_text.CaretLine).Length, false);
        }
        else if (key.IsCtrl('u'))
        {
            Delete(start == caret ? Math.Max(0, caret - 1) : start, caret); // at the start: join the lines
        }
        else if (key.IsCtrl('k'))
        {
            var end = start + _text.Line(_text.CaretLine).Length;
            Delete(caret, end == caret ? Math.Min(_text.Length, caret + 1) : end);
        }
        else if (key.IsCtrl('w'))
        {
            _text.Handle(new KeyEvent(KeyCode.Backspace, default, Modifiers.Ctrl, KeyKind.Press));
        }
        else
        {
            return false;
        }
        return true;
    }

    private void Delete(int from, int to)
    {
        if (from < to)
        {
            _text.Select(from, to);
            _text.DeleteSelection();
        }
    }

    // A placeholder is deleted whole: half of one is sent as it stands, and the
    // paste would be missing.
    private Match? PlaceholderAt(int caret, bool atEnd) =>
        Placeholder().Matches(Text).FirstOrDefault(m => (atEnd ? m.Index + m.Length : m.Index) == caret);

    private void Browse(int step)
    {
        var text = Text;
        var (index, _, draft) = _browsing is { } at && at.Shown == text ? at : (_history.Count, "", text);
        index += step;
        if (index < 0 || index > _history.Count)
        {
            return;
        }
        var shown = index == _history.Count ? draft : _history[index];
        _browsing = index == _history.Count ? null : (index, shown, draft);
        Set(shown);
    }

    /// <summary>Rows is how many rows the text takes in width columns, at most MaxRows.</summary>
    public int Rows(int width)
    {
        if (_measured.Text != Text || _measured.Width != width)
        {
            _measured = (Text, width, 0);
            _measured.Rows = RowOf(_text.Length, seenFrom: 0) + 1;
        }
        return _measured.Rows;
    }

    // RowOf is the row of a caret on a screen of MaxRows rows that was first at
    // seenFrom and scrolled no more than it had to. Only the widget knows how it
    // wraps, so this asks it.
    private int RowOf(int caret, int seenFrom)
    {
        var copy = new TextAreaState(Text);
        var screen = new CellBuffer(Math.Max(1, _measured.Width), MaxRows);
        foreach (var at in new[] { seenFrom, caret })
        {
            copy.MoveCaret(at, false);
            screen.Clear();
            new TextArea { Focused = true }.Render(screen.Area, screen, ref copy);
        }
        return screen.CursorY;
    }

    public void Render(CellBuffer frame, Rect area) => new TextArea { Focused = true }.Render(area, frame, ref _text);

    /// <summary>HandleMouse places the caret or selects.</summary>
    public void HandleMouse(MouseEvent mouse) => _text.HandleMouse(mouse, 1);

    [GeneratedRegex(@"\[(?:Pasted text #(?=\d+ )|Image #(?=\d+\]))(\d+)(?: \+\d+ lines)?\]")]
    private static partial Regex Placeholder();
}
