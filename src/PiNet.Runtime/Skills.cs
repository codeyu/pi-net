// This file implements declarative skills (US-028; Go: internal/agent/skills.go).
// A skill is a markdown file with a YAML frontmatter block (the SKILL.md
// convention). The metadata names it and says when to use it; the body is the
// system prompt of a sub-agent. Running a skill is therefore running a
// SubAgentTool: there is no second execution path.

using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace PiNet.Runtime;

/// <summary>SkillFrontmatter is the YAML block at the head of a skill file.</summary>
public sealed class SkillFrontmatter
{
    /// <summary>The skill's identifier and tool name. Defaults to the file's (or, for SKILL.md, the folder's) name.</summary>
    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    /// <summary>Tells the model what the skill does and when to use it. Required.</summary>
    [YamlMember(Alias = "description")]
    public string? Description { get; set; }

    /// <summary>The tools the skill may use, by name. Null means all of them; an empty list means none.</summary>
    [YamlMember(Alias = "allowed-tools")]
    public List<string>? AllowedTools { get; set; }

    /// <summary>The model the skill asks for; null inherits. The caller applies it in its run configuration.</summary>
    [YamlMember(Alias = "model")]
    public string? Model { get; set; }
}

/// <summary>Skill is a parsed skill file. Name and Description are never empty.</summary>
public sealed record Skill(string Name, string Description, SkillFrontmatter Frontmatter, string Body, string Path)
{
    private const string NestedFileName = "SKILL.md";

    /// <summary>
    /// Parse reads a skill from its file content. The frontmatter and its
    /// description are required, because they are how the model finds the skill.
    /// </summary>
    /// <exception cref="FormatException">The content is not a valid skill.</exception>
    public static Skill Parse(string path, string content)
    {
        SkillFrontmatter meta;
        string body;
        try
        {
            (meta, body) = Frontmatter<SkillFrontmatter>.Parse(content);
        }
        catch (FormatException e)
        {
            throw new FormatException($"skill {path}: {e.Message}", e);
        }
        if (string.IsNullOrWhiteSpace(meta.Description))
        {
            throw new FormatException($"skill {path}: frontmatter missing required 'description'");
        }
        return new Skill(meta.Name is { Length: > 0 } name ? name : DefaultName(path), meta.Description, meta, body.Trim(), path);
    }

    /// <summary>
    /// LoadDirectory loads every "*.md" file in directory and every nested
    /// "&lt;name&gt;/SKILL.md", sorted by name. Skills are optional, so a missing
    /// directory gives none; a malformed file is an error, so a mistake shows up
    /// here instead of as a skill that silently does not exist.
    /// </summary>
    /// <exception cref="FormatException">A file is not a valid skill.</exception>
    /// <exception cref="IOException">The directory or a file cannot be read.</exception>
    public static IReadOnlyList<Skill> LoadDirectory(string directory) =>
        MarkdownFiles.Read("skills", directory, NestedFileName)
            .Select(file => Parse(file.Path, file.Content))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// ToSubAgentSpec makes the skill a sub-agent: the body is its system prompt
    /// and its tools are the given ones, filtered by allowed-tools. newRunConfig
    /// receives the filtered tools so it can build a matching registry.
    /// </summary>
    public SubAgentSpec ToSubAgentSpec(IReadOnlyList<IAgentTool> tools, Func<IReadOnlyList<IAgentTool>, RunConfig> newRunConfig)
    {
        IReadOnlyList<IAgentTool> resolved = Frontmatter.AllowedTools is { } allowed
            ? [.. tools.Where(t => allowed.Contains(t.Name))]
            : tools;
        return new SubAgentSpec
        {
            Name = Name,
            Description = Description,
            SystemPrompt = Body,
            Tools = resolved,
            NewRunConfig = () => newRunConfig(resolved),
        };
    }

    /// <summary>ToTool makes the skill a tool the parent's model can call.</summary>
    public SubAgentTool ToTool(IReadOnlyList<IAgentTool> tools, Func<IReadOnlyList<IAgentTool>, RunConfig> newRunConfig) =>
        new(ToSubAgentSpec(tools, newRunConfig));

    // In the nested layout every file is called SKILL.md, so the folder is what
    // names the skill (pigo would call them all "SKILL").
    private static string DefaultName(string path) =>
        System.IO.Path.GetFileName(path).Equals(NestedFileName, StringComparison.OrdinalIgnoreCase)
        && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) is { Length: > 0 } folder
            ? folder
            : System.IO.Path.GetFileNameWithoutExtension(path);
}

/// <summary>Frontmatter splits and parses a leading "---"-delimited YAML block. Shared by skills and slash commands.</summary>
internal static class Frontmatter<T> where T : class, new()
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();

    /// <summary>IsPresent reports whether content opens with a fence, after an optional BOM and blank lines.</summary>
    public static bool IsPresent(string content) => Trim(content).StartsWith("---", StringComparison.Ordinal);

    public static (T Meta, string Body) Parse(string content)
    {
        if (!IsPresent(content))
        {
            throw new FormatException("missing YAML frontmatter (file must start with '---')");
        }
        var lines = Trim(content).Split('\n');
        var close = Array.FindIndex(lines, 1, line => line.TrimEnd('\r') == "---");
        if (close < 0)
        {
            throw new FormatException("unterminated YAML frontmatter (missing closing '---')");
        }
        try
        {
            // An empty block deserializes to null.
            var meta = Yaml.Deserialize<T?>(string.Join("\n", lines[1..close])) ?? new T();
            return (meta, string.Join("\n", lines[(close + 1)..]));
        }
        catch (YamlException e)
        {
            throw new FormatException($"parse frontmatter: {e.Message}", e);
        }
    }

    private static string Trim(string content) => content.TrimStart('\uFEFF').TrimStart('\r', '\n');
}

/// <summary>MarkdownFiles reads the "*.md" files of a directory. Shared by skills and slash commands.</summary>
internal static class MarkdownFiles
{
    /// <summary>
    /// Read returns each file's path and content, in name order. nestedName, when
    /// given, also reads that file from every direct subdirectory. A missing
    /// directory gives nothing.
    /// </summary>
    public static IReadOnlyList<(string Path, string Content)> Read(string kind, string directory, string? nestedName = null)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }
        var current = directory;
        try
        {
            // Not GetFiles("*.md"): its case sensitivity depends on the platform.
            var paths = Directory.GetFiles(directory).Where(p => Path.GetExtension(p).Equals(".md", StringComparison.OrdinalIgnoreCase));
            if (nestedName is not null)
            {
                paths = paths.Concat(Directory.GetDirectories(directory).Select(d => Path.Combine(d, nestedName)).Where(File.Exists));
            }
            var files = new List<(string, string)>();
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                current = path;
                files.Add((path, File.ReadAllText(path)));
            }
            return files;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"read {kind} {current}: {e.Message}", e);
        }
    }
}
