// The Model Context Protocol, as a client of programs on this computer: their tools
// become tools of the agent. https://modelcontextprotocol.io/specification/2026-07-28
//
// pigo has a protocol of its own for plugins, which is nearly the same (initialize,
// tools/call), so that every plugin has to be written for pigo. For MCP there are
// thousands of servers already. What else pigo's plugins can do, commands and events,
// pinet has as command files, skills and hooks.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

/// <summary>McpServer is one server as the user has set it up.</summary>
public sealed record McpServer(string Name)
{
    public string Command { get; init; } = "";

    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>Variables for it; no secrets, they would be in the file.</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    /// <summary>Names of variables it gets from pinet's own environment, which are otherwise kept from it.</summary>
    public IReadOnlyList<string> EnvVars { get; init; } = [];

    /// <summary>The folder it runs in; relative to the folder pinet was started in. Null means pinet's own.</summary>
    public string? Cwd { get; init; }

    /// <summary>How long one call may take.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long it may take until its tools are known.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The tools to use, as it calls them; null means all. Each one makes every request larger.</summary>
    public IReadOnlyList<string>? Tools { get; init; }

    /// <summary>Its tools that run without asking the user, as it calls them.</summary>
    public IReadOnlyList<string> FreeTools { get; init; } = [];
}

/// <summary>McpException says why a server cannot be used, or what went wrong in a call.</summary>
public sealed class McpException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>McpClient is the connection to one server. It starts the program again when it has ended.</summary>
/// <param name="server">What to start.</param>
/// <param name="folder">Where it runs if it does not say.</param>
/// <param name="project">What a relative folder is relative to.</param>
/// <param name="version">The version of pinet.</param>
/// <param name="hidden">Variables it must not see, see <see cref="JsonRpcProgram.HiddenEnvironment"/>.</param>
public sealed class McpClient(McpServer server, string folder, string project, string version, IReadOnlyCollection<string>? hidden = null) : IAsyncDisposable
{
    /// <summary>The version of the protocol without a handshake: each request says who asks.</summary>
    internal const string Modern = "2026-07-28";

    // Those with a handshake, the latest first. For tools they are the same.
    private static readonly string[] Legacy = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const int UnsupportedVersion = -32022;
    private const int MaxPages = 100;

    private readonly SemaphoreSlim _starting = new(1, 1);
    private JsonRpcClient? _client;
    private bool? _isLegacy;
    private bool _disposed;

    /// <summary>How long an old server may take to refuse a question it does not know, before it is asked the old way too.</summary>
    internal TimeSpan Probe { get; init; } = TimeSpan.FromSeconds(3);

    public McpServer Server { get; } = server;

    /// <summary>Its tools; empty until <see cref="ConnectAsync"/> has returned.</summary>
    public IReadOnlyList<McpTool> Tools { get; private set; } = [];

    /// <summary>What the user should know: tools that were left out.</summary>
    public IReadOnlyList<string> Notices { get; private set; } = [];

    /// <summary>The protocol it speaks; null before it is known.</summary>
    public string? Protocol { get; private set; }

    /// <summary>Whether the program runs.</summary>
    public bool IsRunning => _client is { IsClosed: false };

    /// <summary>ConnectAsync starts the server and asks for its tools.</summary>
    /// <exception cref="McpException">It cannot be used.</exception>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Server.StartTimeout);
        try
        {
            var client = await RunningAsync(limit.Token);
            try
            {
                ReadTools(await ListToolsAsync(client, limit.Token));
            }
            catch
            {
                await EndAsync(); // nobody will use it
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException($"it was not ready after {Server.StartTimeout.TotalSeconds:0} seconds (start_timeout)");
        }
        catch (Exception e) when (e is JsonRpcException or JsonRpcClosedException or InvalidOperationException)
        {
            throw new McpException(e.Message, e);
        }
    }

