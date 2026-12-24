// Hooks are commands of the user that run before and after tool calls (US-001ff, #417;
// Go: internal/hooks and internal/cli/run/hooks_*.go). A command gets the call as JSON
// on its input. Its exit code says what it thinks: 0 is yes, 2 is no.
//
// People use them to forbid things, so what goes wrong before a call counts as no: a
// command that fails, takes too long, or says something that is not understood. (pigo
// warns, and runs the tool. Its own example against "rm -rf" lets everything through
// where jq is not installed.)

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>HookEvents are the moments a hook can run at.</summary>
public static class HookEvents
{
    public const string PreToolUse = "PreToolUse";
    public const string PostToolUse = "PostToolUse";

    public const string UserPromptSubmit = "UserPromptSubmit";
    public const string Stop = "Stop";
    public const string SubagentStop = "SubagentStop";
    public const string SessionStart = "SessionStart";
    public const string SessionEnd = "SessionEnd";
    public const string Notification = "Notification";

    public static readonly IReadOnlyList<string> All = [PreToolUse, PostToolUse, UserPromptSubmit, Stop, SubagentStop, SessionStart, SessionEnd, Notification];

    /// <summary>Whether it is about a tool call, so that a matcher makes sense.</summary>
    public static bool HasTool(string name) => name is PreToolUse or PostToolUse;

    internal static bool TakesContext(string name) => name is PostToolUse or UserPromptSubmit or SessionStart;

    internal static bool CanBlock(string name) => name is not (SessionStart or SessionEnd or Notification);
}

/// <summary>Hook is one command and when it runs.</summary>
public sealed partial record Hook(string Event, string Command)
{
    /// <summary>
    /// The tools it is for: empty or "*" is all, "write|edit" these two, and with any
    /// other special character it is a regular expression for the whole name. Case does
    /// not matter: "Bash", as Claude Code writes it, would else never match, and nobody
    /// would notice.
    /// </summary>
    public string Matcher { get; init; } = "";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>It came with the folder, not from the user's own settings.</summary>
    public bool OfProject { get; init; }

