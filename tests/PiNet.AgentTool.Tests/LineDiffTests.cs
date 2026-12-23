
namespace PiNet.AgentTool.Tests;

// 14.1: LineDiff trims the common prefix and suffix before building the LCS
// table, so a small edit in a large file stays cheap.
public class LineDiffTests
{
    [Fact]
    public void LargeFileSmallEditUsesLittleMemory()
    {
        var a = Enumerable.Range(0, 10_000).Select(i => $"line {i}").ToArray();
        var b = a.ToArray();
        b[5_000] = "changed";

        var before = GC.GetAllocatedBytesForCurrentThread();
        var ops = LineDiff.Lines(a, b);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Untrimmed, the table alone is 10001 × 10001 ints ≈ 400 MB.
        Assert.True(allocated < 2 * 1024 * 1024, $"allocated {allocated / 1024 / 1024} MB");
        Assert.Equal(10_001, ops.Count);
        Assert.Equal(new LineDiff.Op(LineDiff.Kind.Delete, "line 5000"), ops[5_000]);
        Assert.Equal(new LineDiff.Op(LineDiff.Kind.Insert, "changed"), ops[5_001]);
        Assert.Equal(9_999, ops.Count(o => o.Kind == LineDiff.Kind.Equal));
    }

    [Theory]
    [InlineData("a\nb\nc\n", "X\nb\nc\n", "@@ -1,3 +1,3 @@\n-a\n+X\n b\n c\n")]       // change at the start
    [InlineData("a\nb\nc\n", "a\nb\nX\n", "@@ -1,3 +1,3 @@\n a\n b\n-c\n+X\n")]       // change at the end
    [InlineData("a\nb\n", "x\ny\n", "@@ -1,2 +1,2 @@\n-a\n-b\n+x\n+y\n")]              // nothing in common
    [InlineData("", "a\n", "@@ -0,0 +1,1 @@\n+a\n")]                                   // from empty
    [InlineData("a\na\n", "a\na\na\n", "@@ -1,2 +1,3 @@\n a\n a\n+a\n")]               // prefix and suffix overlap
    public void TrimmedEdges(string oldContent, string newContent, string expectedBody)
    {
        Assert.Equal("--- a/f\n+++ b/f\n" + expectedBody, LineDiff.Unified("f", oldContent, newContent));
    }

    private static string Numbers(int from, int to, params (int At, string Text)[] changes) =>
        string.Concat(Enumerable.Range(from, to - from + 1).Select(i => (changes.FirstOrDefault(c => c.At == i).Text ?? $"l{i}") + "\n"));

    [Fact]
    public void OnlyWhatIsNearAChangeIsShown()
    {
        var old = Numbers(1, 40);

        Assert.Equal("", LineDiff.Unified("f", old, old));
        Assert.Equal("--- a/f\n+++ b/f\n@@ -17,7 +17,7 @@\n l17\n l18\n l19\n-l20\n+X\n l21\n l22\n l23\n", LineDiff.Unified("f", old, Numbers(1, 40, (20, "X"))));
        // Six lines between two changes are shared, seven are not.
        Assert.Contains("@@ -7,14 +7,14 @@\n", LineDiff.Unified("f", old, Numbers(1, 40, (10, "X"), (17, "Y"))));
        Assert.Equal(["@@ -7,7 +7,8 @@", "@@ -15,7 +16,6 @@"],
            LineDiff.Unified("f", old, Numbers(1, 40, (10, "X\nX"), (18, "Y")).Replace("Y\n", "")).Split('\n').Where(l => l.StartsWith('@')));
    }

    // git applies what it is given only if every number and every line is right.
    [Fact]
    public void ThePatchRebuildsTheNewFile()
    {
        var random = new Random(8);
        for (var round = 0; round < 500; round++)
        {
            var old = Enumerable.Range(0, random.Next(0, 60)).Select(_ => $"l{random.Next(20)}").ToList();
            var changed = old.ToList();
            for (var i = random.Next(1, 5); i > 0; i--)
            {
                var at = random.Next(changed.Count + 1);
                if (at < changed.Count && random.Next(2) == 0) { changed.RemoveAt(at); } else { changed.Insert(at, $"new{i}"); }
            }

            Assert.Equal(changed, Apply(old, LineDiff.Unified("f", Join(old), Join(changed))));
        }
        static string Join(List<string> lines) => string.Concat(lines.Select(l => l + "\n"));
    }

