// Tests for the pinet command (Go: cmd/pigo/main.go, untested there). They run
// CliApp.RunAsync in-process with their own writers and an empty environment, so
// no test reads a real API key or touches the network.

using PiNet.Agent;
using PiNet.Cli;

namespace PiNet.Agent.Tests;

public class CliTests
{
    // An empty environment: no API key is ever found.
    private static CredentialStore NoKeys() => new(getEnvironmentVariable: _ => null);

    private static async Task<(int Code, string Stdout, string Stderr)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, stdout, stderr, Path.GetTempPath(), NoKeys());
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Theory]
    [InlineData(new[] { "-p", "hello" }, "hello")]
    [InlineData(new[] { "--print", "hello" }, "hello")]
    [InlineData(new[] { "-p=hello" }, "hello")]
    [InlineData(new[] { "--print=a=b" }, "a=b")]
    [InlineData(new[] { "read", "the", "README" }, "read the README")]
    [InlineData(new[] { "--no-tools", "summarize", "-p" }, "summarize -p")] // parsing stops at the first positional
    [InlineData(new[] { "--", "-p", "x" }, "-p x")]
    public void PromptFromFlagsOrPositionalArgs(string[] args, string expected)
    {
        Assert.True(CliApp.TryParse(args, out var options, out _));

        Assert.Equal(expected, options.Prompt);
    }

    [Fact]
    public void FlagsAndDefaults()
    {
        Assert.True(CliApp.TryParse(["-p", "x"], out var defaults, out _));
        Assert.Equal(("openai/gpt-4o", "", "text", false), (defaults.Model, defaults.BaseUrl, defaults.OutputFormat, defaults.NoTools));

        Assert.True(CliApp.TryParse(["--model", "ollama/llama3", "-base-url=http://h:11434/v1", "--output-format", "stream-json", "--no-tools", "-p", "x"], out var set, out _));
        Assert.Equal(("ollama/llama3", "http://h:11434/v1", "stream-json", true), (set.Model, set.BaseUrl, set.OutputFormat, set.NoTools));
    }

    [Theory]
    [InlineData(new[] { "--bogus" }, "flag provided but not defined: -bogus")]
    [InlineData(new[] { "--model" }, "flag needs an argument: -model")]
    [InlineData(new[] { "--no-tools=maybe", "x" }, "invalid boolean value \"maybe\" for -no-tools")]
    public async Task BadFlagsAreUsageErrors(string[] args, string message)
    {
        var (code, _, stderr) = await Run(args);

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains(message, stderr);
    }

    [Fact]
    public async Task NoPromptIsAUsageError()
    {
        var (code, stdout, stderr) = await Run();

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Equal("", stdout);
        Assert.Contains("no prompt", stderr);
    }

    [Fact]
    public async Task NoPromptOnATerminalStartsTheTui()
    {
        // Program passes `interactive` only when stdout is a terminal.
        var cwd = Path.GetTempPath();
        InteractiveSetup? seen = null;

        var code = await CliApp.RunAsync(["--model", "ollama/llama3"], new StringWriter(), new StringWriter(), cwd, NoKeys(),
            interactive: setup => { seen = setup; return 7; });

        Assert.Equal(7, code);
        Assert.NotNull(seen);
        Assert.Equal(("ollama/llama3", "ollama"), (seen.Model, seen.ProviderName)); // same model id the headless path uses
        Assert.Equal(6, seen.Tools.Count);
        Assert.Contains("- Working directory: " + cwd, seen.SystemPrompt);
    }

    [Fact]
    public async Task APromptNeverStartsTheTui()
    {
        var started = false;

        var code = await CliApp.RunAsync(["-p", "hi"], new StringWriter(), new StringWriter(), Path.GetTempPath(), NoKeys(),
            interactive: _ => { started = true; return 0; });

        Assert.False(started);
        Assert.Equal(CliApp.ExitFailure, code); // headless, missing key
    }

    [Fact]
    public async Task TheTuiDoesNotStartWithAnUnreadableAgentsFile()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(cwd, "AGENTS.md"));
        try
        {
            var started = false;
            var stderr = new StringWriter();

            var code = await CliApp.RunAsync([], new StringWriter(), stderr, cwd, NoKeys(), interactive: _ => { started = true; return 0; });

            Assert.False(started);
            Assert.Equal(CliApp.ExitFailure, code);
            Assert.StartsWith("pinet: read ", stderr.ToString());
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [Fact]
    public async Task UnknownOutputFormatIsAUsageError()
    {
        var (code, _, stderr) = await Run("--output-format", "xml", "-p", "x");

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains("unknown --output-format \"xml\"", stderr);
    }

    [Fact]
    public async Task MissingKeyFailsWithExitOneAndNoNetwork()
    {
        // OpenRouter needs a key; with an empty environment the provider refuses
        // before any request is built, so this never leaves the machine.
        var (code, stdout, stderr) = await Run("--no-tools", "-p", "hi");

        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Equal("", stdout);
        Assert.Contains("openrouter: missing API key", stderr);
    }

    [Theory]
    [InlineData("openai/gpt-4o", "", "openrouter", "openai/gpt-4o")]
    [InlineData("ollama/llama3", "", "ollama", "llama3")]
    [InlineData("llama3", "http://localhost:11434/v1", "ollama", "llama3")]
    public void ResolveProvider(string model, string baseUrl, string expectedName, string expectedId)
    {
        var (provider, name) = CliApp.ResolveProvider(model, baseUrl);

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedName, provider.Name);
        Assert.Equal(expectedId, Assert.Single(provider.Models).Id);
    }

    [Fact]
    public void BuiltinToolsAreRootedAtTheWorkingDirectory()
    {
        var tools = CliApp.BuiltinTools("C:/work", disabled: false);

        Assert.Equal(["read", "write", "edit", "grep", "find", "bash"], tools.Select(t => t.Name));
        Assert.Equal("C:/work", tools.OfType<ReadTool>().Single().Root);
        Assert.Equal("C:/work", tools.OfType<BashTool>().Single().Dir);
        Assert.Empty(CliApp.BuiltinTools("C:/work", disabled: true));
    }

    [Fact]
    public void SystemPromptReadsOnlyTheWorkingDirectorysAgentsFile()
    {
        var parent = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(parent, "app");
        Directory.CreateDirectory(cwd);
        try
        {
            File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "PARENT RULE");
            File.WriteAllText(Path.Combine(cwd, "AGENTS.md"), "Always answer in haiku.");

            var prompt = CliApp.BuildSystemPrompt(cwd);

            Assert.StartsWith(SystemPrompt.DefaultBaseInstruction, prompt);
            Assert.Contains("- Working directory: " + cwd, prompt);
            Assert.Matches(@"- OS: (windows|linux|darwin)/\w+", prompt);
            Assert.EndsWith("Always answer in haiku.", prompt);
            Assert.DoesNotContain("PARENT RULE", prompt);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task UnreadableAgentsFileFailsWithExitOne()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "pinet-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(cwd, "AGENTS.md")); // a directory: exists, unreadable
        try
        {
            var stderr = new StringWriter();

            var code = await CliApp.RunAsync(["-p", "hi"], new StringWriter(), stderr, cwd, NoKeys());

            Assert.Equal(CliApp.ExitFailure, code);
            Assert.StartsWith("pinet: read " + Path.Combine(cwd, "AGENTS.md"), stderr.ToString());
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }
}
