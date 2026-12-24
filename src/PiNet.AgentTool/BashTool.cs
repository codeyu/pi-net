// This file implements the bash tool (US-018): run a shell command, streaming
// stdout/stderr back as tool_execution_update partials, honoring a timeout and
// cancellation (which kills the whole process tree; on Windows, everything in
// the command's Job Object). A non-zero exit is surfaced as an error whose
// message carries the captured output.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentTool;

/// <summary>BashDetails is the structured Details of a successful command. Go: map{"exitCode"}.</summary>
/// <param name="ExitCode">The process exit code (0 on success).</param>
public sealed record BashDetails([property: JsonPropertyName("exitCode")] int ExitCode);

/// <summary>
/// BashCommandException reports a command that ran but exited non-zero. The
/// message carries the exit code and the combined output, so the model sees both.
/// </summary>
public sealed class BashCommandException(int exitCode, string output)
    : Exception($"command exited with code {exitCode}\n{output}")
{
    /// <summary>ExitCode is the process exit code.</summary>
    public int ExitCode { get; } = exitCode;

    /// <summary>Output is the combined stdout/stderr captured before the exit.</summary>
    public string Output { get; } = output;
}

/// <summary>
/// BashTool runs shell commands. Dir is the working directory (empty = the
/// process CWD). Shell selects the interpreter (empty = bash, found as described
/// on ResolveShell; on Windows that is Git Bash, and without it the tool fails).
/// </summary>
public sealed class BashTool : IAgentTool
{
    /// <summary>DefaultTimeout bounds a command that does not specify one.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>MaxTimeout caps any requested timeout.</summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "command":    {"type": "string", "description": "Shell command line to run."},
            "timeout_ms": {"type": "integer", "description": "Timeout in milliseconds (capped at 10 minutes). In the background there is none unless set, and no cap.", "minimum": 0},
            "run_in_background": {"type": "boolean", "description": "Return at once with a bash_id while the command goes on. Read its output with bash_output, stop it with kill_bash."}
          },
          "required": ["command"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement ForegroundSchema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "command":    {"type": "string", "description": "Shell command line to run."},
            "timeout_ms": {"type": "integer", "description": "Timeout in milliseconds (capped at 10 minutes).", "minimum": 0}
          },
          "required": ["command"],
          "additionalProperties": false
        }
        """);

    // What a result has at most, in characters. (Go: bashMaxOutputBytes)
    internal const int MaxOutput = 30_000;

    /// <summary>Dir is the working directory for commands. Empty uses the process CWD.</summary>
    public string Dir { get; init; } = "";

    /// <summary>Shell is the interpreter path. Empty means ResolveShell().</summary>
    public string Shell { get; init; } = "";

    /// <summary>
    /// WaitDelay bounds how long to keep reading output after the shell has
    /// exited (or been killed). Go: exec.Cmd.WaitDelay.
    /// </summary>
    public TimeSpan WaitDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// HiddenEnvironment names variables that commands must not inherit, such as
    /// the API key this process uses to reach the model: commands are written by
    /// the model, and it has no business reading it (33.1). Everything else is
    /// inherited, because the user's own tools rely on it.
    /// </summary>
    public IReadOnlyCollection<string> HiddenEnvironment { get; init; } = [];

    /// <summary>Where commands go that run in the background. Null: there are none.</summary>
    public BashJobs? Jobs { get; init; }

    /// <summary>StartGrace is how long a background command is watched, to report one that fails at once.</summary>
    internal TimeSpan StartGrace { get; init; } = TimeSpan.FromMilliseconds(500);

    // ShellResolver finds the default shell; tests replace it.
    internal Func<string?> ShellResolver { get; init; } = ResolveShell;

    /// <inheritdoc/>
    public string Name => "bash";

    /// <inheritdoc/>
    public string Description =>
        "Run a shell command, streaming stdout/stderr. Supports a timeout " +
        "and cancellation. A non-zero exit code is reported as an error. " +
        "Long output loses its middle: filter it, or write it to a file. " +
        (Jobs is null ? "A command must end by itself: do not start a server or a watcher."
            : "Set run_in_background for a command that does not end by itself, such as a server or a watcher; do not use \"&\" for that. " +
                "It is stopped when this program ends.");

    /// <inheritdoc/>
    public JsonElement Schema => Jobs is null ? ForegroundSchema : SchemaElement;

    /// <summary>
    /// WithoutJobs is this tool without background commands, for a sub-agent: it
    /// would be gone when its command ends, and nobody else knows of the command.
    /// </summary>
    public BashTool WithoutJobs() => new()
    {
        Dir = Dir, Shell = Shell, WaitDelay = WaitDelay, HiddenEnvironment = HiddenEnvironment, ShellResolver = ShellResolver,
    };

    /// <summary>Commands can have side effects → sequential.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    // BashArgs is the decoded argument shape for BashTool.
    private sealed record BashArgs(
        [property: JsonPropertyName("command")] string? Command,
        [property: JsonPropertyName("timeout_ms")] int TimeoutMs = 0,
        [property: JsonPropertyName("run_in_background")] bool RunInBackground = false);

    /// <summary>
    /// ResolveShell finds bash. Elsewhere it is just "bash" on PATH. On Windows a
    /// bare "bash" is unreliable: PATH often holds WindowsApps\bash.exe, a WSL
    /// app-execution alias (and System32\bash.exe on older systems), which is not
    /// the Git Bash users expect. So look for Git for Windows first. Returns null
    /// when no suitable bash is found.
    /// </summary>
    internal static string? ResolveShell() => ResolveShell(
        OperatingSystem.IsWindows(),
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe"),
        ],
        Environment.GetEnvironmentVariable("PATH"),
        File.Exists);

    // ResolveShell is the pure core of ResolveShell(): the platform, the known
    // install locations, PATH and the file check are all passed in.
    internal static string? ResolveShell(bool isWindows, IEnumerable<string> known, string? pathVariable, Func<string, bool> exists)
    {
        if (!isWindows)
        {
            return "bash";
        }
        foreach (var candidate in known)
        {
            if (exists(candidate))
            {
                return candidate;
            }
        }
        var path = (pathVariable ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        // git.exe on PATH (…\Git\cmd) → its bash in …\Git\bin.
        foreach (var dir in path)
        {
            if (exists(Path.Combine(dir, "git.exe"))
                && Path.GetFullPath(Path.Combine(dir, "..", "bin", "bash.exe")) is var bash
                && exists(bash))
            {
                return bash;
            }
        }
        // Any other bash.exe on PATH, except the WSL launchers.
        foreach (var dir in path)
        {
            var bash = Path.Combine(dir, "bash.exe");
            if (exists(bash)
                && !dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)
                && !dir.Contains("System32", StringComparison.OrdinalIgnoreCase))
            {
                return bash;
            }
        }
        return null;
    }

    /// <summary>
    /// ExecuteAsync runs the command, streaming the combined stdout/stderr via
    /// onUpdate as a growing snapshot.
    /// </summary>
    /// <exception cref="ArgumentException">The command is missing or the arguments are invalid.</exception>
    /// <exception cref="InvalidOperationException">No bash is found (Windows) or the shell cannot be started.</exception>
    /// <exception cref="BashCommandException">The command exited with a non-zero code.</exception>
    /// <exception cref="TimeoutException">The command ran past its timeout and was killed.</exception>
    /// <exception cref="OperationCanceledException">The call was cancelled and the command was killed.</exception>
    public async Task<AgentToolResult> ExecuteAsync(
        string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        BashArgs? a;
        try
        {
            a = args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<BashArgs>();
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
        if (string.IsNullOrEmpty(a?.Command))
        {
            throw new ArgumentException("command is required", nameof(args));
        }

        var timeout = a.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(a.TimeoutMs) : DefaultTimeout;
        if (timeout > MaxTimeout)
        {
            timeout = MaxTimeout;
        }

        var shell = Shell.Length > 0 ? Shell : ShellResolver() ?? throw new InvalidOperationException(
            "bash not found: install Git for Windows (https://git-scm.com/download/win), " +
            "or set BashTool.Shell to the path of a bash executable");
        var startInfo = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Dir,
        };
        // ArgumentList quotes each argument correctly; no hand-built command line.
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(a.Command);
        foreach (var name in HiddenEnvironment)
        {
            startInfo.Environment.Remove(name);
        }

        if (a.RunInBackground && Jobs is null)
        {
            throw new InvalidOperationException("run_in_background is not available here");
        }
        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            process.Dispose();
            throw new InvalidOperationException($"cannot start shell \"{shell}\": {e.Message}", e);
        }
        // Right after Start, before bash has had time to start anything.
        var group = OperatingSystem.IsWindows() ? ProcessJob.TryAssign(process, killOnClose: a.RunInBackground) : null;
        // No input: a command that reads stdin (e.g. a bare `cat`) sees EOF at
        // once instead of waiting forever (Go: Stdin = nil → os.DevNull).
        process.StandardInput.Close();
        if (a.RunInBackground)
        {
            var job = Jobs!.Add(a.Command, process, group, WaitDelay, a.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(a.TimeoutMs) : null);
            await BashJobArgs.WaitAsync(job, StartGrace, cancellationToken);
            return new([new TextContent($"started in the background as {job.Id}\n{job.Read()}")]) { Details = new BashJobDetails(job.Id, job.Status) };
        }
        using var ownsProcess = process;
        using var ownsGroup = group;

        var output = new OutputCollector(onUpdate);
        var pumps = Task.WhenAll(
            PumpAsync(process.StandardOutput.BaseStream, output.Append),
            PumpAsync(process.StandardError.BaseStream, output.Append));

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var stopped = false;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            Kill(process, group);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        // The pumps end at EOF, once every process holding the pipes is gone. A
        // background process (`cmd &`) can hold them long after the shell exits,
        // so read for at most WaitDelay more (Go: exec.Cmd.WaitDelay).
        var drained = await Task.WhenAny(pumps, Task.Delay(WaitDelay, CancellationToken.None)) == pumps;
        var text = output.Detach();
        if (drained)
        {
            await pumps;
        }
        else
        {
            // The pumps finish on their own once the pipes close; their output no
            // longer reaches the caller.
            _ = pumps.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            text += $"\n[output still held open by a background process; stopped reading after {FormatDuration(WaitDelay)}]";
        }
        if (stopped)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"command canceled\n{text}", cancellationToken);
            }
            throw new TimeoutException($"command timed out after {FormatDuration(timeout)}\n{text}");
        }
        if (process.ExitCode != 0)
        {
            throw new BashCommandException(process.ExitCode, text);
        }
        return new AgentToolResult([new TextContent(text)]) { Details = new BashDetails(0) };
    }

    // Kill ends the shell and everything it started: otherwise a child such as
    // `sleep` keeps running and keeps the output pipes open. On Windows the group (a
    // ProcessJob) also holds what Git Bash started while emulating fork, which the
    // process tree no longer links to bash.
    internal static void Kill(Process process, IDisposable? group)
    {
        if (OperatingSystem.IsWindows())
        {
            (group as ProcessJob)?.Terminate();
        }
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }

    // PumpAsync copies one stream until EOF. Each stream gets its own Decoder,
    // which keeps a multi-byte UTF-8 character that is split across two reads
    // intact instead of turning it into two U+FFFD.
    internal static Task PumpAsync(Stream stream, Action<char[], int> append) => Task.Run(async () =>
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        int read;
        while ((read = await stream.ReadAsync(bytes)) > 0)
        {
            append(chars, decoder.GetChars(bytes, 0, read, chars, 0, flush: false));
        }
        append(chars, decoder.GetChars(bytes, 0, 0, chars, 0, flush: true));
    });

    // FormatDuration prints like Go's time.Duration for the common cases
    // ("100ms", "2m0s") so messages match pigo's.
    internal static string FormatDuration(TimeSpan d) =>
        d < TimeSpan.FromSeconds(1) ? $"{(int)d.TotalMilliseconds}ms"
        : d < TimeSpan.FromMinutes(1) ? $"{d.TotalSeconds:0.###}s"
        : $"{(int)d.TotalMinutes}m{d.Seconds}s";

    // OutputCollector accumulates stdout and stderr and reports each growth as a
    // snapshot. Go: streamWriter. Of long output only the two ends are kept, also
    // while it comes: pigo keeps all of it until the command ends, and copies all of
    // it for each snapshot.
    private sealed class OutputCollector(ToolUpdateCallback? onUpdate)
    {
        private readonly Lock gate = new();
        private readonly StringBuilder head = new();
        private readonly StringBuilder tail = new();
        private int dropped;
        private bool detached;

        // Detach returns the output so far and drops anything that arrives later,
        // so onUpdate is never called after ExecuteAsync has returned.
        public string Detach()
        {
            lock (gate)
            {
                detached = true;
                return Text();
            }
        }

        private string Text() => dropped == 0 ? $"{head}{tail}" : TextCut.Join(head.ToString(), tail.ToString(), dropped);

        public void Append(char[] chars, int count)
        {
            if (count == 0)
            {
                return;
            }
            // onUpdate runs under the lock, so snapshots arrive in order: each one
            // extends the previous. (Go calls it after unlocking, so stdout's and
            // stderr's snapshots can arrive out of order.)
            lock (gate)
            {
                if (detached)
                {
                    return;
                }
                var toHead = Math.Min(count, MaxOutput / 2 - head.Length);
                head.Append(chars, 0, toHead);
                tail.Append(chars, toHead, count - toHead);
                var cut = Math.Max(0, tail.Length - MaxOutput / 2);
                tail.Remove(0, cut);
                dropped += cut;
                onUpdate?.Invoke(new AgentToolResult([new TextContent(Text())]));
            }
        }
    }
}
