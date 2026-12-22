// This file holds the workspace boundary policy shared by the file tools
// (read, write, ...). pigo copies resolvePath into each tool; pi-net keeps one
// implementation so every tool enforces exactly the same rule.

namespace PiNet.AgentTool;

/// <summary>WorkspacePaths resolves tool-supplied paths against a workspace root.</summary>
internal static class WorkspacePaths
{
    /// <summary>
    /// TryResolve resolves p against root (empty root = current directory) and
    /// verifies the result is root itself or a descendant. On failure, error
    /// explains why and full is empty.
    /// </summary>
    public static bool TryResolve(string root, string p, out string full, out string error)
    {
        full = "";
        error = "";
        if (root.Length == 0)
        {
            root = Directory.GetCurrentDirectory();
        }
        string absRoot;
        string candidate;
        try
        {
            absRoot = Path.GetFullPath(root);
            // Combine returns p itself when p is absolute; GetFullPath then
            // normalizes "." and ".." segments (Go: filepath.Join / Clean).
            candidate = Path.GetFullPath(Path.Combine(absRoot, p));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"invalid path \"{p}\": {e.Message}";
            return false;
        }

        // Boundary check: candidate must be absRoot or a descendant.
        var rel = Path.GetRelativePath(absRoot, candidate);
        if (rel == ".."
            || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            // On Windows a path on another drive has no relative form, so
            // GetRelativePath returns it unchanged (Go: filepath.Rel errors).
            || Path.IsPathRooted(rel))
        {
            error = $"path \"{p}\" is outside the workspace root";
            return false;
        }
        full = candidate;
        return true;
    }
}
