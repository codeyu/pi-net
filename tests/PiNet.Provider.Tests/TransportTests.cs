using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace PiNet.Provider.Tests;

public class TransportTests
{
    // JsonDecoder is a trivial IDecoder: each payload is a JSON object with a
    // "text" field yielding a StreamTextEvent, or {"done":true} yielding a
    // StreamDoneEvent.
    private sealed class JsonDecoder : IDecoder
    {
        public bool Finished { get; private set; }

        private sealed record Payload(string? Text, bool Done, bool Bad);

        public IReadOnlyList<AssistantMessageEvent> Decode(string payload)
        {
            var m = JsonSerializer.Deserialize<Payload>(payload, JsonSerializerOptions.Web)
                ?? throw new JsonException("null payload");
            if (m.Bad)
            {
                throw new InvalidOperationException("decoder rejected payload");
            }
            if (m.Done)
            {
                return [new StreamDoneEvent(new AssistantMessage([]) { StopReason = StopReasons.EndTurn })];
            }
            return [new StreamTextEvent(new AssistantMessage([]))];
        }

        public IReadOnlyList<AssistantMessageEvent> Finish()
        {
            Finished = true;
            return [];
        }
    }

    // StubHandler answers every request with the given function (Go:
    // httptest.Server). No sockets are involved.
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    // ChannelStream is a response body the test feeds piece by piece. ReadAsync
    // waits (honoring cancellation) until the test writes or completes it.
    private sealed class ChannelStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> _current;

