// Tests for system-prompt assembly (US-021; Go: internal/agent/prompt_test.go).
// The first five are ported from pigo; the AGENTS.md layout is faked with
// PromptConfig.ReadFile, so ordering is asserted without touching disk. The
// rest are pi-net additions, some against a real temporary directory.

using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class SystemPromptTests
{
    private static readonly Func<DateTimeOffset> FixedTime = () => new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);

    // Paths like "/repo" become "C:\repo" on Windows; Go's filepath.Clean does
    // the equivalent there, so the tests build every path the same way.
    private static string P(params string[] parts) => Path.GetFullPath(Path.Combine(parts));

    private static Func<string, string> Fake(Dictionary<string, string> files) =>
        path => files.TryGetValue(path, out var content) ? content : throw new FileNotFoundException(path);

    private static string Agents(string dir) => Path.Combine(dir, SystemPrompt.AgentsFileName);

    // --- ported from pigo ------------------------------------------------------------

    [Fact]
    public void BaseAndEnv()
    {
        var wd = P("/work/proj");

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Now = FixedTime, ReadFile = Fake([]) });

        Assert.StartsWith(SystemPrompt.DefaultBaseInstruction, got);
        Assert.Contains("Working directory: " + wd, got);
        Assert.Contains("Date: 2026-07-10", got);
        Assert.DoesNotContain("Project instructions", got);
    }

    [Fact]
    public void AgentsOrdering()
    {
        // The acceptance-critical test: general → specific, root first.
        var root = P("/repo");
        var mid = Path.Combine(root, "services");
        var wd = Path.Combine(mid, "api");
        var files = new Dictionary<string, string>
        {
            [Agents(root)] = "ROOT CONVENTIONS",
            [Agents(mid)] = "SERVICES CONVENTIONS",
            [Agents(wd)] = "API CONVENTIONS",
        };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Root = root, Now = FixedTime, ReadFile = Fake(files) });

        var (iRoot, iMid, iApi) = (got.IndexOf("ROOT CONVENTIONS"), got.IndexOf("SERVICES CONVENTIONS"), got.IndexOf("API CONVENTIONS"));
        Assert.True(iRoot >= 0 && iMid >= 0 && iApi >= 0, got);
        Assert.True(iRoot < iMid && iMid < iApi, $"root={iRoot} mid={iMid} api={iApi}");
    }

    [Fact]
    public void SkipsMissingIntermediate()
    {
        var root = P("/repo");
        var wd = Path.Combine(root, "services", "api");
        var files = new Dictionary<string, string> { [Agents(root)] = "ROOT ONLY", [Agents(wd)] = "API ONLY" };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Root = root, Now = FixedTime, ReadFile = Fake(files) });

        var (iRoot, iApi) = (got.IndexOf("ROOT ONLY"), got.IndexOf("API ONLY"));
        Assert.True(iRoot >= 0 && iRoot < iApi, got);
    }

    [Fact]
    public void NoRootOnlyWorkingDir()
    {
        var wd = P("/repo/services/api");
        var files = new Dictionary<string, string>
        {
            [Agents(wd)] = "WD ONLY",
            [Agents(Path.GetDirectoryName(wd)!)] = "ANCESTOR (should NOT appear)",
        };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Now = FixedTime, ReadFile = Fake(files) });

        Assert.Contains("WD ONLY", got);
        Assert.DoesNotContain("ANCESTOR", got);
    }

    [Fact]
    public void ReadErrorSurfaces()
    {
        var wd = P("/repo");

        var e = Assert.Throws<IOException>(() => SystemPrompt.Build(new PromptConfig
        {
            WorkingDir = wd,
            Now = FixedTime,
            ReadFile = _ => throw new UnauthorizedAccessException("denied"),
        }));

        Assert.Equal($"read {Agents(wd)}: denied", e.Message);
    }

    // --- pi-net additions ----------------------------------------------------------------

    [Fact]
    public void LayoutOfTheInjectedSection()
    {
        // Pins the exact text the model sees: a heading naming the file, then
        // the trimmed content.
        var wd = P("/repo");
        var files = new Dictionary<string, string> { [Agents(wd)] = "\n  Use tabs.\n\n" };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Now = FixedTime, ReadFile = Fake(files) });

        Assert.EndsWith($"- Date: 2026-07-10\n\n# Project instructions ({Agents(wd)})\nUse tabs.", got);
    }

    [Fact]
    public void BlankAgentsFileIsSkipped()
    {
        var wd = P("/repo");
        var files = new Dictionary<string, string> { [Agents(wd)] = " \r\n\t " };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Now = FixedTime, ReadFile = Fake(files) });

        Assert.DoesNotContain("Project instructions", got);
    }

    [Fact]
    public void CustomBaseInstructionReplacesTheDefault()
    {
        var got = SystemPrompt.Build(new PromptConfig { BaseInstruction = "Be terse.", WorkingDir = P("/w"), Now = FixedTime, ReadFile = Fake([]) });

        Assert.StartsWith("Be terse.\n\nEnvironment:\n", got);
        Assert.DoesNotContain("You are pi-net", got);
    }

    [Fact]
    public void WorkingDirOutsideRootUsesOnlyWorkingDir()
    {
        var root = P("/repo");
        var wd = P("/elsewhere/proj");
        var files = new Dictionary<string, string> { [Agents(root)] = "ROOT", [Agents(wd)] = "WD" };

        var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Root = root, Now = FixedTime, ReadFile = Fake(files) });

        Assert.Contains("WD", got);
        Assert.DoesNotContain("ROOT", got);
    }

    [Fact]
    public void DirChainNormalizesPaths()
    {
        // Trailing separators and ".." are cleaned before comparing, like Go's
        // filepath.Clean.
        var root = P("/repo");
        var chain = SystemPrompt.AgentsDirChain(root + Path.DirectorySeparatorChar, Path.Combine(root, "a", "..", "b"));

        Assert.Equal([root, Path.Combine(root, "b")], chain);
    }

    [Fact]
    public void RootEqualToWorkingDirIsASingleDirectory()
    {
        // What the CLI passes: never walks into a parent such as the home folder.
        var wd = P("/repo/app");

        Assert.Equal([wd], SystemPrompt.AgentsDirChain(wd, wd));
    }

    [Fact]
    public void DirChainIgnoresCaseOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // Go compares exact strings, so "C:\Repo" vs "c:\repo" would fall back
        // to the working directory alone there.
        var chain = SystemPrompt.AgentsDirChain(@"c:\REPO", @"C:\repo\api");

        Assert.Equal(2, chain.Count);
    }

    [Fact]
    public void RealFilesOnDisk()
    {
        // The default ReadFile: a real nested layout, a BOM-prefixed file, and a
        // directory without AGENTS.md in between.
        var root = Path.Combine(Path.GetTempPath(), "pinet-prompt-" + Guid.NewGuid().ToString("N"));
        var wd = Path.Combine(root, "mid", "leaf");
        Directory.CreateDirectory(wd);
        try
        {
            File.WriteAllText(Agents(root), "ROOT RULE", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Agents(wd), "LEAF RULE");

            var got = SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Root = root, Now = FixedTime });

            Assert.Contains($"({Agents(root)})\nROOT RULE", got); // no BOM left before the text
            Assert.True(got.IndexOf("ROOT RULE") < got.IndexOf("LEAF RULE"));
            Assert.DoesNotContain(Agents(Path.Combine(root, "mid")), got);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AnAgentsDirectoryIsAnError()
    {
        // A directory named AGENTS.md exists but is not a readable file: it must
        // not be mistaken for "no AGENTS.md".
        var wd = Path.Combine(Path.GetTempPath(), "pinet-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Agents(wd));
        try
        {
            var e = Assert.Throws<IOException>(() => SystemPrompt.Build(new PromptConfig { WorkingDir = wd, Now = FixedTime }));

            Assert.StartsWith($"read {Agents(wd)}: ", e.Message);
        }
        finally
        {
            Directory.Delete(wd, recursive: true);
        }
    }
}
