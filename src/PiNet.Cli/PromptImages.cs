// Images in a prompt (US-010, #126; Go: internal/cli/ui/imageref.go): @image:<path>
// or ![text](<path>) anywhere in what the user types sends the file along. The
// reference stays in the text, so the model knows which image is which, and an input
// shown again is the one that was typed. (pigo takes it out.)

using System.Text.RegularExpressions;
using PiNet.AgentCore;

namespace PiNet.Cli;

/// <summary>Prompt is what the user asks: the text, and the same with its images.</summary>
internal sealed record Prompt(string Text, IReadOnlyList<Content> Content)
{
    public static implicit operator Prompt(string text) => new(text, [new TextContent(text)]);

    /// <summary>What the model has set for itself, when that starts a run instead of the user.</summary>
    public ReminderMessage? Reminder { get; init; }

    public static Prompt For(ReminderMessage reminder) => new("", []) { Reminder = reminder };

    public UserMessage ToMessage() => new(Content);
}

/// <summary>PromptImages finds and loads the images. Relative paths start at cwd.</summary>
/// <param name="cwd">The working directory.</param>
/// <param name="objection">Says why the model cannot take images; null when it can, or when that is not known.</param>
/// <param name="clipboard">Returns the image on the clipboard, for @image:clipboard.</param>
internal sealed partial class PromptImages(string cwd, Func<string?>? objection = null, Func<byte[]?>? clipboard = null)
{
    /// <summary>Anthropic takes 10 MB of base64, the least of the big providers.</summary>
    internal const int MaxBytes = 7_500_000;

    /// <summary>
    /// Load returns text with the images that typed refers to. The two differ when
    /// typed is a slash command: what its file says about "@image:" loads nothing.
    /// </summary>
    /// <exception cref="ArgumentException">An image cannot be sent. Nothing should be, then: the question is about it.</exception>
    public Prompt Load(string text, string typed)
    {
        var images = new Dictionary<string, ImageContent>();
        foreach (Match match in Reference().Matches(typed))
        {
            if (Find(match) is { } found && !images.ContainsKey(found.Reference))
            {
                images[found.Reference] = Image(found.Path);
            }
        }
        if (images.Count == 0)
        {
            return text;
        }
        if (objection?.Invoke() is { } reason)
        {
            throw new ArgumentException(reason);
        }
        var content = new List<Content>();
        var (done, from) = (0, 0);
        while (images.Keys.Select(r => (At: text.IndexOf(r, from, StringComparison.Ordinal), Reference: r)).Where(r => r.At >= 0)
            .OrderBy(r => r.At).ThenByDescending(r => r.Reference.Length).FirstOrDefault() is { Reference: { } next } place)
        {
            from = place.At + next.Length;
            if (images.Remove(next, out var image)) // once, even when it is named twice
            {
                content.Add(new TextContent(text[done..from]));
                content.Add(image);
                done = from;
            }
        }
        if (!string.IsNullOrWhiteSpace(text[done..]))
        {
            content.Add(new TextContent(text[done..]));
        }
        // A command that does not repeat its arguments drops the reference, not the image.
        content.AddRange(images.Values);
        return new Prompt(text, content);
    }

    private (string Reference, string Path)? Find(Match match)
    {
        if (match.Groups["markdown"] is { Success: true } markdown)
        {
            // Also found in text that was pasted, about files that are not here.
            return Full(markdown.Value) is { } file && File.Exists(file) ? (match.Value, file) : null;
        }
        if (match.Groups["quoted"] is { Success: true } quoted)
        {
            return (match.Value, Full(quoted.Value) ?? quoted.Value);
        }
        // "@image:a.png, please" and "@image:a.png这张图": the path is what exists.
        var typed = match.Groups["path"].Value;
        for (var end = typed.Length; end > 0; end--)
        {
            if (Full(typed[..end]) is { } file && File.Exists(file))
            {
                return (Prefix + typed[..end], file);
            }
        }
        return typed.StartsWith(ClipboardName, StringComparison.Ordinal) ? (Prefix + ClipboardName, ClipboardName) : (match.Value, Full(typed) ?? typed);
    }

    private const string Prefix = "@image:";
    private const string ClipboardName = "clipboard";

    private string? Full(string path)
    {
        try
        {
            path = path.Trim();
            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
            }
            return Path.GetFullPath(path, Path.GetFullPath(cwd));
        }
        catch (ArgumentException)
        {
            return null; // not a path at all
        }
    }

    private ImageContent Image(string path)
    {
        byte[] data;
        if (path == ClipboardName)
        {
            data = clipboard?.Invoke() ?? throw new ArgumentException("there is no image on the clipboard that pinet can read");
        }
        else
        {
            try
            {
                if (new FileInfo(path) is { Exists: true, Length: > MaxBytes } file)
                {
                    throw TooLarge(file.Length);
                }
                data = File.ReadAllBytes(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new ArgumentException($"image not read: {e.Message}", e);
            }
        }
        if (data.Length > MaxBytes)
        {
            throw TooLarge(data.Length);
        }
        return new ImageContent(Convert.ToBase64String(data), MimeType(data)
            ?? throw new ArgumentException($"{path} is not a PNG, JPEG, GIF or WebP image, the kinds that models take"));

        ArgumentException TooLarge(long bytes) =>
            new($"{path} has {bytes / 1e6:0.0} MB, more than the {MaxBytes / 1e6:0.0} MB that every provider takes; make it smaller");
    }

    // What the file is, not what it is called: providers check, and refuse the
    // whole request. (pigo goes by the name.)
    internal static string? MimeType(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']) ? "image/png"
        : data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : data.StartsWith("GIF8"u8) ? "image/gif"
        : data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) ? "image/webp"
        : null;

    [GeneratedRegex("""@image:"(?<quoted>[^"]+)"|@image:(?<path>[^\s"]+)|!\[[^\]]*\]\((?<markdown>[^)]+)\)""")]
    private static partial Regex Reference();
}
