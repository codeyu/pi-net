// Tests for the todo tool (Go: todo_tool_test.go).

using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public class TodoToolTests
{
    private static async Task<(string Text, object? Details)> Run(string json)
    {
        var result = await new TodoTool().ExecuteAsync("1", JsonDocument.Parse(json).RootElement, null, default);
        return (Assert.IsType<TextContent>(Assert.Single(result.Content)).Text, result.Details);
    }

    [Fact]
    public async Task TheListIsShownWithItsProgress()
    {
        var (text, details) = await Run("""{"todos":[{"content":"a","status":"completed"},{"content":" b\nc ","status":"in_progress"},{"content":"d","status":"pending"}]}""");

        Assert.Equal("[x] a\n[~] b c\n[ ] d\n(1/3 completed)", text);
        Assert.Equal(["completed", "in_progress", "pending"], Assert.IsType<TodoDetails>(details).Todos.Select(t => t.Status));
        Assert.Equal("(no tasks)", (await Run("""{"todos":[]}""")).Text);
    }

    [Fact]
    public void ItDoesNotMakeSubAgentsInTheSameMessageWait() =>
        Assert.Equal(ToolExecutionMode.Parallel, new TodoTool().ExecutionMode);

    [Theory]
    [InlineData("{}", "todos is required")]
    [InlineData("""{"todos":"a"}""", "invalid arguments")]
    [InlineData("""{"todos":[null]}""", "item 1 has empty content")]
    [InlineData("""{"todos":[{"content":"a","status":"pending"},{"content":" ","status":"pending"}]}""", "item 2 has empty content")]
    [InlineData("""{"todos":[{"content":"a","status":"done"}]}""", "item 1 has invalid status \"done\" (want pending|in_progress|completed)")]
    public async Task AWrongListIsRefused(string json, string why) =>
        Assert.StartsWith(why, (await Assert.ThrowsAsync<ArgumentException>(() => Run(json))).Message);
}