    /// <summary>CallAsync calls a tool, and returns what it says as text.</summary>
    /// <exception cref="McpException">The tool reports an error, or there is no answer.</exception>
    internal async Task<string> CallAsync(string tool, JsonElement args, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Server.Timeout);
        try
        {
            var client = await RunningAsync(limit.Token);
            var result = await AskAsync(client, "tools/call", new()
            {
                ["name"] = tool,
                ["arguments"] = args.ValueKind == JsonValueKind.Object ? args : new JsonObject(),
            }, limit.Token);
            var text = ReadResult(result);
            return result.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True ? throw new McpException(text) : text;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException($"no answer after {Server.Timeout.TotalSeconds:0} seconds; it may still have done something");
        }
        catch (JsonRpcClosedException e)
        {
            // Not again by itself: nobody knows how far it got.
            throw new McpException($"the server {Server.Name} ended: {e.Message}. The next call starts it again", e);
        }
    }

    // RunningAsync returns the connection, and makes a new one if there is none.
    private async Task<JsonRpcClient> RunningAsync(CancellationToken cancellationToken)
    {
        await _starting.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is { IsClosed: false } running)
            {
                return running;
            }
            await EndAsync();
            _client = Start();
            try
            {
                await GreetAsync(cancellationToken);
            }
            catch
            {
                await EndAsync(); // half connected is not connected
                throw;
            }
            return _client;
        }
        finally
        {
            _starting.Release();
        }
    }

    private JsonRpcClient Start()
    {
        var variables = new Dictionary<string, string>(Server.Env);
        foreach (var name in Server.EnvVars)
        {
            variables[name] = Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
                : throw new McpException($"the environment variable {name} is not set (env_vars)");
        }
        var directory = Server.Cwd is null ? folder : Path.GetFullPath(Server.Cwd, project);
        return !Directory.Exists(directory) ? throw new McpException($"there is no folder {directory} (cwd)") : JsonRpcClient.Start(new()
        {
            Command = Server.Command,
            Args = Server.Args,
            Dir = directory,
            Environment = variables,
            HiddenEnvironment = hidden ?? [],
            Answer = method => method == "ping" ? new JsonObject() : null, // an old server may ask whether we are there
            CancelMethod = "notifications/cancelled",
        });
    }

    // GreetAsync finds out which protocol the server speaks. The new one has no
    // handshake, so the client asks a question that only new servers know. An old server
    // refuses it with any error, says nothing, or even ends.
    private async Task GreetAsync(CancellationToken cancellationToken)
    {
        if (_isLegacy == true)
        {
            UseLegacy(await InitializeAsync(cancellationToken));
            return;
        }
        var discover = AskAsync(_client!, "server/discover", [], cancellationToken);
        await Task.WhenAny(discover, Task.Delay(Probe, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (!discover.IsCompleted)
        {
            // Old and silent, or new and slow to start, as npx is the first time: it is asked
            // both ways, and the first good answer counts.
            var initialize = InitializeAsync(cancellationToken);
            await Task.WhenAny(discover, initialize);
            if (!discover.IsCompletedSuccessfully)
            {
                try
                {
                    UseLegacy(await initialize);
                    _ = discover.ContinueWith(t => t.Exception, TaskScheduler.Default); // seen
                    return;
                }
                catch (Exception e) when (e is JsonRpcException or JsonRpcClosedException)
                {
                    // A new server does not know initialize; it has answered or will answer the other question.
                }
            }
            _ = initialize.ContinueWith(t => t.Exception, TaskScheduler.Default);
        }
        try
        {
            var reply = await discover;
            if (!Strings(reply, "supportedVersions").Contains(Modern))
            {
                throw Unsupported(Strings(reply, "supportedVersions"));
            }
            (_isLegacy, Protocol) = (false, Modern);
        }
        catch (JsonRpcException e) when (e.Code == UnsupportedVersion)
        {
            throw Unsupported(e.Details is { } details ? Strings(details, "supported") : []);
        }
        catch (JsonRpcException)
        {
            UseLegacy(await InitializeAsync(cancellationToken));
        }
        catch (JsonRpcClosedException) when (!_disposed)
        {
            // Some old servers end at a question before the handshake.
            await EndAsync();
            _client = Start();
            UseLegacy(await InitializeAsync(cancellationToken));
        }
    }

    private static McpException Unsupported(IEnumerable<string> versions) =>
        new($"it speaks version {(string.Join(", ", versions) is { Length: > 0 } list ? list : "?")} of the protocol, pinet {Modern} and older ones");

    private async Task<string> InitializeAsync(CancellationToken cancellationToken)
    {
        // Not to be cancelled with a message, says the protocol; whoever cancels ends the program.
        var reply = await _client!.CallAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = Legacy[0],
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = ClientInfo(),
        }, cancellationToken, tellCancelled: false);
        var version = Text(reply, "protocolVersion") ?? "";
        return Legacy.Contains(version) ? version : throw Unsupported([version]);
    }

    private void UseLegacy(string version)
    {
        _client!.Notify("notifications/initialized", null);
        (_isLegacy, Protocol) = (true, version);
    }

    private JsonObject ClientInfo() => new() { ["name"] = "pinet", ["version"] = version };

    // AskAsync sends a request. Without a handshake every one says who asks, and how.
    private Task<JsonElement> AskAsync(JsonRpcClient client, string method, Dictionary<string, object> parameters, CancellationToken cancellationToken)
    {
        if (_isLegacy != true)
        {
            parameters["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = Modern,
                ["io.modelcontextprotocol/clientInfo"] = ClientInfo(),
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
            };
        }
        return client.CallAsync(method, parameters, cancellationToken);
    }

    private async Task<List<JsonElement>> ListToolsAsync(JsonRpcClient client, CancellationToken cancellationToken)
    {
        var tools = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var reply = await AskAsync(client, "tools/list", cursor is null ? [] : new() { ["cursor"] = cursor }, cancellationToken);
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                throw new McpException("it gave no list of tools");
            }
            tools.AddRange(list.EnumerateArray());
            // An empty text is a cursor too.
            if (Text(reply, "nextCursor") is not { } next)
            {
                return tools;
            }
            cursor = next;
        }
        throw new McpException($"its list of tools has more than {MaxPages} pages");
    }

    private void ReadTools(List<JsonElement> list)
    {
        var tools = new List<McpTool>();
        var notices = new List<string>();
        var offered = new HashSet<string>();
        // A schema that cannot be used would stop every run, not only this tool.
        var registry = new ToolRegistry();
        foreach (var item in list)
        {
            if (Text(item, "name") is not { Length: > 0 } name)
            {
                notices.Add("a tool without a name was left out");
                continue;
            }
            offered.Add(name);
            if (Server.Tools?.Contains(name) == false)
            {
                continue;
            }
            var called = McpTool.NameFor(Server.Name, name, taken: n => tools.Any(t => t.Name == n));
            var tool = new McpTool(this, name, called, Text(item, "description") ?? Text(item, "title") ?? "",
                item.TryGetProperty("inputSchema", out var schema) ? schema : default);
            try
            {
                registry.Register(tool);
                tools.Add(tool);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                notices.Add($"the tool {name} was left out: {e.Message}");
            }
        }
        foreach (var (setting, names) in new[] { ("tools", Server.Tools ?? []), ("free_tools", Server.FreeTools) })
        {
            if (names.Except(offered).ToArray() is { Length: > 0 } unknown)
            {
                notices.Add($"{setting} names what it does not have: {string.Join(", ", unknown)}");
            }
        }
        (Tools, Notices) = (tools, notices);
    }

    // ReadResult makes one text of the parts. Results of tools are text in pinet.
    private static string ReadResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            throw new McpException("the server sent a result that is none");
        }
        if (Text(result, "resultType") is { } type and not "complete")
        {
            throw new McpException(type == "input_required"
                ? "the server wants to ask the user something in the middle of the call, which pinet cannot do"
                : $"the server sent a result of the unknown type \"{type}\"");
        }
        var parts = result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Select(Part).ToList() : [];
        if (parts.Count == 0 && result.TryGetProperty("structuredContent", out var data))
        {
            return data.GetRawText(); // it should also be in a text, but not every server does that
        }
        return parts.Count == 0 ? "(no output)" : string.Join('\n', parts);
    }

    private static string Part(JsonElement part) => Text(part, "type") switch
    {
        "text" => Text(part, "text") ?? "",
        "resource_link" => $"[{Text(part, "name")}: {Text(part, "uri")}]{(Text(part, "description") is { } about ? " " + about : "")}",
        "resource" when part.TryGetProperty("resource", out var resource) =>
            $"[{Text(resource, "uri")}]\n{Text(resource, "text") ?? NotShown(Text(resource, "mimeType"), Text(resource, "blob"))}",
        var type and ("image" or "audio") => NotShown(Text(part, "mimeType") ?? type, Text(part, "data")),
        var type => $"[a part of the unknown type \"{type}\"]",
    };

    private static string NotShown(string? type, string? base64) =>
        $"[{type ?? "data"}, {(base64?.Length ?? 0) * 3L / 4} bytes: pinet can pass on only text]";

    internal static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!) : [];

    private async Task EndAsync()
    {
        if (_client is { } client)
        {
            await client.DisposeAsync();
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await EndAsync(); // before waiting: this also ends a start that hangs
        await _starting.WaitAsync();
        await EndAsync();
        _starting.Release();
    }
}

