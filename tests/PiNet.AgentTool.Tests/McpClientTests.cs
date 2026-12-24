// Tests for the MCP client, with a real child process (JsonRpcTestProgram).

using System.Diagnostics;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public sealed class McpClientTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-mcp-").FullName;

    private string LogFile => Path.Combine(_dir, "log.txt");

    private string[] Log => File.Exists(LogFile) ? File.ReadAllLines(LogFile) : [];

    public void Dispose()
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                Directory.Delete(_dir, true);
                return;
            }
            catch (IOException) when (tries < 20)
            {
                Thread.Sleep(100); // a program that has just ended still holds it
            }
        }
    }

    private McpServer Server(params string[] ways) => new("t")
    {
        Command = JsonRpcTestProgram.Path,
        Args = ["mcp", .. ways],
        Env = new Dictionary<string, string> { ["MCP_LOG"] = LogFile, ["PLAIN"] = "p" },
    };

    private McpClient Client(McpServer server, double probe = 10) => new(server, _dir, _dir, "9.9") { Probe = TimeSpan.FromSeconds(probe) };

    private static async Task<string> Call(McpClient client, string tool, object? args = null, CancellationToken ct = default) =>
        (await client.Tools.Single(t => t.ServerName == tool).ExecuteAsync("1", args is null ? default : JsonSerializer.SerializeToElement(args), null, ct).WaitAsync(TimeSpan.FromSeconds(20))).Content.ContentToText();

    private static async Task<string> Fails(McpClient client, string tool) => (await Assert.ThrowsAsync<McpException>(() => Call(client, tool))).Message;

    private string[] Methods() => [.. Log.Select(l => l == "start" ? l : JsonDocument.Parse(l).RootElement.TryGetProperty("method", out var m) ? m.GetString()! : "?")];

    [Theory]
    [InlineData("new", 10, McpClient.Modern, "start server/discover tools/list tools/list tools/call")]
    [InlineData("old", 10, "2025-03-26", "start server/discover initialize notifications/initialized tools/list tools/list tools/call")]
    [InlineData("fragile", 10, "2025-03-26", "start server/discover start initialize notifications/initialized tools/list tools/list tools/call")]
    [InlineData("silent", 0.05, "2025-03-26", "start server/discover initialize notifications/initialized tools/list tools/list tools/call")]
    [InlineData("new late mute", 0.05, McpClient.Modern, "start server/discover initialize tools/list tools/list tools/call")]
    // Slow to start: asked both ways before it can answer.
    [InlineData("new late", 0.05, McpClient.Modern, "start server/discover initialize tools/list tools/list tools/call")]
    [InlineData("old late", 0.05, "2025-03-26", "start server/discover initialize notifications/initialized tools/list tools/list tools/call")]
    [InlineData("fragile late", 0.05, "2025-03-26", "start server/discover start initialize notifications/initialized tools/list tools/list tools/call")]
    public async Task EveryKindOfServerIsUnderstood(string ways, double probe, string protocol, string methods)
    {
        await using (var client = Client(Server(ways.Split(' ')), probe))
        {
            await client.ConnectAsync(default);
            Assert.Equal(protocol, client.Protocol);
            Assert.True(client.IsRunning);
            Assert.Equal("你好\n", await Call(client, "echo", new { text = "你好\n" }));
        }
        Assert.Equal(methods.Split(' '), Methods());
        var asked = JsonDocument.Parse(Log[1]).RootElement.GetProperty("params").GetProperty("_meta");
        Assert.Equal("""{"name":"pinet","version":"9.9"}""", asked.GetProperty("io.modelcontextprotocol/clientInfo").GetRawText());
        Assert.Equal("{}", asked.GetProperty("io.modelcontextprotocol/clientCapabilities").GetRawText());
        Assert.Equal(ways.Contains("new"), Log[^1].Contains("_meta"));
    }

    [Theory]
    [InlineData("future", "2030-01-01")]
    [InlineData("future-list", "2030-01-01")]
    [InlineData("ancient", "2023-01-01")]
    [InlineData("old endless", "100 pages")]
    [InlineData("old no-list", "no list of tools")]
    public async Task AServerThatCannotBeUsedSaysWhy(string ways, string why)
    {
        await using var client = Client(Server(ways.Split(' ')));
        Assert.Contains(why, (await Assert.ThrowsAsync<McpException>(() => client.ConnectAsync(default))).Message);
        Assert.Empty(client.Tools);
        Assert.False(client.IsRunning); // a program that nobody can use must not go on
    }

    [Fact]
    public async Task WhatIsSetUpWronglyIsSaid()
    {
        async Task<string> Why(McpServer server)
        {
            await using var client = Client(server);
            return (await Assert.ThrowsAsync<McpException>(() => client.ConnectAsync(default))).Message;
        }
        Assert.Contains("no such program", await Why(new("t") { Command = "no-such-program" }));
        Assert.Contains("PINETTEST_NOT_SET is not set", await Why(Server("new") with { EnvVars = ["PINETTEST_NOT_SET"] }));
        Assert.Contains("no folder", await Why(Server("new") with { Cwd = "nowhere" }));
        Assert.Contains("code 3", await Why(Server() with { Args = ["crash"] }));
        var watch = Stopwatch.StartNew();
        Assert.Contains("not ready after 1 seconds", await Why(Server() with { Args = ["deaf"], StartTimeout = TimeSpan.FromSeconds(1) }));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8));

        await using var cancelled = Client(Server("new"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.ConnectAsync(new(true)));
    }

    [Fact]
    public async Task ToolsGetNamesThatEveryModelTakes()
    {
        await using var client = Client(Server("new") with { FreeTools = ["echo", "gone"] });
        await client.ConnectAsync(default);

        Assert.Equal(["mcp__t__echo", "mcp__t__files_list"], client.Tools.Take(2).Select(t => t.Name));
        Assert.Matches("^mcp__t__files_list_[0-9a-f]{8}$", client.Tools[2].Name);
        Assert.Matches("^mcp__t__a_tool_with_a_name_that_is_much_longer_than_the__[0-9a-f]{8}$|^mcp__t__a_tool.{39,}_[0-9a-f]{8}$", client.Tools[^1].Name);
        Assert.Equal(64, client.Tools[^1].Name.Length);
        Assert.Equal(client.Tools.Count, client.Tools.Select(t => t.Name).Distinct().Count());
        Assert.Equal(("says it again", "Lists files", ""), (client.Tools[0].Description, client.Tools[1].Description, client.Tools[2].Description));
        Assert.Equal("""{"type":"object"}""", client.Tools[1].Schema.GetRawText());
        Assert.Contains("\"required\"", client.Tools[0].Schema.GetRawText());
        Assert.Equal(["echo"], client.Tools.Where(t => t.IsFree).Select(t => t.ServerName));
        Assert.Collection(client.Notices,
            n => Assert.Contains("without a name", n),
            n => Assert.StartsWith("the tool broken was left out: ", n),
            n => Assert.Equal("free_tools names what it does not have: gone", n));
        Assert.Equal("{}", await Call(client, "files.list")); // called by its own name
        Assert.InRange(new McpTool(client, "x", "x", new string('x', 10_000), default).Description.Length, 3300, 4200);
    }

    [Fact]
    public async Task OnlyTheChosenToolsAreTaken()
    {
        await using var client = Client(Server("new") with { Tools = ["fail", "echo", "ehco"], FreeTools = ["echo"] });
        await client.ConnectAsync(default);

        Assert.Equal(["mcp__t__echo", "mcp__t__fail"], client.Tools.Select(t => t.Name));
        Assert.Contains("tools names what it does not have: ehco", client.Notices);
        Assert.DoesNotContain(client.Notices, n => n.Contains("broken") || n.StartsWith("free_tools", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AResultBecomesText()
    {
        await using var client = Client(Server("old"));
        await client.ConnectAsync(default);

        Assert.Equal("""
            one
            [image/png, 3 bytes: pinet can pass on only text]
            [audio, 6 bytes: pinet can pass on only text]
            [a: file:///a] about a
            [file:///b]
            text of b
            [file:///c]
            [x/y, 3 bytes: pinet can pass on only text]
            [a part of the unknown type "new"]
            """.ReplaceLineEndings("\n"), await Call(client, "parts"));
        Assert.Equal("""{"a":1}""", await Call(client, "data"));
        Assert.Equal("(no output)", await Call(client, "nothing"));
        Assert.Equal("disk full", await Fails(client, "fail"));
        Assert.Contains("ask the user", await Fails(client, "ask"));
        Assert.Contains("\"odd\"", await Fails(client, "odd"));
        Assert.Equal("""{"jsonrpc":"2.0","id":1,"result":{}}""", await Call(client, "ping"));
    }

    [Fact]
    public async Task ItRunsWhereAndWithWhatItIsToldTo()
    {
        Environment.SetEnvironmentVariable("PINETTEST_MCP_CHOSEN", "t");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(_dir, "project")).FullName;
            await using var one = new McpClient(Server("new"), _dir, project, "1", ["PINETTEST_MCP_CHOSEN"]);
            await using var two = new McpClient(Server("new") with { Cwd = ".", EnvVars = ["PINETTEST_MCP_CHOSEN"] }, _dir, project, "1", ["PINETTEST_MCP_CHOSEN"]);
            await Task.WhenAll(one.ConnectAsync(default), two.ConnectAsync(default));
            // Only the end of the folder: on macOS /var/x is really /private/var/x, and a program sees that.
            static void Check(string chosen, string folder, string env)
            {
                Assert.StartsWith(chosen + "|p|", env);
                Assert.EndsWith(folder, env);
            }
            Check("", _dir, await Call(one, "env"));
            Check("t", project, await Call(two, "env"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PINETTEST_MCP_CHOSEN", null);
        }
    }

    [Theory]
    [InlineData("new", "start server/discover tools/call")]
    [InlineData("old", "start initialize notifications/initialized tools/call")]
    public async Task AServerThatEndsIsStartedAgainByTheNextCall(string way, string methods)
    {
        await using var client = Client(Server(way));
        await client.ConnectAsync(default);

        var why = await Fails(client, "die");
        Assert.Contains("code 5: out of memory", why);
        Assert.Contains("The next call starts it again", why);
        Assert.False(client.IsRunning);
        var before = Log.Length;
        Assert.Equal("back", await Call(client, "echo", new { text = "back" }));
        // What it speaks is known by now.
        Assert.Equal(methods.Split(' '), Methods()[before..]);
    }

    [Fact]
    public async Task TheServerIsToldWhenNobodyWaitsAnyMore()
    {
        await using var client = Client(Server("new") with { Timeout = TimeSpan.FromSeconds(1) });
        await client.ConnectAsync(default);

        Assert.Contains("no answer after 1 seconds", await Fails(client, "sleep"));
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(client, "sleep", ct: cancel.Token));
        await Call(client, "nothing"); // it still works, and has read what came before

        var numbers = Log.Skip(1).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var calls = numbers.Where(m => m.GetRawText().Contains("\"sleep\"")).Select(m => m.GetProperty("id").GetInt64());
        var told = numbers.Where(m => m.GetProperty("method").GetString() == "notifications/cancelled").Select(m => m.GetProperty("params").GetProperty("requestId").GetInt64());
        Assert.Equal(2, calls.Count());
        Assert.Equal(calls, told);
    }

    [Fact]
    public async Task DisposeEndsItForGood()
    {
        var client = Client(Server("new"));
        await client.ConnectAsync(default);
        await client.DisposeAsync();
        Assert.False(client.IsRunning);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Call(client, "nothing"));

        // Also while it starts.
        var starting = Client(Server() with { Args = ["deaf"] });
        var connecting = starting.ConnectAsync(default);
        await Task.Delay(200);
        await starting.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<McpException>(() => connecting);
    }
}
