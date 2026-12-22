// This file implements the search tools (US-019): grep (search file contents by
// regular expression with optional glob filtering), find (locate files by name
// glob), and ls (list a directory, distinguishing files from directories). All
// three resolve paths against a Root with the same boundary guard as the other
// tools; grep and find skip paths ignored by the workspace .gitignore. They are
// read-only → parallel.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>GrepDetails is the structured Details of a grep call. Go: map{"matches"}.</summary>
public sealed record GrepDetails([property: JsonPropertyName("matches")] int Matches);

/// <summary>FindDetails is the structured Details of a find call. Go: map{"count"}.</summary>
public sealed record FindDetails([property: JsonPropertyName("count")] int Count);

/// <summary>LsDetails is the structured Details of an ls call. Go: map{"dirs", "files"}.</summary>
public sealed record LsDetails(
    [property: JsonPropertyName("dirs")] int Dirs,
    [property: JsonPropertyName("files")] int Files);

/// <summary>Search holds what grep, find and ls share.</summary>
internal static class Search
{
    /// <summary>
    /// MaxResults caps the matches/entries a single search returns so a broad
    /// query cannot flood the model's context.
    /// </summary>
    public const int MaxResults = 1000;

    /// <summary>ParseArgs decodes tool arguments, reporting bad JSON as ArgumentException.</summary>
    public static T? ParseArgs<T>(JsonElement args) where T : class
    {
        try
        {
            return args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<T>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
    }

    /// <summary>Resolve applies the workspace boundary to path (empty = Root itself).</summary>
    /// <exception cref="UnauthorizedAccessException">The path is outside Root.</exception>
    public static string Resolve(string root, string? path)
    {
        if (!WorkspacePaths.TryResolve(root, path ?? "", out var full, out var error))
        {
            throw new UnauthorizedAccessException(error);
        }
        return full;
    }

    /// <summary>
    /// ResolveStart returns the absolute root and the absolute start of a walk.
    /// A start that does not exist is an error (pigo silently finds nothing).
    /// </summary>
    public static (string Root, string Start) ResolveStart(string root, string? path)
    {
        var absRoot = Resolve(root, "");
        var start = Resolve(root, path);
        if (!File.Exists(start) && !Directory.Exists(start))
        {
            throw new DirectoryNotFoundException($"\"{path}\" does not exist");
        }
        return (absRoot, start);
    }

    /// <summary>RelativePath is path relative to root with '/' separators on every platform.</summary>
    public static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>CompileGlob compiles an optional glob argument.</summary>
    /// <exception cref="ArgumentException">The glob is malformed.</exception>
    public static Regex CompileGlob(string glob)
    {
        if (!Glob.TryCompile(glob, out var regex, out var error))
        {
            throw new ArgumentException($"invalid glob \"{glob}\": {error}", nameof(glob));
        }
        return regex;
    }

    /// <summary>
    /// WalkFiles yields the files under start in lexical order, like Go's
    /// filepath.WalkDir: skipping the top-level .git directory and everything the
    /// .gitignore ignores, and never following symbolic links / junctions to
    /// directories. Unreadable directories are skipped.
    /// </summary>
    public static IEnumerable<WalkEntry> WalkFiles(string root, string start, Gitignore ignore, CancellationToken cancellationToken)
    {
        if (File.Exists(start))
        {
            var rel = RelativePath(root, start);
            if (!IsGitDir(rel) && !ignore.IsIgnored(rel, isDir: false))
            {
                yield return new WalkEntry(rel, start, Path.GetFileName(start));
            }
            yield break;
        }
        if (start != root)
        {
            var rel = RelativePath(root, start);
            if (IsGitDir(rel) || ignore.IsIgnored(rel, isDir: true))
            {
                yield break;
            }
        }
        foreach (var entry in WalkDirectory(root, new DirectoryInfo(start), ignore, cancellationToken))
        {
            yield return entry;
        }
    }

    private static IEnumerable<WalkEntry> WalkDirectory(string root, DirectoryInfo dir, Gitignore ignore, CancellationToken cancellationToken)
    {
        FileSystemInfo[] entries;
        try
        {
            entries = dir.GetFileSystemInfos();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        // The file system returns entries in no promised order (NTFS happens to
        // sort, ext4 does not); sort so results and truncation are deterministic.
        Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var e in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = RelativePath(root, e.FullName);
            var isDir = e is DirectoryInfo;
            if (IsGitDir(rel) || ignore.IsIgnored(rel, isDir))
            {
                continue;
            }
            if (!isDir)
            {
                yield return new WalkEntry(rel, e.FullName, e.Name);
            }
            else if (e.LinkTarget is null)
            {
                foreach (var child in WalkDirectory(root, (DirectoryInfo)e, ignore, cancellationToken))
                {
                    yield return child;
                }
            }
        }
    }

    private static bool IsGitDir(string rel) => rel == ".git" || rel.StartsWith(".git/", StringComparison.Ordinal);
}

/// <summary>WalkEntry is one file found by Search.WalkFiles.</summary>
/// <param name="Rel">Path relative to the root, '/'-separated.</param>
/// <param name="Full">Absolute path.</param>
/// <param name="Name">File name (the last path component).</param>
internal readonly record struct WalkEntry(string Rel, string Full, string Name);

/// <summary>GrepTool searches file contents by regular expression under Root, honoring .gitignore.</summary>
public sealed class GrepTool : IAgentTool
{
    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "pattern": {"type": "string", "description": "Regular expression to search for."},
            "path":    {"type": "string", "description": "Subdirectory to scope the search to (relative to the workspace root)."},
            "glob":    {"type": "string", "description": "Filter files by base-name glob, e.g. *.go."}
          },
          "required": ["pattern"],
          "additionalProperties": false
        }
        """);

    /// <summary>Root bounds the search; empty defaults to the current working directory.</summary>
    public string Root { get; init; } = "";

    /// <inheritdoc/>
    public string Name => "grep";

    /// <inheritdoc/>
    public string Description =>
        "Search file contents by regular expression under the workspace, " +
        "optionally filtering files by glob. Skips .gitignore'd paths.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Read-only → parallel.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    private sealed record GrepArgs(
        [property: JsonPropertyName("pattern")] string? Pattern,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("glob")] string? Glob);

    /// <summary>ExecuteAsync lists matching lines as "path:line:text".</summary>
    /// <exception cref="ArgumentException">Missing or invalid pattern, invalid glob, bad arguments.</exception>
    /// <exception cref="UnauthorizedAccessException">The path is outside Root.</exception>
    /// <exception cref="DirectoryNotFoundException">The path does not exist.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var a = Search.ParseArgs<GrepArgs>(args);
        if (string.IsNullOrEmpty(a?.Pattern))
        {
            throw new ArgumentException("pattern is required", nameof(args));
        }
        Regex re;
        try
        {
            // NonBacktracking: linear-time matching like Go's RE2, so a pattern
            // from the model such as (a+)+$ cannot hang the search. Like RE2 it has
            // no backreferences or lookarounds (NotSupportedException).
            re = new Regex(a.Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException($"invalid pattern: {e.Message}", nameof(args), e);
        }
        var glob = string.IsNullOrEmpty(a.Glob) ? null : Search.CompileGlob(a.Glob);
        var (root, start) = Search.ResolveStart(Root, a.Path);

        // The walk and the reads are synchronous; Task.Run lets parallel tool calls
        // really run at the same time (see article 7).
        var (matches, truncated) = await Task.Run(() => Scan(root, start, re, glob, cancellationToken), cancellationToken);

        var msg = new StringBuilder($"{matches.Count} match(es) for \"{a.Pattern}\"");
        foreach (var m in matches)
        {
            msg.Append('\n').Append(m);
        }
        if (truncated)
        {
            msg.Append($"\n[truncated at {Search.MaxResults} matches]");
        }
        return new AgentToolResult([new TextContent(msg.ToString())]) { Details = new GrepDetails(matches.Count) };
    }

    private static (List<string> Matches, bool Truncated) Scan(
        string root, string start, Regex re, Regex? glob, CancellationToken cancellationToken)
    {
        var matches = new List<string>();
        foreach (var file in Search.WalkFiles(root, start, Gitignore.Load(root), cancellationToken))
        {
            if (glob is not null && !glob.IsMatch(file.Name))
            {
                continue;
            }
            try
            {
                using var reader = new StreamReader(
                    new FileStream(file.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                    Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var lineNo = 0;
                while (reader.ReadLine() is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lineNo++;
                    if (re.IsMatch(line))
                    {
                        matches.Add($"{file.Rel}:{lineNo}:{line}");
                        if (matches.Count >= Search.MaxResults)
                        {
                            return (matches, true);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable files, as pigo does.
            }
        }
        return (matches, false);
    }
}

/// <summary>FindTool locates files by base-name glob under Root, honoring .gitignore.</summary>
public sealed class FindTool : IAgentTool
{
    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "glob": {"type": "string", "description": "Base-name glob to match, e.g. *.go."},
            "path": {"type": "string", "description": "Subdirectory to scope the search to (relative to the workspace root)."}
          },
          "required": ["glob"],
          "additionalProperties": false
        }
        """);

    /// <summary>Root bounds the search; empty defaults to the current working directory.</summary>
    public string Root { get; init; } = "";

    /// <inheritdoc/>
    public string Name => "find";

    /// <inheritdoc/>
    public string Description => "Find files by base-name glob under the workspace. Skips .gitignore'd paths.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Read-only → parallel.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    private sealed record FindArgs(
        [property: JsonPropertyName("glob")] string? Glob,
        [property: JsonPropertyName("path")] string? Path);

    /// <summary>ExecuteAsync lists matching files, sorted, relative to Root.</summary>
    /// <exception cref="ArgumentException">Missing or invalid glob, bad arguments.</exception>
    /// <exception cref="UnauthorizedAccessException">The path is outside Root.</exception>
    /// <exception cref="DirectoryNotFoundException">The path does not exist.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var a = Search.ParseArgs<FindArgs>(args);
        if (string.IsNullOrEmpty(a?.Glob))
        {
            throw new ArgumentException("glob is required", nameof(args));
        }
        var glob = Search.CompileGlob(a.Glob);
        var (root, start) = Search.ResolveStart(Root, a.Path);

        var (found, truncated) = await Task.Run(() =>
        {
            var found = new List<string>();
            foreach (var file in Search.WalkFiles(root, start, Gitignore.Load(root), cancellationToken))
            {
                if (glob.IsMatch(file.Name))
                {
                    found.Add(file.Rel);
                    if (found.Count >= Search.MaxResults)
                    {
                        return (found, true);
                    }
                }
            }
            return (found, false);
        }, cancellationToken);
        found.Sort(StringComparer.Ordinal);

        var msg = new StringBuilder($"{found.Count} file(s) matching \"{a.Glob}\"");
        foreach (var f in found)
        {
            msg.Append('\n').Append(f);
        }
        // pigo stops at the cap without saying so; the model should know the list is incomplete.
        if (truncated)
        {
            msg.Append($"\n[truncated at {Search.MaxResults} files]");
        }
        return new AgentToolResult([new TextContent(msg.ToString())]) { Details = new FindDetails(found.Count) };
    }
}

