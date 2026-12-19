using System.Diagnostics;
using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class BashToolTests
{
    // pigo skips these on Windows; pi-net runs them with Git Bash. Tests return
    // early (xUnit v2 has no runtime skip) when no bash is installed.
    private static readonly bool HasBash = BashTool.ResolveShell() is { } s && (s == "bash" || File.Exists(s));

    private static Task<AgentToolResult> RunBash(BashTool tool, object args, ToolUpdateCallback? onUpdate = null,
        CancellationToken ct = default) =>
        tool.ExecuteAsync("call-1", JsonSerializer.SerializeToElement(args), onUpdate, ct);

    private static string TextOf(AgentToolResult r) => string.Concat(r.Content.OfType<TextContent>().Select(c => c.Text));

    [Fact]
    public async Task BashToolSuccess()
    {
        if (!HasBash) return;

        var res = await RunBash(new BashTool(), new { command = "echo hello" });

        Assert.Contains("hello", TextOf(res));
        Assert.Equal(0, Assert.IsType<BashDetails>(res.Details).ExitCode);
    }

    [Fact]
    public async Task BashToolNonZeroExitIsError()
    {
        if (!HasBash) return;

        // A non-zero exit must throw so the executor flags isError.
        var e = await Assert.ThrowsAsync<BashCommandException>(() =>
            RunBash(new BashTool(), new { command = "echo oops >&2; exit 3" }));

        Assert.Contains("code 3", e.Message);
        // The captured output must ride along.
        Assert.Contains("oops", e.Message);
        Assert.Equal(3, e.ExitCode);
    }

    [Fact]
    public async Task BashToolStreaming()
    {
        if (!HasBash) return;
        var updates = new List<string>();

        await RunBash(new BashTool(), new { command = "printf 'a'; printf 'b'" }, r => { lock (updates) updates.Add(TextOf(r)); });

        Assert.NotEmpty(updates);
        // The final partial should be the full accumulated output.
        Assert.Contains("ab", updates[^1]);
    }

    [Fact]
    public async Task BashToolTimeout()
    {
        if (!HasBash) return;
        var sw = Stopwatch.StartNew();

        var e = await Assert.ThrowsAsync<TimeoutException>(() =>
            RunBash(new BashTool(), new { command = "sleep 5", timeout_ms = 100 }));

        Assert.Contains("timed out after 100ms", e.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"timeout took too long: {sw.Elapsed} (process not killed?)");
    }

    [Fact]
    public async Task BashToolCancel()
    {
        if (!HasBash) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunBash(new BashTool(), new { command = "sleep 5" }, ct: cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"cancel took too long: {sw.Elapsed} (process not killed?)");
    }

    [Fact]
    public async Task BashToolMissingCommand()
    {
        var e = await Assert.ThrowsAsync<ArgumentException>(() => RunBash(new BashTool(), new { command = "" }));
        Assert.Contains("command is required", e.Message);
    }

    [Fact]
    public void BashToolMode()
    {
        var tool = new BashTool();
        Assert.Equal("bash", tool.Name);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Equal(JsonValueKind.Object, tool.Schema.ValueKind);
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task ExecutorFlagsFailuresAsErrors()
    {
        if (!HasBash) return;
        var registry = new ToolRegistry();
        registry.Register(new BashTool());
        var config = new ToolExecutorConfig { Registry = registry };

        async Task<ToolResultMessage> Run(string command) => (await ToolExecutor.ExecuteToolCallAsync(config,
            new AgentToolCall("1", "bash", JsonSerializer.SerializeToElement(new { command })), null, CancellationToken.None)).Message;

        Assert.False((await Run("echo fine")).IsError);
        var failed = await Run("echo boom; exit 7");
        Assert.True(failed.IsError);
        Assert.Contains("code 7", ((TextContent)failed.Content[0]).Text);
        Assert.Contains("boom", ((TextContent)failed.Content[0]).Text);
    }

    [Fact]
    public async Task SnapshotsOnlyGrow()
    {
        if (!HasBash) return;
        var updates = new List<string>();

        // Interleave stdout and stderr so both pumps report concurrently.
        await RunBash(new BashTool(), new { command = "for i in 1 2 3 4 5 6 7 8; do echo out$i; echo err$i >&2; done" },
            r => { lock (updates) updates.Add(TextOf(r)); });

        for (var i = 1; i < updates.Count; i++)
        {
            Assert.StartsWith(updates[i - 1], updates[i]);
        }
        Assert.Contains("out8", updates[^1]);
        Assert.Contains("err8", updates[^1]);
    }

    [Fact]
    public async Task StdinIsClosed()
    {
        if (!HasBash) return;
        // `cat` with no input must see EOF at once, not wait for the timeout.
        var res = await RunBash(new BashTool(), new { command = "cat; echo done", timeout_ms = 5000 });
        Assert.Contains("done", TextOf(res));
    }

    [Fact]
    public async Task WorkingDirectoryAndUtf8Output()
    {
        if (!HasBash) return;
        var dir = Directory.CreateTempSubdirectory("pinet-bash-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "marker.txt"), "");

            var res = await RunBash(new BashTool { Dir = dir.FullName }, new { command = "ls; printf '中文😀\\n'" });

            Assert.Contains("marker.txt", TextOf(res));
            Assert.Contains("中文😀", TextOf(res));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MissingShellIsReported()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunBash(new BashTool { Shell = Path.Combine(Path.GetTempPath(), "no-such-shell-" + Guid.NewGuid().ToString("N")) },
                new { command = "echo hi" }));
        Assert.Contains("cannot start shell", e.Message);
    }

    [Theory]
    [InlineData(100, "100ms")]
    [InlineData(1500, "1.5s")]
    [InlineData(120_000, "2m0s")]
    public void DurationFormatMatchesGo(int ms, string expected) =>
        Assert.Equal(expected, BashTool.FormatDuration(TimeSpan.FromMilliseconds(ms)));
}