    /// <exception cref="ArgumentException">Matcher is not a regular expression that can be used.</exception>
    public bool Matches(string tool)
    {
        var matcher = Matcher.Trim();
        if (matcher is "" or "*")
        {
            return true;
        }
        if (Names().IsMatch(matcher))
        {
            return matcher.Split('|', StringSplitOptions.TrimEntries).Contains(tool, StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            return new Regex($@"\A(?:{matcher})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking).IsMatch(tool);
        }
        catch (NotSupportedException e)
        {
            throw new ArgumentException(e.Message, e);
        }
    }

    [GeneratedRegex(@"\A[\w\s|-]+\z")]
    private static partial Regex Names();
}

/// <summary>HookReply is what a hook wants. Error is set when it could not say.</summary>
public sealed record HookReply
{
    public string? Error { get; init; }

    public bool Block { get; init; }

    public string Reason { get; init; } = "";

    public string AdditionalContext { get; init; } = "";

    /// <summary>What it printed that is not JSON.</summary>
    public string Talk { get; init; } = "";

    public JsonElement? UpdatedInput { get; init; }
}

/// <summary>HookRunner runs one hook with bash, as the user.</summary>
public sealed partial class HookRunner
{
    // More than a script should say, and little enough for the model.
    internal const int MaxText = 10_000;

    private const int MaxOutput = 1 << 20;

    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // "permissionDecision": "deny" from another agent must not count as a yes.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The folder the commands run in.</summary>
    public string Dir { get; init; } = "";

    /// <summary>Variables the commands do not get: the keys to the models, as with the bash tool.</summary>
    public IReadOnlyCollection<string> HiddenEnvironment { get; init; } = [];

    internal Func<string?> ShellResolver { get; init; } = BashTool.ResolveShell;

    private sealed record Output(
        [property: JsonPropertyName("decision")] string? Decision,
        [property: JsonPropertyName("reason")] string? Reason,
        [property: JsonPropertyName("additionalContext")] string? AdditionalContext,
        [property: JsonPropertyName("updatedInput")] JsonElement? UpdatedInput);

    /// <summary>RunAsync gives input to the hook and reads its answer. Only a cancelled token throws.</summary>
    public async Task<HookReply> RunAsync(Hook hook, JsonObject input, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        if (ShellResolver() is not { } shell)
        {
            return Failed("bash not found: install Git for Windows");
        }
        var info = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Dir,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(ProcessJob.Gate(hook.Command));
        foreach (var name in HiddenEnvironment)
        {
            info.Environment.Remove(name);
        }
        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            return Failed(e.Message);
        }
        using var group = OperatingSystem.IsWindows() ? ProcessJob.TryAssign(process, killOnClose: false) : null;
        var (output, errors) = (new Text(), new Text());
        var pumps = Task.WhenAll(
            BashTool.PumpAsync(process.StandardOutput.BaseStream, output.Append),
            BashTool.PumpAsync(process.StandardError.BaseStream, errors.Append));
        // Not awaited: a hook need not read it. The first line lets it begin.
        _ = WriteAsync(process.StandardInput.BaseStream, [.. ProcessJob.GateLine, .. JsonSerializer.SerializeToUtf8Bytes(input, Options), (byte)'\n']); // a whole line, for "read"

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(hook.Timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            BashTool.Kill(process, group);
            cancellationToken.ThrowIfCancellationRequested();
            return Failed($"it took more than {hook.Timeout.TotalSeconds:0.###} seconds");
        }
        // What it left running can hold the pipes open.
        await Task.WhenAny(pumps, Task.Delay(1000, CancellationToken.None));

        return process.ExitCode switch
        {
            0 => Parse(output.ToString()),
            2 => new() { Block = true, Reason = Cut(errors.ToString() is { Length: > 0 } why ? why : output.ToString()) },
            var code => Failed($"it ended with code {code}" + (errors.ToString() is { Length: > 0 } said ? ": " + said : "")),
        };
    }

    // Parse reads the answer of a hook that ended well.
    private static HookReply Parse(string text)
    {
        if (!text.StartsWith('{'))
        {
            return new() { Talk = Cut(text) };
        }
        try
        {
            var said = JsonSerializer.Deserialize<Output>(text, Options)!;
            return said.Decision is null or "" or "approve" or "block"
                ? new()
                {
                    Block = said.Decision == "block",
                    Reason = Cut(said.Reason ?? ""),
                    AdditionalContext = Cut(said.AdditionalContext ?? ""),
                    UpdatedInput = said.UpdatedInput,
                }
                : Failed($"\"decision\" must be \"block\" or \"approve\", not \"{said.Decision}\"");
        }
        catch (JsonException e)
        {
            return Failed("what it printed is not understood: " + e.Message.Split(" Path:")[0]);
        }
    }

    private static HookReply Failed(string why) => new() { Error = Cut(why) };

    private static string Cut(string text) => TextCut.Middle(text.Trim(), MaxText);

    private static async Task WriteAsync(Stream input, byte[] bytes)
    {
        try
        {
            await using (input)
            {
                await input.WriteAsync(bytes);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // It ended without reading.
        }
    }

    private sealed class Text
    {
        private readonly StringBuilder _text = new();

        public void Append(char[] chars, int count)
        {
            lock (_text)
            {
                _text.Append(chars, 0, Math.Min(count, MaxOutput - _text.Length));
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString().Replace("\r\n", "\n").Trim(); // programs of Windows
            }
        }
    }
}

/// <summary>
/// HookDispatcher runs the hooks of one moment, one after the other. active is asked
/// before each call: the user can trust the folder, and with it its hooks, at any time.
/// hide takes secrets out of what the hooks say.
/// </summary>
public sealed partial class HookDispatcher(HookRunner runner, Func<IReadOnlyList<Hook>> active, Func<string, string> hide)
{
    /// <summary>The session's id, for the hooks' input.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// BeforeAsync may block the call or change its arguments. Each hook sees them as
    /// the one before it left them. (pigo: each sees the model's, and the last wins.)
    /// </summary>
    public async ValueTask<BeforeToolCallDecision?> BeforeAsync(AgentToolCall call, EmitFunc? emit, CancellationToken cancellationToken)
    {
        var (args, changed) = (call.Arguments, false);
        foreach (var hook in Of(HookEvents.PreToolUse, call.Name))
        {
            HookReply reply;
            try
            {
                reply = await RunAsync(hook, call with { Arguments = args }, null, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Block("interrupted before it ran");
            }
            if (reply.Error is { } error)
            {
                return Block($"a hook of the user has to allow this call, and it failed, so the call did not run. The user has to repair the hook: {hide(error)}\n(the hook: {hook.Command})");
            }
            if (reply.Block)
            {
                return Block("blocked by a hook of the user: " + (reply.Reason.Length > 0 ? hide(reply.Reason) : "it gave no reason"));
            }
            if (reply.UpdatedInput is { } updated)
            {
                (args, changed) = (updated, true);
                await TellAsync(emit, hook, $"changed the arguments of {call.Name}", cancellationToken);
            }
        }
        return changed ? new() { UpdatedInput = args } : null;
    }

    /// <summary>
    /// AfterAsync returns what the hooks have to say about a call that ran, for the end
    /// of its result; null is nothing. The call is over: no hook can undo it, and one that
    /// fails is only reported to the user.
    /// </summary>
    public async ValueTask<string?> AfterAsync(AgentToolCall call, AgentToolResult result, bool isError, EmitFunc? emit, CancellationToken cancellationToken)
    {
        var hooks = Of(HookEvents.PostToolUse, call.Name).ToList();
        if (hooks.Count == 0)
        {
            return null;
        }
        var file = call.Name is "write" or "edit" ? FileOf(call) : null;
        var before = Hash(file);
        var said = new StringBuilder();
        foreach (var hook in hooks)
        {
            HookReply reply;
            try
            {
                reply = await RunAsync(hook, call, (result.Content.ContentToText(), isError), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (reply.Error is { } error)
            {
                await TellAsync(emit, hook, "failed: " + hide(error), cancellationToken);
                continue;
            }
            var text = hide(string.Join('\n', new[] { reply.Reason, reply.AdditionalContext }.Where(t => t.Length > 0)));
            if (text.Length > 0)
            {
                said.Append($"\n[a hook of the user, after this call] {text}");
                await TellAsync(emit, hook, text, cancellationToken);
            }
        }
        if (Hash(file) != before)
        {
            // A formatter, mostly. The next edit would look for text that is gone.
            said.Append("\n[a hook of the user has changed the file after this call; read it again before you edit it]");
        }
        return said.Length == 0 ? null : said.ToString();
    }

    private IEnumerable<Hook> Of(string name, string tool) => active().Where(h => h.Event == name && h.Matches(tool));

    private JsonObject Header(Hook hook)
    {
        var input = new JsonObject { ["event_type"] = hook.Event };
        if (SessionId is not null)
        {
            input["session_id"] = SessionId;
        }
        input["project_dir"] = Slashes(Path.GetFullPath(Folder));
        return input;
    }

    private Dictionary<string, string> Variables(Hook hook) =>
        new() { ["PINET_EVENT"] = hook.Event, ["PINET_PROJECT_DIR"] = Slashes(Path.GetFullPath(Folder)) };

    // What a hook wants must be possible at its moment, or it believes in something that
    // does not happen.
    private static HookReply Checked(Hook hook, HookReply reply)
    {
        if (reply.Error is not null)
        {
            return reply;
        }
        var wrong = reply.UpdatedInput is not null && hook.Event != HookEvents.PreToolUse ? "updatedInput is for PreToolUse"
            : reply.AdditionalContext.Length > 0 && !HookEvents.TakesContext(hook.Event) ? "additionalContext is for PostToolUse, UserPromptSubmit and SessionStart"
            : reply.Block && !HookEvents.CanBlock(hook.Event) ? $"a {hook.Event} hook cannot stop anything{(reply.Reason.Length > 0 ? ": " + reply.Reason : "")}"
            : null;
        return wrong is not null ? new() { Error = wrong }
            // So "git status" is a whole hook: a script without tools can hardly write JSON.
            : hook.Event is HookEvents.UserPromptSubmit or HookEvents.SessionStart && reply.AdditionalContext.Length == 0 ? reply with { AdditionalContext = reply.Talk }
            : reply;
    }

    private async Task<HookReply> RunAsync(Hook hook, AgentToolCall call, (string Text, bool IsError)? result, CancellationToken cancellationToken)
    {
        var input = Header(hook);
        input["tool_name"] = call.Name;
        input["tool_input"] = call.Arguments.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(call.Arguments.GetRawText());
        if (result is { } its)
        {
            input["tool_response"] = its.Text;
            input["is_error"] = its.IsError;
        }
        // So that a one-line hook needs no JSON parser: Git Bash has none.
        var environment = Variables(hook);
        environment["PINET_TOOL"] = call.Name;
        if (FileOf(call) is { } file)
        {
            environment["PINET_FILE"] = Slashes(file);
        }
        return Checked(hook, await runner.RunAsync(hook, input, environment, cancellationToken));
    }

    private string Folder => runner.Dir.Length > 0 ? runner.Dir : ".";

    // Bash takes "C:/a/b.cs" everywhere, and "\" often as something else.
    private static string Slashes(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private string? FileOf(AgentToolCall call)
    {
        if (call.Name is not ("read" or "write" or "edit") || call.Arguments.ValueKind != JsonValueKind.Object
            || !call.Arguments.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String || path.GetString()!.Contains('\0'))
        {
            return null;
        }
        return Path.GetFullPath(path.GetString()!, Path.GetFullPath(Folder));
    }

    private static string? Hash(string? file)
    {
        try
        {
            if (file is null)
            {
                return null;
            }
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static BeforeToolCallDecision Block(string text) => new() { Block = true, Content = [new TextContent(text)] };

    private static async ValueTask TellAsync(EmitFunc? emit, Hook hook, string text, CancellationToken cancellationToken)
    {
        try
        {
            await (emit?.Invoke(new HookEvent(hook.Event, hook.Command, text), cancellationToken) ?? ValueTask.CompletedTask);
        }
        catch (Exception)
        {
            // As in the executor: nobody listens any more, and the call goes on.
        }
    }
}