        public void Write(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public void Complete() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current.IsEmpty)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }
                _current = await _chunks.Reader.ReadAsync(cancellationToken);
            }
            var n = Math.Min(buffer.Length, _current.Length);
            _current[..n].CopyTo(buffer);
            _current = _current[n..];
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
    };

    private static HttpResponseMessage Sse(Stream body) => new(HttpStatusCode.OK) { Content = new StreamContent(body) };

    private static HttpRequestMessage NewRequest() =>
        new(HttpMethod.Post, "http://stub.test/v1/stream") { Content = new StringContent("{}") };

    private static TransportConfig ConfigFor(
        Func<HttpRequestMessage, HttpResponseMessage> respond, IDecoder? decoder = null,
        int maxConnectRetries = 0, TimeSpan? idle = null) => new()
    {
        Client = new HttpClient(new StubHandler(respond)),
        NewRequest = NewRequest,
        Decoder = decoder ?? new JsonDecoder(),
        MaxConnectRetries = maxConnectRetries,
        IdleTimeout = idle ?? TimeSpan.FromSeconds(5),
    };

    // SSEParsing verifies data accumulation, blank-line flush, [DONE] discard,
    // and ":" keep-alive handling.
    [Fact]
    public async Task SseParsing()
    {
        const string body = ": keep-alive comment\n" +
            "data: {\"text\":\"hi\"}\n" +
            "\n" +
            "data: [DONE]\n" +
            "\n" +
            "data: {\"done\":true}\n" +
            "\n";
        var decoder = new JsonDecoder();
        var stream = await Transport.StreamRequestAsync(ConfigFor(_ => Sse(body), decoder));

        var kinds = new List<string>();
        await foreach (var ev in stream.Events())
        {
            kinds.Add(ev.EventKind);
        }
        var final = await stream.ResultAsync();

        // text (from the first data) then done; the [DONE] payload is discarded.
        Assert.Equal([StreamEventKinds.Text, StreamEventKinds.Done], kinds);
        Assert.Equal(StopReasons.EndTurn, final.StopReason);
        Assert.True(decoder.Finished, "decoder Finish() was not called on clean EOF");
    }

    // A decode failure becomes a terminal error event, not a thrown exception.
    [Fact]
    public async Task DecodeErrorRidesStream()
    {
        var stream = await Transport.StreamRequestAsync(ConfigFor(_ => Sse("data: {\"bad\":true}\n\n")));
        var final = await stream.ResultAsync();
        Assert.Equal(StopReasons.Error, final.StopReason);
    }

    // A request-build failure is thrown (the only early-error case).
    [Fact]
    public async Task EarlyBuildFailure()
    {
        var config = new TransportConfig
        {
            NewRequest = () => throw new InvalidOperationException("cannot build"),
            Decoder = new JsonDecoder(),
        };
        await Assert.ThrowsAsync<TransportException>(() => Transport.StreamRequestAsync(config));
    }

    // `required` already rejects a missing NewRequest/Decoder at compile time;
    // an explicit null still fails fast at run time.
    [Fact]
    public async Task MissingConfig()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Transport.StreamRequestAsync(
            new TransportConfig { NewRequest = null!, Decoder = new JsonDecoder() }));
        await Assert.ThrowsAsync<ArgumentException>(() => Transport.StreamRequestAsync(
            new TransportConfig { NewRequest = NewRequest, Decoder = null! }));
    }

    // The connect retry path honors a retryable status and eventually succeeds,
    // building a fresh request each time.
    [Fact]
    public async Task RetryOn503()
    {
        var attempts = 0;
        var config = ConfigFor(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                busy.Headers.TryAddWithoutValidation("Retry-After", "0");
                return busy;
            }
            return Sse("data: {\"done\":true}\n\n");
        });

        var stream = await Transport.StreamRequestAsync(config);
        var final = await stream.ResultAsync();

        Assert.Equal(StopReasons.EndTurn, final.StopReason);
        Assert.Equal(2, attempts); // 1 failed + 1 ok
    }

    // A persistently retryable status throws after exhausting retries.
    [Fact]
    public async Task RetryExhausted()
    {
        var attempts = 0;
        var config = ConfigFor(_ =>
        {
            Interlocked.Increment(ref attempts);
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.TryAddWithoutValidation("Retry-After", "0");
            return limited;
        }, maxConnectRetries: 1);

        var e = await Assert.ThrowsAsync<TransportException>(() => Transport.StreamRequestAsync(config));
        Assert.Equal(HttpStatusCode.TooManyRequests, e.StatusCode);
        Assert.Equal(2, attempts);
    }

    private static HttpResponseMessage Busy(int status, HttpContent content)
    {
        var busy = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        busy.Headers.TryAddWithoutValidation("Retry-After", "0");
        return busy;
    }

    // Not in pigo: after the last retry the error says why, in the server's words.
    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(529)]
    public async Task RetryExhaustedSaysWhy(int status)
    {
        var attempts = 0;
        var config = ConfigFor(_ => Busy(status, new StringContent(
            $$"""{"error":{"message":"busy, attempt {{++attempts}}"},"user_id":"user_fake"}""")), maxConnectRetries: 1);

        var e = await Assert.ThrowsAsync<TransportException>(() => Transport.StreamRequestAsync(config));
        Assert.Equal($"transport: upstream {status}: busy, attempt 2", e.Message);
        Assert.Equal(status, (int)e.StatusCode!);
    }

    // Not in pigo: a long Retry-After is reported at once instead of waited out.
    // The last value is beyond what Task.Delay accepts.
    [Theory]
    [InlineData("61", "2m")]
    [InlineData("3600", "1h")]
    [InlineData("99999999", "1157d 9h")]
    public async Task LongRetryAfterIsReportedNotAwaited(string retryAfter, string shown)
    {
        var attempts = 0;
        var config = ConfigFor(_ =>
        {
            attempts++;
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"daily limit"}}"""),
            };
            busy.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return busy;
        });

        var e = await Assert.ThrowsAsync<TransportException>(
            () => Transport.StreamRequestAsync(config).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal($"transport: upstream 429: daily limit (the server asks to wait {shown}; not retrying)", e.Message);
        Assert.Equal(1, attempts);
    }

    // Up to a minute is still waited for: the request is not given up.
    [Fact]
    public async Task ShortRetryAfterIsStillAwaited()
    {
        var config = ConfigFor(_ =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.TryAddWithoutValidation("Retry-After", "60");
            return busy;
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Transport.StreamRequestAsync(config, cancel.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(61, "2m")]
    [InlineData(3599, "1h")]
    [InlineData(83_100, "23h 5m")]
    [InlineData(86_400, "1d")]
    [InlineData(262_800, "3d 1h")]
    public void WaitIsWrittenForPeople(int seconds, string expected) =>
        Assert.Equal(expected, Transport.FormatWait(TimeSpan.FromSeconds(seconds)));

    // An error body that never ends must not hang the run.
    [Theory]
    [InlineData(429, "transport: upstream 429")]
    [InlineData(400, "transport: upstream 400: ")]
    public async Task EndlessErrorBodyIsAbandoned(int status, string expected)
    {
        var config = ConfigFor(_ => Busy(status, new StreamContent(new ChannelStream())),
            maxConnectRetries: 1, idle: TimeSpan.FromMilliseconds(100));

        var e = await Assert.ThrowsAsync<TransportException>(
            () => Transport.StreamRequestAsync(config).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(expected, e.Message);
    }

    // The caller's own cancellation is not mistaken for that time limit.
    [Fact]
    public async Task CancellingWhileReadingAnErrorBody()
    {
        var config = ConfigFor(_ => Busy(400, new StreamContent(new ChannelStream())));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Transport.StreamRequestAsync(config, cancel.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData("""{"error":{"message":"Provider returned error","metadata":{"raw":"m:free is rate-limited upstream."}}}""", "m:free is rate-limited upstream.")]
    [InlineData("""{"error":{"message":"Provider returned error","metadata":{"raw":"{\"error\":{\"message\":\"inner\"}}"}}}""", "inner")]
    [InlineData("""{"error":{"message":"free-models-per-day","metadata":{"headers":{}}}}""", "free-models-per-day")]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", "Overloaded")]
    [InlineData("""[{"error":{"code":503,"message":"high demand"}}]""", "high demand")]
    [InlineData("""{"error":"server busy"}""", "server busy")]
    [InlineData("""{"message":"slow down"}""", "slow down")]
    [InlineData("""{"status":429,"title":"Too Many Requests"}""", """{"status":429,"title":"Too Many Requests"}""")]
    [InlineData("""{"error":{"message":"cut o""", """{"error":{"message":"cut o""")]
    [InlineData("two\r\n lines \u001b[31m", "two lines [31m")]
    [InlineData("<html>busy</html>", "")]
    [InlineData("", "")]
    public void ErrorReasonPicksTheSentence(string body, string expected) =>
        Assert.Equal(expected, Transport.ErrorReason(body));

    [Fact]
    public void ErrorReasonIsCutShort() =>
        Assert.Equal(new string('x', 500) + "…", Transport.ErrorReason(new string('x', 4096)));

    // The idle watchdog fires a terminal error when the server sends nothing.
    [Fact]
    public async Task IdleWatchdog()
    {
        var body = new ChannelStream(); // never written: no data at all
        var stream = await Transport.StreamRequestAsync(ConfigFor(_ => Sse(body), idle: TimeSpan.FromMilliseconds(100)));

        var final = await stream.ResultAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(StopReasons.Error, final.StopReason);
        Assert.StartsWith("idle timeout", final.ErrorMessage);
    }

    // Not in pigo: keep-alive comments keep the idle watchdog quiet, but with no
    // event ever completing, the content-stall watchdog (idle×1.2) fires.
    [Fact]
    public async Task StallWatchdog()
    {
        var body = new ChannelStream();
        using var stop = new CancellationTokenSource();
        var pinger = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                body.Write(": ping\n");
                await Task.Delay(20);
            }
        });
        var stream = await Transport.StreamRequestAsync(ConfigFor(_ => Sse(body), idle: TimeSpan.FromMilliseconds(100)));

        var final = await stream.ResultAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await stop.CancelAsync();
        await pinger;

        Assert.Equal(StopReasons.Error, final.StopReason);
        Assert.Equal("content stall timeout", final.ErrorMessage);
    }

    [Fact]
    public void RetryAfterParsing()
    {
        using var absent = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.Equal(TimeSpan.Zero, Transport.RetryAfter(absent));

        using var seconds = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        seconds.Headers.TryAddWithoutValidation("Retry-After", "3");
        Assert.Equal(TimeSpan.FromSeconds(3), Transport.RetryAfter(seconds));
    }

    // Not in pigo: the Go-duration parser behind PINET_STREAM_IDLE_TIMEOUT.
    [Theory]
    [InlineData("100ms", 100)]
    [InlineData("5s", 5_000)]
    [InlineData("3m", 180_000)]
    [InlineData("1h30m", 5_400_000)]
    [InlineData("1.5s", 1_500)]
    [InlineData(null, 300_000)]
    [InlineData("soon", 300_000)]
    [InlineData("0s", 300_000)]
    public void IdleTimeoutFromEnvironment(string? value, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), Transport.ResolveIdleTimeout(value));
    }
}
