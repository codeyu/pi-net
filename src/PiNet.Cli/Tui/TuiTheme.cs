// The TUI's theme layer (#89; Go: internal/tui/theme.go): every color decision
// is here, so the transcript, the input line and the hint share one palette.
//
// Colors are the 16 ANSI ones, which the user's terminal maps to its own scheme;
// only the logo has others.
// NO_COLOR is not handled here as it is in pigo: Tuinet honors it for the whole
// screen when it writes (ColorMode.None). Meaning must therefore never rest on
// color alone; the role prefixes ("you>", "●", "⚙", "↳", "·", ToolCard.Marker) carry it.

using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>ThemeMode selects the palette.</summary>
internal enum ThemeMode
{
    /// <summary>Bright inks for a dark background (the default).</summary>
    Dark,

    /// <summary>Darker inks for a light background.</summary>
    Light,
}

/// <summary>TuiTheme holds the style of every element the TUI draws.</summary>
/// <param name="User">The user's own prompt lines and the input prompt.</param>
/// <param name="Assistant">The reply text.</param>
/// <param name="ToolCall">A tool-call line.</param>
/// <param name="ToolResult">A tool-result line.</param>
/// <param name="System">Local status lines, such as an interrupt.</param>
/// <param name="Accent">Hints, the running status, headings and a reply's marker.</param>
/// <param name="Error">Error lines.</param>
/// <param name="Code">Code in a reply.</param>
/// <param name="Added">A line an edit added, and the marker of a tool that succeeded.</param>
/// <param name="Removed">A line an edit removed.</param>
/// <param name="Thumb">The scrollbar: a background, so it needs no character.</param>
internal sealed record TuiTheme(
    Style User, Style Assistant, Style ToolCall, Style ToolResult, Style System, Style Accent, Style Error, Style Code,
    Style Added, Style Removed, Style Thumb)
{
    /// <summary>
    /// Build returns the theme for mode. Both leave the reply in the terminal's
    /// own text color: pigo picks white or black, and since nothing tells it the
    /// background, its white replies cannot be read on a light terminal.
    /// </summary>
    public static TuiTheme Build(ThemeMode mode) => mode == ThemeMode.Light
        ? new(
            User: Fg(Color.Blue, Attr.Bold), Assistant: Style.Default,
            ToolCall: Fg(Color.Magenta), ToolResult: Fg(Color.BrightBlack),
            System: Fg(Color.Yellow), Accent: Fg(Color.Cyan), Error: Fg(Color.Red, Attr.Bold), Code: Fg(Color.Green),
            Added: Fg(Color.Green), Removed: Fg(Color.Red), Thumb: Fg(Color.BrightBlack, Attr.Reverse))
        : new(
            User: Fg(Color.BrightBlue, Attr.Bold), Assistant: Style.Default,
            ToolCall: Fg(Color.BrightMagenta), ToolResult: Fg(Color.BrightBlack),
            System: Fg(Color.BrightYellow), Accent: Fg(Color.BrightCyan), Error: Fg(Color.BrightRed, Attr.Bold), Code: Fg(Color.BrightGreen),
            Added: Fg(Color.BrightGreen), Removed: Fg(Color.BrightRed), Thumb: Fg(Color.BrightBlack, Attr.Reverse));

    /// <summary>
    /// Rainbow is a color of the logo, from 0 at its left to 1: the only place without the
    /// 16 colors. They are neither light nor dark, so both backgrounds suit them.
    /// </summary>
    public static Color Rainbow(double at)
    {
        ReadOnlySpan<uint> stops = [0x15AABF, 0x4C6EF5, 0xBE4BDB, 0xF06595];
        var place = Math.Clamp(at, 0, 1) * (stops.Length - 1);
        var left = Math.Min((int)place, stops.Length - 2);
        var (from, to, part) = (stops[left], stops[left + 1], place - left);
        uint Mix(int shift) => (uint)Math.Round(((from >> shift) & 0xFF) * (1 - part) + ((to >> shift) & 0xFF) * part) << shift;
        return Color.Hex(Mix(16) | Mix(8) | Mix(0));
    }

    private static Style Fg(Color color, Attr attributes = Attr.None) => new(color, default, attributes);
}
