using System.Text;
using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public sealed class WriteToolTests : IDisposable
{
    // Base holds Root plus room to check that nothing was written outside it.
    private readonly string baseDir = Path.Combine(Path.GetTempPath(), "pinet-write-" + Guid.NewGuid().ToString("N"));
    private readonly string root;

    public WriteToolTests()
    {
        root = Path.Combine(baseDir, "root");
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        // Clear read-only flags left by tests so the directory can be deleted.
        foreach (var f in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(f, FileAttributes.Normal);
        }
        Directory.Delete(baseDir, recursive: true);
    }

    // RunWrite executes the tool through ToolExecutor, as the agent loop does.
    private static async Task<(string Text, bool IsError, object? Details)> RunWrite(WriteTool tool, object args)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var call = new AgentToolCall("call-1", "write", JsonSerializer.SerializeToElement(args));
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(
            new ToolExecutorConfig { Registry = registry }, call, null, CancellationToken.None);
        return (string.Concat(message.Content.OfType<TextContent>().Select(c => c.Text)), message.IsError, message.Details);
    }

    [Fact]
    public async Task WriteToolCreate()
    {
        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "out.txt", content = "hello" });

        Assert.False(isError);
        Assert.Contains("Created", text);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(root, "out.txt")));
    }

    [Fact]
    public async Task WriteToolCreatesParentDirs()
    {
        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "a/b/c/deep.txt", content = "x" });

        Assert.False(isError, text);
        Assert.True(File.Exists(Path.Combine(root, "a", "b", "c", "deep.txt")));
    }

    [Fact]
    public async Task WriteToolOverwrite()
    {
        var path = Path.Combine(root, "exists.txt");
        File.WriteAllText(path, "old");

        var (text, _, details) = await RunWrite(new WriteTool { Root = root }, new { path = "exists.txt", content = "new" });

        Assert.Contains("Overwrote", text);
        Assert.Equal("new", File.ReadAllText(path));
        // Details should flag the overwrite.
        var d = Assert.IsType<WriteDetails>(details);
        Assert.True(d.Overwrote);
    }

    [Fact]
    public async Task WriteToolPathTraversal()
    {
        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "../escape.txt", content = "x" });

        Assert.True(isError);
        Assert.Contains("outside the workspace root", text);
        // The escape file must not exist.
        Assert.False(File.Exists(Path.Combine(baseDir, "escape.txt")), "path traversal wrote outside the root!");
    }

    [Fact]
    public async Task WriteToolDirectoryTarget()
    {
        Directory.CreateDirectory(Path.Combine(root, "adir"));
        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "adir", content = "x" });

        Assert.True(isError);
        Assert.Contains("is a directory", text);
    }

    [Fact]
    public async Task WriteToolMissingArgs()
    {
        // Called directly: through the executor the schema would reject the call
        // before the tool runs.
        var e = await Assert.ThrowsAsync<ArgumentException>(() => new WriteTool { Root = root }.ExecuteAsync(
            "call-1", JsonSerializer.SerializeToElement(new { content = "x" }), null, CancellationToken.None));
        Assert.Contains("path is required", e.Message);
    }

    [Fact]
    public void WriteToolMode()
    {
        var tool = new WriteTool();
        Assert.Equal("write", tool.Name);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Equal(JsonValueKind.Object, tool.Schema.ValueKind);
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task ByteCountIsUtf8WithoutBom()
    {
        const string content = "中文😀"; // 3 + 3 + 4 bytes in UTF-8, but 4 UTF-16 chars

        var (text, _, details) = await RunWrite(new WriteTool { Root = root }, new { path = "u.txt", content });

        var onDisk = File.ReadAllBytes(Path.Combine(root, "u.txt"));
        Assert.Equal(Encoding.UTF8.GetBytes(content), onDisk); // no BOM in front
        Assert.Equal(10, Assert.IsType<WriteDetails>(details).Bytes);
        Assert.Contains("(10 bytes)", text);
    }

    [Fact]
    public async Task SiblingWithRootPrefixIsOutside()
    {
        // The shared boundary policy: "root-evil" merely shares a prefix with "root".
        var (text, isError, _) = await RunWrite(new WriteTool { Root = root },
            new { path = Path.Combine(root + "-evil", "x.txt"), content = "x" });

        Assert.True(isError);
        Assert.Contains("outside the workspace root", text);
        Assert.False(Directory.Exists(root + "-evil"));
    }

    [Fact]
    public async Task ParentThatIsAFileFails()
    {
        File.WriteAllText(Path.Combine(root, "plain.txt"), "I am a file");

        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "plain.txt/child.txt", content = "x" });

        Assert.True(isError);
        Assert.Contains("cannot create parent directories", text);
    }

    [Fact]
    public async Task ReadOnlyFileFails()
    {
        var path = Path.Combine(root, "locked.txt");
        File.WriteAllText(path, "keep me");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var (text, isError, _) = await RunWrite(new WriteTool { Root = root }, new { path = "locked.txt", content = "x" });

        Assert.True(isError);
        Assert.Contains("cannot write", text);
        Assert.Equal("keep me", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteThenReadRoundTrips()
    {
        // The two tools share one boundary policy and one encoding.
        await RunWrite(new WriteTool { Root = root }, new { path = "notes/today.md", content = "# 标题\nbody\n" });

        var res = await new ReadTool { Root = root }.ExecuteAsync(
            "call-2", JsonSerializer.SerializeToElement(new { path = "notes/today.md" }), null, CancellationToken.None);

        var text = Assert.IsType<TextContent>(Assert.Single(res.Content)).Text;
        Assert.Equal("     1\t# 标题\n     2\tbody\n", text);
    }
}
