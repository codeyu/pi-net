// The logo at the start of the conversation (Go: internal/cli/tui/banner.go). pigo's
// is 13 rows high and stands beside the model and the folder; here it is two, since
// the status line shows those all the time.

using System.Globalization;
using Tuinet;

namespace PiNet.Cli.Tui;

/// <summary>Logo writes "pinet" in blocks.</summary>
internal static class Logo
{
    internal static readonly string[] Lines =
    [
        "█▀█ █ █▄ █ █▀▀ ▀█▀",
        "█▀▀ █ █ ▀█ ██▄  █ ",
    ];

    private const string Gap = "   ";

    /// <summary>Rows is the logo with a line of text beside each of its own, or null when that is too wide.</summary>
    public static List<Span[]>? Rows(IReadOnlyList<string> beside, int width, TuiTheme theme) =>
        beside.Max(text => TextLayout.Width(text)) + Lines[0].Length + Gap.Length > width ? null
            : [.. Lines.Select((line, row) => (Span[])[.. line.Select((c, column) => new Span(c.ToString(), Ink(column))), new Span(Gap + beside[row], row == 0 ? Style.Default : theme.ToolResult)])];

    private static Style Ink(int column) => new(TuiTheme.Rainbow((double)column / (Lines[0].Length - 1)), default, Attr.None);

    /// <summary>
    /// CanShow says whether blocks are as wide as letters. In the old console of a Chinese,
    /// Japanese or Korean Windows they are twice as wide, and the logo would fall apart.
    /// </summary>
    public static bool CanShow(Func<string, string?> getEnv, bool isWindows, int codePage) =>
        !isWindows || codePage is not (932 or 936 or 949 or 950)
            || getEnv("WT_SESSION") is { Length: > 0 } || getEnv("TERM_PROGRAM") is { Length: > 0 };

    /// <summary>CanShow for the terminal that pinet runs in.</summary>
    public static bool CanShow() => CanShow(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), CultureInfo.InstalledUICulture.TextInfo.OEMCodePage);
}
