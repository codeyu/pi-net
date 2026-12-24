// This file implements the write tool (US-016): create or overwrite a file at a
// given path, creating parent directories as needed. Overwrites are reported so
// the caller/model knows an existing file was replaced (parity with pi's write
// behavior). Paths resolve against a Root and are rejected if they escape it.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentTool;

/// <summary>
/// WriteDetails is the structured Details of a successful write, for UIs that
/// want to highlight overwrites. Go: map[string]any{"path", "bytes", "overwrote"}.
/// </summary>
/// <param name="Path">The path as the model supplied it.</param>
/// <param name="Bytes">The number of bytes written (UTF-8).</param>
/// <param name="Overwrote">True when an existing file was replaced.</param>
public sealed record WriteDetails(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] int Bytes,
    [property: JsonPropertyName("overwrote")] bool Overwrote);

/// <summary>WriteTool writes text files under Root, creating parent directories as needed.</summary>
public sealed class WriteTool : IAgentTool
{
    // UTF-8 without a byte-order mark: what Go writes, and what source files expect.
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "path":    {"type": "string", "description": "File path to write, relative to the workspace root."},
            "content": {"type": "string", "description": "Full file contents to write."}
          },
          "required": ["path", "content"],
          "additionalProperties": false
        }
        """);

    /// <summary>
    /// Root bounds all writes; a path resolving outside Root is rejected. Empty
    /// Root defaults to the current working directory.
    /// </summary>
    public string Root { get; init; } = "";

    /// <summary>Where the former contents are kept, for /rewind. Null: nowhere.</summary>
    public FileHistory? History { get; init; }

    /// <inheritdoc/>
    public string Name => "write";

    /// <inheritdoc/>
    public string Description =>
        "Create or overwrite a file at the given path, creating parent " +
        "directories as needed. Overwriting an existing file is reported.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>
    /// Writes mutate the filesystem → sequential, so a batch does not race
    /// concurrent writes to the same tree (and a whole batch containing a write
    /// runs serially, see BatchExecutor).
    /// </summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    // WriteArgs is the decoded argument shape for WriteTool.
    private sealed record WriteArgs(
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("content")] string? Content);

    /// <summary>
    /// ExecuteAsync writes the file. Failures throw, so ToolExecutor reports them
    /// with IsError = true (the pi-net 12.1 convention; pigo returns a plain result).
    /// </summary>
    /// <exception cref="ArgumentException">The arguments are invalid or the path is missing.</exception>
    /// <exception cref="UnauthorizedAccessException">The path resolves outside Root.</exception>
    /// <exception cref="IOException">The target is a directory, or the file cannot be written.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        WriteArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<WriteArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        if (string.IsNullOrEmpty(a?.Path))
        {
            throw new ArgumentException("path is required", nameof(args));
        }
        if (!WorkspacePaths.TryResolve(Root, a.Path, out var full, out var error))
        {
            throw new UnauthorizedAccessException(error);
        }

        // Detect overwrite before writing so the result can report it. A path
        // that points at a directory is an error, not an overwrite.
        if (Directory.Exists(full))
        {
            throw new IOException($"\"{a.Path}\" is a directory, not a file");
        }
        var overwrote = File.Exists(full);
        History?.Before(full);

        // Create parent directories as needed (Go: os.MkdirAll).
        if (Path.GetDirectoryName(full) is { Length: > 0 } dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"cannot create parent directories for \"{a.Path}\": {e.Message}", e);
            }
        }

        // Count bytes, not chars: "中" is 1 char but 3 bytes on disk (Go: len).
        var bytes = Utf8NoBom.GetBytes(a.Content ?? "");
        await FileChanges.OneAtATime.WaitAsync(cancellationToken);
        try
        {
            await File.WriteAllBytesAsync(full, bytes, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw TransientException.For($"cannot write \"{a.Path}\": {e.Message}", e);
        }
        finally
        {
            FileChanges.OneAtATime.Release();
        }

        var verb = overwrote ? "Overwrote" : "Created";
        return new AgentToolResult([new TextContent($"{verb} {a.Path} ({bytes.Length} bytes)")])
        {
            Details = new WriteDetails(a.Path, bytes.Length, overwrote),
        };
    }
}
