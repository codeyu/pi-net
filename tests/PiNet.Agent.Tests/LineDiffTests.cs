using PiNet.Agent;

namespace PiNet.Agent.Tests;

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
    [InlineData("a\nb\nc\n", "X\nb\nc\n", "-a\n+X\n b\n c\n")]       // change at the start
    [InlineData("a\nb\nc\n", "a\nb\nX\n", " a\n b\n-c\n+X\n")]       // change at the end
    [InlineData("a\nb\n", "x\ny\n", "-a\n-b\n+x\n+y\n")]              // nothing in common
    [InlineData("a\nb\n", "a\nb\n", " a\n b\n")]                      // nothing changed
    [InlineData("", "a\n", "+a\n")]                                   // from empty
    [InlineData("a\na\n", "a\na\na\n", " a\n a\n+a\n")]               // prefix and suffix overlap
    public void TrimmedEdges(string oldContent, string newContent, string expectedBody)
    {
        Assert.Equal("--- a/f\n+++ b/f\n" + expectedBody, LineDiff.Unified("f", oldContent, newContent));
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
