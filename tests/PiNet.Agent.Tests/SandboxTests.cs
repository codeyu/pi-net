using System.Diagnostics;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public sealed class SandboxTests : IDisposable
{
    private readonly string baseDir = Directory.CreateTempSubdirectory("pinet-sandbox-").FullName;

    public void Dispose()
    {
        // Remove links first so deleting the tree never follows one outside.
        foreach (var d in Directory.EnumerateDirectories(baseDir, "*", SearchOption.AllDirectories)
                     .Where(d => new DirectoryInfo(d).LinkTarget is not null).ToList())
        {
            Directory.Delete(d);
        }
        Directory.Delete(baseDir, recursive: true);
    }

    private string NewDir(string name) => Directory.CreateDirectory(Path.Combine(baseDir, name)).FullName;

    private SandboxPolicy NewPolicy() => new() { Root = NewDir("jail-" + Guid.NewGuid().ToString("N")[..8]) };

    private static SandboxDecision Exec(SandboxPolicy p, string command) =>
        p.Evaluate(new SandboxRequest { Kind = AccessKind.Exec, Command = command });

    // TryLinkDirectory creates a directory link: a symbolic link if allowed, else
    // (on Windows without the privilege) a junction, which needs no privilege.
    private static bool TryLinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.WaitForExit();
        return Directory.Exists(link);
    }

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void EvaluateReadAllowed()
    {
        var p = NewPolicy();
        Assert.Equal(SandboxDecision.Allow, p.Evaluate(new SandboxRequest { Kind = AccessKind.Read, Path = "any/file.txt" }));
        // Reads outside the jail are still allowed (read-all posture).
        Assert.Equal(SandboxDecision.Allow, p.Evaluate(new SandboxRequest { Kind = AccessKind.Read, Path = "/etc/hosts" }));
    }

    [Fact]
    public void EvaluateReadDenied()
    {
        var p = NewPolicy() with { DenyPaths = ["secrets"] };
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Read, Path = "secrets/key.pem" }));
    }

    [Fact]
    public void EvaluateWriteJail()
    {
        var p = NewPolicy();
        Assert.Equal(SandboxDecision.Allow, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "out/result.txt" }));
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "/tmp/escape.txt" }));
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "../escape.txt" }));
    }

    [Fact]
    public void EvaluateWriteAllowWritePaths()
    {
        var extra = NewDir("extra");
        var p = NewPolicy() with { AllowWritePaths = [extra] };
        Assert.Equal(SandboxDecision.Allow, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = Path.Combine(extra, "f.txt") }));
    }

    [Fact]
    public void EvaluateProtectGit()
    {
        var p = NewPolicy();
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = ".git/config" }));
    }

    [Fact]
    public void EvaluateWriteLinkEscape()
    {
        var p = NewPolicy();
        var outside = NewDir("outside");
        // A link inside the jail pointing outside must not grant a write escape.
        if (!TryLinkDirectory(Path.Combine(p.Root, "escape"), outside)) return;

        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "escape/pwned.txt" }));
    }

    [Theory]
    [InlineData("rm -rf /")]
    [InlineData("dd if=/dev/zero of=/dev/sda")]
    [InlineData("echo hi && rm foo")]
    public void EvaluateExecDangerousDenied(string command) =>
        Assert.Equal(SandboxDecision.Deny, Exec(NewPolicy(), command));

    [Fact]
    public void EvaluateExecRiskyPrompts()
    {
        var p = NewPolicy();
        Assert.Equal(SandboxDecision.Prompt, Exec(p, "git push origin main"));
        Assert.Equal(SandboxDecision.Deny, Exec(p with { PromptOnRiskyExec = false }, "git push"));
    }

    [Theory]
    [InlineData("ls -la")]
    [InlineData("cat file.txt | grep foo")]
    [InlineData("echo hello")]
    public void EvaluateExecSafeAllowed(string command) =>
        Assert.Equal(SandboxDecision.Allow, Exec(NewPolicy(), command));

    [Fact]
    public void EvaluateExecDenyCommand() =>
        Assert.Equal(SandboxDecision.Deny, Exec(NewPolicy() with { DenyCommands = ["curl"] }, "curl http://evil"));

    [Fact]
    public void EvaluateExecAllowList()
    {
        var p = NewPolicy() with { AllowCommands = ["go", "ls"] };
        Assert.Equal(SandboxDecision.Allow, Exec(p, "go test ./..."));
        Assert.Equal(SandboxDecision.Deny, Exec(p, "python evil.py"));
    }

    [Fact]
    public void EvaluateExecUnparseableFailsClosed() =>
        Assert.NotEqual(SandboxDecision.Allow, Exec(NewPolicy(), "echo \"unterminated"));

    [Fact]
    public void EvaluateNetwork()
    {
        var p = NewPolicy();
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Network, Host = "example.com" }));
        p = p with { AllowHosts = ["example.com"] };
        Assert.Equal(SandboxDecision.Allow, p.Evaluate(new SandboxRequest { Kind = AccessKind.Network, Host = "example.com" }));
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Network, Host = "evil.com" }));
    }

    [Fact]
    public void EvaluateUnknownKindDenies() =>
        Assert.Equal(SandboxDecision.Deny, NewPolicy().Evaluate(new SandboxRequest { Kind = (AccessKind)99 }));

    [Theory]
    [InlineData("ls", RiskLevel.Safe)]
    [InlineData("rm foo", RiskLevel.Dangerous)]
    [InlineData("sudo ls", RiskLevel.Risky)]
    [InlineData("cat a | rm b", RiskLevel.Dangerous)]
    [InlineData("echo hi; git commit", RiskLevel.Risky)]
    [InlineData("/bin/rm -rf x", RiskLevel.Dangerous)]
    internal void ClassifyCommandRisk(string command, RiskLevel expected) =>
        Assert.Equal(expected, ShellCommands.ClassifyRisk(command));

    [Fact]
    public void CommandNamesResolvesBase()
    {
        Assert.Equal(["git"], ShellCommands.Names("/usr/bin/git status"));
        Assert.Null(ShellCommands.Names("\"unterminated"));
    }

    // --- pi-net additions: the shell parser ----------------------------------

    [Theory]
    [InlineData("ls -la", "ls")]
    [InlineData("a | b || c && d; e & f", "a b c d e f")]
    [InlineData("(cd x && make)", "cd make")]
    [InlineData("{ ls; pwd; }", "ls pwd")]
    [InlineData("echo $(rm x) `rm y`", "echo rm rm")]
    [InlineData("echo \"$(rm x)\"", "echo rm")]
    [InlineData("diff <(ls a) <(ls b)", "diff ls ls")]
    [InlineData("FOO=1 BAR=2 rm x", "rm")]
    [InlineData("2>/dev/null rm x", "rm")]
    [InlineData("ls > out.txt 2>&1", "ls")]
    [InlineData("ls >out.txt rm", "ls")]                      // rm is an argument
    [InlineData("'rm' x", "rm")]                              // quotes do not hide the name
    [InlineData("r\"m\" x", "rm")]
    [InlineData("echo \"rm -rf /\"", "echo")]                 // a quoted string is data
    [InlineData("echo rm", "echo")]
    [InlineData("ls # rm -rf /", "ls")]                       // a comment
    [InlineData("if test -f x; then rm x; else touch x; fi", "test rm touch")]
    [InlineData("for f in a b; do rm $f; done", "rm")]
    [InlineData("while read l; do echo $l; done < in.txt", "read echo")]
    [InlineData("f() { rm x; }; f", "f rm f")]
    [InlineData("function g { rm x; }", "rm")]
    [InlineData("[[ -f rm ]] && ls", "ls")]
    [InlineData("x=$((1+2)); echo $x", "echo")]
    [InlineData("ls \\\n  -la", "ls")]                        // line continuation
    [InlineData("! grep -q x f", "grep")]
    [InlineData("cat <<EOF\nrm -rf /\nEOF\nls", "cat ls")]   // here-document body is data
    [InlineData("cat <<'EOF'\n$(rm x)\nEOF", "cat")]          // quoted: no substitution
    [InlineData("cat <<-EOF\n\trm\n\tEOF", "cat")]
    [InlineData("$cmd -rf /", "")]                            // dynamic name: skipped (as pigo)
    internal void ShellNames(string command, string expected) =>
        Assert.Equal(expected.Split(' ', StringSplitOptions.RemoveEmptyEntries), ShellCommands.Names(command));

    [Theory]
    [InlineData("echo 'x")]
    [InlineData("echo $(ls")]
    [InlineData("echo `ls")]
    [InlineData("(ls")]
    [InlineData("ls)")]
    [InlineData("echo ${x")]
    [InlineData("ls >")]
    [InlineData("cat <<EOF\nno end")]
    [InlineData("cat <<EOF\n$(rm x)\nEOF")]                  // unquoted: would run → be cautious
    [InlineData("case $x in a) rm;; esac")]                  // not modeled
    public void ShellUnparseable(string command) => Assert.Null(ShellCommands.Names(command));

    [Fact]
    public void DeepNestingFailsClosedWithoutCrashing()
    {
        var command = string.Concat(Enumerable.Repeat("$(", 10_000)) + "ls" + new string(')', 10_000);
        Assert.Null(ShellCommands.Names(command));
        Assert.Equal(RiskLevel.Risky, ShellCommands.ClassifyRisk(command));
    }

    // --- pi-net additions: Windows ------------------------------------------

    [Theory]
    [InlineData("rm.exe -rf x")]
    [InlineData("RM -rf x")]
    [InlineData("'C:\\msys64\\usr\\bin\\rm.exe' x")]   // quoted: bash keeps the backslashes
    public void CommandNameVariantsStillClassify(string command) =>
        Assert.Equal(RiskLevel.Dangerous, ShellCommands.ClassifyRisk(command));

    [Fact]
    public void PathRulesFollowFileSystemCase()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var p = NewPolicy() with { DenyPaths = ["secrets"] };

        // Same file on NTFS/APFS: the rules must not be bypassed by changing case.
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Read, Path = "SECRETS/key.pem" }));
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = ".GIT/config" }));
    }

    [Fact]
    public void TrailingDotsDoNotHideGit()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Windows drops trailing dots and spaces from path segments: ".git." is ".git".
        Assert.Equal(SandboxDecision.Deny, NewPolicy().Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = ".git./config" }));
    }

    [Fact]
    public void PrefixComparesWholeSegments()
    {
        var root = Path.Combine(baseDir, "a", "b");
        Assert.True(SandboxPolicy.HasPathPrefix(root, root));
        Assert.True(SandboxPolicy.HasPathPrefix(Path.Combine(root, "c"), root));
        Assert.False(SandboxPolicy.HasPathPrefix(Path.Combine(baseDir, "a", "bc"), root));
    }

    [Fact]
    public void WriteToNewNestedPathInsideJail() =>
        Assert.Equal(SandboxDecision.Allow, NewPolicy().Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "new/deeper/file.txt" }));

    [Fact]
    public void DefaultsAreSafe()
    {
        // Go's zero-value Policy has ProtectGit = false; here the default is safe.
        var p = new SandboxPolicy { Root = NewDir("defaults") };
        Assert.True(p.ProtectGit);
        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = ".git/HEAD" }));
        Assert.Equal(SandboxDecision.Deny, default(SandboxDecision));
    }

    // --- 17.1: fail-open fixes ----------------------------------------------

    [Fact]
    public void AllowListRejectsUnparseable()
    {
        // The quote never closes: no command names can be extracted, and "every
        // name is allowed" is vacuously true for an empty list.
        var p = NewPolicy() with { AllowCommands = ["ls"] };
        Assert.Equal(SandboxDecision.Deny, Exec(p, "ls \"oops; rm -rf /"));
    }

    [Theory]
    [InlineData("$x -rf /")]
    [InlineData("ls; $(echo rm) x")]
    [InlineData("\"$CMD\" x")]
    public void AllowListRejectsDynamicNames(string command) =>
        Assert.Equal(SandboxDecision.Deny, Exec(NewPolicy() with { AllowCommands = ["ls", "echo"] }, command));

    [Theory]
    [InlineData("x=rm; $x -rf /")]
    [InlineData("$(echo rm) -rf /")]
    [InlineData("`echo rm` -rf /")]
    [InlineData("${TOOL} build")]
    [InlineData("echo $($x y)")]                  // inside a substitution
    [InlineData("cat <(`which tool` --list)")]
    public void DynamicCommandNameIsRisky(string command)
    {
        Assert.Equal(RiskLevel.Risky, ShellCommands.ClassifyRisk(command));
        Assert.Equal(SandboxDecision.Prompt, Exec(NewPolicy(), command));
    }

    [Theory]
    [InlineData("echo $HOME")]
    [InlineData("ls \"$DIR\"")]
    [InlineData("cat $(ls)")]
    public void DynamicArgumentsStaySafe(string command) =>
        Assert.Equal(RiskLevel.Safe, ShellCommands.ClassifyRisk(command));

    [Fact]
    public void DanglingLinkIsStillALink()
    {
        var p = NewPolicy();
        var target = NewDir("gone");
        if (!TryLinkDirectory(Path.Combine(p.Root, "dangling"), target)) return;
        // The link stays; its target disappears. It must still count as pointing outside.
        Directory.Delete(target);

        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "dangling/new.txt" }));
    }

    [Fact]
    public void DanglingFileSymlinkIsStillALink()
    {
        var p = NewPolicy();
        var outside = Path.Combine(NewDir("outside-file"), "created-by-write.txt");   // does not exist
        try
        {
            File.CreateSymbolicLink(Path.Combine(p.Root, "link.txt"), outside);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;   // no symlink privilege (Windows without Developer Mode)
        }

        Assert.Equal(SandboxDecision.Deny, p.Evaluate(new SandboxRequest { Kind = AccessKind.Write, Path = "link.txt" }));
    }
}