/// <summary>McpTool is a tool of a server, as a tool of the agent.</summary>
public sealed partial class McpTool : IAgentTool
{
    // What the services of the models take.
    private const int MaxName = 64;

    // Some servers send whole manuals, with every request.
    private const int MaxDescription = 4000;

    private readonly McpClient _client;

    internal McpTool(McpClient client, string serverName, string name, string description, JsonElement schema)
    {
        (_client, ServerName, Name) = (client, serverName, name);
        Description = description.Length <= MaxDescription ? description : TextCut.Middle(description, MaxDescription);
        Schema = schema.ValueKind == JsonValueKind.Object ? schema : JsonElement.Parse("""{"type":"object"}""");
    }

    /// <summary>What the server calls it.</summary>
    public string ServerName { get; }

    /// <summary>Whether the user lets it run without being asked.</summary>
    public bool IsFree => _client.Server.FreeTools.Contains(ServerName);

    public string Name { get; }

    public string Description { get; }

    public JsonElement Schema { get; }

    // Nobody knows what it does. (A server can say that a tool only reads, but that is only what it says.)
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public async Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
        new([new TextContent(await _client.CallAsync(ServerName, args, cancellationToken))]);

    /// <summary>PrefixFor is how the names of all tools of a server begin. Two servers can both have a "search", and none can call itself "bash".</summary>
    public static string PrefixFor(string server) => $"mcp__{server}__";

    internal static string NameFor(string server, string tool, Func<string, bool> taken)
    {
        var name = PrefixFor(server) + NotInName().Replace(tool, "_");
        return name.Length <= MaxName && !taken(name) ? name
            : $"{name[..Math.Min(name.Length, MaxName - 9)]}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tool)))[..8]}";
    }

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex NotInName();
}