    private static List<string> Apply(List<string> old, string patch)
    {
        var result = new List<string>();
        var at = 0; // lines of old used up
        foreach (var hunk in patch.Split("\n@@ -").Skip(1))
        {
            var lines = hunk.TrimEnd('\n').Split('\n');
            var n = System.Text.RegularExpressions.Regex.Match(lines[0], @"^(\d+),(\d+) \+(\d+),(\d+) @@$").Groups;
            int oldStart = int.Parse(n[1].Value), oldCount = int.Parse(n[2].Value), newStart = int.Parse(n[3].Value), newCount = int.Parse(n[4].Value);
            var start = oldCount == 0 ? oldStart : oldStart - 1;
            result.AddRange(old[at..start]);
            Assert.Equal(newCount == 0 ? newStart : newStart - 1, result.Count);
            Assert.Equal(old[start..(start + oldCount)], lines.Skip(1).Where(l => l[0] != '+').Select(l => l[1..]));
            var added = lines.Skip(1).Where(l => l[0] != '-').Select(l => l[1..]).ToList();
            Assert.Equal(newCount, added.Count);
            result.AddRange(added);
            at = start + oldCount;
        }
        return [.. result, .. old[at..]];
    }

    [Fact]
    public void AChangeEverywhereInALongFileStaysSmall()
    {
        string[] a = [.. Enumerable.Range(0, 20_000).Select(i => $"old {i}")];
        string[] b = [.. a.Select((l, i) => i == 7 ? l : l.Replace("old", "new"))];
        var before = GC.GetAllocatedBytesForCurrentThread();

        var ops = LineDiff.Lines(a, b);
        Assert.Equal((39_999, 1), (ops.Count, ops.Count(o => o.Kind == LineDiff.Kind.Equal)));
        Assert.Equal([LineDiff.Kind.Delete, LineDiff.Kind.Insert], ops.Take(2).Select(o => o.Kind));

        // One more line: all of it is one change.
        ops = LineDiff.Lines(a, [.. b, "more"]);
        Assert.Equal(a, ops.Where(o => o.Kind != LineDiff.Kind.Insert).Select(o => o.Text));
        Assert.Equal([.. b, "more"], ops.Where(o => o.Kind != LineDiff.Kind.Delete).Select(o => o.Text));

        var diff = LineDiff.Unified("f", string.Join('\n', a), string.Join('\n', b)).TrimEnd('\n').Split('\n');
        Assert.Equal(2 + LineDiff.MaxLines + 1, diff.Length);
        Assert.Equal("… 39800 more lines of this diff", diff[^1]);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64 * 1024 * 1024);
    }

    // Whatever the trimming does, the diff must still (1) rebuild both sides and
    // (2) be minimal: keep as many lines as the longest common subsequence.
    [Fact]
    public void TrimmedDiffIsValidAndMinimal()
    {
        var random = new Random(14_1);
        for (var round = 0; round < 2_000; round++)
        {
            var a = RandomLines(random);
            var b = RandomLines(random);

            var ops = LineDiff.Lines(a, b);

            Assert.Equal(a, ops.Where(o => o.Kind != LineDiff.Kind.Insert).Select(o => o.Text));
            Assert.Equal(b, ops.Where(o => o.Kind != LineDiff.Kind.Delete).Select(o => o.Text));
            Assert.Equal(LcsLength(a, b), ops.Count(o => o.Kind == LineDiff.Kind.Equal));
        }
    }

    // Small alphabet so lines repeat often: repeats are what make trimming and
    // LCS ambiguous.
    private static string[] RandomLines(Random random) =>
        [.. Enumerable.Range(0, random.Next(0, 9)).Select(_ => ((char)('a' + random.Next(3))).ToString())];

    // Reference LCS length, written independently of LineDiff.
    private static int LcsLength(string[] a, string[] b)
    {
        var prev = new int[b.Length + 1];
        foreach (var x in a)
        {
            var cur = new int[b.Length + 1];
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = x == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], cur[j - 1]);
            }
            prev = cur;
        }
        return prev[b.Length];
    }
}
