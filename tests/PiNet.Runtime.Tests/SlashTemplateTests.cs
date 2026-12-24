// Tests for the arguments of command templates (Go: args_test.go and template_test.go).

namespace PiNet.Runtime.Tests;

public sealed class SlashTemplateTests
{
    private static string Words(string typed) => string.Join("|", SlashTemplate.Words(typed).Select(w => w.Text));

    [Theory]
    [InlineData("", "")]
    [InlineData("  a \t b\n c ", "a|b|c")]
    [InlineData("Button \"click handler\"", "Button|click handler")]
    [InlineData("'two words' \"a 'b' c\"", "two words|a 'b' c")]
    [InlineData("\"\" x", "|x")]
    [InlineData("C:\\src\\a.cs \"C:\\my files\\\"", "C:\\src\\a.cs|C:\\my files\\")] // pigo: C:srca.cs
    [InlineData("fix the user's bug", "fix|the|user's|bug")] // pigo: one argument
    [InlineData("\"not closed here", "\"not|closed|here")]
    [InlineData("'don't stop' now", "don't stop|now")]
    [InlineData("a=\"b\"c", "a=\"b\"c")]
    public void WhatWasTypedIsSplit(string typed, string expected) => Assert.Equal(expected, Words(typed));

    [Theory]
    [InlineData("A $1 B $2.", "x \"y z\"", "A x B y z.")]
    [InlineData("A $2 B", "x", "A  B")]
    [InlineData("$1 $1", "x", "x x")]
    [InlineData("$2 $1", "a b", "b a")]
    [InlineData("$10", "a b c d e f g h i j", "j")]
    [InlineData("do $ARGUMENTS now", "a  \"b c\"", "do a  \"b c\" now")] // as typed
    [InlineData("do $@ now", "a  b", "do a  b now")]
    [InlineData("${1:-main} ${@:-all} ${ARGUMENTS:-every}", "", "main all every")]
    [InlineData("${1:-main} ${@:-all}", "x y", "x x y")]
    [InlineData("${1:-main}", "\"\"", "main")]
    [InlineData("${1:-}", "", "")]
    [InlineData("${1:-a $2 b}", "", "a $2 b")]
    [InlineData("${1} ${@} ${ARGUMENTS}", "x", "x x x")]
    [InlineData("$1: ${@:2}", "a b  'c d'", "a: b  'c d'")]
    [InlineData("${@:2:2}|${@:3:9}|${@:2:0}|${ARGUMENTS:9}", "a b c d", "b c|c d||")]
    [InlineData("$1", "$2 b", "$2\n\nb")] // an argument is only text
    [InlineData("$99999999999 ${@:99999999999} ${@:1:99999999999}", "a b", "  a b")]
    public void PlaceholdersAreFilled(string template, string typed, string expected) =>
        Assert.Equal(expected, SlashTemplate.Expand(template, typed));

    [Theory]
    [InlineData("$HOME ${HOME} $0 $0.50 $ {1 ${} ${1:2} ${1-x} ${@:0} $")]
    [InlineData("a \\ b \\$HOME")]
    public void OtherDollarsStay(string template) => Assert.Equal(template, SlashTemplate.Expand(template, ""));

    [Fact]
    public void ABackslashKeepsAPlaceholder() =>
        Assert.Equal("$1 ${1:-x} $ARGUMENTS a", SlashTemplate.Expand("\\$1 \\${1:-x} \\$ARGUMENTS $1", "a"));

    [Theory]
    [InlineData("Look.", "a  \"b c\"", "Look.\n\na  \"b c\"")]
    [InlineData("Look at $1.", "a.cs and be  strict", "Look at a.cs.\n\nand be  strict")] // pigo: lost
    [InlineData("Look at $1.", "a.cs", "Look at a.cs.")]
    [InlineData("Look at ${2:-x}.", "a.cs", "Look at x.")]
    [InlineData("Look at ${@:2}.", "a b", "Look at b.")]
    [InlineData("Cost \\$1.", "a", "Cost $1.\n\na")]
    public void NothingTypedIsLost(string template, string typed, string expected) =>
        Assert.Equal(expected, SlashTemplate.Expand(template, typed));

    [Fact]
    public void ASkillKnowsOnlyAllArguments()
    {
        var skill = Skill.Parse("x.md", "---\ndescription: d\nargument-hint: \"<file>\"\n---\nRun awk '{print $1}' $ARGUMENTS ${1:-x}").ToSlashCommand();

        Assert.Equal("Run awk '{print $1}' a b ${1:-x}", skill.Run("a b"));
        Assert.Equal((SlashCommandSource.Skill, "/x <file> (skill)"), (skill.Source, skill.Label));
    }

    [Theory]
    [InlineData("[file]", "[file]")] // pigo: these two are errors
    [InlineData("[pr] [the user's title]  ", "[pr] [the user's title]")]
    [InlineData("<file> [focus]", "<file> [focus]")]
    [InlineData("\"[file]\"", "[file]")]
    [InlineData("", "")]
    public void TheHintNeedsNoQuotes(string written, string expected)
    {
        foreach (var end in new[] { "\n", "\r\n" })
        {
            var command = SlashCommand.ParseUser("x", $"---\nargument-hint: {written}\ndescription: d\n---\nbody".Replace("\n", end));

            Assert.Equal((expected, "d", "body"), (command.ArgumentHint, command.Description, command.Run("")));
            Assert.Equal(expected.Length == 0 ? "/x" : "/x " + expected, command.Label);
        }
    }

    [Fact]
    public void TheFirstLineStandsInForTheDescription()
    {
        Assert.Equal("Review it.", SlashCommand.ParseUser("x", "\n\n  Review it.  \nMore").Description);
        Assert.Equal("Review it.", SlashCommand.ParseUser("x", "---\ndescription: \" \"\n---\nReview it.").Description);
        Assert.Equal("", SlashCommand.ParseUser("x", "").Description);
    }

    [Fact]
    public void ArgumentsMayBeginOnTheNextLine()
    {
        var registry = new SlashRegistry();
        registry.AddUser(SlashCommand.ParseUser("x", "Do $1"));

        Assert.Equal("Do a\n\nb\nc", registry.Resolve("/x\na b\nc").Prompt);
        Assert.Equal("Do a", registry.Resolve("/x\r\na").Prompt);
    }

    [Fact]
    public void ARefusedCommandDoesNotRun()
    {
        var registry = new SlashRegistry();
        string? why = "no";
        var runs = 0;
        registry.AddUser(new SlashCommand("x", "", SlashCommandSource.Project, _ => $"run {++runs}") { Refusal = () => why });

        Assert.Equal(new SlashResolution("", Error: "no"), registry.Resolve("/x"));
        Assert.Equal(0, runs);
        why = null;
        Assert.Equal("run 1", registry.Resolve("/x").Prompt);
        registry.AddUser(new SlashCommand("y", "", SlashCommandSource.Builtin, _ => ""));
        Assert.Equal(["/x (project)", "/y"], registry.List().Where(c => c.Name is "x" or "y").Select(c => c.Label));
        Assert.Equal(SlashCommandSource.User, registry.List().Single(c => c.Name == "y").Source);
    }
}
