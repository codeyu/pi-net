// JSON-RPC 2.0 with a program over its standard input and output, one message
// per line (#116; Go: internal/jsonrpc). Plugins and MCP servers speak it.
//
// Calls may overlap: each has a number, and the reply names it. One task reads
// and one writes, so nobody waits for anything but the reply to their own call.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;

namespace PiNet.AgentTool;

/// <summary>JsonRpcProgram is the program to start.</summary>
public sealed class JsonRpcProgram
{
    public required string Command { get; init; }

    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>The folder it runs in; empty means that of this process.</summary>
    public string Dir { get; init; } = "";

    /// <summary>
    /// Variables for it alone. It inherits the others, without those that look like
    /// a secret (<see cref="ChildEnvironment"/>), so a key it needs is given here.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Variables it must not inherit whatever they are called, such as one that config.toml names as a key.</summary>
    public IReadOnlyCollection<string> HiddenEnvironment { get; init; } = [];

    /// <summary>What to reply to a question of the program, by its method; null says that there is no such method.</summary>
    internal Func<string, object?> Answer { get; init; } = _ => null;

    /// <summary>The notification that tells the program that nobody waits for a reply any more, with its requestId; empty means that it is not told.</summary>
    internal string CancelMethod { get; init; } = "";

    /// <summary>How many characters one message may have. Without a limit a broken program could fill the memory.</summary>
    internal int MaxLine { get; init; } = 16 * 1024 * 1024;

    /// <summary>How long it may take to end by itself once its input has ended.</summary>
    internal TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>JsonRpcException is an error the other side answered with. The connection still works.</summary>
public sealed class JsonRpcException(int code, string message, JsonElement? details = null) : Exception($"{message} (code {code})")
{
    public int Code { get; } = code;

    /// <summary>What the other side added for programs ("data").</summary>
    public JsonElement? Details { get; } = details;
}

/// <summary>JsonRpcClosedException says that there is nobody to talk to any more, and why.</summary>
public sealed class JsonRpcClosedException(string message) : Exception(message);

/// <summary>JsonRpcClient is one running program and the calls to it. It is safe to use from several tasks.</summary>
public sealed class JsonRpcClient : IAsyncDisposable
{
    private const int MethodNotFound = -32601;

    // How much of the program's error output an error message quotes.
    private const int MaxErrorOutput = 2000;

    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly JsonRpcProgram _program;
    private readonly Process _process;
    private readonly IDisposable? _group;
    private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly StringBuilder _errorOutput = new();
    private readonly Task _reading, _writing, _readingErrors;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _waiting = [];
    private long _lastId;
    private JsonRpcClosedException? _closed;
    private Task? _disposing;

    private JsonRpcClient(JsonRpcProgram program, Process process, IDisposable? group)
    {
        (_program, _process, _group) = (program, process, group);
        _readingErrors = BashTool.PumpAsync(process.StandardError.BaseStream, KeepErrorOutput);
        _writing = Task.Run(WriteAsync);
        _reading = Task.Run(ReadAsync);
    }

    /// <summary>Whether there is nobody to talk to any more.</summary>
    public bool IsClosed
    {
        get
        {
            lock (_lock)
            {
                return _closed is not null;
            }
        }
    }

