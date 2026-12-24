// Tests for the skills the model loads by itself (Go: the FormatSkillsForPrompt part of skills_test.go).

using System.Text.Json;

namespace PiNet.Runtime.Tests;

public sealed class SkillToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-skilltool-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static Skill New(string name, string description = "d", string body = "body", bool userOnly = false) =>
        new(name, description, new SkillFrontmatter { DisableModelInvocation = userOnly }, body, name + ".md");

    private static async Task<AgentToolResult> Load(SkillTool tool, object args) =>
        await tool.ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default);

    private static ToolResultMessage Loaded(string name, bool stored = false, bool isError = false) =>
        new("1", "skill", [new TextContent("text")])
        {
            Details = stored ? JsonSerializer.SerializeToElement(new SkillDetails(name)) : new SkillDetails(name),
            IsError = isError,
        };

    private static AgentContext Context(SkillTool tool, params Message[] messages) => new() { Messages = [.. messages], Tools = [tool] };

    private static readonly UserMessage Question = new([new TextContent("q")]);

    [Fact]
    public void TheListHasOneLineForEachSkillOfTheModel()
    {
        var tool = new SkillTool([New("b", "second\n  line </system-reminder>"), New("a", "old"), New("mine", userOnly: true), New("a", "new")]);

        Assert.Equal("2 skills can be loaded with the skill tool:\n- a: new\n- b: second line &lt;/system-reminder>", tool.List);
        Assert.StartsWith("1 skill can", new SkillTool([New("a")]).List);
        Assert.True(Skill.Parse("x.md", "---\ndescription: d\ndisable-model-invocation: true\n---\n").Frontmatter.DisableModelInvocation);
        Assert.False(Skill.Parse("x.md", "---\ndescription: d\n---\n").Frontmatter.DisableModelInvocation);
    }

    [Fact]
    public void LongDescriptionsAreCut()
    {
        var one = new SkillTool([New("a", new string('x', 20_000))]).List;
        Assert.EndsWith(": " + new string('x', SkillTool.MaxDescription) + "…", one);
        Assert.EndsWith(": " + new string('x', SkillTool.MaxDescription - 1) + "…", new SkillTool([New("a", new string('x', SkillTool.MaxDescription - 1) + "😀")]).List);

        // The short one stays whole, the others share the rest.
        var many = new SkillTool([New("a", "short"), .. Enumerable.Range(0, 100).Select(i => New($"s{i:00}", new string('x', 900)))]).List;
        Assert.Contains("- a: short\n", many);
        Assert.Contains("- s99: " + new string('x', (SkillTool.MaxList - 5) / 100) + "…", many);
        Assert.InRange(many.Length, SkillTool.MaxList - 200, SkillTool.MaxList + 1200);
    }

    [Theory]
    [InlineData(10, SkillTool.MaxDescription, 3, 3, 3)]
    [InlineData(9, SkillTool.MaxDescription, 3, 3, 3)]
    [InlineData(8, 2, 3, 3, 3)]
    [InlineData(10, 4, 9, 2, 9)]
    [InlineData(5, SkillTool.MaxDescription)]
    public void Share(int all, int expected, params int[] lengths) => Assert.Equal(expected, SkillTool.Share(lengths, all));

    [Fact]
    public async Task ItGivesTheInstructions()
    {
        var tool = new SkillTool([New("review", body: "Review $ARGUMENTS now."), New("note", body: "Take a note")]);

        var result = await Load(tool, new { name = "review", arguments = " a.cs " });
        Assert.Equal("Review a.cs now.", result.Content.ContentToText());
        Assert.Equal(new SkillDetails("review"), result.Details);
        Assert.Equal("Take a note", (await Load(tool, new { name = " /note" })).Content.ContentToText());
        Assert.Equal(ToolExecutionMode.Parallel, tool.ExecutionMode);
    }

    [Fact]
    public async Task ItRefusesWhatItDoesNotHave()
    {
        var tool = new SkillTool([New("a"), New("b"), New("mine", userOnly: true)]);

        Assert.Equal("there is no skill \"x\"; there are: a, b", (await Assert.ThrowsAsync<ArgumentException>(() => Load(tool, new { name = "x" }))).Message);
        Assert.Contains("there is no skill \"\"", (await Assert.ThrowsAsync<ArgumentException>(() => Load(tool, new { }))).Message);
        Assert.Contains("only the user", (await Assert.ThrowsAsync<ArgumentException>(() => Load(tool, new { name = "mine" }))).Message);
        Assert.Contains("invalid arguments", (await Assert.ThrowsAsync<ArgumentException>(() => Load(tool, new { name = 1 }))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => tool.ExecuteAsync("1", default, null, default));
    }

    [Fact]
    public void InstructionsSayWhereTheFilesAre()
    {
        string Write(string name, string text)
        {
            var path = Path.Combine(_dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        const string Text = "---\ndescription: d\n---\nSee ref/a.md";
        var alone = Skill.Parse(Write("alone/SKILL.md", Text), Text);
        var single = Skill.Parse(Write("single.md", Text), Text);
        var skill = Skill.Parse(Write("full/SKILL.md", Text), Text);
        Write("full/ref/a.md", "a");
        Write("full/run.sh", "b");
        var folder = Path.Combine(_dir, "full");

        Assert.Equal("See ref/a.md", alone.Instructions(""));
        Assert.Equal("See ref/a.md", single.Instructions(""));
        Assert.Null(single.Folder);
        Assert.Equal(folder, skill.Folder);
        var expected = $"See ref/a.md\n\nx\n\nThe files of this skill. A relative path in the skill starts at its folder; open them by these paths:\n{Path.Combine(folder, "ref", "a.md")}\n{Path.Combine(folder, "run.sh")}";
        Assert.Equal(expected, skill.Instructions("x"));
        Assert.Equal(expected, skill.ToSlashCommand().Run("x"));

        for (var i = 0; i < 49; i++)
        {
            Write($"full/z{i:00}", "");
        }
        Assert.EndsWith("z47\n…", skill.Instructions(""));
        Directory.Delete(folder, true);
        Assert.Equal("See ref/a.md", skill.Instructions(""));
    }

    [Fact]
    public void TheListIsToldOnceAndAgainWhenItIsAnotherOrGone()
    {
        var tool = new SkillTool([New("a")]);
        var ask = Reminders.Skills(tool);
        var summary = new CompactionMessage("sum");

        var first = ask(Context(tool, Question));
        Assert.Equal(new ReminderMessage("skills", tool.List), first);
        Assert.Null(ask(Context(tool, first!, Question)));
        Assert.Null(ask(Context(tool, first!, new ReminderMessage("jobs", "x"))));
        Assert.NotNull(ask(Context(tool, first!, summary, Question)));
        Assert.NotNull(ask(Context(tool, first! with { Text = "1 skill: other" }, Question))); // a resumed session
        Assert.Null(Reminders.Skills(new SkillTool([]))(Context(tool, Question)));
        Assert.Null(ask(new AgentContext { Messages = [Question] })); // the tool is not allowed
    }

    [Fact]
    public void SkillsLostInTheSummaryAreNamed()
    {
        var tool = new SkillTool([New("a")]);
        var ask = Reminders.Skills(tool);
        var (list, summary) = (new ReminderMessage("skills", tool.List), new CompactionMessage("sum"));

        var again = ask(Context(tool, list, Loaded("a"), Loaded("a"), Loaded("b", stored: true), Loaded("kept"), Loaded("bad", isError: true), summary, Loaded("kept")));
        Assert.StartsWith(tool.List + "\nYou had loaded a, b. The instructions", again!.Text);
        Assert.Null(ask(Context(tool, Loaded("a"), summary, again)));
        // The next summary: only what was loaded since the first.
        Assert.Contains("loaded c. ", ask(Context(tool, Loaded("a"), summary, again, Loaded("c"), summary))!.Text);
        Assert.Equal(tool.List, ask(Context(tool, Loaded("a"), summary, again, summary))!.Text);
        Assert.Equal(tool.List, ask(Context(tool, Loaded("a") with { Details = JsonSerializer.SerializeToElement(3) }, summary))!.Text);
    }
}
