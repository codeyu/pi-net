using System.Diagnostics;
using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public sealed class SearchToolsTests : IDisposable
{
    private readonly string dir;

    // seedTree: a small directory tree with a .gitignore (pigo's fixture).
    public SearchToolsTests()
    {
        dir = Directory.CreateTempSubdirectory("pinet-search-").FullName;
        Write("main.go", "package main\nfunc main() { hello() }\n");
        Write("util.go", "package main\nfunc hello() {}\n");
        Write("README.md", "# project\nhello world\n");
        Write("sub/deep.go", "package sub\n// hello from sub\n");
        Write("build/generated.go", "package build\nfunc hello() {}\n");
        Write(".gitignore", "build/\n*.log\n");
        Write("debug.log", "hello log line\n");
    }

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private void Write(string rel, string content)
    {
        var p = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    // Run executes the tool through ToolExecutor, as the agent loop does, and
    // returns what the model sees.
    private static async Task<(string Text, bool IsError, object? Details)> Run(IAgentTool tool, object args,
        CancellationToken ct = default)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var call = new AgentToolCall("call-1", tool.Name, JsonSerializer.SerializeToElement(args));
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(new ToolExecutorConfig { Registry = registry }, call, null, ct);
        return (((TextContent)message.Content[0]).Text, message.IsError, message.Details);
    }

    private static async Task<string> Text(IAgentTool tool, object args) => (await Run(tool, args)).Text;

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public async Task GrepBasic()
    {
        var txt = await Text(new GrepTool { Root = dir }, new { pattern = "hello" });

        // Matches in tracked files.
        Assert.Contains("main.go", txt);
        Assert.Contains("util.go", txt);
        // .gitignore'd paths must be skipped.
        Assert.DoesNotContain("build/generated.go", txt);
        Assert.DoesNotContain("debug.log", txt);
    }

    [Fact]
    public async Task GrepGlobFilter()
    {
        var txt = await Text(new GrepTool { Root = dir }, new { pattern = "hello", glob = "*.md" });

        Assert.Contains("README.md", txt);
        Assert.DoesNotContain(".go", txt);
    }

    [Fact]
    public async Task GrepInvalidPattern()
    {
        var (txt, isError, _) = await Run(new GrepTool { Root = dir }, new { pattern = "[" });

        Assert.True(isError);
        Assert.Contains("invalid pattern", txt);
    }

    [Fact]
    public async Task FindGlob()
    {
        var txt = await Text(new FindTool { Root = dir }, new { glob = "*.go" });

        Assert.Contains("main.go", txt);
        // '/' on every platform: pigo prints sub\deep.go on Windows, and its own
        // test would fail there.
        Assert.Contains("sub/deep.go", txt);
        Assert.DoesNotContain("build/generated.go", txt);
        Assert.DoesNotContain("README.md", txt);
    }

    [Fact]
    public async Task LsDistinguishesFilesAndDirs()
    {
        var (txt, _, details) = await Run(new LsTool { Root = dir }, new { });

        // Directories carry a trailing slash.
        Assert.Contains("sub/", txt);
        Assert.Contains("main.go", txt);
        var d = Assert.IsType<LsDetails>(details);
        Assert.Equal(2, d.Dirs);   // build/, sub/
        Assert.Equal(5, d.Files);   // main.go, util.go, README.md, .gitignore, debug.log
    }

    [Fact]
    public async Task LsNotADirectory()
    {
        var (txt, isError, _) = await Run(new LsTool { Root = dir }, new { path = "main.go" });
        Assert.True(isError);
        Assert.Contains("not a directory", txt);
    }

    [Fact]
    public async Task LsMissing()
    {
        var (txt, isError, _) = await Run(new LsTool { Root = dir }, new { path = "nope" });
        Assert.True(isError);
        Assert.Contains("does not exist", txt);
    }

    [Theory]
    [InlineData("grep")]
    [InlineData("find")]
    [InlineData("ls")]
    public async Task SearchPathTraversal(string name)
    {
        var (tool, args) = name switch
        {
            "grep" => ((IAgentTool)new GrepTool { Root = dir }, (object)new { pattern = "x", path = "../" }),
            "find" => (new FindTool { Root = dir }, new { glob = "*", path = "../" }),
            _ => (new LsTool { Root = dir }, new { path = "../" }),
        };

        var (txt, isError, _) = await Run(tool, args);

        Assert.True(isError);
        Assert.Contains("outside the workspace root", txt);
    }

    [Fact]
    public void SearchToolModes()
    {
        foreach (IAgentTool tool in new IAgentTool[] { new GrepTool(), new FindTool(), new LsTool() })
        {
            Assert.Equal(ToolExecutionMode.Parallel, tool.ExecutionMode);
            Assert.Equal(JsonValueKind.Object, tool.Schema.ValueKind);
        }
    }

    [Fact]
    public void GitignoreNegation()
    {
        var gi = Gitignore.Parse(["*.txt", "!keep.txt"]);

        Assert.True(gi.IsIgnored("drop.txt", false));
        Assert.False(gi.IsIgnored("keep.txt", false));
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task GrepOutputFormatAndOrder()
    {
        var (txt, isError, details) = await Run(new GrepTool { Root = dir }, new { pattern = "hello" });

        Assert.False(isError);
        // Lexical walk order, path:line:text, '/' separators.
        Assert.Equal(
            "4 match(es) for \"hello\"\n" +
            "README.md:2:hello world\n" +
            "main.go:2:func main() { hello() }\n" +
            "sub/deep.go:2:// hello from sub\n" +
            "util.go:2:func hello() {}",
            txt);
        Assert.Equal(4, Assert.IsType<GrepDetails>(details).Matches);
    }

    [Fact]
    public async Task GrepSkipsDotGit()
    {
        Write(".git/config", "hello from git\n");
        Assert.DoesNotContain(".git", (await Text(new GrepTool { Root = dir }, new { pattern = "hello from git" })));
    }

    [Fact]
    public async Task GrepPathMayBeAFile()
    {
        var txt = await Text(new GrepTool { Root = dir }, new { pattern = "hello", path = "util.go" });
        Assert.StartsWith("1 match(es)", txt);
        Assert.Contains("util.go:2:", txt);
    }

    [Fact]
    public async Task GrepAndFindReportMissingPath()
    {
        // pigo answers "0 match(es)", which reads like "nothing there".
        var grep = await Run(new GrepTool { Root = dir }, new { pattern = "x", path = "nope" });
        var find = await Run(new FindTool { Root = dir }, new { glob = "*", path = "nope" });

        Assert.True(grep.IsError);
        Assert.Contains("does not exist", grep.Text);
        Assert.True(find.IsError);
        Assert.Contains("does not exist", find.Text);
    }

    [Fact]
    public async Task CatastrophicPatternIsFast()
    {
        // (a+)+$ backtracks exponentially on "aaa…a!" in a backtracking engine.
        Write("evil.txt", new string('a', 40) + "!\n");
        var sw = Stopwatch.StartNew();

        var txt = await Text(new GrepTool { Root = dir }, new { pattern = "(a+)+$", glob = "evil.txt" });

        Assert.StartsWith("0 match(es)", txt);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task BackreferenceIsReportedAsInvalid()
    {
        // RE2 (Go) and NonBacktracking both reject backreferences.
        var (txt, isError, _) = await Run(new GrepTool { Root = dir }, new { pattern = @"(a)\1" });
        Assert.True(isError);
        Assert.Contains("invalid pattern", txt);
    }

    [Fact]
    public async Task FindInvalidGlobIsAnError()
    {
        // pigo ignores filepath.ErrBadPattern and reports "0 file(s)".
        var (txt, isError, _) = await Run(new FindTool { Root = dir }, new { glob = "[a-" });
        Assert.True(isError);
        Assert.Contains("invalid glob", txt);
    }

    [Fact]
    public async Task FindTruncatesAndSays()
    {
        for (var i = 0; i < Search.MaxResults + 5; i++)
        {
            File.WriteAllText(Path.Combine(dir, $"f{i:D4}.txt"), "");
        }

        var (txt, _, details) = await Run(new FindTool { Root = dir }, new { glob = "f*.txt" });

        Assert.Equal(Search.MaxResults, Assert.IsType<FindDetails>(details).Count);
        Assert.EndsWith($"[truncated at {Search.MaxResults} files]", txt);
    }

    [Fact]
    public async Task CrlfGitignoreWorks()
    {
        // A .gitignore saved on Windows: without splitting on \r\n the patterns
        // would be "build/\r" and "*.log\r" and match nothing.
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "build/\r\n*.log\r\n");

        var txt = await Text(new GrepTool { Root = dir }, new { pattern = "hello" });

        Assert.DoesNotContain("build/", txt);
        Assert.DoesNotContain("debug.log", txt);
    }

    [Fact]
    public async Task CancelledSearchStops()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GrepTool { Root = dir }.ExecuteAsync("1", JsonSerializer.SerializeToElement(new { pattern = "x" }), null, cts.Token));
    }

    [Fact]
    public async Task LsDoesNotApplyGitignore()
    {
        // Like pigo: ls shows everything, including ignored entries.
        var txt = await Text(new LsTool { Root = dir }, new { });
        Assert.Contains("build/", txt);
        Assert.Contains("debug.log", txt);
        Assert.StartsWith(". (2 dir(s), 5 file(s))\nbuild/\nsub/\n.gitignore\n", txt);
    }

    [Theory]
    [InlineData("build/", "build", true, true)]
    [InlineData("build/", "build", false, false)]          // dir-only rule, file named build
    [InlineData("build/", "src/build", true, true)]        // unanchored: any level
    [InlineData("/build", "build", true, true)]
    [InlineData("/build", "src/build", true, false)]       // anchored to the root
    [InlineData("docs/*.md", "docs/a.md", false, true)]    // has '/': whole path
    [InlineData("docs/*.md", "x/docs/a.md", false, false)]
    [InlineData("docs/*.md", "docs/sub/a.md", false, false)]
    [InlineData("*.log", "logs/a.log", false, true)]
    [InlineData("# comment", "# comment", false, false)]
    [InlineData(@"\#notes", "#notes", false, true)]        // escaped '#'
    [InlineData("tmp   ", "tmp", false, true)]             // trailing spaces trimmed
    public void GitignoreRules(string rule, string path, bool isDir, bool ignored) =>
        Assert.Equal(ignored, Gitignore.Parse([rule]).IsIgnored(path, isDir));

    [Fact]
    public void GitignoreLaterRulesWin()
    {
        Assert.False(Gitignore.Parse(["*.txt", "!keep.txt"]).IsIgnored("keep.txt", false));
        Assert.True(Gitignore.Parse(["!keep.txt", "*.txt"]).IsIgnored("keep.txt", false));
    }

    [Theory]
    [InlineData("*.go", "a.go", true)]
    [InlineData("*.go", "a.GO", false)]       // case-sensitive, like Go
    [InlineData("*", "a/b", false)]           // '*' stops at '/'
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "a/c", false)]
    [InlineData("a?c", "a😀c", true)]         // '?' is one character, even outside the BMP
    [InlineData("[a-c]x", "bx", true)]
    [InlineData("[a-c]x", "dx", false)]
    [InlineData("[^a-c]x", "dx", true)]
    [InlineData("[^a-c]x", "bx", false)]
    [InlineData(@"\*", "*", true)]
    [InlineData(@"\*", "a", false)]
    [InlineData("a.b", "aXb", false)]         // '.' is literal (no regex leaking through)
    [InlineData("(x)", "(x)", true)]
    [InlineData("a*", "a\n", true)]           // \z, not $
    [InlineData("a", "a\n", false)]
    public void GlobMatches(string pattern, string name, bool expected) =>
        Assert.Equal(expected, Glob.IsMatch(pattern, name));

    [Theory]
    [InlineData("[")]
    [InlineData("a[")]
    [InlineData("[]")]
    [InlineData("[-a]")]
    [InlineData("[z-a]")]
    [InlineData(@"a\")]
    public void GlobRejectsMalformed(string pattern) =>
        Assert.False(Glob.TryCompile(pattern, out _, out _));
}
