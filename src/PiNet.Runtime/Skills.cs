// This file implements declarative skills (US-028; Go: internal/agent/skills.go).
// A skill is a markdown file with a YAML frontmatter block (the SKILL.md
// convention). The metadata names it and says when to use it; the body is the
// system prompt of a sub-agent. Running a skill is therefore running a
// SubAgentTool: there is no second execution path.

using YamlDotNet.Core;
using YamlDotNet.Core.Events;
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

    /// <summary>
    /// The tools the skill may use, by name. Null means all of them; an empty list
    /// means none. The file may give a YAML list or one string (see ToolListConverter).
    /// </summary>
    [YamlMember(Alias = "allowed-tools")]
    public List<string>? AllowedTools { get; set; }

    /// <summary>The model the skill asks for; null inherits. The caller applies it in its run configuration.</summary>
    [YamlMember(Alias = "model")]
    public string? Model { get; set; }

    /// <summary>Only the user may start the skill, by its "/name"; the model does not hear of it.</summary>
    [YamlMember(Alias = "disable-model-invocation")]
    public bool DisableModelInvocation { get; set; }

    /// <summary>Shows the user what to type after "/name".</summary>
    [YamlMember(Alias = "argument-hint")]
    public string? ArgumentHint { get; set; }
}

/// <summary>Skill is a parsed skill file. Name and Description are never empty.</summary>
public sealed record Skill(string Name, string Description, SkillFrontmatter Frontmatter, string Body, string Path)
{
    private const string NestedFileName = "SKILL.md";

    private const int MaxFiles = 50;

    /// <summary>
    /// Folder is the skill's own folder, which can hold more files: in the layout
    /// "NAME/SKILL.md". Null for a single file, which lies among others.
    /// </summary>
    public string? Folder => IsNested(Path) ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path)) : null;

    /// <summary>
    /// Instructions is the body with the arguments, and where the files are that it
    /// speaks of. Without that, "see reference.md" means nothing: the model looks in the
    /// workspace. Full paths, because a small model does not put them together
    /// correctly. (pigo leaves all this out when the user types "/name".)
    /// </summary>
    public string Instructions(string args)
    {
        var text = SlashCommand.ExpandAll(Body, args);
        return Files() is { Count: > 0 } files
            ? $"{text}\n\nThe files of this skill. A relative path in the skill starts at its folder; open them by these paths:\n{string.Join('\n', files.Take(MaxFiles).Select(f => System.IO.Path.Combine(Folder!, f)))}{(files.Count > MaxFiles ? "\n…" : "")}"
            : text;
    }

    private List<string> Files()
    {
        if (Folder is not { } folder)
        {
            return [];
        }
        try
        {
            return [.. Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 })
                .Select(f => System.IO.Path.GetRelativePath(folder, f))
                .Where(f => !f.Equals(NestedFileName, StringComparison.OrdinalIgnoreCase))
                .Take(MaxFiles + 1).Order(StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return []; // removed since the start; the text is still good
        }
    }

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
    /// directory gives none. A file that cannot be used is left out and reported,
    /// so it hides neither itself nor the other skills.
    /// </summary>
    public static LoadedFiles<Skill> LoadDirectory(string directory) =>
        MarkdownFiles.Load("skill", directory, Parse, s => s.Name, NestedFileName);

    /// <summary>
    /// ToSlashCommand makes the skill a "/name" command: the body becomes the next
    /// prompt of the current conversation. No sub-agent is involved, so
    /// allowed-tools and model have no effect here.
    /// </summary>
    public SlashCommand ToSlashCommand() =>
        new(Name, Description, SlashCommandSource.Skill, Instructions) { ArgumentHint = Frontmatter.ArgumentHint?.Trim() ?? "" };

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

    private static bool IsNested(string path) => System.IO.Path.GetFileName(path).Equals(NestedFileName, StringComparison.OrdinalIgnoreCase);

    // In the nested layout every file is called SKILL.md, so the folder is what
    // names the skill (pigo would call them all "SKILL").
    private static string DefaultName(string path) =>
        IsNested(path)
        && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) is { Length: > 0 } folder
            ? folder
            : System.IO.Path.GetFileNameWithoutExtension(path);
}

