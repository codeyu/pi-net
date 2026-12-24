// Tests for article 78.1: whatever a command starts is held with it, however late pinet
// gets to that. Windows only; elsewhere there is no job.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.AgentTool.Tests;

public sealed class ProcessJobTests : IDisposable
{
    private static readonly bool Skip = !OperatingSystem.IsWindows() || BashTool.ResolveShell() is null;

    // Lives for some seconds only, so that a failing test leaves nothing behind for long.
    private const string Beat = "for ((i = 0; i < 100; i++)); do echo x >> beat; sleep 0.05; done";

    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-job-").FullName;

    public ProcessJobTests() => ProcessJob.LateBy.Value = 700; // bash has long begun by then

    public void Dispose()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (IOException) when (i < 200)
            {
                Thread.Sleep(50);
            }
        }
    }

    private long Beats => File.Exists(Path.Combine(_dir, "beat")) ? new FileInfo(Path.Combine(_dir, "beat")).Length : 0;

    private async Task AssertDead()
    {
        await Task.Delay(200);
        var before = Beats;
        Assert.True(before > 0);
        await Task.Delay(400);
        Assert.Equal(before, Beats);
    }

    private async Task UntilItBeats()
    {
        for (var i = 0; i < 1000 && Beats == 0; i++)
        {
            await Task.Delay(10);
        }
    }

    private static Task<AgentToolResult> Run(BashTool tool, object args) => tool.ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default);

    [Fact]
    public async Task ACommandThatTimesOut()
    {
        if (Skip) return;
        await Assert.ThrowsAsync<TimeoutException>(() => Run(new BashTool { Dir = _dir }, new { command = $"( ({Beat}) & ); sleep 5", timeout_ms = 1500 }));
        await AssertDead();
    }

    [Fact]
    public async Task ABackgroundCommandWhenPinetEnds()
    {
        if (Skip) return;
        var jobs = new BashJobs();
        await Run(new BashTool { Dir = _dir, Jobs = jobs }, new { command = $"({Beat}) > /dev/null 2>&1 &", run_in_background = true });
        await UntilItBeats();
        jobs.Dispose();
        await AssertDead();
    }

    [Fact]
    public async Task AHookThatTimesOut()
    {
        if (Skip) return;
        var reply = await new HookRunner { Dir = _dir }.RunAsync(
            new Hook(HookEvents.Stop, $"cat > input; ( ({Beat}) & ); sleep 5") { Timeout = TimeSpan.FromSeconds(1.5) }, new JsonObject { ["a"] = 1 }, new Dictionary<string, string>(), default);
        Assert.Contains("more than 1.5 seconds", reply.Error);
        await AssertDead();
        Assert.Equal("{\"a\":1}\n", File.ReadAllText(Path.Combine(_dir, "input")));
    }

    [Fact]
    public async Task AProgramThatHasStartedOthers()
    {
        if (Skip) return;
        var client = JsonRpcClient.Start(new() { Command = BashTool.ResolveShell()!, Args = ["-c", $"({Beat}) & read"], Dir = _dir, Grace = TimeSpan.FromSeconds(3) }); // it ends by itself when its input does
        await UntilItBeats();
        await client.DisposeAsync();
        await AssertDead();
    }
}
