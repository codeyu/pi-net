using System.Text;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public sealed class ReadToolTests : IDisposable
{
    // Each test gets its own directory: Base holds Root plus room for files that
    // must sit outside Root (Go: t.TempDir, removed when the test ends).
    private readonly string baseDir = Path.Combine(Path.GetTempPath(), "pinet-read-" + Guid.NewGuid().ToString("N"));
    private readonly string root;

    public ReadToolTests()
    {
        root = Path.Combine(baseDir, "root");
        Directory.CreateDirectory(root);
    }

    public void Dispose() => Directory.Delete(baseDir, recursive: true);

    // RunRead executes the tool the way the agent loop does, through
    // ToolExecutor, and returns the text plus the IsError flag the model sees.
    private static async Task<string> RunRead(ReadTool tool, object args) => (await RunReadFull(tool, args)).Text;

    private static async Task<(string Text, bool IsError)> RunReadFull(ReadTool tool, object args)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var call = new AgentToolCall("call-1", "read", JsonSerializer.SerializeToElement(args));
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(
            new ToolExecutorConfig { Registry = registry }, call, null, CancellationToken.None);
        return (string.Concat(message.Content.OfType<TextContent>().Select(c => c.Text)), message.IsError);
    }

    [Fact]
    public async Task OtherFoldersCanBeReadToo()
    {
        var skill = Path.Combine(baseDir, "all", "skill");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "a.md"), "reference");
        File.WriteAllText(Path.Combine(baseDir, "b.md"), "secret");
        var tool = new ReadTool { Root = root, AlsoReadable = [Path.Combine(baseDir, "none"), skill] };

        Assert.Contains("reference", await RunRead(tool, new { path = Path.Combine(skill, "a.md") }));
        Assert.Contains("does not exist", await RunRead(tool, new { path = "a.md" }), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reference", await RunRead(tool, new { path = "../all/skill/a.md" }));
        Assert.Contains("outside the workspace root", await RunRead(tool, new { path = "../b.md" }));
        Assert.Contains("invalid path", await RunRead(tool, new { path = "a\0b" }));
        Assert.Contains("outside the workspace root", await RunRead(tool, new { path = Path.Combine(skill, "..", "..", "b.md") }));
        Assert.Contains("outside the workspace root", await RunRead(new ReadTool { Root = root }, new { path = Path.Combine(skill, "a.md") }));
    }

    [Fact]
    public async Task ReadToolBasic()
    {
        File.WriteAllText(Path.Combine(root, "hello.txt"), "line one\nline two\nline three\n");

        var text = await RunRead(new ReadTool { Root = root }, new { path = "hello.txt" });

        Assert.Contains("line one", text);
        Assert.Contains("line three", text);
        // Line numbers present.
        Assert.Contains("1\tline one", text);
        Assert.Contains("3\tline three", text);
    }

    [Fact]
    public async Task ReadToolOffsetLimit()
    {
        File.WriteAllText(Path.Combine(root, "rows.txt"), string.Concat(Enumerable.Repeat("row\n", 10)));

        var text = await RunRead(new ReadTool { Root = root }, new { path = "rows.txt", offset = 3, limit = 2 });

        // Should include line numbers 3 and 4, not 2 or 5.
        Assert.Contains("3\trow", text);
        Assert.Contains("4\trow", text);
        Assert.DoesNotContain("2\trow", text);
        Assert.DoesNotContain("5\trow", text);
    }

    [Fact]
    public async Task ReadToolMissingFile()
    {
        var text = await RunRead(new ReadTool { Root = root }, new { path = "nope.txt" });
        Assert.Contains("does not exist", text);
    }

    [Fact]
    public async Task ReadToolPathTraversal()
    {
        // A secret sits outside the root.
        File.WriteAllText(Path.Combine(baseDir, "secret.txt"), "top secret");

        var text = await RunRead(new ReadTool { Root = root }, new { path = "../secret.txt" });

        Assert.DoesNotContain("top secret", text);
        Assert.Contains("outside the workspace root", text);
    }

    [Fact]
    public async Task ReadToolDirectory()
    {
        Directory.CreateDirectory(Path.Combine(root, "subdir"));
        var text = await RunRead(new ReadTool { Root = root }, new { path = "subdir" });
        Assert.Contains("is a directory", text);
    }

    [Fact]
    public async Task ReadToolTruncation()
    {
        File.WriteAllText(Path.Combine(root, "big.txt"), string.Concat(Enumerable.Repeat("x\n", ReadTool.MaxLines + 50)));
        var text = await RunRead(new ReadTool { Root = root }, new { path = "big.txt" });
        Assert.Contains("output truncated", text);
    }

    [Fact]
    public async Task ReadToolMissingPathArg()
    {
        // Called directly: through the executor the schema ("required": ["path"])
        // would reject the call before the tool runs.
        var e = await Assert.ThrowsAsync<ArgumentException>(() => new ReadTool { Root = root }.ExecuteAsync(
            "call-1", JsonSerializer.SerializeToElement(new { }), null, CancellationToken.None));
        Assert.Contains("path is required", e.Message);
    }

    [Fact]
    public void ReadToolSchemaAndMode()
    {
        var tool = new ReadTool();
        Assert.Equal("read", tool.Name);
        Assert.Equal(ToolExecutionMode.Parallel, tool.ExecutionMode);
        Assert.Equal(JsonValueKind.Object, tool.Schema.ValueKind);
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task AbsolutePaths()
    {
        File.WriteAllText(Path.Combine(root, "inside.txt"), "inside");
        File.WriteAllText(Path.Combine(baseDir, "outside.txt"), "outside");
        var tool = new ReadTool { Root = root };

        Assert.Contains("1\tinside", await RunRead(tool, new { path = Path.Combine(root, "inside.txt") }));
        // A sibling directory that merely shares the root's name as a prefix.
        Directory.CreateDirectory(root + "-evil");
        File.WriteAllText(Path.Combine(root + "-evil", "x.txt"), "evil");
        Assert.Contains("outside the workspace root", await RunRead(tool, new { path = Path.Combine(root + "-evil", "x.txt") }));
        Assert.Contains("outside the workspace root", await RunRead(tool, new { path = Path.Combine(baseDir, "outside.txt") }));
        // ".." in the middle that stays inside is fine.
        Assert.Contains("1\tinside", await RunRead(tool, new { path = "sub/../inside.txt" }));
    }

    [Fact]
    public async Task FileNameStartingWithDotsIsInside()
    {
        // "..notes.txt" is an ordinary name, not a parent reference.
        File.WriteAllText(Path.Combine(root, "..notes.txt"), "dots");
        Assert.Contains("1\tdots", await RunRead(new ReadTool { Root = root }, new { path = "..notes.txt" }));
    }

    [Fact]
    public async Task OtherDriveIsOutside()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // drive letters exist only on Windows
        }
        var otherDrive = char.ToUpperInvariant(root[0]) == 'C' ? "D" : "C";

        var text = await RunRead(new ReadTool { Root = root }, new { path = otherDrive + @":\secret.txt" });

        Assert.Contains("outside the workspace root", text);
    }

    [Fact]
    public async Task ReadsFileOpenForWriting()
    {
        var path = Path.Combine(root, "live.log");
        // Another writer holds the file open (e.g. a running build's log).
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("still writing\n"u8);
        writer.Flush();

        Assert.Contains("1\tstill writing", await RunRead(new ReadTool { Root = root }, new { path = "live.log" }));
    }

    [Fact]
    public async Task LongLineTruncationKeepsSurrogatePairs()
    {
        // 1999 'a' then an emoji (two UTF-16 chars) straddling the cut at 2000.
        var line = new string('a', ReadTool.MaxLineLength - 1) + "😀" + "tail";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(line + "\n"));

        var (text, truncated) = await ReadTool.ReadNumberedAsync(input, 0, 0, CancellationToken.None);

        Assert.False(truncated);
        Assert.Contains("… (line truncated)", text);
        Assert.DoesNotContain("tail", text);
        // No lone high surrogate left behind: the text round-trips through UTF-8.
        Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public async Task ExactlyMaxLinesIsNotTruncated()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("x\n", ReadTool.MaxLines))));
        var (_, truncated) = await ReadTool.ReadNumberedAsync(input, 0, 0, CancellationToken.None);
        Assert.False(truncated);
    }

    // --- 12.1: read failures are flagged as errors ------------------------

    [Fact]
    public async Task FailuresAreFlaggedAsErrors()
    {
        File.WriteAllText(Path.Combine(root, "ok.txt"), "fine");
        Directory.CreateDirectory(Path.Combine(root, "subdir"));
        File.WriteAllText(Path.Combine(baseDir, "secret.txt"), "top secret");
        var tool = new ReadTool { Root = root };

        var ok = await RunReadFull(tool, new { path = "ok.txt" });
        Assert.False(ok.IsError);
        Assert.Contains("1\tfine", ok.Text);

        foreach (var (args, expected) in new (object, string)[]
        {
            (new { path = "nope.txt" }, "does not exist"),
            (new { path = "subdir" }, "is a directory"),
            (new { path = "../secret.txt" }, "outside the workspace root"),
        })
        {
            var (text, isError) = await RunReadFull(tool, args);
            Assert.True(isError, $"expected IsError for {expected}: {text}");
            Assert.Contains(expected, text);
            // The executor names the tool once; the message does not repeat "read:".
            Assert.StartsWith("tool \"read\" failed: ", text);
            Assert.DoesNotContain("read: ", text);
        }
    }
}
