// This file implements glob patterns with Go's filepath.Match syntax (Unix
// flavor), used by the find/grep tools and the .gitignore matcher. Go parses the
// pattern again on every Match call; pi-net compiles it once into a Regex.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>
/// Glob compiles a filepath.Match pattern:
/// <c>*</c> any run of characters except '/', <c>?</c> one character except '/',
/// <c>[abc]</c> / <c>[a-z]</c> / <c>[^a-z]</c> character classes, <c>\x</c> a
/// literal x. Matching is ordinal (case-sensitive), as in Go.
/// </summary>
internal static class Glob
{
    // One character other than '/': a surrogate pair counts as one character,
    // like a rune in Go.
    private const string AnyChar = @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^/])";

    /// <summary>
    /// TryCompile turns pattern into an anchored Regex. A malformed pattern
    /// (unclosed '[', bad range, trailing '\') fails with a reason; Go reports
    /// those as filepath.ErrBadPattern.
    /// </summary>
    public static bool TryCompile(string pattern, [NotNullWhen(true)] out Regex? regex, out string error)
    {
        regex = null;
        var sb = new StringBuilder(@"\A");
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '*':
                    sb.Append("[^/]*");
                    break;
                case '?':
                    sb.Append(AnyChar);
                    break;
                case '\\':
                    if (++i == pattern.Length)
                    {
                        error = "trailing backslash";
                        return false;
                    }
                    AppendLiteral(sb, pattern[i]);
                    break;
                case '[':
                    if (!TryAppendClass(pattern, ref i, sb, out error))
                    {
                        return false;
                    }
                    break;
                default:
                    AppendLiteral(sb, pattern[i]);
                    break;
            }
        }
        // \z, not $: in .NET "$" also matches before a final '\n'.
        sb.Append(@"\z");
        // NonBacktracking: matching time is linear in the input, whatever the pattern.
        regex = new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        error = "";
        return true;
    }

    /// <summary>IsMatch compiles and matches in one step; a malformed pattern matches nothing (as pigo ignores ErrBadPattern).</summary>
    public static bool IsMatch(string pattern, string name) =>
        TryCompile(pattern, out var regex, out _) && regex.IsMatch(name);

    // TryAppendClass translates "[...]" starting at pattern[i] == '['. On return
    // i is the index of the closing ']'.
    private static bool TryAppendClass(string pattern, ref int i, StringBuilder sb, out string error)
    {
        var j = i + 1;
        var cls = new StringBuilder("[");
        if (j < pattern.Length && pattern[j] == '^')
        {
            cls.Append('^');
            j++;
        }
        var ranges = 0;
        while (true)
        {
            if (j >= pattern.Length)
            {
                error = "unclosed character class";
                return false;
            }
            if (pattern[j] == ']' && ranges > 0)
            {
                break;
            }
            if (!TryClassChar(pattern, ref j, out var lo, out error))
            {
                return false;
            }
            var hi = lo;
            if (j < pattern.Length && pattern[j] == '-')
            {
                j++;
                if (!TryClassChar(pattern, ref j, out hi, out error))
                {
                    return false;
                }
                if (hi < lo)
                {
                    error = "character range out of order";
                    return false;
                }
            }
            AppendLiteral(cls, lo);
            if (hi != lo)
            {
                cls.Append('-');
                AppendLiteral(cls, hi);
            }
            ranges++;
        }
        sb.Append(cls).Append(']');
        i = j;
        error = "";
        return true;
    }

    // TryClassChar reads one (possibly escaped) character inside a class. An
    // unescaped '-' or ']' where a character is expected is malformed, as in Go.
    private static bool TryClassChar(string pattern, ref int j, out char c, out string error)
    {
        c = '\0';
        if (j >= pattern.Length)
        {
            error = "unclosed character class";
            return false;
        }
        c = pattern[j];
        if (c is '-' or ']')
        {
            error = $"unexpected '{c}' in character class";
            return false;
        }
        if (c == '\\')
        {
            if (++j >= pattern.Length)
            {
                error = "unclosed character class";
                return false;
            }
            c = pattern[j];
        }
        j++;
        error = "";
        return true;
    }

    // AppendLiteral writes c as \uXXXX, which is literal both inside and outside
    // a character class, so no regex metacharacter needs special handling.
    private static void AppendLiteral(StringBuilder sb, char c) =>
        sb.Append(@"\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
}
