// Tests for trying a failed tool call again (Go: tool_retry_test.go, which expects any
// tool to be run again, bash too).

using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

[Collection("file changes")] // these count on when a file is free
public sealed class RetryTests
{
    private sealed class Tool(Func<int, CancellationToken, Task<AgentToolResult>> run) : IAgentTool
    {
        public int Calls;

        public string Name => "t";
        public string Description => "";
        public JsonElement Schema => default;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            run(++Calls, cancellationToken);
    }

    private static readonly TimeSpan[] AtOnce = [TimeSpan.Zero, TimeSpan.Zero];

    private static AgentToolResult Text(string text) => new([new TextContent(text)]);

    private static async Task<(ToolResultMessage Message, List<AgentEvent> Events)> Run(
        IAgentTool tool, string args = "{}", IReadOnlyList<TimeSpan>? delays = null, CancellationToken ct = default, Action? onRetry = null)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var events = new List<AgentEvent>();
        var (message, _) = await ToolExecutor.ExecuteToolCallAsync(
            new ToolExecutorConfig { Registry = registry, RetryDelays = delays ?? AtOnce }, new AgentToolCall("1", tool.Name, JsonSerializer.Deserialize<JsonElement>(args)),
            (ev, _) =>
            {
                events.Add(ev);
                if (ev is ToolExecutionUpdateEvent)
                {
                    onRetry?.Invoke();
                }
                return ValueTask.CompletedTask;
            }, ct);
        return (message, events);
    }

    [Fact]
    public async Task AFailureThatPassesIsNotSeenByTheModel()
    {
        var tool = new Tool((n, _) => n < 3 ? throw new TransientException("busy") : Task.FromResult(Text("ok")));

        var (message, events) = await Run(tool);

        Assert.Equal((3, "ok", false), (tool.Calls, message.Content.ContentToText(), message.IsError));
        // The user does.
        Assert.Equal(["busy; trying again", "busy; trying again"],
            events.OfType<ToolExecutionUpdateEvent>().Select(e => e.PartialResult.Content.ContentToText()));
        Assert.Single(events.OfType<ToolExecutionStartEvent>());
    }

    [Fact]
    public async Task ItEndsAfterThreeTriesAndSaysSo()
    {
        var tool = new Tool((n, _) => throw new TransientException("busy " + n));
        var (message, _) = await Run(tool);
        Assert.Equal((3, "tool \"t\" failed 3 times: busy 3", true), (tool.Calls, message.Content.ContentToText(), message.IsError));

        tool.Calls = 0;
        (message, _) = await Run(tool, delays: []);
        Assert.Equal((1, "tool \"t\" failed: busy 1"), (tool.Calls, message.Content.ContentToText()));
    }

    [Fact]
    public async Task OtherFailuresAreFinal()
    {
        foreach (var error in new Exception[] { new IOException("connection refused"), new TimeoutException("i/o timeout"), new SocketException((int)SocketError.ConnectionReset) })
        {
            var tool = new Tool((_, _) => throw error);
            var (message, _) = await Run(tool);
            Assert.Equal((1, true), (tool.Calls, message.IsError));
        }
    }

    [Fact]
    public async Task ACommandIsNeverRunAgain()
    {
        // pigo runs this one three times.
        var directory = Directory.CreateTempSubdirectory("pinet-retry-").FullName;
        try
        {
            await Run(new BashTool { Dir = directory }, """{"command":"echo ran >> count.txt; echo connection refused; exit 1"}""");
            Assert.Equal(["ran"], File.ReadAllLines(Path.Combine(directory, "count.txt")));
        }
        finally
        {
            TempFolder.Delete(directory);
        }
    }

    [Fact]
    public async Task TheOtherSideCanSayHowLongToWait()
    {
        var tool = new Tool((n, _) => n < 2 ? throw new TransientException("busy") { Wait = TimeSpan.FromMilliseconds(300) } : Task.FromResult(Text("ok")));
        var (message, events) = await Run(tool, delays: [TimeSpan.FromMinutes(5)]).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("ok", message.Content.ContentToText());
        // The time includes the wait.
        Assert.InRange(events.OfType<ToolExecutionEndEvent>().Single().Elapsed!.Value.TotalMilliseconds, 280, 20_000);
    }

    [Fact]
    public async Task EscEndsTheWait()
    {
        using var stop = new CancellationTokenSource(100);
        var tool = new Tool((_, _) => throw new TransientException("busy"));
        var (message, _) = await Run(tool, delays: [TimeSpan.FromMinutes(5)], ct: stop.Token).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((1, "tool \"t\" failed: busy"), (tool.Calls, message.Content.ContentToText()));

        using var stopped = new CancellationTokenSource();
        tool = new Tool((_, _) => { stopped.Cancel(); throw new TransientException("busy"); });
        await Run(tool, ct: stopped.Token);
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task ACallThatDidNotRunTookNoTime()
    {
        var registry = new ToolRegistry();
        ToolExecutionEndEvent? end = null;
        await ToolExecutor.ExecuteToolCallAsync(new ToolExecutorConfig { Registry = registry }, new AgentToolCall("1", "none", default),
            (ev, _) => { end = ev as ToolExecutionEndEvent; return ValueTask.CompletedTask; }, default);
        Assert.NotNull(end);
        Assert.Null(end.Elapsed);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, true)]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.TryAgain, true)]
    [InlineData(SocketError.HostNotFound, false)]
    [InlineData(SocketError.TimedOut, false)]
    [InlineData(SocketError.NetworkUnreachable, false)]
    public void SomeConnectionErrorsPass(SocketError error, bool passes)
    {
        var cause = new HttpRequestException("x", new IOException("y", new SocketException((int)error)));
        Assert.Equal(passes, TransientException.For("m", cause) is TransientException);
        Assert.True(TransientException.IsConnection(cause));
    }

    [Fact]
    public void AnAnswerThatBreaksOffPasses()
    {
        Assert.IsType<TransientException>(TransientException.For("m", new HttpRequestException(HttpRequestError.ResponseEnded)));
        Assert.IsType<TransientException>(TransientException.For("m", new HttpIOException(HttpRequestError.ResponseEnded)));
        Assert.IsType<IOException>(TransientException.For("m", new HttpRequestException(HttpRequestError.SecureConnectionError)));
        Assert.True(TransientException.IsConnection(new HttpIOException(HttpRequestError.ResponseEnded)));
        Assert.True(TransientException.IsConnection(new IOException("x", new SocketException())));
        Assert.False(TransientException.IsConnection(new IOException("not text")));
    }

    [Theory]
    [InlineData(429, null, true)]
    [InlineData(502, null, true)]
    [InlineData(503, "3", true)]
    [InlineData(504, null, true)]
    [InlineData(503, "10", true)]
    [InlineData(503, "11", false)]
    [InlineData(500, null, false)]
    [InlineData(404, "1", false)]
    public void ABusyServerIsAskedAgain(int status, string? retryAfter, bool again)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (retryAfter is not null)
        {
            response.Headers.Add("Retry-After", retryAfter);
        }
        var error = TransientException.ForStatus("m", response);
        Assert.Equal(again, error is TransientException);
        Assert.Equal(again && retryAfter is not null ? TimeSpan.FromSeconds(int.Parse(retryAfter)) : null, (error as TransientException)?.Wait);
        Assert.Equal(retryAfter == "11" ? "m; it asks to wait 11 seconds" : "m", error.Message);
    }

    [Fact]
    public void ARetryAfterCanBeADate()
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.IsType<IOException>(TransientException.ForStatus("m", response));
        response.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Null(Assert.IsType<TransientException>(TransientException.ForStatus("m", response)).Wait);
    }

    private sealed class Web(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(++Asked));
    }

    [Fact]
    public async Task APageIsAskedForAgain()
    {
        var web = new Web(n => n switch
        {
            1 => new(HttpStatusCode.ServiceUnavailable),
            2 => throw new HttpRequestException("x", new SocketException((int)SocketError.ConnectionReset)),
            _ => new(HttpStatusCode.OK) { Content = new StringContent("hello") },
        });
        var (message, _) = await Run(new WebFetchTool(new HttpClient(web)), """{"url":"https://site.example/"}""");
        Assert.EndsWith("hello", message.Content.ContentToText());
        Assert.Equal(3, web.Asked);

        web = new Web(n => throw new HttpRequestException("x", new SocketException((int)SocketError.ConnectionReset)));
        (message, _) = await Run(new WebSearchTool((_, _) => ValueTask.FromResult(""), new HttpClient(web)), """{"query":"x"}""");
        Assert.StartsWith("tool \"websearch\" failed 3 times: DuckDuckGo could not be reached", message.Content.ContentToText());
    }

    [Theory]
    [InlineData("read", """{"path":"a.txt"}""")]
    [InlineData("edit", """{"path":"a.txt","old_string":"one","new_string":"two"}""")]
    [InlineData("edit", """{"path":"a.txt","old_string":"one","new_string":"two"}""", FileShare.Read)] // fails only when it writes
    [InlineData("write", """{"path":"a.txt","content":"two"}""")]
    public async Task AFileInUseIsTriedAgain(string name, string args, FileShare share = FileShare.None)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // elsewhere a file in use can be opened
        }
        var directory = Directory.CreateTempSubdirectory("pinet-retry-").FullName;
        var file = Path.Combine(directory, "a.txt");
        File.WriteAllText(file, "one");
        try
        {
            IAgentTool tool = name switch
            {
                "read" => new ReadTool { Root = directory },
                "edit" => new EditTool { Root = directory },
                _ => new WriteTool { Root = directory },
            };
            using var held = new FileStream(file, FileMode.Open, share == FileShare.None ? FileAccess.ReadWrite : FileAccess.Read, share);
            // Free as soon as the first try has failed, however long that took.
            var (message, events) = await Run(tool, args, [TimeSpan.Zero], onRetry: held.Dispose);
            Assert.False(message.IsError, message.Content.ContentToText());
            Assert.Single(events.OfType<ToolExecutionUpdateEvent>());
            Assert.Equal(name == "read" ? "one" : "two", File.ReadAllText(file));
        }
        finally
        {
            TempFolder.Delete(directory);
        }
    }
}
