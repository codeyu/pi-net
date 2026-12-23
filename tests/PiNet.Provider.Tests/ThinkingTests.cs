using System.Text.Json;
using PiNet.Provider;

namespace PiNet.Provider.Tests;

public class ThinkingTests
{
    [Fact]
    public void LevelsHaveNames()
    {
        Assert.Equal(["off", "minimal", "low", "medium", "high", "xhigh", "max"], Thinking.Names);
        Assert.All(Enum.GetValues<ThinkingLevel>(), level => Assert.Equal(level, Thinking.Parse(level.ToWire())));
        Assert.Null(Thinking.Parse("adaptive"));
        Assert.Null(Thinking.Parse("3")); // Enum.Parse takes numbers
        Assert.Null(Thinking.Parse(""));
    }

    [Theory]
    [InlineData("low,medium,high", "medium", "medium")]
    [InlineData("low,medium,high", "max", "high")]       // the next lower one
    [InlineData("low,high,max", "medium", "low")]
    [InlineData("low,medium,high", "minimal", "low")]    // nothing lower: its lowest
    [InlineData("off,high,max", "low", "high")]          // never off without being asked
    [InlineData("off,high,max", "off", "off")]
    [InlineData("low,high", "off", "low")]               // cannot be turned off
    [InlineData("off", "high", null)]
    [InlineData("", "high", null)]                       // no levels at all
    public void AModelGetsTheClosestLevelItHas(string has, string wanted, string? expected)
    {
        var levels = has.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(n => Thinking.Parse(n)!.Value).ToHashSet();
        Assert.Equal(expected, Thinking.Fit(levels, Thinking.Parse(wanted)!.Value)?.ToWire());
    }

    [Fact]
    public void WhatIsNotKnownIsLeftToTheServer() => Assert.Equal(ThinkingLevel.XHigh, Thinking.Fit(null, ThinkingLevel.XHigh));

    // The field of the request body that carries the level, as JSON.
    [Theory]
    [InlineData("groq", Protocols.OpenAI, "high", "reasoning_effort", "\"high\"")]
    [InlineData("google", Protocols.OpenAI, "off", "reasoning_effort", "\"none\"")]
    [InlineData("deepseek", Protocols.OpenAI, "max", "reasoning_effort", "\"max\"")]
    [InlineData("deepseek", Protocols.OpenAI, "off", "thinking", """{"type":"disabled"}""")]
    [InlineData("openrouter", Protocols.OpenAI, "xhigh", "reasoning", """{"effort":"xhigh"}""")]
    [InlineData("openrouter", Protocols.OpenAI, "off", "reasoning", """{"effort":"none"}""")]
    [InlineData("openai", Protocols.OpenAIResponses, "max", "reasoning", """{"effort":"max"}""")]
    [InlineData("openai", Protocols.OpenAIResponses, "off", "reasoning", """{"effort":"none"}""")]
    [InlineData("anthropic", Protocols.Anthropic, "medium", "output_config", """{"effort":"medium"}""")]
    [InlineData("anthropic", Protocols.Anthropic, "minimal", "output_config", """{"effort":"low"}""")]
    [InlineData("anthropic", Protocols.Anthropic, "off", "thinking", """{"type":"disabled"}""")]
    [InlineData("google", Protocols.GeminiInteractions, "high", "generation_config", """{"thinking_summaries":"auto","thinking_level":"high"}""")]
    [InlineData("google", Protocols.GeminiInteractions, "off", "generation_config", """{"thinking_summaries":"auto","thinking_level":"minimal"}""")]
    [InlineData("google", Protocols.GeminiInteractions, "max", "generation_config", """{"thinking_summaries":"auto","thinking_level":"xhigh"}""")]
    public void EachProtocolHasItsFieldForTheLevel(string provider, string protocol, string level, string field, string expected)
    {
        var body = Encode(provider, protocol, Thinking.Parse(level));
        Assert.Equal([field], Fields(body));
        Assert.Equal(expected, body.GetProperty(field).GetRawText());
    }

    [Theory]
    [InlineData("groq", Protocols.OpenAI)]
    [InlineData("openrouter", Protocols.OpenAI)]
    [InlineData("openai", Protocols.OpenAIResponses)]
    [InlineData("anthropic", Protocols.Anthropic)]
    public void WithoutALevelNothingIsAskedFor(string provider, string protocol) => Assert.Empty(Fields(Encode(provider, protocol, null)));

    [Theory]
    [InlineData(null, 32000)]
    [InlineData("high", 32000)]
    [InlineData("xhigh", 64000)]
    [InlineData("max", 64000)]
    public void ClaudeHasRoomToThink(string? level, int expected) =>
        Assert.Equal(expected, Encode("anthropic", Protocols.Anthropic, Thinking.Parse(level)).GetProperty("max_tokens").GetInt32());

    private static List<string> Fields(JsonElement body) =>
        [.. body.EnumerateObject().Select(p => p.Name).Where(n => n is "reasoning" or "reasoning_effort" or "thinking" or "output_config" or "generation_config")];

    private static JsonElement Encode(string provider, string protocol, ThinkingLevel? level)
    {
        var request = new CompletionRequest("m", new LlmContext("", [new UserMessage([new TextContent("hi")])], []), new StreamConfig { ThinkingLevel = level });
        return JsonDocument.Parse(protocol switch
        {
            Protocols.OpenAI => OpenAICompatDriver.EncodeRequest(request, provider),
            Protocols.OpenAIResponses => ResponsesDriver.EncodeRequest(request, provider),
            Protocols.GeminiInteractions => GeminiInteractionsDriver.EncodeRequest(request, provider),
            _ => AnthropicCompatDriver.EncodeRequest(request, provider),
        }).RootElement;
    }
}
