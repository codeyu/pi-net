// Full-text search over a few hundred short texts, best match first: BM25, what SQLite's
// FTS5 uses too (Go: internal/memory/{ftsquery,search}.go, on SQLite).
//
// pigo leaves the splitting into words to FTS5, which takes a run of Chinese characters
// for one word. "配置文件" is then found only where it stands between two punctuation
// marks. Here Chinese, Japanese, Korean, Thai and the like are cut into overlapping pairs
// of characters, a usual way for languages without spaces: 配置, 置文, 文件.

using System.Globalization;
using System.Text;

namespace PiNet.Runtime;

/// <summary>WordSearch finds the texts that have the words of a query.</summary>
internal static class WordSearch
{
    // The usual values: K limits what repeating a word gains, B is how much a long text loses.
    private const double K = 1.2;
    private const double B = 0.75;

    // What scores less than this share of the best only has a common word in it (as pigo).
    private const double Floor = 0.15;

    /// <summary>
    /// Rank returns the documents with at least one word of query, the best first. A
    /// document is a heading, whose words count three times, and a text.
    /// </summary>
    public static IReadOnlyList<T> Rank<T>(string query, IReadOnlyList<T> documents, Func<T, (string Heading, string Text)> read)
    {
        var wanted = Words(query, asQuery: true).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0 || documents.Count == 0)
        {
            return [];
        }
        var counted = new List<(T Document, Dictionary<string, int> Found, int Length)>();
        foreach (var document in documents)
        {
            var (heading, text) = read(document);
            Dictionary<string, int> found = new(StringComparer.Ordinal);
            var length = 0;
            foreach (var (part, weight) in new[] { (heading, 3), (text, 1) })
            {
                foreach (var word in Words(part))
                {
                    length += weight;
                    if (wanted.Contains(word))
                    {
                        found[word] = found.GetValueOrDefault(word) + weight;
                    }
                }
            }
            counted.Add((document, found, length));
        }
        var average = Math.Max(1, counted.Average(c => (double)c.Length));
        // A word that few documents have says more. The 1 keeps it above zero for a word
        // that most have: among three memories that is normal.
        var rarity = wanted.ToDictionary(w => w, w =>
        {
            var having = counted.Count(c => c.Found.ContainsKey(w));
            return Math.Log(1 + (counted.Count - having + 0.5) / (having + 0.5));
        }, StringComparer.Ordinal);
        var scored = counted
            .Select(c => (c.Document, Score: c.Found.Sum(f => rarity[f.Key] * f.Value * (K + 1) / (f.Value + K * (1 - B + B * c.Length / average)))))
            .Where(s => s.Score > 0).OrderByDescending(s => s.Score).ToList();
        return [.. scored.Where(s => s.Score >= scored[0].Score * Floor).Select(s => s.Document)];
    }

    /// <summary>
    /// Words splits a text: letters and digits that touch are a word, in lower case;
    /// where there are no spaces, every two neighbours are one. Single characters are
    /// words of a document too, so that a query of one character finds something.
    /// </summary>
    internal static IEnumerable<string> Words(string text, bool asQuery = false)
    {
        // Full-width letters become normal ones. Half an emoji would make Normalize fail.
        text = string.Concat(text.EnumerateRunes()).Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var word = new StringBuilder();
        List<string> run = [];
        foreach (var rune in text.EnumerateRunes().Append(new Rune(' ')))
        {
            // A mark belongs to the letter before it; the one after an emoji is no word.
            var isLetter = Rune.IsLetterOrDigit(rune) || (word.Length > 0 || run.Count > 0) && Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
            var joined = isLetter && HasNoSpaces(rune.Value);
            if (word.Length > 0 && (!isLetter || joined))
            {
                yield return word.ToString();
                word.Clear();
            }
            if (run.Count > 0 && !joined)
            {
                for (var i = 0; i < run.Count; i++)
                {
                    if (!asQuery || run.Count == 1)
                    {
                        yield return run[i];
                    }
                    if (i > 0)
                    {
                        yield return run[i - 1] + run[i];
                    }
                }
                run.Clear();
            }
            if (joined)
            {
                run.Add(rune.ToString());
            }
            else if (isLetter)
            {
                word.Append(rune.ToString());
            }
        }
    }

    private static bool HasNoSpaces(int c) => c is
        >= 0x0E00 and <= 0x0EFF // Thai, Lao
        or >= 0x1000 and <= 0x109F or >= 0x1780 and <= 0x17FF // Burmese, Khmer
        or 0x3005 or >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF // 々, kana
        or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3FFFF // Chinese characters
        or >= 0xAC00 and <= 0xD7AF; // Korean: it has spaces, but endings stick to the words
}