    /// <summary>How many calls have no reply yet.</summary>
    internal int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _waiting.Count;
            }
        }
    }

    /// <summary>Start runs the program. Dispose ends it.</summary>
    /// <exception cref="InvalidOperationException">It cannot be started.</exception>
    public static JsonRpcClient Start(JsonRpcProgram program)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = program.Dir,
        };
        ChildEnvironment.Clean(info.Environment);
        foreach (var name in program.HiddenEnvironment)
        {
            info.Environment.Remove(name);
        }
        foreach (var (name, value) in program.Environment)
        {
            info.Environment[name] = value;
        }
        info.Environment.TryGetValue("PATH", out var path);
        ProgramPath.Use(info, ProgramPath.Find(program.Command, path)
            ?? throw new InvalidOperationException($"cannot start \"{program.Command}\": there is no such program"), program.Args);
        var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            process.Dispose();
            throw new InvalidOperationException($"cannot start \"{program.Command}\": {e.Message}", e);
        }
        return new(program, process, OperatingSystem.IsWindows() ? ProcessJob.TryAssign(process, killOnClose: true) : null);
    }

    /// <summary>
    /// CallAsync sends a request and waits for the reply to it. Cancelling stops the
    /// waiting at once; the program is told if there is a CancelMethod, and its late reply is dropped.
    /// </summary>
    /// <exception cref="JsonRpcException">The program answered with an error.</exception>
    /// <exception cref="JsonRpcClosedException">The program has ended, or ends before it answers.</exception>
    public async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken cancellationToken, bool tellCancelled = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id;
        lock (_lock)
        {
            if (_closed is not null)
            {
                throw new JsonRpcClosedException(_closed.Message);
            }
            _waiting[id = ++_lastId] = reply;
        }
        try
        {
            Send(Message(("id", id), ("method", method), ("params", parameters)));
            return await reply.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (tellCancelled && _program.CancelMethod.Length > 0)
        {
            Notify(_program.CancelMethod, new { requestId = id });
            throw;
        }
        finally
        {
            lock (_lock)
            {
                _waiting.Remove(id);
            }
        }
    }

    /// <summary>Notify sends a message that gets no reply. Nobody learns whether it arrived.</summary>
    public void Notify(string method, object? parameters) => Send(Message(("method", method), ("params", parameters)));

    // params is left out when there are none: null is not allowed there.
    private static Dictionary<string, object?> Message(params ReadOnlySpan<(string Name, object? Value)> parts)
    {
        var message = new Dictionary<string, object?> { ["jsonrpc"] = "2.0" };
        foreach (var (name, value) in parts)
        {
            if (value is not null)
            {
                message[name] = value;
            }
        }
        return message;
    }

    // Send only puts the message in line. A program that does not read its input
    // would block whoever writes, and cancelling a write in the middle would leave
    // half a message, after which nothing can be understood.
    private void Send(Dictionary<string, object?> message) =>
        _outbox.Writer.TryWrite([.. JsonSerializer.SerializeToUtf8Bytes(message, Options), (byte)'\n']);

    private async Task WriteAsync()
    {
        var input = _process.StandardInput.BaseStream;
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync())
            {
                await input.WriteAsync(message);
            }
            input.Close(); // the sign for the program to end
        }
        catch (IOException)
        {
            // The program is gone; the reader finds out why.
        }
    }

    private async Task ReadAsync()
    {
        var why = "";
        try
        {
            using var output = new StreamReader(_process.StandardOutput.BaseStream, new UTF8Encoding(false));
            var line = new StringBuilder();
            var buffer = new char[8192];
            for (int read; why.Length == 0 && (read = await output.ReadAsync(buffer)) > 0;)
            {
                var rest = buffer.AsMemory(0, read);
                for (int end; (end = rest.Span.IndexOf('\n')) >= 0; rest = rest[(end + 1)..])
                {
                    Receive(line.Append(rest.Span[..end]).ToString());
                    line.Clear();
                }
                if (line.Append(rest.Span).Length > _program.MaxLine)
                {
                    why = $"sent a message of more than {_program.MaxLine} characters";
                }
            }
        }
        catch (IOException)
        {
        }
        if (why.Length == 0)
        {
            // Its output has ended; usually it has too, and has said why.
            var ended = Task.WhenAll(_process.WaitForExitAsync(), _readingErrors);
            await Task.WhenAny(ended, Task.Delay(500));
            why = _process.HasExited ? $"has ended with code {_process.ExitCode}" : "has closed its output";
        }
        lock (_errorOutput)
        {
            Close(why + (_errorOutput.ToString().Trim() is { Length: > 0 } said ? ": " + said : ""));
        }
    }

    private void Receive(string line)
    {
        JsonElement message;
        try
        {
            using var document = JsonDocument.Parse(line);
            message = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return; // Some libraries print to the standard output; it is not for us.
        }
        if (message.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var hasId = message.TryGetProperty("id", out var id);
        // Before anything else, whether it is a question: the program counts its own
        // questions, so they have the same numbers as ours. (pigo takes a question
        // for the reply to its call with that number, and returns null.)
        if (message.TryGetProperty("method", out var method))
        {
            if (hasId)
            {
                // It waits for a reply, so it gets one.
                Send(method.ValueKind == JsonValueKind.String && _program.Answer(method.GetString()!) is { } known ? Message(("id", id), ("result", known)) :
                    Message(("id", id), ("error", new { code = MethodNotFound, message = $"method not found: {method}" })));
            }
            return;
        }
        TaskCompletionSource<JsonElement>? call = null;
        lock (_lock)
        {
            if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number))
            {
                _waiting.Remove(number, out call);
            }
        }
        if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var value) ? value : 0;
            var text = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "error";
            call?.TrySetException(new JsonRpcException(code, text, error.TryGetProperty("data", out var data) ? data : null));
        }
        else if (message.TryGetProperty("result", out var result))
        {
            call?.TrySetResult(result);
        }
        else
        {
            call?.TrySetException(new JsonRpcException(0, "the reply has neither a result nor an error"));
        }
    }

    private void KeepErrorOutput(char[] chars, int count)
    {
        lock (_errorOutput)
        {
            _errorOutput.Append(chars, 0, count);
            if (_errorOutput.Length > MaxErrorOutput)
            {
                _errorOutput.Remove(0, _errorOutput.Length - MaxErrorOutput); // the end says why it failed
            }
        }
    }

    // Close ends all calls. The first reason is the true one.
    private void Close(string why)
    {
        List<TaskCompletionSource<JsonElement>> left;
        lock (_lock)
        {
            _closed ??= new($"\"{Path.GetFileName(_program.Command)}\" {why}");
            left = [.. _waiting.Values];
            _waiting.Clear();
        }
        foreach (var call in left)
        {
            call.TrySetException(new JsonRpcClosedException(_closed.Message));
        }
        _outbox.Writer.TryComplete();
    }

    /// <summary>DisposeAsync ends the program: first by ending its input, then, if it does not go, by force.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            _disposing ??= EndAsync();
        }
        return new(_disposing);
    }

    private async Task EndAsync()
    {
        await Task.Yield(); // out of the lock
        Close("was closed");
        await Task.WhenAny(_process.WaitForExitAsync(), Task.Delay(_program.Grace));
        // Also when it has ended: on Windows this finds what it has left behind.
        BashTool.Kill(_process, _group);
        // Something that got away can hold the pipes open for ever.
        await Task.WhenAny(Task.WhenAll(_reading, _writing, _readingErrors), Task.Delay(_program.Grace));
        _group?.Dispose();
        _process.Dispose();
    }
}
