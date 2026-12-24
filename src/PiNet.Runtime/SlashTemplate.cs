// The arguments of a command template (US-001, US-002, #331, #332; Go: args.go and
// template.go in internal/runtime).
//
//   $1, $2, …            one argument, "" when it is not there
//   $ARGUMENTS, $@       everything that was typed
//   ${1:-text}, ${@:-text}   the same, or text when there is nothing
//   ${@:2}, ${@:2:3}     from the second on; three from the second on
//   \$1                  "$1" itself
//
// Everything else that has a "$" stays as it is: $HOME, ${HOME}, $0.50. (pigo removes
// ${HOME} and $0.) Skills know only $ARGUMENTS: they are full of shell scripts, where
// $1 means something else.

using System.Text.RegularExpressions;

namespace PiNet.Runtime;

internal static partial class SlashTemplate
{
    [GeneratedRegex(@"\\?\$(?:(?<n>[1-9][0-9]*)|(?<all>@|ARGUMENTS)|\{(?:(?<n>[1-9][0-9]*)|(?<all>@|ARGUMENTS))(?::-(?<text>[^}]*)|(?<=[@S]):(?<from>[1-9][0-9]*)(?::(?<count>[0-9]+))?)?\})")]
    private static partial Regex Placeholder();

    /// <summary>
    /// Expand puts what was typed into template. In one pass, so that a "$1" in an
    /// argument stays what it is. Arguments after the last one that is asked for are
    /// added at the end, not lost (pigo: they are, once there is a placeholder).
    /// </summary>
    public static string Expand(string template, string typed)
    {
        var words = Words(typed);
        var (used, all) = (0, false);
        var text = Placeholder().Replace(template, m =>
        {
            if (m.Value[0] == '\\')
            {
                return m.Value[1..];
            }
            string value;
            if (m.Groups["n"].Success)
            {
                var n = Number(m.Groups["n"]);
                used = Math.Max(used, n);
                value = n <= words.Count ? words[n - 1].Text : "";
            }
            else
            {
                all = true;
                var from = m.Groups["from"].Success ? Number(m.Groups["from"]) - 1 : 0;
                var count = m.Groups["count"].Success ? Number(m.Groups["count"]) : int.MaxValue;
                value = from >= words.Count || count == 0 ? ""
                    : typed[words[from].Start..words[from + Math.Min(count, words.Count - from) - 1].End];
            }
            return value.Length == 0 ? m.Groups["text"].Value : value;
        });
        return all || used >= words.Count ? text : text + "\n\n" + typed[words[used].Start..];
    }

    private static int Number(Group group) => int.TryParse(group.ValueSpan, out var n) ? n : int.MaxValue;

    /// <summary>
    /// Words splits what was typed at white space; "two words" and 'two words' are one
    /// argument. This is no shell: "\" is only a character, or C:\src\a.cs would become
    /// C:srca.cs, and the quote in "the user's bug" opens nothing. (pigo has both.)
    /// </summary>
    internal static List<(string Text, int Start, int End)> Words(string typed)
    {
        var words = new List<(string, int, int)>();
        for (var i = 0; i < typed.Length; i++)
        {
            if (char.IsWhiteSpace(typed[i]))
            {
                continue;
            }
            var start = i;
            if (typed[i] is '"' or '\'' && Closing(typed, i) is > 0 and var close)
            {
                words.Add((typed[(start + 1)..close], start, close + 1));
                i = close;
                continue;
            }
            while (i < typed.Length && !char.IsWhiteSpace(typed[i]))
            {
                i++;
            }
            words.Add((typed[start..i], start, i));
        }
        return words;
    }

    // The quote that ends the argument which begins with the one at open: the next one
    // at the end of a word. -1 when there is none.
    private static int Closing(string typed, int open)
    {
        for (var i = open + 1; i < typed.Length; i++)
        {
            if (typed[i] == typed[open] && (i + 1 == typed.Length || char.IsWhiteSpace(typed[i + 1])))
            {
                return i;
            }
        }
        return -1;
    }
}
