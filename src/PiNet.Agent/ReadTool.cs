// This file implements the read tool (US-015): read a file's contents by path,
// with optional line offset/limit, numbered output, and large-file truncation.
// Paths are resolved against a Root and rejected if they escape it (path
// traversal guard) or do not exist.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Agent;

/// <summary>
/// ReadTool reads text files under Root. It is the first concrete IAgentTool.
/// </summary>
public sealed class ReadTool : IAgentTool
{
    /// <summary>
    /// MaxLines caps how many lines a single read returns before truncating
    /// (protects the model's context from huge files). Callers page with offset.
    /// </summary>
    internal const int MaxLines = 2000;

    /// <summary>
    /// MaxLineLength caps how many characters of a single line are returned;
    /// longer lines are truncated with a marker. Go counts bytes; see the notes.
    /// </summary>
    internal const int MaxLineLength = 2000;

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "path":   {"type": "string", "description": "File path to read, relative to the workspace root."},
            "offset": {"type": "integer", "description": "1-based line number to start from.", "minimum": 0},
            "limit":  {"type": "integer", "description": "Maximum number of lines to return.", "minimum": 0}
          },
          "required": ["path"],
          "additionalProperties": false
        }
        """);

    /// <summary>
    /// Root is the directory that bounds all reads. A path resolving outside Root
    /// is rejected. Empty Root defaults to the current working directory.
    /// </summary>
    public string Root { get; init; } = "";

    /// <inheritdoc/>
    public string Name => "read";

    /// <inheritdoc/>
    public string Description =>
        "Read a text file's contents by path, with optional line offset/limit. " +
        "Output is line-numbered; very large files are truncated.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Reads are side-effect free → parallel.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    // ReadArgs is the decoded argument shape for ReadTool.
    private sealed record ReadArgs(
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("offset")] int Offset = 0,   // 1-based; 0 and 1 both mean line 1
        [property: JsonPropertyName("limit")] int Limit = 0);    // 0 means the default cap

    /// <summary>
    /// ExecuteAsync throws for a read failure (bad arguments, path outside Root,
    /// missing file, directory, unreadable file). ToolExecutor turns the
    /// exception into a result with IsError = true and the message as its text,
    /// so the model both sees why and is told the call failed (pi-net 12.1;
    /// pigo returns a plain result without the error flag).
    /// </summary>
    /// <exception cref="ArgumentException">The arguments are invalid or the path is missing.</exception>
    /// <exception cref="UnauthorizedAccessException">The path resolves outside Root.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="IOException">The path is a directory, or the file cannot be opened.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        ReadArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<ReadArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        // Messages do not start with "read:": the executor already reports
        // 'tool "read" failed: <message>'.
        if (string.IsNullOrEmpty(a?.Path))
        {
            throw new ArgumentException("path is required", nameof(args));
        }
        if (!TryResolvePath(a.Path, out var full, out var error))
        {
            throw new UnauthorizedAccessException(error);
        }
        if (Directory.Exists(full))
        {
            throw new IOException($"\"{a.Path}\" is a directory, not a file");
        }
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"file \"{a.Path}\" does not exist", a.Path);
        }

        FileStream stream;
        try
        {
            // FileShare.ReadWrite | Delete: like Go's os.Open, do not lock others
            // out, and do not fail because another process is writing the file
            // (File.OpenRead allows only other readers).
            stream = new FileStream(full, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"cannot open \"{a.Path}\": {e.Message}", e);
        }

        await using (stream)
        {
            var (text, truncated) = await ReadNumberedAsync(stream, a.Offset, a.Limit, cancellationToken);
            if (truncated)
            {
                text += $"\n... (output truncated at {MaxLines} lines; use offset to read more)";
            }
            return new AgentToolResult([new TextContent(text)]);
        }
    }

    // TryResolvePath resolves p against Root and verifies it stays within Root.
    internal bool TryResolvePath(string p, out string full, out string error)
    {
        full = "";
        error = "";
        var root = Root.Length == 0 ? Directory.GetCurrentDirectory() : Root;
        string absRoot;
        try
        {
            absRoot = Path.GetFullPath(root);
            // Combine returns p itself when p is absolute; GetFullPath then
            // normalizes "." and ".." segments (Go: filepath.Join / Clean).
            full = Path.GetFullPath(Path.Combine(absRoot, p));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"invalid path \"{p}\": {e.Message}";
            return false;
        }

        // Boundary check: full must be absRoot or a descendant.
        var rel = Path.GetRelativePath(absRoot, full);
        if (rel == ".."
            || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            // On Windows a path on another drive has no relative form, so
            // GetRelativePath returns it unchanged (Go: filepath.Rel errors).
            || Path.IsPathRooted(rel))
        {
            error = $"path \"{p}\" is outside the workspace root";
            return false;
        }
        return true;
    }

    // ReadNumberedAsync reads lines starting at 1-based offset, returning at most
    // limit lines (capped at MaxLines), each prefixed with its line number. The
    // bool reports whether the output was truncated by the cap.
    internal static async Task<(string Text, bool Truncated)> ReadNumberedAsync(
        Stream input, int offset, int limit, CancellationToken cancellationToken)
    {
        if (offset < 1)
        {
            offset = 1;
        }
        var max = limit <= 0 || limit > MaxLines ? MaxLines : limit;

        // StreamReader detects and strips a byte-order mark; defaults to UTF-8.
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var b = new StringBuilder();
        var lineNo = 0;
        var emitted = 0;
        var truncated = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lineNo++;
            if (lineNo < offset)
            {
                continue;
            }
            if (emitted >= max)
            {
                truncated = true;
                break;
            }
            if (line.Length > MaxLineLength)
            {
                // Do not split a surrogate pair (e.g. an emoji) in half.
                var cut = char.IsHighSurrogate(line[MaxLineLength - 1]) ? MaxLineLength - 1 : MaxLineLength;
                line = line[..cut] + "… (line truncated)";
            }
            b.Append($"{lineNo,6}\t{line}\n");
            emitted++;
        }
        return (b.ToString(), truncated);
    }
}
