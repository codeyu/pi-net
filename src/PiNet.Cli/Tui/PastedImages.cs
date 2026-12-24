// The images pasted in the TUI (Go: clipimage.go). They become files, so that a
// pasted image is the same as one the user names: @image:<path>. pigo leaves its
// files in the temporary folder for good.

namespace PiNet.Cli.Tui;

/// <summary>PastedImages is a folder of its own, made for the first image and deleted by Dispose.</summary>
internal sealed class PastedImages : IDisposable
{
    private string? _folder;
    private int _count;

    /// <summary>Save writes an image and returns its path.</summary>
    /// <exception cref="IOException">It could not be written.</exception>
    public string Save(byte[] image)
    {
        _folder ??= Directory.CreateTempSubdirectory("pinet-images-").FullName; // on Unix only the user can read it
        var path = Path.Combine(_folder, $"pasted-{++_count}.png");
        File.WriteAllBytes(path, image);
        return path;
    }

    public void Dispose()
    {
        try
        {
            if (_folder is not null)
            {
                Directory.Delete(_folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Somebody looks at one of them.
        }
        _folder = null;
    }
}
