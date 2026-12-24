// Commands that run in the background (Go: bash_background.go and bash_control.go): a
// server or a watcher goes on while the agent works. bash starts one, bash_output reads
// what it has written since, kill_bash stops it.
//
// None outlives pinet. (pigo stops them when its REPL ends, but not when its TUI or a
// "-p" run does.)

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.AgentTool;

/// <summary>BashJob is one background command.</summary>
public sealed class BashJob
{
    // What is kept of output nobody has read. A server can write for days. (pigo keeps
    // all of it, also what was read.)
    internal const int MaxUnread = 30_000;

    private readonly Process _process;
    private readonly IDisposable? _group; // on Windows a ProcessJob: all that the command started
    private readonly Lock _lock = new();
    private readonly StringBuilder _unread = new();
    private int _dropped;
    private bool _stopped;
    private bool _endSeen;
    private int? _exitCode;

    internal BashJob(string id, string command, Process process, IDisposable? group, TimeSpan waitDelay, TimeSpan? timeout)
    {
        (Id, Command, _process, _group) = (id, command, process, group);
        Ended = Task.Run(() => FollowAsync(waitDelay));
        if (timeout is { } limit)
        {
            _ = Task.Delay(limit).ContinueWith(_ => Stop(), TaskScheduler.Default);
        }
    }

    public string Id { get; }

    public string Command { get; }

    public DateTime StartedAt { get; } = DateTime.Now;

    /// <summary>Ended completes when the command has ended and its output is here.</summary>
    public Task Ended { get; }

    /// <summary>Status is "running", "stopped", or "exited with code N".</summary>
    public string Status
    {
        get
        {
            lock (_lock)
            {
                return _exitCode is not { } code ? "running" : _stopped ? "stopped"
                    : "exited with code " + code.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// Read returns what came since the last Read, and the status. While the command
    /// runs it gives whole lines only: half a key at the end of one result and half at
    /// the beginning of the next would not be recognized as a secret.
    /// </summary>
    public string Read()
    {
        lock (_lock)
        {
            var text = _unread.ToString();
            var end = _exitCode is null ? text.LastIndexOf('\n') + 1 : text.Length;
            _unread.Remove(0, end);
            _endSeen = _exitCode is not null;
            var b = new StringBuilder();
            if (_dropped > 0)
            {
                b.Append(CultureInfo.InvariantCulture, $"[{_dropped} characters left out]\n");
                _dropped = 0;
            }
            b.Append(text.AsSpan(0, end).TrimEnd('\n'));
            return b.Append(b.Length > 0 ? "\n" : "").Append($"[{Id}: {Status}]").ToString();
        }
    }

    /// <summary>TakeEnd is true once: when the command has ended and Read has not said so yet.</summary>
    public bool TakeEnd()
    {
        lock (_lock)
        {
            return _exitCode is not null && !_endSeen && (_endSeen = true);
        }
    }

    /// <summary>Stop ends the command and all it started. False when it had ended already.</summary>
    public bool Stop()
    {
        lock (_lock)
        {
            if (_exitCode is not null)
            {
                return false;
            }
            _stopped = true;
        }
        BashTool.Kill(_process, _group);
        return true;
    }

    // Release also ends what a command left running after its own end ("server &").
    // Where there is no ProcessJob, that is not known.
    internal void Release()
    {
        Stop();
        _group?.Dispose();
    }

    private async Task FollowAsync(TimeSpan waitDelay)
    {
        var pumps = Task.WhenAll(
            BashTool.PumpAsync(_process.StandardOutput.BaseStream, Append), BashTool.PumpAsync(_process.StandardError.BaseStream, Append));
        await _process.WaitForExitAsync();
        // As in BashTool: something it left running can hold the pipes open.
        await Task.WhenAny(pumps, Task.Delay(waitDelay));
        _ = pumps.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        lock (_lock)
        {
            _exitCode = _process.ExitCode;
        }
    }

    private void Append(char[] chars, int count)
    {
        lock (_lock)
        {
            _unread.Append(chars, 0, count);
            if (_unread.Length > MaxUnread)
            {
                // The end says what is wrong now. Cut at a line, if there is one.
                var text = _unread.ToString();
                var cut = text.Length - MaxUnread;
                cut = text.IndexOf('\n', cut - 1) is var line and >= 0 && line + 1 < text.Length ? line + 1 : cut;
                _unread.Remove(0, cut);
                _dropped += cut;
            }
        }
    }
}

/// <summary>BashJobs are the background commands of one pinet. Dispose stops them.</summary>
public sealed class BashJobs : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<BashJob> _all = [];

    /// <summary>All commands, also those that have ended, the oldest first.</summary>
    public IReadOnlyList<BashJob> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _all];
            }
        }
    }

    /// <summary>Find returns the command with this id.</summary>
    /// <exception cref="ArgumentException">There is none.</exception>
    public BashJob Find(string? id) =>
        All.FirstOrDefault(j => j.Id == id) ?? throw new ArgumentException(
            $"no background command \"{id}\"" + (All.Count > 0 ? $" (there are: {string.Join(", ", All.Select(j => j.Id))})" : ""));

    internal BashJob Add(string command, Process process, IDisposable? group, TimeSpan waitDelay, TimeSpan? timeout)
    {
        lock (_lock)
        {
            var job = new BashJob($"bash_{_all.Count + 1}", command, process, group, waitDelay, timeout);
            _all.Add(job);
            return job;
        }
    }

    public void Dispose()
    {
        foreach (var job in All)
        {
            job.Release();
        }
    }
}

