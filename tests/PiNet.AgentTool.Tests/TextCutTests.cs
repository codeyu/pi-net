// Tests for how much of a result the model gets (Go: TestTruncateBashOutput and
// TestExecuteToolCall_ResultBudget).

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool.Tests;

public class TextCutTests
{
    private static readonly bool HasBash = BashTool.ResolveShell() is { } s && (s == "bash" || File.Exists(s));

    private static (string Head, int Dropped, string Tail) Parts(string cut)
    {
        var m = Regex.Match(cut, @"^(.*)\n\[(\d+) characters left out here; [^\]]*\]\n(.*)$", RegexOptions.Singleline);
        Assert.True(m.Success, cut);
        return (m.Groups[1].Value, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Value);
    }

    [Fact]
    public void AShortTextStaysAsItIs() => Assert.Equal("abcd", TextCut.Middle("abcd", 4));

    [Fact]
    public void WholeLinesStayAndTheRestIsCounted()
    {
        var text = string.Concat(Enumerable.Range(1000, 100).Select(i => $"a {i} z\n")); // 9 characters each

        var (head, dropped, tail) = Parts(TextCut.Middle(text, 95));

        Assert.Equal("a 1000 z\na 1001 z\na 1002 z\na 1003 z\na 1004 z", head);
        Assert.Equal("a 1095 z\na 1096 z\na 1097 z\na 1098 z\na 1099 z\n", tail);
        Assert.Equal(810, dropped);
    }

    [Fact]
    public void AKeyIsNotCutInHalf()
    {
        var key = "sk-fake_" + new string('k', 60);
        var around = new string('中', 200);
        var text = around + key + around + around + key + around;

        foreach (var max in new[] { 402, 420, 470, 520, 534 }) // each half ends inside a key
        {
            var cut = TextCut.Middle(text, max);
            Assert.DoesNotContain("kk", cut.Replace(key, ""));
        }
    }

    [Fact]
    public void AVeryLongWordIsCutAnyway()
    {
        var (head, dropped, tail) = Parts(TextCut.Middle(new string('x', 10_000), 4000));

        Assert.Equal((1700, 1700, 6600), (head.Length, tail.Length, dropped));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void NoHalfOfAnEmojiIsLeft(int max)
    {
        var (head, dropped, tail) = Parts(TextCut.Middle(string.Concat(Enumerable.Repeat("😀", 20)), max));

        Assert.Equal("", (head + tail).Replace("😀", ""));
        Assert.Equal(40, head.Length + tail.Length + dropped);
    }

    [Theory]
    [InlineData("")]
    [InlineData("; exit 3")]
    public async Task LongOutputOfACommandKeepsItsTwoEnds(string end)
    {
        if (!HasBash) return;
        var longest = 0;
        var tool = new BashTool();
        var args = JsonSerializer.SerializeToElement(new { command = "echo first; seq 100000 199999; echo last" + end });

        string text;
        try
        {
            text = ((TextContent)(await tool.ExecuteAsync("1", args, r => longest = Math.Max(longest, ((TextContent)r.Content[0]).Text.Length), default)).Content[0]).Text;
            Assert.Equal("", end);
        }
        catch (BashCommandException e)
        {
            Assert.Equal(3, e.ExitCode);
            text = e.Output;
        }

        var (head, dropped, tail) = Parts(text);
        Assert.StartsWith("first\n100000\n", head);
        Assert.EndsWith("\n199999\nlast\n", tail);
        Assert.Equal(700_000 + 11, head.Length + 1 + dropped + tail.Length);
        Assert.InRange(text.Length, BashTool.MaxOutput - 100, BashTool.MaxOutput + 100);
        Assert.InRange(longest, 1, BashTool.MaxOutput + 100); // also while it runs
    }

    [Theory]
    [InlineData(20_004)]
    [InlineData(BashTool.MaxOutput)]
    public async Task OutputThatFitsIsWhole(int length)
    {
        if (!HasBash) return;
        // Exactly as much as needed, 6 characters a line. Not with "| head": where SIGPIPE is
        // ignored, as in GitHub Actions, seq then complains about the broken pipe.
        var args = JsonSerializer.SerializeToElement(new { command = $"seq 10001 {10_000 + length / 6}" });

        var result = await new BashTool().ExecuteAsync("1", args, null, default);

        Assert.Equal(string.Concat(Enumerable.Range(10001, length / 6).Select(i => $"{i}\n")), ((TextContent)result.Content[0]).Text);
    }

    private sealed class Tool(IReadOnlyList<Content> content, bool fails = false) : IAgentTool
    {
        public string Name => "big";
        public string Description => "";
        public JsonElement Schema => default;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            fails ? throw new InvalidOperationException(((TextContent)content[0]).Text) : Task.FromResult(new AgentToolResult(content));
    }

    private static async Task<(ToolResultMessage Message, AgentToolResult Shown)> Run(IAgentTool tool, int? max = null, AfterToolCallFunc? after = null)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var config = new ToolExecutorConfig { Registry = registry, AfterToolCall = after };
        if (max is { } most)
        {
            config.MaxResult = most;
        }
        AgentToolResult? shown = null;
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(config, new AgentToolCall("1", "big", default), (ev, _) =>
        {
            shown = (ev as ToolExecutionEndEvent)?.Result ?? shown;
            return ValueTask.CompletedTask;
        }, default);
        return (message, shown!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryToolHasALimit(bool fails)
    {
        var (message, shown) = await Run(new Tool([new TextContent(string.Concat(Enumerable.Repeat("0123456 89\n", 20_000)))], fails));

        Assert.Equal(fails, message.IsError);
        Assert.InRange(((TextContent)Assert.Single(message.Content)).Text.Length, 99_900, 100_100);
        Assert.Same(message.Content, shown.Content);
    }

    [Fact]
    public async Task ThePartsCountTogetherAndImagesStay()
    {
        var image = new ImageContent("AAAA", "image/png");
        Content[] content = [new TextContent("one two "), image, new TextContent("six seven")];

        Assert.Same(content, (await Run(new Tool(content), 17)).Message.Content);
        var cut = (await Run(new Tool(content), 16)).Message.Content;

        Assert.Equal(2, cut.Count);
        Assert.StartsWith("one two \n[", ((TextContent)cut[0]).Text);
        Assert.Same(image, cut[1]);
    }

    [Fact]
    public async Task SecretsAreHiddenBeforeTheCut()
    {
        var text = new string('中', 30) + "SECRET" + new string('中', 30);

        var (message, _) = await Run(new Tool([new TextContent(text)]), 40, (_, result, _, _) =>
            ValueTask.FromResult<AfterToolCallResult?>(new() { Content = [new TextContent(((TextContent)result.Content[0]).Text.Replace("SECRET", ""))] }));

        Assert.Equal(20, Parts(((TextContent)message.Content[0]).Text).Dropped);
    }
}
