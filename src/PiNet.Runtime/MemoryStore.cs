// What pinet remembers after it was closed (US-001.., #473..; Go: internal/memory).
//
// A memory is a Markdown file, so the user can read, change and delete it with any
// editor. pigo copies the files into an SQLite database to search them. A few hundred
// small files are read faster than one notices, there is no copy that could be out of
// date, and no native library for every platform.
//
//     ~/.pinet/memory/global/NAME.md           for all projects
//     ~/.pinet/memory/projects/ID/NAME.md      for one

using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace PiNet.Runtime;

/// <summary>Memory is one thing remembered. Description is the thing itself on one line; Text, which can be empty, has the details.</summary>
public sealed record Memory(string Name, string Description, string Text, bool ForAll, DateTime SavedAt, string Path);

/// <summary>MemoryException says why a memory could not be saved or deleted.</summary>
public sealed class MemoryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>MemoryStore is the memories for all projects and those for one. Files are read when asked for: the user can change them at any time.</summary>
public sealed partial class MemoryStore(string root, string project)
{
    internal const int MaxDescription = 300;
    internal const int MaxText = 4000;

    /// <summary>How many characters the list may have. It is part of every request.</summary>
    internal const int MaxList = 8000;

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _writing = new();

    private volatile bool _tellAgain = true;

    /// <summary>The folder of the memories for all projects.</summary>
    public string GlobalFolder { get; } = Path.Combine(root, "global");

    /// <summary>The folder of the memories for this project.</summary>
    public string ProjectFolder { get; } = Path.Combine(root, "projects", project);

    /// <summary>Load reads the memories, those of the project first, and says which files could not be read.</summary>
    public LoadedFiles<Memory> Load()
    {
        var mine = MarkdownFiles.Load("memory file", ProjectFolder, (path, content) => Parse(path, content, false), m => m.Name);
        var all = MarkdownFiles.Load("memory file", GlobalFolder, (path, content) => Parse(path, content, true), m => m.Name);
        return new([.. mine.Items, .. all.Items], [.. mine.Errors, .. all.Errors]);
    }

