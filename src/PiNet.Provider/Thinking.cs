// This file has what the drivers share about thinking levels: their names, and
// which one a model gets that does not have the level asked for.
//
// Until article 63 it also translated levels to token budgets, as pigo does.
// Current models of all makers take the level by name, and Claude refuses budgets.

namespace PiNet.Provider;

/// <summary>Thinking names and fits <see cref="ThinkingLevel"/>s.</summary>
public static class Thinking
{
    /// <summary>The names, lowest level first.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Enum.GetValues<ThinkingLevel>().Select(ToWire)];

    /// <summary>ToWire is a level's name for people: "off", "minimal" … "max".</summary>
    public static string ToWire(this ThinkingLevel level) => level.ToString().ToLowerInvariant();

    /// <summary>Parse reads a name; null when there is no such level.</summary>
    public static ThinkingLevel? Parse(string? name) =>
        Enum.GetValues<ThinkingLevel>().Where(level => level.ToWire() == name).Select(level => (ThinkingLevel?)level).FirstOrDefault();

    /// <summary>Effort is the level as the APIs call it: "none" is off.</summary>
    internal static string Effort(this ThinkingLevel level) => level == ThinkingLevel.Off ? "none" : level.ToWire();

    internal static ThinkingLevel? FromWire(string? effort) => effort == "none" ? ThinkingLevel.Off : Parse(effort);

    /// <summary>
    /// Fit returns the level to ask a model for when the user wants level: that one if
    /// the model has it, else the next lower one, else its lowest. Thinking is
    /// turned off only when that was asked for. Null when the model has no levels;
    /// supported is null when nobody knows, then the server decides.
    /// </summary>
    public static ThinkingLevel? Fit(IReadOnlySet<ThinkingLevel>? supported, ThinkingLevel level)
    {
        if (supported is null || supported.Contains(level))
        {
            return level;
        }
        var levels = supported.Where(l => l != ThinkingLevel.Off).Order().ToList();
        return levels.Count == 0 ? null : levels.LastOrDefault(l => l < level, levels[0]);
    }
}