/// <summary>LsTool lists the entries of a directory, distinguishing files from directories.</summary>
public sealed class LsTool : IAgentTool
{
    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "path": {"type": "string", "description": "Directory to list, relative to the workspace root."}
          },
          "additionalProperties": false
        }
        """);

    /// <summary>Root bounds the listing; empty defaults to the current working directory.</summary>
    public string Root { get; init; } = "";

    /// <inheritdoc/>
    public string Name => "ls";

    /// <inheritdoc/>
    public string Description => "List a directory's entries, marking directories with a trailing slash.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Read-only → parallel.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    private sealed record LsArgs([property: JsonPropertyName("path")] string? Path);

    /// <summary>
    /// ExecuteAsync lists directories first (with a trailing '/'), then files,
    /// each group sorted. Like pigo, ls does not apply .gitignore.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">The path is outside Root.</exception>
    /// <exception cref="DirectoryNotFoundException">The path does not exist.</exception>
    /// <exception cref="IOException">The path is not a directory, or cannot be read.</exception>
    public Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        // One directory listing: quick enough to run inline. Task.FromResult /
        // FromException keep every failure inside the returned Task.
        try
        {
            return Task.FromResult(List(Search.ParseArgs<LsArgs>(args)?.Path));
        }
        catch (Exception e)
        {
            return Task.FromException<AgentToolResult>(e);
        }
    }

    private AgentToolResult List(string? path)
    {
        var full = Search.Resolve(Root, path);
        if (File.Exists(full))
        {
            throw new IOException($"\"{path}\" is not a directory");
        }
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"\"{path}\" does not exist");
        }
        FileSystemInfo[] entries;
        try
        {
            entries = new DirectoryInfo(full).GetFileSystemInfos();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"cannot read \"{path}\": {e.Message}", e);
        }

        var dirs = entries.OfType<DirectoryInfo>().Select(d => d.Name + "/").Order(StringComparer.Ordinal).ToList();
        var files = entries.OfType<FileInfo>().Select(f => f.Name).Order(StringComparer.Ordinal).ToList();

        var label = string.IsNullOrEmpty(path) ? "." : path;
        var msg = new StringBuilder($"{label} ({dirs.Count} dir(s), {files.Count} file(s))");
        foreach (var line in dirs.Concat(files))
        {
            msg.Append('\n').Append(line);
        }
        return new AgentToolResult([new TextContent(msg.ToString())]) { Details = new LsDetails(dirs.Count, files.Count) };
    }
}