    /// <summary>Find returns the memory with this name. When there are two, it is that of the project.</summary>
    public Memory? Find(string name) => Load().Items.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Save writes a memory and returns the one it replaces, if any.</summary>
    /// <exception cref="MemoryException">A value cannot be used, or the file cannot be written.</exception>
    public Memory? Save(string name, string description, string text, bool forAll)
    {
        name = name.Trim().ToLowerInvariant();
        description = OneLine(description);
        text = text.Trim();
        if (!GoodName().IsMatch(name) || Reserved().IsMatch(name))
        {
            throw new MemoryException($"\"{name}\" cannot be a name: use up to 60 letters, digits and hyphens, as in test-command");
        }
        if (description.Length is 0 or > MaxDescription)
        {
            throw new MemoryException($"description must have 1 to {MaxDescription} characters, it has {description.Length}; details belong in text");
        }
        if (text.Length > MaxText)
        {
            throw new MemoryException($"text has {text.Length} characters, at most {MaxText} are possible; save what matters, or several memories");
        }
        lock (_writing)
        {
            var old = Find(name);
            if (old is not null && old.ForAll != forAll)
            {
                throw new MemoryException($"there is a memory \"{name}\" for {Scope(old.ForAll)} already: {old.Description}\nChoose another name, or delete that one first.");
            }
            var folder = forAll ? GlobalFolder : ProjectFolder;
            var path = old?.Path ?? Path.Combine(folder, name + ".md");
            // JSON text in quotes is YAML too.
            var content = $"---\ndescription: {JsonSerializer.Serialize(description, Readable)}\n---\n{(text.Length > 0 ? $"\n{text.ReplaceLineEndings("\n")}\n" : "")}";
            // Not directly: another pinet could read half of it.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(temporary, content);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                TryDelete(temporary);
                throw new MemoryException("not saved: " + e.Message, e);
            }
            return old;
        }
    }

    /// <summary>Delete deletes the memory with this name and returns it; null when there is none.</summary>
    /// <exception cref="MemoryException">The file cannot be deleted.</exception>
    public Memory? Delete(string name)
    {
        lock (_writing)
        {
            // Only a file that was found can be deleted, whatever the name looks like.
            if (Find(name.Trim()) is not { } memory)
            {
                return null;
            }
            try
            {
                File.Delete(memory.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new MemoryException("not deleted: " + e.Message, e);
            }
            return memory;
        }
    }

    /// <summary>Search returns the memories that have words of query in them, the best match first.</summary>
    public IReadOnlyList<Memory> Search(string query, int most)
    {
        var all = Load().Items;
        var exact = all.Where(m => m.Name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return [.. exact.Concat(WordSearch.Rank(query, all, m => ($"{m.Name} {m.Description}", m.Text)).Except(exact)).Take(most)];
    }

    /// <summary>TellAgain has the model told about the memories once more: the user has changed them.</summary>
    public void TellAgain() => _tellAgain = true;

    /// <summary>TakeTellAgain reports whether the model must be told although it was before: once at the start of pinet, for a session that is resumed, and after <see cref="TellAgain"/>.</summary>
    internal bool TakeTellAgain()
    {
        var again = _tellAgain;
        _tellAgain = false;
        return again;
    }

    /// <summary>List is what the model is told: every memory on one line, and only the newest when there are too many. Empty without memories.</summary>
    public string List()
    {
        var all = Load().Items;
        if (all.Count == 0)
        {
            return "";
        }
        var left = MaxList;
        HashSet<Memory> shown = [];
        foreach (var memory in all.OrderByDescending(m => m.SavedAt).ThenBy(m => m.Name, StringComparer.Ordinal))
        {
            if ((left -= Line(memory).Length + 1) < 0)
            {
                break;
            }
            shown.Add(memory);
        }
        var text = new StringBuilder($"{all.Count} {(all.Count == 1 ? "memory" : "memories")} from earlier conversations");
        foreach (var forAll in new[] { false, true })
        {
            if (all.Where(m => m.ForAll == forAll && shown.Contains(m)).ToList() is { Count: > 0 } part)
            {
                text.Append($"\nFor {Scope(forAll)}:\n").AppendJoin('\n', part.Select(Line));
            }
        }
        if (shown.Count < all.Count)
        {
            text.Append($"\n{all.Count - shown.Count} older ones are not listed; memory_search finds them.");
        }
        return text.ToString();
    }

    // "<" could end the reminder that the list is in.
    private static string Line(Memory m) => $"- {m.Name} ({m.SavedAt.ToLocalTime():yyyy-MM-dd}{(m.Text.Length > 0 ? ", has details" : "")}): {Cut(m.Description, MaxDescription)}".Replace("<", "&lt;");

    /// <summary>Scope is "all projects" or "this project".</summary>
    public static string Scope(bool forAll) => forAll ? "all projects" : "this project";

    /// <summary>
    /// ProjectOf is a name for the project that directory is in: that of its folder, for
    /// the user, and a hash of the whole path. The folder is the one with .git, so that
    /// pinet started in a subfolder remembers the same, and all worktrees of a repository
    /// are one project.
    /// </summary>
    public static string ProjectOf(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var folder = Repository(directory) ?? directory;
        var same = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? folder.ToLowerInvariant() : folder;
        var name = NotInName().Replace(Path.GetFileName(folder), "-").Trim('-');
        return $"{Cut(name, 40, "")}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(same)))[..10]}".TrimStart('-');
    }

    private static string? Repository(string directory)
    {
        try
        {
            for (var at = directory; at is not null; at = Path.GetDirectoryName(at))
            {
                var git = Path.Combine(at, ".git");
                if (Directory.Exists(git))
                {
                    return at;
                }
                if (File.Exists(git))
                {
                    // "gitdir: /home/me/repo/.git/worktrees/name". A submodule has "modules" there and is its own project.
                    var link = Worktree().Match(File.ReadLines(git).FirstOrDefault() ?? "");
                    return link.Success ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(link.Groups[1].Value, at)) : at;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    // A file without a description, written by hand, is fine: its first line is one.
    private static Memory Parse(string path, string content, bool forAll)
    {
        var (description, body) = ("", content);
        if (Frontmatter<MemoryFrontmatter>.IsPresent(content))
        {
            try
            {
                (var meta, body) = Frontmatter<MemoryFrontmatter>.Parse(content);
                description = OneLine(meta.Description ?? "");
            }
            catch (FormatException e)
            {
                throw new FormatException($"memory file {path}: {e.Message}", e);
            }
        }
        body = body.TrimStart('\uFEFF').Trim();
        if (description.Length == 0)
        {
            var first = body.Split('\n')[0];
            description = first.TrimStart('#').Trim();
            body = first.Length < body.Length || description.Length > MaxDescription ? body : "";
        }
        return description.Length == 0 ? throw new FormatException($"memory file {path}: it is empty")
            : new(Path.GetFileNameWithoutExtension(path), description, body, forAll, File.GetLastWriteTimeUtc(path), path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string Cut(string text, int most, string end = "…") =>
        text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + end;

    [GeneratedRegex(@"\A[\p{L}\p{N}][\p{L}\p{M}\p{N}_-]{0,59}\z")]
    private static partial Regex GoodName();

    // Windows gives these names to devices, with any ending.
    [GeneratedRegex(@"\A(con|prn|aux|nul|com\d|lpt\d)\z")]
    private static partial Regex Reserved();

    [GeneratedRegex(@"[^\p{L}\p{N}_-]+")]
    private static partial Regex NotInName();

    [GeneratedRegex(@"\Agitdir: (.+?)[/\\]\.git[/\\]worktrees[/\\][^/\\]+\s*\z")]
    private static partial Regex Worktree();
}

/// <summary>MemoryFrontmatter is the YAML block at the head of a memory.</summary>
internal sealed class MemoryFrontmatter
{
    [YamlMember(Alias = "description")]
    public string? Description { get; set; }
}
