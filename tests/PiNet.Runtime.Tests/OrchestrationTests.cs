// Tests for sub-agents, skills and slash commands (US-027/028/029; Go:
// internal/agent/orchestration_test.go). The sub-agent tests run a real parent
// loop and a real child loop over FauxProvider (article 23).

using System.Text.Json;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class OrchestrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-orch-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string TextOf(IEnumerable<Content> content) => string.Concat(content.OfType<TextContent>().Select(t => t.Text));

    private static SubAgentTool SubAgent(string name, IProvider provider, params IAgentTool[] tools) => new(new SubAgentSpec
    {
        Name = name,
        Description = "delegate to " + name,
        SystemPrompt = "you are " + name,
        Tools = tools,
        NewRunConfig = _ => NewRunConfig(provider, tools),
    });

    private static async Task<List<AgentEvent>> Run(AgentContext context, RunConfig config, CancellationToken ct = default)
    {
        var events = new List<AgentEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var ev in AgentRunner.StartRun(context, config, ct).Events(timeout.Token))
        {
            events.Add(ev);
        }
        return events;
    }

    private static AgentContext Ask(string text) => new() { Messages = [new UserMessage([new TextContent(text)])] };

    private static Task<AgentToolResult> Call(SubAgentTool tool, string args = """{"prompt":"go"}""", CancellationToken ct = default) =>
        tool.ExecuteAsync("id", Args(args), null, ct).WaitAsync(TimeSpan.FromSeconds(10));

    private void Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // ---- sub-agents, ported from pigo ----

    [Fact]
    public async Task SubAgentParentChildParent()
    {
        var child = new FauxProvider(TextTurn("child result: 42"));
        var parent = new FauxProvider(
            ToolCallTurn("call-sub", "researcher", """{"prompt":"find the answer"}"""),
            TextTurn("final: incorporated child result"));
        var context = Ask("delegate this");

        var events = await Run(context, NewRunConfig(parent, SubAgent("researcher", child)));

        Assert.Single(events.OfType<ToolExecutionStartEvent>());
        Assert.Equal(1, child.CallCount);
        var result = Assert.Single(context.Messages.OfType<ToolResultMessage>());
        Assert.Equal(("child result: 42", false), (TextOf(result.Content), result.IsError));
        Assert.Equal("final: incorporated child result", TextOf(((AssistantMessage)context.Messages[^1]).Content));
        // The child saw only its own prompt and system prompt, not the parent's.
        var seen = child.RequestAt(0).Context;
        Assert.Equal("you are researcher", seen.SystemPrompt);
        Assert.Equal("find the answer", TextOf(((UserMessage)Assert.Single(seen.Messages)).Content));
    }

    [Fact]
    public async Task SubAgentConcurrent()
    {
        // pigo checks only that both results come back, which also holds when the
        // children run one after the other. Here each child waits for the other.
        using var both = new Barrier(2);
        ExecTool Meet() => new("meet", _ => Task.Run(() => new AgentToolResult(
            [new TextContent(both.SignalAndWait(TimeSpan.FromSeconds(30)) ? "met" : "alone")])));
        FauxProvider Child(string answer) => new(ToolCallTurn("m", "meet", "{}"), TextTurn(answer));
        var alpha = Child("alpha");
        var parent = new FauxProvider(
            ToolCallsTurn(StopReasons.ToolUse,
                new ToolCallContent("c1", "agent-a", Args("""{"prompt":"go"}""")),
                new ToolCallContent("c2", "agent-b", Args("""{"prompt":"go"}"""))),
            TextTurn("done"));
        var context = Ask("delegate both");

        await Run(context, NewRunConfig(parent, SubAgent("agent-a", alpha, Meet()), SubAgent("agent-b", Child("beta"), Meet())));

        Assert.Equal([("c1", "alpha"), ("c2", "beta")],
            context.Messages.OfType<ToolResultMessage>().Select(r => (r.ToolCallId, TextOf(r.Content))));
        Assert.Equal("met", TextOf(((ToolResultMessage)alpha.RequestAt(1).Context.Messages[^1]).Content));
    }

    [Theory]
    [InlineData("""{"prompt":""}""")]
    [InlineData("""{"prompt":"  "}""")]
    [InlineData("{}")]
    public async Task SubAgentEmptyPromptErrors(string args)
    {
        var child = new FauxProvider();

        await Assert.ThrowsAsync<SubAgentException>(() => Call(SubAgent("x", child), args));

        Assert.Equal(0, child.CallCount);
    }

    [Fact]
    public async Task SubAgentFailedChildErrors()
    {
        var failed = new AssistantMessage([new TextContent("provider blew up")]) { StopReason = StopReasons.Error };

        var e = await Assert.ThrowsAsync<SubAgentException>(() => Call(SubAgent("x", new FauxProvider([new StreamDoneEvent(failed)]))));

        Assert.Equal("sub-agent \"x\" failed (error): provider blew up", e.Message);
    }

    // ---- sub-agents, pi-net additions ----

    [Fact]
    public async Task AFailureReasonInErrorMessageReachesTheParent()
    {
        // The shape real provider failures have: no content, only ErrorMessage.
        var failed = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "429 slow down" };

        var e = await Assert.ThrowsAsync<SubAgentException>(() => Call(SubAgent("x", new FauxProvider([new StreamDoneEvent(failed)]))));

        Assert.Contains("429 slow down", e.Message);
    }

    [Fact]
    public async Task AChildThatCouldNotStartIsAFailureNotASuccess()
    {
        // No key: the request is never sent, so no message is added to the run.
        var parent = new FauxProvider(ToolCallTurn("c", "x", """{"prompt":"go"}"""), TextTurn("ok"));
        var context = Ask("go");

        await Run(context, NewRunConfig(parent, SubAgent("x", Providers.OpenRouter(null, []))));

        var result = Assert.Single(context.Messages.OfType<ToolResultMessage>());
        Assert.True(result.IsError);
        Assert.Contains("missing API key", TextOf(result.Content));
    }

    [Fact]
    public async Task AChildWithoutTextSaysSo()
    {
        var result = await Call(SubAgent("x", new FauxProvider(TextTurn(""))));

        Assert.Equal("(sub-agent \"x\" produced no text output)", TextOf(result.Content));
    }

    [Fact]
    public async Task CancellingTheParentStopsTheChild()
    {
        var child = new FauxProvider(TextTurn("too late")) { Delay = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource();

        var call = Call(SubAgent("x", child), ct: cts.Token);
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ChildEventsArePassedOnWithoutTheGrowingTextAndEachCallStartsAfresh()
    {
        var child = new FauxProvider(TextTurn("one"), TextTurn("two"));
        var tool = SubAgent("x", child);
        var updates = new List<string>();

        void Update(AgentToolResult r) => updates.Add(Assert.IsType<SubAgentProgress>(r.Details).Event.EventType);
        await tool.ExecuteAsync("1", Args("""{"prompt":"a"}"""), Update, default);
        await tool.ExecuteAsync("2", Args("""{"prompt":"b"}"""), Update, default);

        string[] one = ["agent_start", "turn_start", "message_start", "message_end", "turn_end", "agent_end"];
        Assert.Equal([.. one, .. one], updates);
        Assert.Equal("b", TextOf(((UserMessage)Assert.Single(child.RequestAt(1).Context.Messages)).Content));
    }

    // ---- skills, ported from pigo ----

    [Fact]
    public void ParseSkill()
    {
        var skill = Skill.Parse("summarize.md", "---\nname: summarize\ndescription: summarize a file\nallowed-tools:\n  - read\n---\nYou summarize files.\nBe concise.\n");

        Assert.Equal(("summarize", "summarize a file"), (skill.Name, skill.Description));
        Assert.Equal(["read"], skill.Frontmatter.AllowedTools!);
        Assert.Equal("You summarize files.\nBe concise.", skill.Body);
    }

    [Theory]
    [InlineData("/skills/deploy.md", "deploy")]
    [InlineData("/skills/review/SKILL.md", "review")] // pigo: "SKILL"
    public void ParseSkillDefaultsNameToFile(string path, string expected) =>
        Assert.Equal(expected, Skill.Parse(path, "---\ndescription: d\n---\nbody").Name);

    [Theory]
    [InlineData("---\nname: x\n---\nbody", "missing required 'description'")]
    [InlineData("---\n---\nbody", "missing required 'description'")]
    [InlineData("no frontmatter here", "missing YAML frontmatter")]
    [InlineData("---\ndescription: d\nbody", "unterminated")]
    [InlineData("---\ndescription: [d\n---\nbody", "parse frontmatter")]
    public void ParseSkillRejectsBadFiles(string content, string expected)
    {
        var e = Assert.Throws<FormatException>(() => Skill.Parse("x.md", content));

        Assert.StartsWith("skill x.md: ", e.Message);
        Assert.Contains(expected, e.Message);
    }

    [Fact]
    public void LoadSkillsDirectory()
    {
        Write("beta.md", "---\ndescription: beta skill\n---\nbeta body");
        Write("alpha/SKILL.md", "---\ndescription: alpha skill\n---\nalpha body");
        Write("alpha/reference.md", "not a skill");
        Write("notes.txt", "not a skill");
        Directory.CreateDirectory(Path.Combine(_dir, "empty"));

        Assert.Equal(["alpha", "beta"], Skill.LoadDirectory(_dir).Items.Select(s => s.Name));
        Assert.Empty(Skill.LoadDirectory(_dir).Errors);
        var missing = Skill.LoadDirectory(Path.Combine(_dir, "does-not-exist"));
        Assert.Empty(missing.Items);
        Assert.Empty(missing.Errors);
    }

    [Theory]
    [InlineData("allowed-tools: [read]", "read")]
    [InlineData("", "read,write,bash")]
    [InlineData("allowed-tools: []", "")] // pigo: all tools
    public void SkillToSubAgentSpec(string frontmatter, string expected)
    {
        var skill = Skill.Parse("reader.md", $"---\ndescription: reads\n{frontmatter}\n---\nyou read files");
        IReadOnlyList<IAgentTool>? received = null;

        var spec = skill.ToSubAgentSpec([EchoTool("read"), EchoTool("write"), EchoTool("bash")], tools =>
        {
            received = tools;
            return NewRunConfig(new FauxProvider());
        });
        spec.NewRunConfig((_, _) => ValueTask.CompletedTask);

        Assert.Equal(("reader", "reads", "you read files"), (spec.Name, spec.Description, spec.SystemPrompt));
        Assert.Equal(expected, string.Join(",", spec.Tools.Select(t => t.Name)));
        Assert.Same(spec.Tools, received);
    }

    // ---- skills, pi-net additions ----

    [Fact]
    public async Task ASkillRunsAsASubAgent()
    {
        Write("shout.md", "\uFEFF\r\n---\r\ndescription: shouts # a comment\r\nfuture-field: 1\r\n---\r\nyou shout\r\n");
        var child = new FauxProvider(TextTurn("HI"));
        var tool = Assert.Single(Skill.LoadDirectory(_dir).Items).ToTool([], tools => NewRunConfig(child, [.. tools]));

        Assert.Equal(("shout", "shouts"), (tool.Name, tool.Description));
        Assert.Equal("HI", TextOf((await Call(tool)).Content));
        Assert.Equal("you shout", child.RequestAt(0).Context.SystemPrompt);
    }

    [Fact]
    public void ABadSkillIsReportedAndHidesNoOther()
    {
        Write("good.md", "---\ndescription: d\n---\nbody");
        Write("bad.md", "oops");

        Write("locked.md", "---\ndescription: d\n---\nbody");
        using var locked = new FileStream(Path.Combine(_dir, "locked.md"), FileMode.Open, FileAccess.Read, FileShare.None);

        var (skills, errors) = Skill.LoadDirectory(_dir);

        Assert.Equal(["good"], skills.Select(s => s.Name));
        Assert.Equal(2, errors.Count);
        Assert.Contains("bad.md: missing YAML", errors[0]);
        Assert.Contains("locked.md", errors[1]);
    }

    [Theory]
    [InlineData("allowed-tools: read", "read")]
    [InlineData("allowed-tools: Bash(foo:*), Read", "Bash(foo:*)|Read")]
    [InlineData("allowed-tools: Bash(git:*) Read", "Bash(git:*)|Read")] // pigo: one entry
    [InlineData("allowed-tools: Bash(npm run a, b:*) , Read,", "Bash(npm run a, b:*)|Read")] // pigo: three entries
    [InlineData("allowed-tools: \"\"", "")]
    [InlineData("allowed-tools: \"null\"", "null")]
    [InlineData("allowed-tools:\n  - read\n  - Bash(a b)", "read|Bash(a b)")]
    [InlineData("allowed-tools:", null)]
    [InlineData("allowed-tools: null", null)]
    [InlineData("model: m", null)]
    public void AllowedToolsMayBeAListOrAString(string frontmatter, string? expected)
    {
        var tools = Skill.Parse("x.md", $"---\ndescription: d\n{frontmatter}\n---\nbody").Frontmatter.AllowedTools;

        Assert.Equal(expected, tools is null ? null : string.Join('|', tools));
    }

    [Theory]
    [InlineData("allowed-tools: {a: b}")]
    [InlineData("allowed-tools: [[a]]")]
    public void AnUnusableToolListIsAnError(string frontmatter) =>
        Assert.Contains("parse frontmatter", Assert.Throws<FormatException>(
            () => Skill.Parse("x.md", $"---\ndescription: d\n{frontmatter}\n---\nbody")).Message);

    [Fact]
    public void ASkillIsAlsoASlashCommand()
    {
        var command = Skill.Parse("greet.md", "---\ndescription: say hello\n---\nYou are a friendly greeter.").ToSlashCommand();

        Assert.Equal(("greet", "say hello", false), (command.Name, command.Description, command.IsAction));
        Assert.Equal("You are a friendly greeter.", command.Run(""));
        Assert.Equal("You are a friendly greeter.\n\nBob", command.Run("Bob"));
    }

    // ---- slash commands, ported from pigo ----

    [Fact]
    public void SlashBuiltinWinsOverUser()
    {
        var name = "test-" + Guid.NewGuid().ToString("N"); // built-ins are global
        SlashRegistry.RegisterBuiltin(name, "builtin", _ => "BUILTIN");
        var registry = new SlashRegistry();

        registry.AddUser(SlashCommand.ParseUser(name, "USER"));

        Assert.True(registry.TryGet(name, out var command));
        Assert.Equal((SlashCommandSource.Builtin, "BUILTIN"), (command.Source, command.Run("")));
        Assert.Equal([name], registry.Shadowed);
        Assert.Throws<InvalidOperationException>(() => SlashRegistry.RegisterBuiltin(name, "", _ => ""));
    }

    [Fact]
    public void AnActionIsCarriedOutAndGivesAStatusInsteadOfAPrompt()
    {
        var registry = new SlashRegistry();
        var ran = new List<string>();
        registry.AddBuiltin(new SlashCommand("act", "", SlashCommandSource.Builtin, args =>
        {
            ran.Add(args);
            return "did " + args;
        }, IsAction: true));

        Assert.Equal(new SlashResolution("", IsCommand: true, Status: "did a b"), registry.Resolve("/act  a b "));
        Assert.Equal(["a b"], ran);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASessionBuiltinWinsWhicheverIsAddedFirst(bool userFirst)
    {
        var registry = new SlashRegistry();
        var builtin = new SlashCommand("x", "", SlashCommandSource.Builtin, _ => "builtin");
        var user = new SlashCommand("x", "", SlashCommandSource.User, _ => "user");
        if (userFirst)
        {
            registry.AddUser(user);
        }
        registry.AddBuiltin(builtin);
        if (!userFirst)
        {
            registry.AddUser(user);
        }

        Assert.Equal("builtin", registry.Resolve("/x").Prompt);
        Assert.Equal(["x"], registry.Shadowed);
        Assert.Throws<InvalidOperationException>(() => registry.AddBuiltin(builtin));
        Assert.False(new SlashRegistry().TryGet("x", out _)); // this registry only
    }

    [Theory]
    [InlineData("/greet world", "hello world", true, null)]
    [InlineData("  /greet \t big  world ", "hello big  world", true, null)]
    [InlineData("/greet", "hello", true, null)]
    [InlineData("just a normal prompt", "just a normal prompt", false, null)]
    [InlineData("what is /greet", "what is /greet", false, null)]
    [InlineData("/nope x", "", false, "unknown command \"/nope\"")]
    [InlineData("/Greet", "", false, "unknown command \"/Greet\"")]
    [InlineData("/", "", false, "unknown command \"/\"")]
    [InlineData("/blank", "", false, "command \"/blank\" is empty")]
    public void SlashResolve(string input, string prompt, bool isCommand, string? error)
    {
        var registry = new SlashRegistry();
        registry.AddUser(new SlashCommand("greet", "", SlashCommandSource.User, args => ("hello " + args).Trim()));
        registry.AddUser(SlashCommand.ParseUser("blank", "---\ndescription: d\n---\n"));

        Assert.Equal(new SlashResolution(prompt, isCommand, error), registry.Resolve(input));
    }

    [Fact]
    public void ParseUserCommand()
    {
        var review = SlashCommand.ParseUser("review", "---\ndescription: review code\n---\nReview this: $ARGUMENTS please");
        Assert.Equal(("review", "review code"), (review.Name, review.Description));
        Assert.Equal("Review this: main.go please", review.Run("main.go"));

        var bare = SlashCommand.ParseUser("note", "Take a note");
        Assert.Equal("Take a note\n\nbuy milk", bare.Run("buy milk"));
        Assert.Equal("Take a note", bare.Run(""));

        Assert.Equal("other", SlashCommand.ParseUser("file", "---\nname: other\n---\nx").Name);
        Assert.StartsWith("command bad: ", Assert.Throws<FormatException>(() => SlashCommand.ParseUser("bad", "---\nx")).Message);
    }

    [Fact]
    public void LoadUserCommandsDirectory()
    {
        Write("test.md", "---\ndescription: run tests\n---\nRun tests");
        Write("deploy.md", "Deploy $ARGUMENTS now");
        Write("nested/other.md", "not loaded");

        var commands = SlashCommand.LoadUserDirectory(_dir).Items;

        Assert.Equal(["deploy", "test"], commands.Select(c => c.Name));
        Assert.Equal("Deploy prod now", commands[0].Run("prod"));
        Assert.Empty(SlashCommand.LoadUserDirectory(Path.Combine(_dir, "missing")).Items);
    }

    [Fact]
    public void ALaterUserCommandReplacesAnEarlierOne()
    {
        var registry = new SlashRegistry();
        registry.AddUser(SlashCommand.ParseUser("x", "old"));
        registry.AddUser(SlashCommand.ParseUser("x", "new"));

        Assert.Equal("new", registry.Resolve("/x").Prompt);
        Assert.Single(registry.List(), c => c.Name == "x");
        Assert.Empty(registry.Shadowed);
    }
}
