// This file implements the bash tool (US-018): run a shell command, streaming
// stdout/stderr back as tool_execution_update partials, honoring a timeout and
// cancellation (which kills the whole process tree). A non-zero exit is
// surfaced as an error whose message carries the captured output.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Agent;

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
/// on ResolveShell).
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
            "timeout_ms": {"type": "integer", "description": "Timeout in milliseconds (capped at 10 minutes).", "minimum": 0}
          },
          "required": ["command"],
          "additionalProperties": false
        }
        """);

    /// <summary>Dir is the working directory for commands. Empty uses the process CWD.</summary>
    public string Dir { get; init; } = "";

    /// <summary>Shell is the interpreter path. Empty means ResolveShell().</summary>
    public string Shell { get; init; } = "";

    /// <inheritdoc/>
    public string Name => "bash";

    /// <inheritdoc/>
    public string Description =>
        "Run a shell command, streaming stdout/stderr. Supports a timeout " +
        "and cancellation. A non-zero exit code is reported as an error.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <summary>Commands can have side effects → sequential.</summary>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    // BashArgs is the decoded argument shape for BashTool.
    private sealed record BashArgs(
        [property: JsonPropertyName("command")] string? Command,
        [property: JsonPropertyName("timeout_ms")] int TimeoutMs = 0);

    /// <summary>
    /// ResolveShell finds bash. Elsewhere it is just "bash" on PATH. On Windows a
    /// bare "bash" is unreliable: PATH often holds WindowsApps\bash.exe, a WSL
    /// app-execution alias (and System32\bash.exe on older systems), which is not
    /// the Git Bash users expect. So look for Git for Windows first. Returns null
    /// when no suitable bash is found.
    /// </summary>
    internal static string? ResolveShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "bash";
        }
        string[] known =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe"),
        ];
        foreach (var candidate in known)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        // git.exe on PATH (…\Git\cmd) → its bash in …\Git\bin.
        foreach (var dir in path)
        {
            if (File.Exists(Path.Combine(dir, "git.exe"))
                && Path.GetFullPath(Path.Combine(dir, "..", "bin", "bash.exe")) is var bash
                && File.Exists(bash))
            {
                return bash;
            }
        }
        // Any other bash.exe on PATH, except the WSL launchers.
        foreach (var dir in path)
        {
            var bash = Path.Combine(dir, "bash.exe");
            if (File.Exists(bash)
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
    /// <exception cref="InvalidOperationException">The shell cannot be started.</exception>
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

        var shell = Shell.Length > 0 ? Shell : ResolveShell() ?? "bash";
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

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException($"cannot start shell \"{shell}\": {e.Message}", e);
        }
        // No input: a command that reads stdin (e.g. a bare `cat`) sees EOF at
        // once instead of waiting forever (Go: Stdin = nil → os.DevNull).
        process.StandardInput.Close();

        var output = new OutputCollector(onUpdate);
        var pumps = Task.WhenAll(
            output.PumpAsync(process.StandardOutput.BaseStream),
            output.PumpAsync(process.StandardError.BaseStream));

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
            // Kill the shell and everything it started: otherwise a child such as
            // `sleep` keeps running and keeps the output pipes open.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }
        // The pumps end at EOF, once every process holding the pipes is gone.
        await pumps;
        await process.WaitForExitAsync(CancellationToken.None);

        var text = output.Text;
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

    // FormatDuration prints like Go's time.Duration for the common cases
    // ("100ms", "2m0s") so messages match pigo's.
    internal static string FormatDuration(TimeSpan d) =>
        d < TimeSpan.FromSeconds(1) ? $"{(int)d.TotalMilliseconds}ms"
        : d < TimeSpan.FromMinutes(1) ? $"{d.TotalSeconds:0.###}s"
        : $"{(int)d.TotalMinutes}m{d.Seconds}s";

    // OutputCollector accumulates stdout and stderr into one buffer and reports
    // each growth as a snapshot. Go: streamWriter.
    private sealed class OutputCollector(ToolUpdateCallback? onUpdate)
    {
        private readonly Lock gate = new();
        private readonly StringBuilder combined = new();

        public string Text
        {
            get
            {
                lock (gate)
                {
                    return combined.ToString();
                }
            }
        }

        // PumpAsync copies one stream until EOF. Each stream gets its own Decoder,
        // which keeps a multi-byte UTF-8 character that is split across two reads
        // intact instead of turning it into two U+FFFD.
        public Task PumpAsync(Stream stream) => Task.Run(async () =>
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[4096];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            int read;
            while ((read = await stream.ReadAsync(bytes)) > 0)
            {
                Append(chars, decoder.GetChars(bytes, 0, read, chars, 0, flush: false));
            }
            Append(chars, decoder.GetChars(bytes, 0, 0, chars, 0, flush: true));
        });

        private void Append(char[] chars, int count)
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
                combined.Append(chars, 0, count);
                onUpdate?.Invoke(new AgentToolResult([new TextContent(combined.ToString())]));
            }
        }
    }
}
