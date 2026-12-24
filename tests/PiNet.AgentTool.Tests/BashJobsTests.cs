// Tests for commands in the background (Go: bash_background_test.go).

using System.Diagnostics;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public sealed class BashJobsTests : IDisposable
{
    private static readonly bool HasBash = BashTool.ResolveShell() is { } s && (s == "bash" || File.Exists(s));

    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-jobs-").FullName;
    private readonly BashJobs _jobs = new();

    public void Dispose()
    {
        _jobs.Dispose();
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(50); // Windows holds the folder until the killed shell is gone
            }
        }
    }

    private static string Text(AgentToolResult r) => string.Concat(r.Content.OfType<TextContent>().Select(c => c.Text));

    private static async Task<string> Call(IAgentTool tool, object args, CancellationToken ct = default) =>
        Text(await tool.ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, ct));

    private Task<string> Start(string command, int timeout = 0, int graceMs = 0) => Call(
        new BashTool { Dir = _dir, Jobs = _jobs, StartGrace = TimeSpan.FromMilliseconds(graceMs) },
        new { command, run_in_background = true, timeout_ms = timeout });

    private Task<string> Output(string id, int wait = 0, CancellationToken ct = default) => Call(new BashOutputTool(_jobs), new { bash_id = id, wait_ms = wait }, ct);

    private Task<string> Kill(string id) => Call(new KillBashTool(_jobs), new { bash_id = id });

    private async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++)
        {
            await Task.Delay(10);
        }
        Assert.True(done());
    }

    // A command that shows that it lives: the file grows.
    private const string Beat = "while true; do echo x >> beat; sleep 0.05; done";

    private long Beats => File.Exists(Path.Combine(_dir, "beat")) ? new FileInfo(Path.Combine(_dir, "beat")).Length : 0;

    private async Task AssertNoLongerBeats()
    {
        await Task.Delay(300);
        var before = Beats;
        await Task.Delay(500);
        Assert.Equal(before, Beats);
    }

    [Fact]
    public async Task OutputIsReadPieceByPiece()
    {
        if (!HasBash) return;

        Assert.Equal("started in the background as bash_1\n[bash_1: running]",
            await Start("until [ -f a ]; do sleep 0.02; done; echo one; until [ -f b ]; do sleep 0.02; done; echo two >&2; exit 3"));
        Assert.Equal("[bash_1: running]", await Output("bash_1"));
        File.WriteAllText(Path.Combine(_dir, "a"), "");
        var text = "";
        for (var i = 0; i < 500 && !text.Contains("one"); i++)
        {
            text = await Output("bash_1", 20);
        }
        Assert.Equal("one\n[bash_1: running]", text);

        File.WriteAllText(Path.Combine(_dir, "b"), "");
        var watch = Stopwatch.StartNew();
        Assert.Equal("two\n[bash_1: exited with code 3]", await Output("bash_1", 60_000));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20)); // it waited for the end, not for a minute
        Assert.Equal("[bash_1: exited with code 3]", await Output("bash_1"));
    }

    [Fact]
    public async Task ACommandThatFailsAtOnceSaysSoAtOnce()
    {
        if (!HasBash) return;

        var text = await Start("echo no such thing >&2; exit 127", graceMs: 20_000);

        Assert.Equal("started in the background as bash_1\nno such thing\n[bash_1: exited with code 127]", text);
    }

    [Fact]
    public async Task KillStopsAllThatTheCommandStarted()
    {
        if (!HasBash) return;
        await Start($"echo hello; ({Beat}) & wait");
        await Until(() => Beats > 0);

        Assert.Equal("hello\n[bash_1: stopped]", await Kill("bash_1"));
        await AssertNoLongerBeats();
        Assert.Equal("[bash_1: stopped]", await Kill("bash_1"));
        Assert.False(_jobs.All[0].Stop());
    }

    [Fact]
    public async Task ItOutlivesTheTurnButNotPinet()
    {
        if (!HasBash) return;
        using var turn = new CancellationTokenSource();
        await new BashTool { Dir = _dir, Jobs = _jobs, StartGrace = TimeSpan.Zero }.ExecuteAsync("1",
            JsonSerializer.SerializeToElement(new { command = Beat, run_in_background = true }), null, turn.Token);
        turn.Cancel();
        await Until(() => Beats > 0);
        var before = Beats;
        await Until(() => Beats > before);

        _jobs.Dispose();
        await AssertNoLongerBeats();
    }

    [Fact]
    public async Task WhatACommandLeftBehindEndsWithPinet()
    {
        if (!HasBash || !OperatingSystem.IsWindows()) return; // elsewhere nothing holds them together
        await Start($"({Beat}) > /dev/null 2>&1 &");
        await _jobs.All[0].Ended.WaitAsync(TimeSpan.FromSeconds(20));
        await Until(() => Beats > 0);

        _jobs.Dispose();
        await AssertNoLongerBeats();
    }

    [Fact]
    public async Task AnOrdinaryCommandMayLeaveSomethingRunning()
    {
        if (!HasBash) return;
        await Call(new BashTool { Dir = _dir, Jobs = _jobs }, new { command = "(until [ -f stop ]; do echo x >> beat; sleep 0.05; done) > /dev/null 2>&1 &" });
        await Until(() => Beats > 0);
        var before = Beats;

        await Until(() => Beats > before);
        File.WriteAllText(Path.Combine(_dir, "stop"), "");
        await AssertNoLongerBeats();
    }

    [Fact]
    public async Task ATimeoutStopsIt()
    {
        if (!HasBash) return;
        await Start("sleep 60", timeout: 200);

        Assert.Equal("[bash_1: stopped]", await Output("bash_1", 30_000));
    }

    [Fact]
    public async Task AnUnfinishedLineWaits()
    {
        if (!HasBash) return;
        await Start("printf 'whole\\nhalf of a'; touch written; until [ -f a ]; do sleep 0.02; done; printf ' key'");
        await Until(() => File.Exists(Path.Combine(_dir, "written")));
        await Task.Delay(300);

        Assert.Equal("whole\n[bash_1: running]", await Output("bash_1"));
        File.WriteAllText(Path.Combine(_dir, "a"), "");
        Assert.Equal("half of a key\n[bash_1: exited with code 0]", await Output("bash_1", 30_000));
    }

    [Fact]
    public async Task MuchOutputKeepsItsEnd()
    {
        if (!HasBash) return;
        await Start("seq 1 150000");
        await _jobs.All[0].Ended.WaitAsync(TimeSpan.FromSeconds(30));

        var lines = (await Output("bash_1")).Split('\n');

        Assert.Matches(@"^\[\d+ characters left out\]$", lines[0]);
        Assert.Equal(6, lines[1].Length); // a whole line
        Assert.Equal(["150000", "[bash_1: exited with code 0]"], lines[^2..]);
        Assert.InRange(lines.Sum(l => l.Length + 1), BashJob.MaxUnread - 100, BashJob.MaxUnread + 100);
        var left = int.Parse(lines[0].Split(' ')[0][1..]);
        Assert.Equal(Enumerable.Range(1, 150000).Sum(n => n.ToString().Length + 1), left + lines[1..^1].Sum(l => l.Length + 1));
        Assert.Equal("[bash_1: exited with code 0]", await Output("bash_1")); // told once
    }

    [Fact]
    public async Task OutputAfterTheEndIsWaitedForButNotForever()
    {
        if (!HasBash) return;
        await Start("(sleep 0.5; echo late) & echo early");
        Assert.Equal("early\nlate\n[bash_1: exited with code 0]", await Output("bash_1", 30_000));

        var watch = Stopwatch.StartNew();
        await Start("sleep 60 & echo early");
        Assert.Equal("early\n[bash_2: exited with code 0]", await Output("bash_2", 40_000));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task WaitingCanBeInterrupted()
    {
        if (!HasBash) return;
        await Start("sleep 60");
        using var cancel = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Output("bash_1", 60_000, cancel.Token));
        Assert.Equal("running", _jobs.All[0].Status);
    }

    [Fact]
    public async Task AWrongIdSaysWhichThereAre()
    {
        Assert.Equal("no background command \"bash_1\"", (await Assert.ThrowsAsync<ArgumentException>(() => Output("bash_1"))).Message);
        if (!HasBash) return;
        await Start("true");
        await Start("true");
        Assert.Equal("no background command \"x\" (there are: bash_1, bash_2)", (await Assert.ThrowsAsync<ArgumentException>(() => Kill("x"))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => Call(new KillBashTool(_jobs), new { }));
    }

    [Fact]
    public async Task WithoutAPlaceForThemThereAreNone()
    {
        if (!HasBash) return;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(new BashTool { Dir = _dir }, new { command = Beat, run_in_background = true }));

        var with = new BashTool { Dir = _dir, Shell = "sh", HiddenEnvironment = ["A"], WaitDelay = TimeSpan.FromSeconds(9), Jobs = new() };
        var without = with.WithoutJobs();
        Assert.Contains("background", with.Description + with.Schema);
        Assert.DoesNotContain("background", without.Description + without.Schema);
        Assert.Equal((_dir, "sh", TimeSpan.FromSeconds(9)), (without.Dir, without.Shell, without.WaitDelay));
        Assert.Equal(["A"], without.HiddenEnvironment);
        await Task.Delay(200);
        Assert.Equal(0, Beats);
    }
}
