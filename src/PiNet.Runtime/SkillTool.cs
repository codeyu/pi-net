// The skill tool: the model loads the instructions of a skill by itself (US-003, #303;
// Go: FormatSkillsForPrompt in internal/runtime/skills.go).
//
// pigo puts the names and file paths into the system prompt and has the model open the
// file with read. A resumed session keeps its old system prompt, so there the list can
// be out of date; and it needs read to reach outside the workspace, for which pigo also
// lets write and edit change the skills. Here the list is a reminder (Reminders.Skills),
// and a tool gives the text.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Runtime;

/// <summary>SkillDetails is the structured Details of a skill call.</summary>
public sealed record SkillDetails([property: JsonPropertyName("name")] string Name);

/// <summary>SkillTool gives the model the instructions of a skill when it asks for them.</summary>
public sealed class SkillTool : IAgentTool
{
    internal const string ToolName = "skill";

    /// <summary>How many characters of one description are listed, as the Agent Skills format has it.</summary>
    internal const int MaxDescription = 1024;

    /// <summary>
    /// How many characters all descriptions may have together. Every request carries
    /// them, and some people have over a hundred skills. (pigo has no limit.)
    /// </summary>
    internal const int MaxList = 16_000;

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "name":      {"type": "string", "description": "The name of the skill."},
            "arguments": {"type": "string", "description": "What the skill is to work on, if it needs that: a file, a topic."}
          },
          "required": ["name"],
          "additionalProperties": false
        }
        """);

    private readonly Dictionary<string, Skill> _skills = new(StringComparer.Ordinal);

    /// <summary>Of two skills with one name the later one counts, as for the slash commands.</summary>
    public SkillTool(IEnumerable<Skill> skills)
    {
        foreach (var skill in skills)
        {
            _skills[skill.Name] = skill;
        }
        Offered = [.. _skills.Values.Where(s => !s.Frontmatter.DisableModelInvocation).OrderBy(s => s.Name, StringComparer.Ordinal)];
        List = Render(Offered);
    }

    /// <summary>The skills the model may load. The others are for the user alone, as "/name".</summary>
    public IReadOnlyList<Skill> Offered { get; }

    /// <summary>List is what the model is told about them: one line each.</summary>
    public string List { get; }

    /// <inheritdoc/>
    public string Name => ToolName;

    /// <inheritdoc/>
    public string Description =>
        "Load a skill: instructions, installed by the user, for one kind of task. A system-reminder lists the skills there are. " +
        "When a task fits the description of one, load it before you begin, and follow it. Do not load a skill that you can still see.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <inheritdoc/>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    private sealed record SkillArgs(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);

    /// <summary>ExecuteAsync returns the instructions. It changes nothing.</summary>
    /// <exception cref="ArgumentException">There is no such skill, or only the user may start it.</exception>
    public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        SkillArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<SkillArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        var name = (a?.Name ?? "").Trim().TrimStart('/'); // the user writes "/name"
        if (!_skills.TryGetValue(name, out var skill))
        {
            throw new ArgumentException($"there is no skill \"{name}\"; there are: {string.Join(", ", Offered.Select(s => s.Name))}");
        }
        if (skill.Frontmatter.DisableModelInvocation)
        {
            throw new ArgumentException($"only the user can start the skill \"{name}\", by typing /{name}");
        }
        return Task.FromResult(new AgentToolResult([new TextContent(skill.Instructions((a!.Arguments ?? "").Trim()))]) { Details = new SkillDetails(name) });
    }

    private static string Render(IReadOnlyList<Skill> skills)
    {
        var lines = skills.Select(s => OneLine(s.Description)).ToList();
        var most = Share(lines.Select(l => Math.Min(l.Length, MaxDescription)), MaxList);
        var text = new StringBuilder($"{skills.Count} {(skills.Count == 1 ? "skill" : "skills")} can be loaded with the skill tool:");
        for (var i = 0; i < skills.Count; i++)
        {
            text.Append($"\n- {OneLine(skills[i].Name)}: {Cut(lines[i], most)}");
        }
        return text.ToString();
    }

    // "<" could end the reminder that the list is in.
    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("<", "&lt;");

    // Share is the longest that each part may be so that all fit: short ones leave
    // their rest to the long ones.
    internal static int Share(IEnumerable<int> lengths, int all)
    {
        var sorted = lengths.Order().ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            var share = all / (sorted.Count - i);
            if (sorted[i] > share)
            {
                return share;
            }
            all -= sorted[i];
        }
        return MaxDescription;
    }

    private static string Cut(string text, int most) =>
        text.Length <= most ? text : text[..(most > 0 && char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + "…";
}
