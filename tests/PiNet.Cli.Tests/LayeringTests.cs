// pi-net tests that hold the project split in place (US-006). pigo verified its
// layering once, by hand; the compiler rejects only cycles, so a reference from
// AgentTool to Provider would build. These read the project files themselves:
// what is declared is what is allowed, whether or not any code uses it yet.

using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace PiNet.Cli.Tests;

public class LayeringTests
{
    // Every project under src and what it may reference. A new project fails the
    // tests until somebody decides where it belongs.
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["PiNet.AgentCore"] = [],
        ["PiNet.Provider"] = ["PiNet.AgentCore"],
        ["PiNet.AgentTool"] = ["PiNet.AgentCore"],
        ["PiNet.Runtime"] = ["PiNet.AgentCore", "PiNet.AgentTool", "PiNet.Provider"],
        ["PiNet.Sdk"] = ["PiNet.AgentCore", "PiNet.AgentTool", "PiNet.Provider", "PiNet.Runtime"],
        ["PiNet.Cli"] = ["PiNet.AgentCore", "PiNet.AgentTool", "PiNet.Provider", "PiNet.Runtime"],
    };

    private static readonly string Root = FindRoot();

    private static string FindRoot([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static string[] Projects(string folder) =>
        [.. Directory.GetDirectories(Path.Combine(Root, folder))
            .SelectMany(d => Directory.GetFiles(d, "*.csproj")).Order(StringComparer.Ordinal)];

    // Included returns the Include values of every item of one kind.
    private static string[] Included(string project, string item) =>
        [.. XDocument.Load(project).Descendants(item).Select(e => (string?)e.Attribute("Include") ?? "")];

    private static string NameOf(string projectPath) => Path.GetFileNameWithoutExtension(projectPath.Replace('\\', '/'));

    [Fact]
    public void ProjectsReferenceOnlyTheLayersBelowThem()
    {
        var projects = Projects("src");
        Assert.Equal(Allowed.Keys.Order(StringComparer.Ordinal), projects.Select(NameOf));

        var violations = projects.SelectMany(p => Included(p, "ProjectReference").Select(NameOf)
            .Except(Allowed[NameOf(p)])
            .Select(r => $"{NameOf(p)} must not reference {r}"));

        Assert.Empty(violations);
    }

    [Fact]
    public void InternalsAreVisibleOnlyToAProjectsOwnTests()
    {
        var violations = Projects("src").SelectMany(p => Included(p, "InternalsVisibleTo")
            .Where(friend => friend != NameOf(p) + ".Tests")
            .Select(friend => $"{NameOf(p)} shows its internals to {friend}"));

        Assert.Empty(violations);
    }

    [Fact]
    public void TheConversationDoesNotKnowItsFrontEnds()
    {
        // One project holds these, so no reference stops a shared file from using
        // the TUI. What it did would then be missing from the REPL.
        var code = string.Concat(new[] { "Conversation.cs", "RunReader.cs", "Repl.cs" }
            .SelectMany(f => File.ReadLines(Path.Combine(Root, "src", "PiNet.Cli", f)))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        Assert.All(new[] { "Tuinet", "PiNet.Cli.Tui", "TuiApp", "TuiState", "Console." }, name => Assert.DoesNotContain(name, code));
    }

    [Fact]
    public void EveryProjectHasTestsAndIsInTheSolution()
    {
        // `dotnet test` runs what the solution lists: a test project left out
        // of it is never run, and nothing else would say so.
        Assert.Equal(Projects("src").Select(p => NameOf(p) + ".Tests"), Projects("tests").Select(NameOf));

        var solution = File.ReadAllText(Path.Combine(Root, "PiNet.sln"));
        Assert.All(Projects("src").Concat(Projects("tests")),
            p => Assert.Contains($"\\{NameOf(p)}.csproj\"", solution));
    }
}
