using System.Diagnostics;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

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
            RunBash(new BashTool(), new { command = "sleep 30", timeout_ms = 100 }));

        Assert.Contains("timed out after 100ms", e.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"timeout took too long: {sw.Elapsed} (process not killed?)");
    }

    [Fact]
    public async Task BashToolCancel()
    {
        if (!HasBash) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunBash(new BashTool(), new { command = "sleep 30" }, ct: cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"cancel took too long: {sw.Elapsed} (process not killed?)");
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

    // --- 15.1: process cleanup and shell lookup ----------------------------

    [Fact]
    public async Task CompoundCommandTimeoutKillsEverything()
    {
        if (!HasBash) return;
        var sw = Stopwatch.StartNew();

        // `sleep` is not the last command, so Git Bash runs it in a process that
        // the Windows process tree no longer links to bash.
        // A long WaitDelay: only killing `sleep` itself can make this fast.
        var e = await Assert.ThrowsAsync<TimeoutException>(() =>
            RunBash(new BashTool { WaitDelay = TimeSpan.FromSeconds(10) }, new { command = "sleep 30; echo x", timeout_ms = 300 }));

        Assert.DoesNotContain("stopped reading", e.Message);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"timeout took too long: {sw.Elapsed}");
    }

    [Fact]
    public async Task CompoundCommandCancelKillsEverything()
    {
        if (!HasBash) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var sw = Stopwatch.StartNew();

        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunBash(new BashTool { WaitDelay = TimeSpan.FromSeconds(10) }, new { command = "sleep 30; echo x" }, ct: cts.Token));

        Assert.DoesNotContain("stopped reading", e.Message);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"cancel took too long: {sw.Elapsed}");
    }

    [Fact]
    public async Task BackgroundProcessDoesNotHangTheTool()
    {
        if (!HasBash) return;
        var updatesAfterReturn = 0;
        var returned = false;
        var sw = Stopwatch.StartNew();

        // The shell exits at once; the background subshell keeps the pipes open
        // and writes again after the tool has returned.
        var res = await RunBash(new BashTool { WaitDelay = TimeSpan.FromMilliseconds(300) },
            new { command = "echo started; (sleep 4; echo late) &" },
            _ => { if (Volatile.Read(ref returned)) Interlocked.Increment(ref updatesAfterReturn); });
        Volatile.Write(ref returned, true);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"tool waited for the background process: {sw.Elapsed}");
        Assert.Contains("started", TextOf(res));
        Assert.Contains("stopped reading", TextOf(res));
        Assert.DoesNotContain("late", TextOf(res));
        // "late" arrives after the return and must not reach onUpdate.
        await Task.Delay(4500);
        Assert.Equal(0, Volatile.Read(ref updatesAfterReturn));
    }

    [Fact]
    public async Task MissingBashOnWindowsIsExplained()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunBash(new BashTool { ShellResolver = () => null }, new { command = "echo hi" }));

        Assert.Contains("Git for Windows", e.Message);
        Assert.Contains("Shell", e.Message);
    }

    [Fact]
    public void ResolveShellSkipsWslLaunchers()
    {
        if (!OperatingSystem.IsWindows()) return; // Path treats C:\ paths as such only there
        string[] files =
        [
            @"C:\Users\u\AppData\Local\Microsoft\WindowsApps\bash.exe",
            @"C:\Windows\System32\bash.exe",
        ];
        var path = @"C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Windows\System32";

        Assert.Null(BashTool.ResolveShell(true, [], path, files.Contains));
    }

    [Fact]
    public void ElsewhereTheShellIsPlainBash() =>
        Assert.Equal("bash", BashTool.ResolveShell(false, [], null, _ => false));

    [Fact]
    public void ResolveShellOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] files = [@"D:\Git\cmd\git.exe", @"D:\Git\bin\bash.exe", @"E:\msys64\usr\bin\bash.exe", @"C:\Known\bash.exe"];
        bool Exists(string f) => files.Contains(f);

        // 1. a known install location wins
        Assert.Equal(@"C:\Known\bash.exe", BashTool.ResolveShell(true, [@"C:\Missing\bash.exe", @"C:\Known\bash.exe"], @"E:\msys64\usr\bin;D:\Git\cmd", Exists));
        // 2. then git.exe on PATH → ..\bin\bash.exe, even if another bash comes first
        Assert.Equal(@"D:\Git\bin\bash.exe", BashTool.ResolveShell(true, [], @"E:\msys64\usr\bin;D:\Git\cmd", Exists));
        // 3. then any other bash.exe on PATH
        Assert.Equal(@"E:\msys64\usr\bin\bash.exe", BashTool.ResolveShell(true, [], @"E:\msys64\usr\bin", Exists));
    }

    [Fact]
    public async Task HiddenEnvironmentIsNotInherited()
    {
        if (!HasBash) return;
        var id = Guid.NewGuid().ToString("N");
        var (hidden, visible) = ("PINET_HIDDEN_" + id, "PINET_VISIBLE_" + id);
        Environment.SetEnvironmentVariable(hidden, "fake-secret");
        Environment.SetEnvironmentVariable(visible, "fine");
        try
        {
            var result = await RunBash(new BashTool { HiddenEnvironment = [hidden, "PINET_NOT_SET"] },
                new { command = $"echo \"[${hidden}][${visible}]\"; env | grep -c {hidden} || true" });

            Assert.Equal("[][fine]\n0\n", TextOf(result));
            Assert.Equal("fake-secret", Environment.GetEnvironmentVariable(hidden)); // still ours
        }
        finally
        {
            Environment.SetEnvironmentVariable(hidden, null);
            Environment.SetEnvironmentVariable(visible, null);
        }
    }
}
