using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public class SandboxGateTests
{
    private static readonly SandboxPolicy Policy = new() { Root = Path.GetTempPath() };

    private static string TextOf(IReadOnlyList<Content> content) => ((TextContent)content[0]).Text;

    // --- ported from pigo ---------------------------------------------------

    [Fact]
    public void ScrubRegisteredSecret()
    {
        var reg = new SecretRegistry();
        reg.Register("OPENAI_API_KEY", "supersecretvalue123");

        var output = SecretRedactor.Scrub("token is supersecretvalue123 ok", reg);

        Assert.DoesNotContain("supersecretvalue123", output);
        Assert.Contains("[REDACTED:OPENAI_API_KEY]", output);
    }

    [Theory]
    [InlineData("key sk-ant-abc123def456ghi789jkl0 here", "anthropic-key")]
    [InlineData("AKIAIOSFODNN7EXAMPLE cred", "aws-access-key")]
    [InlineData("token ghp_1234567890abcdefghijABCDEF here", "github-token")]
    public void ScrubPatternKeys(string input, string label) =>
        Assert.Contains($"[REDACTED:{label}]", SecretRedactor.Scrub(input, null));

    [Fact]
    public void ScrubShortRegisteredValueIgnored()
    {
        var reg = new SecretRegistry();
        reg.Register("X", "abc");   // too short, ignored
        Assert.Equal("abc def abc", SecretRedactor.Scrub("abc def abc", reg));
    }

    [Fact]
    public void ScrubLongestMatchFirst()
    {
        var reg = new SecretRegistry();
        reg.Register("short", "secretpart");
        reg.Register("long", "secretpartlonger");

        var output = SecretRedactor.Scrub("value secretpartlonger end", reg);

        Assert.DoesNotContain("secretpart", output);
        Assert.Contains("[REDACTED:long]", output);
    }

    [Fact]
    public void ScrubNoSecrets() =>
        Assert.Equal("plain output text", SecretRedactor.Scrub("plain output text", null));

    [Fact]
    public void ScrubContentList()
    {
        var reg = new SecretRegistry();
        reg.Register("KEY", "topsecret9999");
        var image = new ImageContent("data", "image/png");

        var output = SecretRedactor.ScrubContent([new TextContent("has topsecret9999"), image], reg);

        Assert.DoesNotContain("topsecret9999", TextOf(output));
        Assert.Same(image, output[1]);
    }

    private static SandboxGate GateFor(string command, Func<AgentToolCall, SandboxRequest, CancellationToken, ValueTask<bool>>? approver = null) => new()
    {
        Policy = Policy,
        Classify = _ => new SandboxRequest { Kind = AccessKind.Exec, Command = command },
        PromptApprover = approver,
    };

    private static readonly AgentToolCall BashCall = new("1", "bash", default);

    [Fact]
    public async Task SandboxGateBeforeHookDenies()
    {
        var decision = await GateFor("rm -rf /").BeforeToolCallAsync(BashCall, CancellationToken.None);
        Assert.True(decision?.Block);
    }

    [Fact]
    public async Task SandboxGateBeforeHookPromptNoApproverBlocks()
    {
        // No approver → a prompt must fail closed (block).
        var decision = await GateFor("git push").BeforeToolCallAsync(BashCall, CancellationToken.None);
        Assert.True(decision?.Block);
    }

    [Fact]
    public async Task SandboxGateBeforeHookPromptApproved()
    {
        var decision = await GateFor("git push", (_, _, _) => ValueTask.FromResult(true)).BeforeToolCallAsync(BashCall, CancellationToken.None);
        Assert.Null(decision);
    }

    [Fact]
    public async Task SandboxGateBeforeHookAllows() =>
        Assert.Null(await GateFor("ls").BeforeToolCallAsync(BashCall, CancellationToken.None));

    [Fact]
    public async Task SandboxGateAfterHookScrubs()
    {
        var reg = new SecretRegistry();
        reg.Register("KEY", "leakedsecret42");
        var gate = new SandboxGate { Secrets = reg };

        var over = await gate.AfterToolCallAsync(BashCall, new AgentToolResult([new TextContent("out leakedsecret42")]), false, CancellationToken.None);

        Assert.NotNull(over?.Content);
        Assert.DoesNotContain("leakedsecret42", TextOf(over.Content));
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task FailingApproverBlocks()
    {
        var gate = GateFor("git push", (_, _, _) => throw new InvalidOperationException("UI closed"));
        Assert.True((await gate.BeforeToolCallAsync(BashCall, CancellationToken.None))?.Block);
    }

    [Fact]
    public async Task ApproverSeesTheRequest()
    {
        SandboxRequest? seen = null;
        var gate = GateFor("git push", (_, req, _) => { seen = req; return ValueTask.FromResult(false); });

        var decision = await gate.BeforeToolCallAsync(BashCall, CancellationToken.None);

        Assert.True(decision?.Block);
        Assert.Equal("git push", seen?.Command);
        Assert.Contains("not granted", TextOf(decision!.Content!));
    }

    [Fact]
    public async Task UngatedToolsPass()
    {
        var gate = new SandboxGate { Policy = Policy, Classify = _ => null };
        Assert.Null(await gate.BeforeToolCallAsync(BashCall, CancellationToken.None));
    }

    [Theory]
    [InlineData("sk-proj-abcdefghijklmnopqrstuvwx", "openai-key")]
    [InlineData("AIzaSyA1234567890abcdefghijklmnopqrstuv", "google-api-key")]
    [InlineData("xoxb-1234567890-abc", "slack-token")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz", "bearer-token")]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----", "private-key-block")]
    public void ScrubMorePatterns(string input, string label) =>
        Assert.Contains($"[REDACTED:{label}]", SecretRedactor.Scrub(input, null));

    // The first line alone would leave the key itself (65).
    [Theory]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkq\nAbc=\n-----END PRIVATE KEY-----")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\n     2\tMIIEvQIBADANBgkq/+\n     3\tAbc=\n     4\t-----END RSA PRIVATE KEY-----")]
    [InlineData("-----BEGIN PRIVATE KEY-----\\nMIIEvQIBADANBgkq\\nAbc=\\n-----END PRIVATE KEY-----")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEF")]
    public void AWholePrivateKeyIsHidden(string key) =>
        Assert.Equal("a [REDACTED:private-key-block]\nand more", SecretRedactor.Scrub("a " + key + "\nand more", null).Replace("]and", "]\nand"));

    [Fact]
    public void AnthropicLabelWinsTheTie()
    {
        // Both patterns match the whole key with the same length.
        var output = SecretRedactor.Scrub("sk-ant-abc123def456ghi789jkl0", null);
        Assert.Equal("[REDACTED:anthropic-key]", output);
    }

    [Fact]
    public void ProseIsLeftAlone()
    {
        const string text = "The skeleton key opens AKIA doors; bearer of news; ghp is short.";
        Assert.Equal(text, SecretRedactor.Scrub(text, null));
    }

    // Echo is a tool that returns (or fails with) the given text.
    private sealed class EchoTool : IAgentTool
    {
        public string Name => "echo";
        public string Description => "echo";
        public JsonElement Schema { get; } = JsonSerializer.SerializeToElement(new { type = "object" });
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;
        public int Runs { get; private set; }

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
        {
            Runs++;
            var text = args.GetProperty("text").GetString()!;
            if (args.TryGetProperty("fail", out _))
            {
                throw new InvalidOperationException(text);
            }
            return Task.FromResult(new AgentToolResult([new TextContent(text)]));
        }
    }

    private static async Task<(ToolResultMessage Message, EchoTool Tool)> RunThroughExecutor(SandboxGate gate, object args)
    {
        var tool = new EchoTool();
        var registry = new ToolRegistry();
        registry.Register(tool);
        var config = new ToolExecutorConfig
        {
            Registry = registry,
            BeforeToolCall = gate.BeforeToolCallAsync,
            AfterToolCall = gate.AfterToolCallAsync,
        };
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(config,
            new AgentToolCall("1", "echo", JsonSerializer.SerializeToElement(args)), null, CancellationToken.None);
        return (message, tool);
    }

    [Fact]
    public async Task WiredIntoExecutorBlocksWithoutRunning()
    {
        var gate = new SandboxGate
        {
            Policy = Policy,
            Classify = c => new SandboxRequest { Kind = AccessKind.Exec, Command = c.Arguments.GetProperty("text").GetString()! },
        };

        var (message, tool) = await RunThroughExecutor(gate, new { text = "rm -rf /" });

        Assert.True(message.IsError);
        Assert.Equal("sandbox: operation denied by policy", TextOf(message.Content));
        Assert.Equal(0, tool.Runs);
    }

    [Fact]
    public async Task WiredIntoExecutorScrubsResultsAndErrors()
    {
        var reg = new SecretRegistry();
        reg.Register("DB_PASSWORD", "hunter2hunter2");
        var gate = new SandboxGate { Secrets = reg };

        var ok = (await RunThroughExecutor(gate, new { text = "password=hunter2hunter2" })).Message;
        // A failing tool's message (e.g. bash output on a non-zero exit) goes through the same hook.
        var failed = (await RunThroughExecutor(gate, new { text = "connect failed for hunter2hunter2", fail = true })).Message;

        Assert.Equal("password=[REDACTED:DB_PASSWORD]", TextOf(ok.Content));
        Assert.True(failed.IsError);
        Assert.Equal("tool \"echo\" failed: connect failed for [REDACTED:DB_PASSWORD]", TextOf(failed.Content));
    }

    // --- 17.1: overlapping redactions -----------------------------------------

    [Fact]
    public void OverlappingSecretsAreFullyRedacted()
    {
        var reg = new SecretRegistry();
        reg.Register("A", "abcdef123");
        reg.Register("B", "123ghi456");

        var output = SecretRedactor.Scrub("key=abcdef123ghi456 end", reg);

        // Replacing one value first used to destroy the other's occurrence and
        // leave half of it in clear text.
        Assert.DoesNotContain("abcdef", output);
        Assert.DoesNotContain("ghi456", output);
        Assert.Matches(@"^key=\[REDACTED:[AB]\] end$", output);
    }

    [Fact]
    public void PatternOverlappingARegisteredValue()
    {
        // The AWS pattern is exactly 20 characters, so it stops inside the
        // registered value that continues after it.
        var reg = new SecretRegistry();
        reg.Register("TAIL", "EXAMPLEtail99");

        var output = SecretRedactor.Scrub("AKIAIOSFODNN7EXAMPLEtail99 end", reg);

        Assert.DoesNotContain("tail99", output);
        Assert.Equal("[REDACTED:aws-access-key] end", output);
    }

    [Fact]
    public void EveryOccurrenceAndNeighboursAreRedacted()
    {
        var reg = new SecretRegistry();
        reg.Register("K", "secret99");

        Assert.Equal("[REDACTED:K] and [REDACTED:K][REDACTED:K]!", SecretRedactor.Scrub("secret99 and secret99secret99!", reg));
    }

    [Fact]
    public void MarkersAreNotRedactedAgain()
    {
        // A registered value that happens to occur inside a marker must not
        // rewrite markers produced in the same pass.
        var reg = new SecretRegistry();
        reg.Register("TOKEN", "REDACTED");
        reg.Register("K", "secret99");

        Assert.Equal("[REDACTED:K] [REDACTED:TOKEN]", SecretRedactor.Scrub("secret99 REDACTED", reg));
    }

    // --- writing a scrubbed file back (33.1) --------------------------------

    [Theory]
    [InlineData("write", """{"path":".env","content":"KEY=[REDACTED:MY_KEY]\\nDEBUG=1"}""", true)]
    [InlineData("write", """{"path":".env","content":"KEY=[REDACTED:openai-key]"}""", true)]
    [InlineData("edit", """{"path":".env","old_string":"DEBUG=0","new_string":"DEBUG=1 # [REDACTED:MY_KEY]"}""", true)]
    [InlineData("edit", """{"path":".env","old_string":"DEBUG=0","new_string":"DEBUG=1"}""", false)]
    [InlineData("write", """{"path":"notes.md","content":"secrets show as [REDACTED:<label>]"}""", false)]
    [InlineData("bash", """{"command":"echo '[REDACTED:MY_KEY]'"}""", false)]
    public async Task WritingARedactionMarkerIsBlocked(string tool, string args, bool blocked)
    {
        var secrets = new SecretRegistry();
        secrets.Register("MY_KEY", "fake-key-123456");
        var gate = new SandboxGate { Secrets = secrets };

        var decision = await gate.BeforeToolCallAsync(
            new AgentToolCall("1", tool, JsonDocument.Parse(args).RootElement), CancellationToken.None);

        Assert.Equal(blocked, decision?.Block == true);
    }

    [Fact]
    public async Task AnEditsDiffIsScrubbedToo()
    {
        // The diff shows the lines around the change, and those hold the key.
        var dir = Directory.CreateTempSubdirectory("pinet-gate-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "app.env"), "KEY=fake-key-123456\nDEBUG=0\n");
            var secrets = new SecretRegistry();
            secrets.Register("MY_KEY", "fake-key-123456");
            var registry = new ToolRegistry();
            registry.Register(new EditTool { Root = dir });
            var config = new ToolExecutorConfig { Registry = registry, AfterToolCall = new SandboxGate { Secrets = secrets }.AfterToolCallAsync };
            var call = new AgentToolCall("1", "edit",
                JsonDocument.Parse("""{"path":"app.env","old_string":"DEBUG=0","new_string":"DEBUG=1"}""").RootElement);

            var (message, _) = await ToolExecutor.ExecuteToolCallAsync(config, call, null, CancellationToken.None);

            Assert.False(message.IsError);
            Assert.Contains("KEY=[REDACTED:MY_KEY]", Assert.IsType<EditDetails>(message.Details).Diff);
            Assert.DoesNotContain("fake-key-123456", JsonSerializer.Serialize<Message>(message, AgentJson.Options));
            Assert.Equal("KEY=fake-key-123456\nDEBUG=1\n", File.ReadAllText(Path.Combine(dir, "app.env")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
