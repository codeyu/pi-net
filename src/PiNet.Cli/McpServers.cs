// The user's MCP servers: they start with pinet and end with it. /mcp shows them.

using PiNet.AgentTool;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>McpServers holds the servers of config.toml.</summary>
internal sealed class McpServers : IAsyncDisposable
{
    private readonly List<(McpClient Client, string? Error)> _servers = [];

    /// <summary>The tools of all servers that run.</summary>
    internal IReadOnlyList<McpTool> Tools => [.. _servers.SelectMany(s => s.Client.Tools)];

    /// <summary>The servers whose tools are not known, because they did not start.</summary>
    internal IReadOnlyList<string> Missing => [.. _servers.Where(s => s.Error is not null).Select(s => s.Client.Server.Name)];

    /// <summary>What went wrong. pinet goes on without them.</summary>
    internal IReadOnlyList<string> Notices =>
        [.. _servers.SelectMany(s => (s.Error is null ? [] : new[] { $"does not work: {s.Error}" }).Concat(s.Client.Notices)
            .Select(n => $"MCP server {s.Client.Server.Name}: {Short(n)}"))];

    // The reason is often on the last lines of a long error output.
    private static string Short(string text) => TextCut.Middle(Approvals.Visible(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))), 600).ReplaceLineEndings(" ");

    /// <summary>StartAsync starts them all at once. wait is called when that takes a while.</summary>
    internal async Task StartAsync(IEnumerable<McpClient> clients, Action<string> wait, CancellationToken cancellationToken)
    {
        _servers.AddRange(clients.Select(c => (c, (string?)null))); // first, so that Dispose ends them whatever happens
        if (_servers.Count == 0)
        {
            return;
        }
        var all = Task.WhenAll(_servers.Select(s => ConnectAsync(s.Client, cancellationToken)));
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)) != all)
        {
            wait($"waiting for MCP servers: {string.Join(", ", _servers.Select(s => s.Client.Server.Name))}");
        }
        var errors = await all;
        for (var i = 0; i < errors.Length; i++)
        {
            _servers[i] = (_servers[i].Client, errors[i]);
        }
    }

    private static async Task<string?> ConnectAsync(McpClient client, CancellationToken cancellationToken)
    {
        try
        {
            await client.ConnectAsync(cancellationToken);
            return null;
        }
        catch (McpException e)
        {
            await client.DisposeAsync();
            return e.Message;
        }
    }

    internal void Add(SlashRegistry registry, IReadOnlyList<string> used) => registry.AddBuiltin(new SlashCommand(
        "mcp", "list the MCP servers and their tools", SlashCommandSource.Builtin,
        _ => _servers.Count == 0 ? "no MCP servers; they are set up in config.toml, see the README"
            : Approvals.Visible(string.Join('\n', _servers.Select(s => Lines(s.Client, s.Error, used)))), IsAction: true));

    private static string Lines(McpClient client, string? error, IReadOnlyList<string> used)
    {
        if (error is not null)
        {
            return $"{client.Server.Name}: does not work: {Short(error)}";
        }
        var state = client.IsRunning ? "runs" : "has ended, and starts again with the next call";
        // Every request has them; the user should know what a server costs.
        var tokens = client.Tools.Where(t => used.Contains(t.Name)).Sum(t => t.Name.Length + t.Description.Length + t.Schema.GetRawText().Length) / 4;
        return $"{client.Server.Name}: {state} (MCP {client.Protocol}), about {tokens} tokens in every request" + string.Concat(client.Tools.Select(t =>
            $"\n  {t.Name}{(!used.Contains(t.Name) ? "  [turned off]" : t.IsFree ? "  [does not ask]" : "")}  {RunReader.OneLine(t.Description)}"));
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await Task.WhenAll(_servers.Select(s => s.Client.DisposeAsync().AsTask()));
}