/// <summary>BashJobDetails is the structured Details of a call about a background command.</summary>
public sealed record BashJobDetails(
    [property: JsonPropertyName("bash_id")] string BashId,
    [property: JsonPropertyName("status")] string Status);

/// <summary>BashOutputTool reads the new output of a background command.</summary>
public sealed class BashOutputTool(BashJobs jobs) : IAgentTool
{
    internal const int MaxWaitMs = 60_000;

    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "bash_id": {"type": "string", "description": "The bash_id returned by a background bash call."},
            "wait_ms": {"type": "integer", "description": "First wait until the command ends, but at most this long (up to 60000). Without it, returns at once.", "minimum": 0}
          },
          "required": ["bash_id"],
          "additionalProperties": false
        }
        """);

    /// <inheritdoc/>
    public string Name => "bash_output";

    /// <inheritdoc/>
    public string Description =>
        "Read the output a background command has written since the last read, and whether it is still running. " +
        "To wait for it, set wait_ms instead of calling again and again.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <inheritdoc/>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

    /// <inheritdoc/>
    public async Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var a = BashJobArgs.Read(args);
        var job = jobs.Find(a.BashId);
        await BashJobArgs.WaitAsync(job, TimeSpan.FromMilliseconds(Math.Clamp(a.WaitMs, 0, MaxWaitMs)), cancellationToken);
        return new([new TextContent(job.Read())]) { Details = new BashJobDetails(job.Id, job.Status) };
    }
}

/// <summary>KillBashTool stops a background command.</summary>
public sealed class KillBashTool(BashJobs jobs) : IAgentTool
{
    private static readonly JsonElement SchemaElement = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "bash_id": {"type": "string", "description": "The bash_id returned by a background bash call."}
          },
          "required": ["bash_id"],
          "additionalProperties": false
        }
        """);

    /// <inheritdoc/>
    public string Name => "kill_bash";

    /// <inheritdoc/>
    public string Description => "Stop a background command and everything it started. Returns the output that was not read yet.";

    /// <inheritdoc/>
    public JsonElement Schema => SchemaElement;

    /// <inheritdoc/>
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    /// <inheritdoc/>
    public async Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken)
    {
        var job = jobs.Find(BashJobArgs.Read(args).BashId);
        if (job.Stop())
        {
            await BashJobArgs.WaitAsync(job, TimeSpan.FromSeconds(5), cancellationToken); // for the last of its output
        }
        return new([new TextContent(job.Read())]) { Details = new BashJobDetails(job.Id, job.Status) };
    }
}

// The arguments of both tools.
internal sealed record BashJobArgs(
    [property: JsonPropertyName("bash_id")] string? BashId,
    [property: JsonPropertyName("wait_ms")] int WaitMs = 0)
{
    internal static BashJobArgs Read(JsonElement args)
    {
        try
        {
            return (args.ValueKind == JsonValueKind.Undefined ? null : args.Deserialize<BashJobArgs>()) is { BashId: not null } a ? a
                : throw new ArgumentException("bash_id is required", nameof(args));
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid arguments: {e.Message}", nameof(args), e);
        }
    }

    /// <summary>WaitAsync waits for the end of job, but not longer than limit.</summary>
    internal static async Task WaitAsync(BashJob job, TimeSpan limit, CancellationToken cancellationToken)
    {
        await Task.WhenAny(job.Ended, Task.Delay(limit, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
