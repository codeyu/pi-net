// Tests for the pinet command (Go: cmd/pigo/main.go, untested there). They run
// CliApp.RunAsync in-process with their own writers and an empty environment, so
// no test reads a real API key or touches the network.

using PiNet.Agent;
using PiNet.Cli;

namespace PiNet.Agent.Tests;

public sealed class CliTests : IDisposable
{
    // Never the real ~/.pinet.
    private readonly string _sessions = Path.Combine(Path.GetTempPath(), "pinet-cli-sessions-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }
    }

    // RunTui runs the CLI as if stdout were a terminal and returns the setup the
    // TUI would have started with, or null if it did not start.
    private async Task<(int Code, string Stdout, string Stderr, InteractiveSetup? Setup)> RunTui(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        InteractiveSetup? setup = null;
        var code = await CliApp.RunAsync(args, stdout, stderr, Path.GetTempPath(), NoKeys(),
            interactive: s => { setup = s; return 0; }, sessionDir: _sessions);
        return (code, stdout.ToString(), stderr.ToString(), setup);
    }

    private void SaveSession(string id, int hour, string? systemPrompt = "saved prompt") =>
        new SessionStore(_sessions).Save(
            new SessionHeader { Id = id, UpdatedAt = new DateTime(2026, 7, 10, hour, 0, 0, DateTimeKind.Utc), Model = "m-" + id, SystemPrompt = systemPrompt },
            SessionTests.SampleMessages());

    [Fact]
    public async Task ListSessionsPrintsTheMostRecentFirst()
    {
        Assert.Equal((0, "no sessions"), (await RunTui("--list-sessions")) is var none ? (none.Code, none.Stdout.Trim()) : default);
        SaveSession("a", 1);
        SaveSession("b", 2);

        var (code, stdout, _, setup) = await RunTui("--list-sessions");

        Assert.Equal(0, code);
        Assert.Null(setup);
        var lines = stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["b", "a"], lines.Select(l => l.Split('\t')[0]));
        Assert.Equal("m-b", lines[0].Split('\t')[2]);
    }

    [Theory]
    [InlineData("a", "--resume", "a")]
    [InlineData("b", "--continue")]
    [InlineData("a", "--continue", "--resume", "a")] // an explicit id wins
    public async Task ResumeAndContinuePickTheSession(string expected, params string[] args)
    {
        SaveSession("a", 1);
        SaveSession("b", 2);

        var (code, _, _, setup) = await RunTui(args);

        Assert.Equal(0, code);
        Assert.Equal(expected, setup!.Session.Header.Id);
        Assert.Equal(4, setup.Session.Context.Messages.Count);
        Assert.Equal("saved prompt", setup.Session.Context.SystemPrompt);
        Assert.Equal(6, setup.Session.Context.Tools.Count);
    }

    [Fact]
    public async Task ASessionWithoutASystemPromptGetsTheCurrentOne()
    {
        SaveSession("a", 1, systemPrompt: null);

        var (_, _, _, setup) = await RunTui("--resume", "a");

        Assert.Contains("- Working directory: ", setup!.Session.Context.SystemPrompt);
    }

    [Theory]
    [InlineData("no sessions to continue", "--continue")]
    [InlineData("session: load nope", "--resume", "nope")]
    [InlineData("invalid session id", "--resume", "../x")]
    public async Task ASessionThatCannotBeResumedIsAnError(string message, params string[] args)
    {
        var (code, _, stderr, setup) = await RunTui(args);

        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Null(setup);
        Assert.StartsWith("pinet: ", stderr);
        Assert.Contains(message, stderr);
    }

    [Theory]
    [InlineData("--continue", "-p", "hi")]
    [InlineData("--resume", "a", "hi")]
    public async Task ResumingWithAPromptIsAUsageError(params string[] args)
    {
        var (code, _, stderr, _) = await RunTui(args);

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains("cannot be combined with a prompt", stderr);
    }

    [Fact]
    public void SessionDirectoryHonorsPinetHome()
    {
        Assert.Equal(Path.Combine("x", "sessions"), CliApp.SessionDirectory(name => name == "PINET_HOME" ? "x" : null));
        Assert.EndsWith(Path.Combine(".pinet", "sessions"), CliApp.SessionDirectory(_ => null));
    }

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
            interactive: setup => { seen = setup; return 7; }, sessionDir: _sessions);

        Assert.Equal(7, code);
        Assert.NotNull(seen);
        Assert.Equal(("ollama/llama3", "ollama"), (seen.Model, seen.ProviderName)); // same model id the headless path uses
        Assert.Equal(6, seen.Tools.Count);
        Assert.Contains("- Working directory: " + cwd, seen.Session.Context.SystemPrompt);
    }

    [Fact]
    public async Task APromptNeverStartsTheTui()
    {
        var started = false;

        var code = await CliApp.RunAsync(["-p", "hi"], new StringWriter(), new StringWriter(), Path.GetTempPath(), NoKeys(),
            interactive: _ => { started = true; return 0; }, sessionDir: _sessions);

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

            var code = await CliApp.RunAsync([], new StringWriter(), stderr, cwd, NoKeys(), interactive: _ => { started = true; return 0; }, sessionDir: _sessions);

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
