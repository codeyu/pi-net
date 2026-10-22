using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class TypesTests
{
    private static JsonElement Raw(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    [Fact]
    public void ContentListRoundTrip()
    {
        List<Content> input =
        [
            new TextContent("hello"),
            new ThinkingContent("pondering"),
            new ToolCallContent("call_1", "read", Raw("""{"path":"a.go"}""")),
            new ImageContent("YmFzZTY0", "image/png"),
        ];

        var data = JsonSerializer.Serialize(input, AgentJson.Options);
        var output = JsonSerializer.Deserialize<List<Content>>(data, AgentJson.Options)!;

        Assert.Equal(4, output.Count);
        Assert.IsType<TextContent>(output[0]);
        Assert.IsType<ThinkingContent>(output[1]);
        var tc = Assert.IsType<ToolCallContent>(output[2]);
        Assert.Equal("call_1", tc.Id);
        Assert.Equal("read", tc.Name);
        Assert.Equal("""{"path":"a.go"}""", tc.Arguments.GetRawText());
        Assert.IsType<ImageContent>(output[3]);
    }

    // WireFormat pins the exact JSON shape: the discriminant comes first and is
    // written once. (Not in pigo: Go has no base/override property to duplicate.)
    [Fact]
    public void WireFormat()
    {
        Message msg = new AssistantMessage([new TextContent("ok")]) { Timestamp = 2 };
        Assert.Equal(
            """{"role":"assistant","content":[{"type":"text","text":"ok"}],"timestamp":2}""",
            JsonSerializer.Serialize(msg, AgentJson.Options));
    }

    [Fact]
    public void ContentUnknownTypeRejected()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<List<Content>>("""[{"type":"bogus"}]""", AgentJson.Options));
    }

    [Fact]
    public void ContentMissingTypeRejected()
    {
        // Built-in polymorphism reports a missing discriminant on an abstract type
        // as NotSupportedException (an unknown one is a JsonException).
        Assert.Throws<NotSupportedException>(() =>
            JsonSerializer.Deserialize<List<Content>>("""[{"text":"no type"}]""", AgentJson.Options));
    }

    // OutOfOrderDiscriminant verifies "type" need not be the first property when
    // reading with AgentJson.Options, and documents that default options reject
    // it. (Not in pigo: Go's decodeContent never cared about field order.)
    [Fact]
    public void OutOfOrderDiscriminant()
    {
        const string json = """[{"text":"x","type":"text"}]""";

        var output = JsonSerializer.Deserialize<List<Content>>(json, AgentJson.Options)!;
        Assert.Equal("x", Assert.IsType<TextContent>(output[0]).Text);

        Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize<List<Content>>(json));
    }

    [Fact]
    public void MessageListRoundTrip()
    {
        List<Message> input =
        [
            new UserMessage([new TextContent("hi")]) { Timestamp = 1 },
            new AssistantMessage([new TextContent("ok"), new ToolCallContent("c1", "ls", Raw("{}"))])
            {
                StopReason = StopReasons.ToolUse,
                Timestamp = 2,
            },
            new ToolResultMessage("c1", "ls", [new TextContent("file.go")]) { Timestamp = 3 },
        ];

        var data = JsonSerializer.Serialize(input, AgentJson.Options);
        var output = JsonSerializer.Deserialize<List<Message>>(data, AgentJson.Options)!;

        Assert.Equal(3, output.Count);
        Assert.Equal(Roles.User, output[0].Role);
        var am = Assert.IsType<AssistantMessage>(output[1]);
        var calls = am.ToolCalls();
        Assert.Single(calls);
        Assert.Equal("ls", calls[0].Name);
        Assert.Equal(Roles.ToolResult, output[2].Role);
    }

    [Fact]
    public void MessageUnknownRoleRejected()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<List<Message>>("""[{"role":"system"}]""", AgentJson.Options));
    }

    // AgentEventCoverage asserts all 10 event types report a distinct,
    // non-empty discriminant (PRD FR-24).
    [Fact]
    public void AgentEventCoverage()
    {
        var empty = new AgentToolResult([]);
        AgentEvent[] events =
        [
            new AgentStartEvent(), new AgentEndEvent([]), new TurnStartEvent(),
            new TurnEndEvent(new AssistantMessage([]), []),
            new MessageStartEvent(null), new MessageUpdateEvent(null, null), new MessageEndEvent(null),
            new ToolExecutionStartEvent("", "", null), new ToolExecutionUpdateEvent("", "", empty),
            new ToolExecutionEndEvent("", "", empty, false),
        ];

        var seen = new HashSet<string>();
        foreach (var e in events)
        {
            Assert.False(string.IsNullOrEmpty(e.EventType), $"{e.GetType().Name} has empty EventType");
            Assert.True(seen.Add(e.EventType), $"duplicate event type \"{e.EventType}\"");
        }
        Assert.Equal(10, seen.Count);
    }
}
