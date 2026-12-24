// What write and edit changed, to undo it (/rewind; Go: internal/agenttool/file_snapshot.go).
//
// Before a tool writes a file, it hands the path to Before, which keeps what was in it.
// End closes a turn and looks at the files again: that is how the agent left them.
// Rewind undoes a turn and all after it, but only in files that are still as the agent
// left them. (pigo writes the old contents back in any case, over what the user has
// written since.)
//
// All of it is in memory: a later pinet cannot undo what this one did.

using System.Security.Cryptography;

namespace PiNet.AgentTool;

/// <summary>FileHistory keeps the former contents of files that tools change, turn by turn.</summary>
public sealed class FileHistory
{
    /// <summary>Contents of larger files are not kept, so they cannot be restored.</summary>
    internal int MaxBytes { get; init; } = 16 * 1024 * 1024;

    // Hash is null for a file that was not there, Content for one that cannot be put back.
    private readonly record struct State(string? Hash, byte[]? Content);

    private sealed record Change(State Before, string? After);

    private sealed record Turn(Message Question, Dictionary<string, Change> Files);

    // As the file system: "A.cs" and "a.cs" are one file here, and two on Linux.
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly Lock _lock = new();
    private readonly List<Turn> _turns = [];
    private Dictionary<string, State> _open = new(PathComparer);

    /// <summary>A turn that changed files: its question, and the full paths.</summary>
    public sealed record Entry(Message Question, IReadOnlyList<string> Files);

    /// <summary>What Rewind did: the files that are as before now, and those left alone, with the reason.</summary>
    public sealed record Outcome(Message Question, IReadOnlyList<string> Restored, IReadOnlyList<(string File, string Why)> Skipped);

    /// <summary>The turns that can be undone, the oldest first.</summary>
    public IReadOnlyList<Entry> Turns
    {
        get
        {
            lock (_lock)
            {
                return [.. _turns.Select(t => new Entry(t.Question, [.. t.Files.Keys]))];
            }
        }
    }

    /// <summary>Before keeps what is in the file at path. Call it before each write; only the first of a turn counts.</summary>
    public void Before(string path)
    {
        lock (_lock)
        {
            if (!_open.ContainsKey(path))
            {
                _open[path] = Read(path, keep: true);
            }
        }
    }

    /// <summary>
    /// End closes the turn that question began. What a command did to these files
    /// during the turn (a formatter, say) counts as part of it.
    /// </summary>
    public void End(Message question)
    {
        lock (_lock)
        {
            var files = new Dictionary<string, Change>(PathComparer);
            foreach (var (path, before) in _open)
            {
                var after = Read(path, keep: false).Hash;
                if (after != before.Hash)
                {
                    files[path] = new(before, after);
                }
            }
            _open = new(PathComparer);
            if (files.Count > 0)
            {
                _turns.Add(new(question, files));
            }
        }
    }

    /// <summary>Rewind puts the files back to before the turn at index, and forgets it and all later ones.</summary>
    public Outcome Rewind(int index)
    {
        lock (_lock)
        {
            var undone = _turns[index..];
            var restored = new List<string>();
            var skipped = new List<(string, string)>();
            foreach (var path in undone.SelectMany(t => t.Files.Keys).Distinct(PathComparer))
            {
                var changes = undone.Where(t => t.Files.ContainsKey(path)).Select(t => t.Files[path]).ToList();
                if (Restore(path, changes) is { } why)
                {
                    skipped.Add((path, why));
                }
                else
                {
                    restored.Add(path);
                }
            }
            _turns.RemoveRange(index, _turns.Count - index);
            return new(undone[0].Question, restored, skipped);
        }
    }

    private string? Restore(string path, List<Change> changes)
    {
        var target = changes[0].Before;
        var now = Read(path, keep: false).Hash;
        if (now == target.Hash)
        {
            return null; // someone did it already, with git perhaps
        }
        // Someone else wrote to it: after the last turn, or between two of them.
        if (now != changes[^1].After || changes.Zip(changes.Skip(1)).Any(pair => pair.First.After != pair.Second.Before.Hash))
        {
            return "changed since, not by pinet";
        }
        if (target.Hash is not null && target.Content is null)
        {
            return "too large to keep, or it could not be read";
        }
        try
        {
            if (target.Content is null)
            {
                File.Delete(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); // a command can have removed it
                File.WriteAllBytes(path, target.Content);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    private State Read(string path, bool keep)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (keep && file.Length <= MaxBytes)
            {
                var content = new byte[file.Length];
                file.ReadExactly(content);
                return new(Convert.ToHexString(SHA256.HashData(content)), content);
            }
            return new(Convert.ToHexString(SHA256.HashData(file)), null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new("unreadable " + Guid.NewGuid(), null); // equal to nothing
        }
    }
}

/// <summary>FileChanges keeps edits and writes from getting in each other's way. They take milliseconds, so one lock for all files is enough.</summary>
internal static class FileChanges
{
    internal static readonly SemaphoreSlim OneAtATime = new(1, 1);
}
