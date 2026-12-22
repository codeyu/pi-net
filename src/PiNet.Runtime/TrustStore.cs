// This file stores which directories the user trusts (US-018, #134; Go:
// internal/trust/manager.go): a JSON map from directory to true or false. What
// trust means is decided by the caller.

using System.Text.Json;

namespace PiNet.Runtime;

/// <summary>TrustException is any failure to read or write the trust file.</summary>
public sealed class TrustException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// TrustStore reads the file for every question and before every change, so
/// several pinet processes see each other's decisions and do not undo them. (pigo
/// reads it once, at the start.)
/// </summary>
public sealed class TrustStore(string path)
{
    // The same directory can be spelled "C:\Work" and "c:\work". (pigo compares
    // bytes, and asks again for the other spelling.)
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string FilePath { get; } = path;

    /// <summary>
    /// Find returns the decision that applies to directory: its own, else that of
    /// the nearest parent with one, and where it was found. Null when undecided.
    /// </summary>
    /// <exception cref="TrustException">The file cannot be read. Treat the directory as not trusted.</exception>
    public (bool Trusted, string Directory)? Find(string directory)
    {
        var decisions = Load();
        for (var dir = Normalize(directory); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (decisions.TryGetValue(dir, out var trusted))
            {
                return (trusted, dir);
            }
        }
        return null;
    }

    /// <summary>Set saves a decision for directory and everything below it.</summary>
    /// <exception cref="TrustException">The file cannot be read or written. A damaged file is left as it is.</exception>
    public void Set(string directory, bool trusted)
    {
        var decisions = Load();
        decisions[Normalize(directory)] = trusted;
        // Another process may save at the same time, so the name is unique.
        var tmp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(new SortedDictionary<string, bool>(decisions, StringComparer.Ordinal), Json) + "\n");
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TrustException($"write {FilePath}: {e.Message}", e);
        }
    }

    private Dictionary<string, bool> Load()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(FilePath)) ?? [];
            var decisions = new Dictionary<string, bool>(PathComparer);
            foreach (var (dir, trusted) in saved)
            {
                // Edited by hand, one directory can be in twice: "no" wins.
                var key = Normalize(dir);
                decisions[key] = trusted && decisions.GetValueOrDefault(key, true);
            }
            return decisions;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(PathComparer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new TrustException($"read {FilePath}: {e.Message}", e);
        }
    }

    private static string Normalize(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
}
