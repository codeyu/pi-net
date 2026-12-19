using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class ThinkingTests
{
    // Three-state map semantics: supported with a wire value, supported but
    // disabled (null value), and unsupported (absent key / null map).
    [Fact]
    public void ResolveThinkingThreeState()
    {
        var m = new ThinkingLevelMap
        {
            [ThinkingLevel.High] = "high-effort",
            [ThinkingLevel.Low] = null, // supported but disabled
        };

        Assert.True(Thinking.TryResolve(m, ThinkingLevel.High, out var high));
        Assert.Equal("high-effort", high);

        Assert.True(Thinking.TryResolve(m, ThinkingLevel.Low, out var low));
        Assert.Equal("", low);

        Assert.False(Thinking.TryResolve(m, ThinkingLevel.XHigh, out _), "xhigh (absent key) must be unsupported");
        Assert.False(Thinking.TryResolve(null, ThinkingLevel.High, out _), "null map must be unsupported");
    }

    // XHigh clamps down to the highest supported level.
    [Fact]
    public void ClampReasoning()
    {
        var m = new ThinkingLevelMap
        {
            [ThinkingLevel.Low] = "l",
            [ThinkingLevel.Medium] = "m",
            [ThinkingLevel.High] = "h",
        };

        // xhigh unsupported → clamps to high.
        Assert.True(Thinking.TryClamp(m, ThinkingLevel.XHigh, out var x));
        Assert.Equal(ThinkingLevel.High, x);

        // medium supported → itself.
        Assert.True(Thinking.TryClamp(m, ThinkingLevel.Medium, out var med));
        Assert.Equal(ThinkingLevel.Medium, med);

        // null map → not found.
        Assert.False(Thinking.TryClamp(null, ThinkingLevel.High, out _));

        // map without any level ≤ requested → not found.
        var only = new ThinkingLevelMap { [ThinkingLevel.XHigh] = "x" };
        Assert.False(Thinking.TryClamp(only, ThinkingLevel.Low, out _));
    }

    // Off, budget fallback via clamping, unsupported model, and the minimal tier.
    [Fact]
    public void TranslateAnthropicThinking()
    {
        var m = new ThinkingLevelMap
        {
            [ThinkingLevel.Low] = "l",
            [ThinkingLevel.Medium] = "m",
            [ThinkingLevel.High] = "h",
        };

        Assert.False(Thinking.TranslateAnthropic(m, ThinkingLevel.Off).Enabled);

        // xhigh clamps to high → high budget.
        Assert.Equal(
            new AnthropicThinking(true, Thinking.DefaultBudgets[ThinkingLevel.High]),
            Thinking.TranslateAnthropic(m, ThinkingLevel.XHigh));

        // medium → medium budget.
        Assert.Equal(
            new AnthropicThinking(true, Thinking.DefaultBudgets[ThinkingLevel.Medium]),
            Thinking.TranslateAnthropic(m, ThinkingLevel.Medium));

        // null map (no thinking support) → disabled.
        Assert.False(Thinking.TranslateAnthropic(null, ThinkingLevel.High).Enabled);

        // minimal tier → disabled (no budget).
        var mm = new ThinkingLevelMap { [ThinkingLevel.Minimal] = "min" };
        Assert.False(Thinking.TranslateAnthropic(mm, ThinkingLevel.Minimal).Enabled);
    }

    // Explicit wire value, clamp fallback, off, and unsupported model.
    [Fact]
    public void TranslateGoogleThinking()
    {
        var m = new ThinkingLevelMap
        {
            [ThinkingLevel.High] = "HIGH",
            [ThinkingLevel.Medium] = "MEDIUM",
        };

        Assert.Null(Thinking.TranslateGoogle(m, ThinkingLevel.Off).ThinkingLevel);
        Assert.Equal("HIGH", Thinking.TranslateGoogle(m, ThinkingLevel.High).ThinkingLevel);
        // xhigh clamps to high → HIGH wire.
        Assert.Equal("HIGH", Thinking.TranslateGoogle(m, ThinkingLevel.XHigh).ThinkingLevel);
        // unsupported model → none.
        Assert.Null(Thinking.TranslateGoogle(null, ThinkingLevel.High).ThinkingLevel);
    }

    // Not in pigo: a clamped level whose map value is null falls back to the
    // level's own name; and the wire JSON omits empty fields like Go's omitempty.
    [Fact]
    public void GoogleFallsBackToLevelNameAndWireJson()
    {
        var m = new ThinkingLevelMap { [ThinkingLevel.Medium] = null };
        Assert.Equal("medium", Thinking.TranslateGoogle(m, ThinkingLevel.High).ThinkingLevel);

        Assert.Equal("""{"thinkingEnabled":false}""", JsonSerializer.Serialize(new AnthropicThinking(false)));
        Assert.Equal("""{"thinkingEnabled":true,"budgetTokens":8192}""", JsonSerializer.Serialize(new AnthropicThinking(true, 8192)));
        Assert.Equal("{}", JsonSerializer.Serialize(new GoogleThinking()));
    }

    // Not in pigo: Go's ThinkingLevel strings. C# enum names are PascalCase, so
    // the canonical strings come from an explicit switch, not ToString().
    [Theory]
    [InlineData(ThinkingLevel.Off, "off")]
    [InlineData(ThinkingLevel.Minimal, "minimal")]
    [InlineData(ThinkingLevel.Low, "low")]
    [InlineData(ThinkingLevel.Medium, "medium")]
    [InlineData(ThinkingLevel.High, "high")]
    [InlineData(ThinkingLevel.XHigh, "xhigh")]
    public void LevelWireNames(ThinkingLevel level, string expected) => Assert.Equal(expected, level.ToWire());
}
