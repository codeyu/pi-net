using System.Text;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

[Collection("file changes")] // all edits share one lock
public sealed class EditToolTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pinet-edit-" + Guid.NewGuid().ToString("N"));

    public EditToolTests() => Directory.CreateDirectory(root);

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Seed(string name, string content)
    {
        var p = Path.Combine(root, name);
        File.WriteAllText(p, content); // UTF-8 without BOM
        return p;
    }

    // RunEdit executes the tool through ToolExecutor, as the agent loop does.
    private static async Task<(string Text, bool IsError, object? Details)> RunEdit(EditTool tool, object args)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var call = new AgentToolCall("call-1", "edit", JsonSerializer.SerializeToElement(args));
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(
            new ToolExecutorConfig { Registry = registry }, call, null, CancellationToken.None);
        return (string.Concat(message.Content.OfType<TextContent>().Select(c => c.Text)), message.IsError, message.Details);
    }

    [Fact]
    public async Task EditToolUniqueMatch()
    {
        var p = Seed("f.txt", "alpha\nbeta\ngamma\n");

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "beta", new_string = "BETA" });

        Assert.False(isError, text);
        Assert.Equal("alpha\nBETA\ngamma\n", File.ReadAllText(p));
        // Diff present.
        Assert.Contains("-beta", text);
        Assert.Contains("+BETA", text);
    }

    [Fact]
    public async Task EditsOfSubAgentsSideBySideAreAllKept()
    {
        // Each edit writes the whole file: without a lock the last one wins.
        var p = Seed("f.txt", string.Concat(Enumerable.Range(10, 40).Select(i => $"line {i}\n")) + new string('x', 50_000));

        var results = await Task.WhenAll(Enumerable.Range(10, 40).Select(i => Task.Run(() =>
            RunEdit(new EditTool { Root = root }, new { path = "f.txt", old_string = $"line {i}", new_string = $"done {i}" }))));

        Assert.All(results, r => Assert.False(r.IsError, r.Text));
        Assert.Equal(Enumerable.Range(10, 40).Select(i => $"done {i}"), File.ReadAllLines(p)[..40]);
    }

    [Fact]
    public async Task AWriteWaitsForAnEditAndAFailureLetsTheNextOneGo()
    {
        await RunEdit(new EditTool { Root = root }, new { path = "none.txt", old_string = "a", new_string = "b" });
        await FileChanges.OneAtATime.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Task<AgentToolResult> write;
        try
        {
            write = new WriteTool { Root = root }.ExecuteAsync("1", JsonSerializer.SerializeToElement(new { path = "w.txt", content = "x" }), null, default);
            await Task.Delay(100);
            Assert.False(File.Exists(Path.Combine(root, "w.txt")));
        }
        finally
        {
            FileChanges.OneAtATime.Release();
        }
        await write.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(File.Exists(Path.Combine(root, "w.txt")));
        await RunEdit(new EditTool { Root = root }, new { path = "w.txt", old_string = "x", new_string = "y" }).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task EditToolNonUniqueErrors()
    {
        var p = Seed("f.txt", "x\nx\nx\n");

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "x", new_string = "y" });

        Assert.True(isError);
        Assert.Contains("not unique", text);
        Assert.Contains("3 matches", text);
        // File unchanged.
        Assert.Equal("x\nx\nx\n", File.ReadAllText(p));
    }

    [Fact]
    public async Task EditToolReplaceAll()
    {
        var p = Seed("f.txt", "x\nx\nx\n");

        var (_, _, details) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "x", new_string = "y", replace_all = true });

        Assert.Equal("y\ny\ny\n", File.ReadAllText(p));
        Assert.Equal(3, Assert.IsType<EditDetails>(details).Replacements);
    }

    [Fact]
    public async Task EditToolNotFound()
    {
        Seed("f.txt", "hello\n");
        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "missing", new_string = "x" });

        Assert.True(isError);
        Assert.Contains("not found", text);
    }

    [Fact]
    public async Task EditToolMissingFile()
    {
        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "nope.txt", old_string = "a", new_string = "b" });

        Assert.True(isError);
        Assert.Contains("does not exist", text);
    }

    [Fact]
    public async Task EditToolIdenticalStrings()
    {
        Seed("f.txt", "a\n");
        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "a", new_string = "a" });

        Assert.True(isError);
        Assert.Contains("identical", text);
    }

    [Fact]
    public async Task EditToolPathTraversal()
    {
        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "../x.txt", old_string = "a", new_string = "b" });

        Assert.True(isError);
        Assert.Contains("outside the workspace root", text);
    }

    [Fact]
    public void EditToolMode()
    {
        var tool = new EditTool();
        Assert.Equal("edit", tool.Name);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Equal(JsonValueKind.Object, tool.Schema.ValueKind);
    }

    [Fact]
    public void UnifiedDiff()
    {
        var diff = LineDiff.Unified("f.txt", "a\nb\nc\n", "a\nB\nc\n");

        Assert.Contains("--- a/f.txt", diff);
        Assert.Contains("+++ b/f.txt", diff);
        Assert.Contains("-b", diff);
        Assert.Contains("+B", diff);
        // Unchanged context lines carry a leading space.
        Assert.Contains(" a", diff);
        Assert.Contains(" c", diff);
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public void UnifiedDiffExactOutput()
    {
        // Pins the format and the order: a changed line is "-old" then "+new".
        Assert.Equal("--- a/f.txt\n+++ b/f.txt\n@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n",
            LineDiff.Unified("f.txt", "a\nb\nc\n", "a\nB\nc\n"));
        // Pure insertion and pure deletion.
        Assert.Equal("--- a/f\n+++ b/f\n@@ -1,2 +1,3 @@\n a\n+new\n b\n", LineDiff.Unified("f", "a\nb\n", "a\nnew\nb\n"));
        Assert.Equal("--- a/f\n+++ b/f\n@@ -1,1 +0,0 @@\n-gone\n", LineDiff.Unified("f", "gone\n", ""));
    }

    [Fact]
    public async Task EmptyOldStringIsRejected()
    {
        var p = Seed("f.txt", "abc");

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "", new_string = "X", replace_all = true });

        Assert.True(isError);
        Assert.Contains("must not be empty", text);
        Assert.Equal("abc", File.ReadAllText(p));
    }

    [Fact]
    public async Task CountIsNonOverlapping()
    {
        // "aaa" contains "aa" once non-overlapping (Go: strings.Count), not twice.
        Assert.Equal(1, EditTool.CountOrdinal("aaa", "aa"));
        var p = Seed("f.txt", "aaa");

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "f.txt", old_string = "aa", new_string = "b" });

        Assert.False(isError, text);
        Assert.Equal("ba", File.ReadAllText(p));
    }

    [Fact]
    public async Task ByteOrderMarkIsPreserved()
    {
        var p = Path.Combine(root, "bom.txt");
        File.WriteAllText(p, "hello\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "bom.txt", old_string = "hello", new_string = "你好" });

        Assert.False(isError, text);
        var bytes = File.ReadAllBytes(p);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Equal("你好\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        // The BOM is not part of the text, so it does not leak into the diff.
        Assert.EndsWith("@@ -1,1 +1,1 @@\n-hello\n+你好", text);
    }

    [Fact]
    public async Task InvalidUtf8IsRefused()
    {
        // Latin-1 "café": 0xE9 alone is not valid UTF-8.
        var p = Path.Combine(root, "latin1.txt");
        byte[] original = [(byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)'\n'];
        File.WriteAllBytes(p, original);

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "latin1.txt", old_string = "caf", new_string = "CAF" });

        Assert.True(isError);
        Assert.Contains("not valid UTF-8", text);
        Assert.Equal(original, File.ReadAllBytes(p)); // untouched, not "CAF\uFFFD"
    }

    [Fact]
    public async Task CrlfFileKeepsItsLineEndings()
    {
        var p = Seed("crlf.txt", "one\r\ntwo\r\n");

        var (text, isError, _) = await RunEdit(new EditTool { Root = root },
            new { path = "crlf.txt", old_string = "two", new_string = "TWO" });

        Assert.False(isError, text);
        Assert.Equal("one\r\nTWO\r\n", File.ReadAllText(p));
    }
}
