// This file implements the three-stage thinking normalization (US-007 support,
// decision #10): a unified ThinkingLevel → per-model ThinkingLevelMap → per-
// provider wire format. ThinkingLevel and ThinkingLevelMap live in Hooks.cs;
// this file adds the resolution + per-provider translation + budget fallback.

using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace PiNet.Provider;

/// <summary>AnthropicThinking is the Anthropic wire shape: a token budget, or disabled.</summary>
public sealed record AnthropicThinking(
    [property: JsonPropertyName("thinkingEnabled")] bool Enabled,
    [property: JsonPropertyName("budgetTokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int BudgetTokens = 0);

/// <summary>GoogleThinking is the Google wire shape: thinkingConfig.thinkingLevel (null = none).</summary>
public sealed record GoogleThinking(
    [property: JsonPropertyName("thinkingLevel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ThinkingLevel = null);

/// <summary>Thinking resolves unified thinking levels to per-model and per-provider values.</summary>
public static class Thinking
{
    // DefaultBudgets is the fallback token budget per level for providers that
    // express thinking as a token budget (e.g. Anthropic budgetTokens) when a
    // model does not carry an explicit wire value. Off/Minimal have no budget.
    internal static readonly FrozenDictionary<ThinkingLevel, int> DefaultBudgets =
        new Dictionary<ThinkingLevel, int>
        {
            [ThinkingLevel.Low] = 4096,
            [ThinkingLevel.Medium] = 8192,
            [ThinkingLevel.High] = 16384,
            [ThinkingLevel.XHigh] = 32768,
        }.ToFrozenDictionary();

    /// <summary>
    /// ToWire returns the unified level's canonical string ("off" … "xhigh"),
    /// matching pi's level names.
    /// </summary>
    public static string ToWire(this ThinkingLevel level) => level switch
    {
        ThinkingLevel.Off => "off",
        ThinkingLevel.Minimal => "minimal",
        ThinkingLevel.Low => "low",
        ThinkingLevel.Medium => "medium",
        ThinkingLevel.High => "high",
        ThinkingLevel.XHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
    };

    /// <summary>
    /// TryResolve maps a unified level through a model's ThinkingLevelMap,
    /// preserving the map's three-state semantics:
    /// <list type="bullet">
    /// <item>true, wire = value — level supported (wire may be "" if the map stores "").</item>
    /// <item>true, wire = "" — the map stores null: supported but disabled at this level.</item>
    /// <item>false — level not supported (absent key), or the map is null (no thinking at all).</item>
    /// </list>
    /// </summary>
    public static bool TryResolve(ThinkingLevelMap? map, ThinkingLevel level, out string wire)
    {
        wire = "";
        if (map is null || !map.TryGetValue(level, out var value))
        {
            return false;
        }
        wire = value ?? "";
        return true;
    }

    /// <summary>
    /// TryClamp lowers a level to the highest one the model supports that is not
    /// above the requested level. XHigh→High is the common case (decision #10).
    /// Returns false when the map is null or has no level ≤ the requested one.
    /// </summary>
    internal static bool TryClamp(ThinkingLevelMap? map, ThinkingLevel level, out ThinkingLevel clamped)
    {
        clamped = level;
        if (map is null)
        {
            return false;
        }
        if (map.ContainsKey(level))
        {
            return true;
        }
        // The enum is declared lowest → highest effort, so levels compare directly
        // (Go needs a separate thinkingOrder rank table for its string levels).
        var candidates = map.Keys.Where(l => l <= level).ToList();
        if (candidates.Count == 0)
        {
            return false;
        }
        clamped = candidates.Max();
        return true;
    }

    /// <summary>
    /// TranslateAnthropic maps a unified level to Anthropic's wire form. The level
    /// is first clamped to one the model supports; the budget comes from
    /// DefaultBudgets. Off, Minimal and unsupported models are disabled.
    /// </summary>
    public static AnthropicThinking TranslateAnthropic(ThinkingLevelMap? map, ThinkingLevel level)
    {
        if (level == ThinkingLevel.Off || !TryClamp(map, level, out var resolved))
        {
            return new AnthropicThinking(Enabled: false);
        }
        return DefaultBudgets.TryGetValue(resolved, out var budget)
            ? new AnthropicThinking(Enabled: true, BudgetTokens: budget)
            : new AnthropicThinking(Enabled: false); // Off/Minimal: no budget
    }

    /// <summary>
    /// TranslateGoogle maps a unified level to Google's thinkingConfig. It prefers
    /// the model's explicit wire value; when absent it clamps to a supported level
    /// and uses that level's wire value, or the level name itself.
    /// </summary>
    public static GoogleThinking TranslateGoogle(ThinkingLevelMap? map, ThinkingLevel level)
    {
        if (level == ThinkingLevel.Off)
        {
            return new GoogleThinking();
        }
        if (TryResolve(map, level, out var wire))
        {
            return new GoogleThinking(wire.Length == 0 ? null : wire);
        }
        if (!TryClamp(map, level, out var resolved))
        {
            return new GoogleThinking();
        }
        if (TryResolve(map, resolved, out var clampedWire) && clampedWire.Length > 0)
        {
            return new GoogleThinking(clampedWire);
        }
        return new GoogleThinking(resolved.ToWire());
    }
}
