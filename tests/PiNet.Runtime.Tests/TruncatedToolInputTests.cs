using PiNet.Provider.Tests;

namespace PiNet.Runtime.Tests;

// Crosses two layers on purpose: a decoder and the tool registry each do their
// half, and only together do they keep a cut-short tool call from running.
public class TruncatedToolInputTests
{
    public static TheoryData<string, string> CutShortStreams => new()
    {
        {
            "anthropic", SseFixtures.Lines(
                """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"write"}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a.txt\",\"content\":\"hal"}}""")
        },
        {
            "openai", SseFixtures.Lines(
                """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"t1","function":{"name":"write","arguments":"{\"path\":\"a.txt\",\"content\":\"hal"}}]}}]}""")
        },
        {
            "gemini-interactions", SseFixtures.Lines(
                """{"event_type":"step.start","index":0,"step":{"type":"function_call","id":"t1","name":"write"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"arguments_delta","arguments":"{\"path\":\"a.txt\",\"content\":\"hal"}}""",
                """{"event_type":"interaction.completed","interaction":{"status":"incomplete"}}""")
        },
    };

    [Theory]
    [MemberData(nameof(CutShortStreams))]
    public void IsRejectedByTheToolSchema(string wire, string body)
    {
        IDecoder decoder = wire switch
        {
            "anthropic" => new AnthropicDecoder(),
            "openai" => new OpenAIDecoder(),
            _ => new GeminiInteractionsDecoder(),
        };
        var registry = new ToolRegistry();
        registry.Register(new SseFixtures.SchemaTool("write", """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""));

        var (_, final) = SseFixtures.FeedSse(decoder, body);

        var call = Assert.IsType<ToolCallContent>(Assert.Single(final!.Content));
        Assert.Contains("hal", call.Arguments.GetString()); // the decoder did see the arguments
        Assert.NotEmpty(registry.Validate("write", call.Arguments));
    }
}
