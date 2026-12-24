// This file implements the edit tool (US-017): exact string replacement within
// a file. old_string must match exactly; if it is not unique (and replace_all
// is false) the edit is rejected. A diff of the change is returned, for the model
// and for the UI. Paths resolve against a Root with the same traversal guard as
// the read/write tools.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentTool;

/// <summary>
/// EditDetails is the structured Details of a successful edit.
/// Go: map[string]any{"path", "replacements", "diff"}.
/// </summary>
/// <param name="Path">The path as the model supplied it.</param>
/// <param name="Replacements">How many occurrences were replaced.</param>
/// <param name="Diff">The line diff of the change.</param>
public sealed record EditDetails(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("replacements")] int Replacements,
    [property: JsonPropertyName("diff")] string Diff);

/// <summary>EditTool performs exact string replacements in files under Root.</summary>
public sealed class EditTool : IAgentTool
{
    // Strict UTF-8: invalid bytes throw instead of silently becoming U+FFFD,
    // which would corrupt the file when it is written back.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "path":        {"type": "string", "description": "File path to edit, relative to the workspace root."},
            "old_string":  {"type": "string", "description": "Exact text to replace."},
            "new_string":  {"type": "string", "description": "Replacement text."},
            "replace_all": {"type": "boolean", "description": "Replace every occurrence instead of requiring a unique match."}
          },
          "required": ["path", "old_string", "new_string"],
          "additionalProperties": false
        }
        """);

    /// <summary>
    /// Root bounds all edits; a path resolving outside Root is rejected. Empty
    /// Root defaults to the current working directory.
    /// </summary>
    public string Root { get; init; } = "";

    /// <summary>Where the former contents are kept, for /rewind. Null: nowhere.</summary>
    public FileHistory? History { get; init; }

    /// <inheritdoc/>
    public string Name => "edit";

    /// <inheritdoc/>
    public string Description =>
        "Replace an exact string in a file. old_string must be unique unless " +
        "replace_all is set. Returns a diff of the change.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Edits mutate the filesystem → sequential.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    // EditArgs is the decoded argument shape for EditTool.
    private sealed record EditArgs(
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("old_string")] string? OldString,
        [property: JsonPropertyName("new_string")] string? NewString,
        [property: JsonPropertyName("replace_all")] bool ReplaceAll = false);

    /// <summary>
    /// ExecuteAsync applies the edit. Failures throw, so ToolExecutor reports them
    /// with IsError = true (the pi-net 12.1 convention; pigo returns a plain result).
    /// </summary>
    /// <exception cref="ArgumentException">Invalid arguments, a missing path, an empty or unchanged old_string.</exception>
    /// <exception cref="UnauthorizedAccessException">The path resolves outside Root.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidOperationException">old_string is not found, or not unique without replace_all.</exception>
    /// <exception cref="IOException">The file cannot be read, is not UTF-8 text, or cannot be written.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        EditArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<EditArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        if (string.IsNullOrEmpty(a?.Path))
        {
            throw new ArgumentException("path is required", nameof(args));
        }
        var oldString = a.OldString ?? "";
        var newString = a.NewString ?? "";
        if (oldString.Length == 0)
        {
            // pigo counts "" as matching between every character; with
            // replace_all that would insert new_string everywhere.
            throw new ArgumentException("old_string must not be empty", nameof(args));
        }
        if (oldString == newString)
        {
            throw new ArgumentException("old_string and new_string are identical; nothing to change", nameof(args));
        }
        if (!WorkspacePaths.TryResolve(Root, a.Path, out var full, out var error))
        {
            throw new UnauthorizedAccessException(error);
        }

        byte[] data;
        try
        {
            data = await File.ReadAllBytesAsync(full, cancellationToken);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException($"file \"{a.Path}\" does not exist", a.Path, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw TransientException.For($"cannot read \"{a.Path}\": {e.Message}", e);
        }

        // Keep a byte-order mark exactly as found: Go edits raw bytes, so it never
        // adds or drops one.
        var hasBom = data.AsSpan().StartsWith(Utf8Bom);
        string original;
        try
        {
            original = StrictUtf8.GetString(data, hasBom ? Utf8Bom.Length : 0, data.Length - (hasBom ? Utf8Bom.Length : 0));
        }
        catch (DecoderFallbackException e)
        {
            throw new IOException($"\"{a.Path}\" is not valid UTF-8 text; refusing to edit it", e);
        }

        var count = CountOrdinal(original, oldString);
        if (count == 0)
        {
            throw new InvalidOperationException($"old_string not found in \"{a.Path}\"");
        }
        if (count > 1 && !a.ReplaceAll)
        {
            throw new InvalidOperationException(
                $"old_string is not unique in \"{a.Path}\" ({count} matches); provide more context or set replace_all");
        }

        string updated;
        if (a.ReplaceAll)
        {
            updated = original.Replace(oldString, newString, StringComparison.Ordinal);
        }
        else
        {
            var at = original.IndexOf(oldString, StringComparison.Ordinal);
            updated = string.Concat(original.AsSpan(0, at), newString, original.AsSpan(at + oldString.Length));
        }

        byte[] output = hasBom ? [.. Utf8Bom, .. StrictUtf8.GetBytes(updated)] : StrictUtf8.GetBytes(updated);
        History?.Before(full);
        try
        {
            await File.WriteAllBytesAsync(full, output, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw TransientException.For($"cannot write \"{a.Path}\": {e.Message}", e);
        }

        var diff = LineDiff.Unified(a.Path, original, updated);
        var replaced = a.ReplaceAll ? count : 1;
        return new AgentToolResult([new TextContent($"Edited {a.Path} ({replaced} replacement(s))\n{diff}".TrimEnd('\n'))])
        {
            Details = new EditDetails(a.Path, replaced, diff),
        };
    }

    // CountOrdinal counts non-overlapping occurrences of value in s, scanning
    // left to right (Go: strings.Count). value must not be empty.
    internal static int CountOrdinal(string s, string value)
    {
        var count = 0;
        for (var at = s.IndexOf(value, StringComparison.Ordinal);
             at >= 0;
             at = s.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }
}
