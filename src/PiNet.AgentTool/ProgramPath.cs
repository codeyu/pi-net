// Finds the program that a name such as "npx" stands for, and starts scripts of
// cmd.exe. pigo leaves both to Go, which does the same.

using System.Diagnostics;

namespace PiNet.AgentTool;

/// <summary>
/// ProgramPath looks in PATH, and only there. Windows also looks in the current
/// folder, and before PATH: a cloned repository with an npx.exe in it would run it.
/// </summary>
internal static class ProgramPath
{
    // What Windows can start; PATHEXT also has scripts that need another program.
    private static readonly string[] Endings = [".com", ".exe", ".bat", ".cmd"];

    /// <summary>Find returns the full path of command, or null. One with a folder in it is not looked for.</summary>
    internal static string? Find(string command, string? path)
    {
        if (command.Contains('/') || OperatingSystem.IsWindows() && command.Contains('\\'))
        {
            return Candidates(Path.GetFullPath(command)).FirstOrDefault(File.Exists);
        }
        return (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .SelectMany(d => Candidates(Path.Combine(d, command)))
            .FirstOrDefault(IsProgram);
    }

    // On Windows a file without an ending is not a program: npm puts a shell script "npx" next to npx.cmd.
    private static IEnumerable<string> Candidates(string file) =>
        !OperatingSystem.IsWindows() || Endings.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) ? [file] : Endings.Select(e => file + e);

    private static bool IsProgram(string file) =>
        File.Exists(file) && (OperatingSystem.IsWindows()
            || (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    /// <summary>Use sets what info starts. A script of cmd.exe needs cmd.exe, and its rules for quotes.</summary>
    /// <exception cref="InvalidOperationException">An argument cannot be given to a script.</exception>
    internal static void Use(ProcessStartInfo info, string file, IReadOnlyList<string> args)
    {
        if (!OperatingSystem.IsWindows() || Path.GetExtension(file).ToLowerInvariant() is not (".cmd" or ".bat"))
        {
            info.FileName = file;
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
            return;
        }
        // Between quotes & | < > ^ mean nothing, but these still do, and there is no
        // way to write them that every script understands.
        if (args.Prepend(file).FirstOrDefault(a => a.AsSpan().IndexOfAny("\"%\r\n") >= 0) is { } wrong)
        {
            throw new InvalidOperationException($"\"{Path.GetFileName(file)}\" is a script, and cannot be given an argument with a quote, a percent sign or a line break: {wrong}");
        }
        info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        info.Arguments = $"/d /v:off /s /c \"{string.Join(' ', args.Prepend(file).Select(Quote))}\"";
    }

    // The program behind the script would take \" for a quote.
    private static string Quote(string arg) => $"\"{arg}{new string('\\', arg.Length - arg.TrimEnd('\\').Length)}\"";
}