/// <summary>Frontmatter splits and parses a leading "---"-delimited YAML block. Shared by skills and slash commands.</summary>
internal static partial class Frontmatter<T> where T : class, new()
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .IgnoreUnmatchedProperties().WithTypeConverter(new ToolListConverter()).Build();

    // Everyone writes "argument-hint: [file] [focus]" without quotes, but "[" begins a
    // list in YAML. (pigo reports an error, and then loads no command at all.)
    [System.Text.RegularExpressions.GeneratedRegex(@"^(argument-hint:[ \t]*)(\[.*)$", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex BareHint();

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
            var yaml = BareHint().Replace(string.Join("\n", lines[1..close]), m => $"{m.Groups[1]}'{m.Groups[2].Value.Replace("'", "''")}'");
            var meta = Yaml.Deserialize<T?>(yaml) ?? new T();
            return (meta, string.Join("\n", lines[(close + 1)..]));
        }
        catch (YamlException e)
        {
            throw new FormatException($"parse frontmatter: {e.Message}", e);
        }
    }

    private static string Trim(string content) => content.TrimStart('\uFEFF').TrimStart('\r', '\n');
}

/// <summary>
/// ToolListConverter reads allowed-tools. Skills in the wild write it as a list,
/// or as one string separated by commas ("Read, Bash(git:*)") or by spaces, as
/// the Agent Skills format has it. Separators inside parentheses belong to the
/// entry: "Bash(npm run test:*)" is one tool.
/// </summary>
internal sealed class ToolListConverter : IYamlTypeConverter
{
    public bool Accepts(Type type) => type == typeof(List<string>);

    public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
    {
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            // "allowed-tools:" with nothing after it says nothing: null, not none.
            return scalar.Style == ScalarStyle.Plain && scalar.Value is "" or "~" or "null" ? null : Split(scalar.Value);
        }
        parser.Consume<SequenceStart>();
        var tools = new List<string>();
        while (!parser.TryConsume<SequenceEnd>(out _))
        {
            tools.Add(parser.Consume<Scalar>().Value);
        }
        return tools;
    }

    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
        throw new NotSupportedException();

    internal static List<string> Split(string text)
    {
        var tools = new List<string>();
        var (start, depth) = (0, 0);
        for (var i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || (depth == 0 && (text[i] == ',' || char.IsWhiteSpace(text[i]))))
            {
                if (i > start)
                {
                    tools.Add(text[start..i]);
                }
                start = i + 1;
            }
            else if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')' && depth > 0)
            {
                depth--;
            }
        }
        return tools;
    }
}

/// <summary>
/// LoadedFiles is what a directory gave: the usable items and, for the files that
/// had to be left out, the reasons (Go: a slice together with a joined error).
/// </summary>
public sealed record LoadedFiles<T>(IReadOnlyList<T> Items, IReadOnlyList<string> Errors);

/// <summary>MarkdownFiles loads the "*.md" files of a directory. Shared by skills and slash commands.</summary>
internal static class MarkdownFiles
{
    /// <summary>
    /// Load parses each file and returns the results sorted by name. nestedName,
    /// when given, also loads that file from every direct subdirectory. Each file
    /// stands alone: one that cannot be read or parsed becomes an error in the
    /// result. A missing directory gives nothing.
    /// </summary>
    public static LoadedFiles<T> Load<T>(
        string kind, string directory, Func<string, string, T> parse, Func<T, string> nameOf, string? nestedName = null)
    {
        if (!Directory.Exists(directory))
        {
            return new([], []);
        }
        List<string> paths;
        try
        {
            // Not GetFiles("*.md"): its case sensitivity depends on the platform.
            paths = [.. Directory.GetFiles(directory).Where(p => Path.GetExtension(p).Equals(".md", StringComparison.OrdinalIgnoreCase))];
            if (nestedName is not null)
            {
                paths.AddRange(Directory.GetDirectories(directory).Select(d => Path.Combine(d, nestedName)).Where(File.Exists));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new([], [$"read {kind}s {directory}: {e.Message}"]);
        }
        var items = new List<T>();
        var errors = new List<string>();
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            try
            {
                items.Add(parse(path, File.ReadAllText(path)));
            }
            catch (FormatException e)
            {
                errors.Add(e.Message); // names the file
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"read {kind} {path}: {e.Message}");
            }
        }
        return new([.. items.OrderBy(nameOf, StringComparer.Ordinal)], errors);
    }
}
