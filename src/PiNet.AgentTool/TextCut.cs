// Shortens a text that is too long for the model's context (#249, #250; Go:
// truncateToBudget in tool_executor.go): the beginning and the end stay, because a
// build log says at the top what ran and at the bottom what went wrong.

namespace PiNet.AgentTool;

/// <summary>TextCut takes the middle out of a long text.</summary>
public static class TextCut
{
    // How far a cut moves to fall between two lines, or else between two words.
    private const int MaxLineShift = 2000;
    private const int MaxWordShift = 300;

    /// <summary>Middle returns text with at most max of its characters, and says how many are missing.</summary>
    public static string Middle(string text, int max) =>
        text.Length <= max ? text : Join(text[..(max / 2)], text[^(max / 2)..], text.Length - max / 2 * 2);

    /// <summary>
    /// Join puts the two ends of a text together, of which dropped characters are not
    /// here. Each end is cut back to a whole line, or to a whole word where the lines
    /// are long: half a key would not be recognized as a secret.
    /// </summary>
    internal static string Join(string head, string tail, int dropped)
    {
        var end = EndOf(head);
        var start = StartOf(tail);
        dropped += head.Length - end + start;
        return $"{head[..end].TrimEnd('\n')}\n[{dropped} characters left out here; to see them, ask for a smaller part]\n{tail[start..]}";
    }

    private static int EndOf(string head)
    {
        if (head.LastIndexOf('\n') is var line and >= 0 && head.Length - line <= Math.Min(MaxLineShift, head.Length / 2))
        {
            return line + 1;
        }
        var end = head.Length;
        var least = end - Math.Min(MaxWordShift, end / 2);
        while (end > least && InWord(head[end - 1]))
        {
            end--;
        }
        return end > 0 && char.IsHighSurrogate(head[end - 1]) ? end - 1 : end;
    }

    private static int StartOf(string tail)
    {
        if (tail.IndexOf('\n') is var line and >= 0 && line < Math.Min(MaxLineShift, tail.Length / 2))
        {
            return line + 1;
        }
        var start = 0;
        var most = Math.Min(MaxWordShift, tail.Length / 2);
        while (start < most && InWord(tail[start]))
        {
            start++;
        }
        return start < tail.Length && char.IsLowSurrogate(tail[start]) ? start + 1 : start;
    }

    // What keys and tokens are made of.
    private static bool InWord(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '+' or '/' or '=';
}
