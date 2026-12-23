// Tests for the status bar and the git state in it (#386; Go:
// internal/cli/tui/statusbar_test.go and gitinfo_test.go).

using System.Diagnostics;
using PiNet.Cli.Tui;
using Tuinet.Testing;

namespace PiNet.Cli.Tests;

public sealed class StatusBarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-status-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal); // git's objects are read-only
        }
        Directory.Delete(_dir, recursive: true);
    }

    private static ContextMeter Meter(int tokens) => new(new AgentContext { SystemPrompt = new string('x', tokens * 4) });

    private static StatusBar Bar(int tokens = 32000, int window = 128000, GitState? git = null) =>
        new(new ActiveModel("ollama/m") { FixedWindow = window }, Meter(tokens), "/work/app", "/home/me", () => null) { Git = git };

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", .. args])
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private void Commit()
    {
        Git("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "a");
        Git("add", ".");
        Git("commit", "-qm", "one");
    }

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void WhatDoesNotFitIsLeftOutByImportance()
    {
        var bar = Bar(git: new("main", 3, 2));

        const string full = "ollama/m · context 25% of 128k · main (3 changed, 2 not pushed) · /work/app";
        Assert.Equal(full, bar.Render(200));
        Assert.Equal(full, bar.Render(full.Length));
        Assert.Equal("ollama/m · context 25% of 128k · main (3 changed, 2 not pushed)", bar.Render(full.Length - 1));
        Assert.Equal("ollama/m · context 25% of 128k", bar.Render(40));
        Assert.Equal("ollama/m", bar.Render(12));
        Assert.Equal("oll…", bar.Render(4));
    }

    [Theory]
    [InlineData("## main...origin/main [ahead 4, behind 1]\n M a\n?? b\n", 2, 4)]
    [InlineData("## main...origin/main [behind 1]\n", 0, 0)]
    [InlineData("## main\r\n M a\r\n", 1, 0)]
    [InlineData("## HEAD (no branch)\n", 0, 0)]
    [InlineData("", 0, 0)]
    public void StatusOutputIsRead(string output, int changed, int unpushed) =>
        Assert.Equal(new GitState("main", changed, unpushed), GitState.Parse(output, "main"));

    [Fact]
    public void AFolderOutsideARepositoryHasNoState() => Assert.Null(GitState.Read(Path.Combine(_dir, "missing"), true));

    // --- pi-net -------------------------------------------------------------

    [Fact]
    public void WithoutAWindowTheBarHasTheTokensAlone()
    {
        Assert.StartsWith("ollama/m · context ~32k · ", Bar(window: 0).Render(200));
        Assert.Contains("context 100% of 8k", Bar(window: 8000).Render(200));
        Assert.Contains("context ~999 ", Bar(tokens: 999, window: 0).Render(200));
    }

    [Fact]
    public void AThinkingLevelIsShownOnceChosen()
    {
        var active = new ActiveModel("ollama/m") { FixedWindow = 0 };
        var bar = new StatusBar(active, Meter(1), "", "", () => null);
        Assert.Equal("ollama/m · context ~1", bar.Render(200));
        active.Thinking = ThinkingLevel.High;
        Assert.Equal("ollama/m · thinking high · context ~1", bar.Render(200));
    }

    [Fact]
    public void TheHomeDirectoryIsShort()
    {
        var home = Path.Combine(_dir, "me");
        var separator = Path.DirectorySeparatorChar;

        Assert.Equal("~", StatusBar.ShortPath(home, home));
        Assert.Equal($"~{separator}src{separator}app", StatusBar.ShortPath(Path.Combine(home, "src", "app"), home));
        Assert.Equal(home + "2", StatusBar.ShortPath(home + "2", home)); // no folder of its
        Assert.Equal(_dir, StatusBar.ShortPath(_dir, home));
    }

    [Fact]
    public void ATrustedRepositoryIsCountedAndAnotherOnlyNamed()
    {
        Commit();
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "b");
        var below = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;

        Assert.Equal(new GitState("main", 1), GitState.Read(below, trusted: true));
        Assert.Equal(new GitState("main"), GitState.Read(below, trusted: false));

        Git("checkout", "-q", "--detach");
        Assert.Equal(Git("rev-parse", "HEAD")[..7], GitState.Read(_dir, trusted: false)?.Branch);
    }

    [Fact]
    public void AWorktreeHasItsOwnBranch()
    {
        Commit();
        Git("worktree", "add", "-q", "-b", "feature/x", "tree");

        Assert.Equal("feature/x", GitState.Read(Path.Combine(_dir, "tree"), trusted: false)?.Branch);
    }

    [Fact]
    public void ARepositoryThatIsNotTrustedStartsNoProgram()
    {
        // "git status" runs what the repository's own config names.
        Commit();
        var mark = Path.Combine(_dir, "ran");
        Git("config", "core.fsmonitor", $"echo x >> '{mark.Replace('\\', '/')}'; false");

        GitState.Read(_dir, trusted: false);
        Assert.False(File.Exists(mark));

        GitState.Read(_dir, trusted: true);
        Assert.True(File.Exists(mark)); // so the check above can fail
    }

    [Fact]
    public void TheBarIsTheLastRowAndGoesFirstOnALowScreen()
    {
        var bar = Bar();
        var app = new TuiApp((_, _) => throw new InvalidOperationException("no run in this test"), _ => { }, status: bar);
        using var term = new TestTerminal(app, 60, 10, Interactive.TerminalOptions);

        Assert.StartsWith("ollama/m · context 25% of 128k", term.Text.Split('\n')[9]);
        Assert.StartsWith(">", term.Text.Split('\n')[8]);
        term.Post(new GitStateMessage(new GitState("dev")));
        Assert.Contains("dev", term.Text.Split('\n')[9]);

        term.Resize(60, TuiApp.MinStatusHeight - 1);
        Assert.DoesNotContain("context", term.Text);
        Assert.StartsWith(">", term.Text.Split('\n')[^1]);
    }
}
