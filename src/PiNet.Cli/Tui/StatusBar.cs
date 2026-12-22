// The line at the bottom of the screen (US-003, #386; Go:
// internal/cli/tui/statusbar.go): model, context, git and folder. pigo draws
// colored blocks joined by arrows from the private-use area, which show as boxes
// without a Nerd Font; this is plain text.

using PiNet.Runtime;

namespace PiNet.Cli.Tui;

/// <summary>StatusBar knows what the status line says. window is the model's context window, 0 for unknown.</summary>
internal sealed class StatusBar(ActiveModel active, ContextMeter meter, int window, string cwd, string home, Func<GitState?> readGit)
{
    /// <summary>The model's context, which follows the run's events.</summary>
    public ContextMeter Meter => meter;

    /// <summary>The last known git state; null outside a repository.</summary>
    public GitState? Git { get; set; }

    /// <summary>ReadGit reads the git state again. It can take a while: not for the UI thread.</summary>
    public GitState? ReadGit() => readGit();

    /// <summary>
    /// Render returns the line for width columns. What does not fit is left out
    /// whole, the folder first and the model last: half a number would be a wrong one.
    /// </summary>
    public string Render(int width)
    {
        string[] parts = [active.Model, ContextText(), Git?.Text() ?? "", ShortPath(cwd, home)]; // by importance
        for (var count = parts.Length; count > 0; count--)
        {
            var line = string.Join(" · ", parts.Take(count).Where(p => p.Length > 0));
            if (TextLayout.Width(line) <= width || count == 1)
            {
                return TextLayout.Truncate(line, width);
            }
        }
        return "";
    }

    private string ContextText() => window > 0
        ? $"context {(int)Math.Min(100, (100L * meter.Tokens + window / 2) / window)}% of {Thousands(window)}"
        : $"context ~{Thousands(meter.Tokens)}";

    private static string Thousands(int tokens) => tokens < 1000 ? $"{tokens}" : $"{(tokens + 500) / 1000}k";

    /// <summary>ShortPath writes the user's home directory as "~".</summary>
    internal static string ShortPath(string path, string home)
    {
        if (home.Length == 0 || path.Length == 0)
        {
            return path;
        }
        var relative = Path.GetRelativePath(home, path);
        return relative == "." ? "~"
            : relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path
            : "~" + Path.DirectorySeparatorChar + relative;
    }
}
