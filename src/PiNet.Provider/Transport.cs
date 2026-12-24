// This file implements the shared transport driver (US-007 support): a
// provider-agnostic layer that turns an HTTP request into a stream of
// AssistantMessageEvents. Each provider degenerates to a stateful IDecoder; the
// transport owns HTTP + SSE line parsing + retry + dual watchdogs + the dual
// failure model.
//
// The design mirrors pi's providerio: the transport never throws a runtime
// failure once streaming has begun — it rides the stream as a terminal
// StreamErrorEvent. Only the earliest "cannot build the stream" case (bad
// request construction, connection never established) throws.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiNet.Provider;

/// <summary>
/// IDecoder is the per-provider stateful SSE payload decoder. The transport calls
/// Decode for every complete SSE data payload (one event's worth of text) and
/// Finish once the stream ends so the decoder can flush any buffered terminal
/// event.
/// </summary>
public interface IDecoder
{
    /// <summary>
    /// Decode turns one SSE data payload into zero or more events. Throwing is
    /// treated as a runtime stream failure (terminal error event).
    /// </summary>
    IReadOnlyList<AssistantMessageEvent> Decode(string payload);

    /// <summary>Finish flushes any trailing state, returning a final batch of events.</summary>
    IReadOnlyList<AssistantMessageEvent> Finish();
}

/// <summary>TransportConfig configures a single StreamRequestAsync run.</summary>
public sealed class TransportConfig
{
    /// <summary>Client is the HTTP client; a shared default client is used when null.</summary>
    public HttpClient? Client { get; init; }

    /// <summary>
    /// NewRequest builds a fresh request for each connection attempt. It is called
    /// once per connect (initial + retries) so retries never replay a consumed
    /// body — the caller owns idempotent request construction.
    /// </summary>
    public required Func<HttpRequestMessage> NewRequest { get; init; }

    /// <summary>Decoder converts SSE payloads to events (required).</summary>
    public required IDecoder Decoder { get; init; }

    /// <summary>MaxConnectRetries bounds connect-only retries (0 = default 2).</summary>
    public int MaxConnectRetries { get; init; }

    /// <summary>
    /// IdleTimeout overrides the idle watchdog window. When null it comes from
    /// PINET_STREAM_IDLE_TIMEOUT, else 5 minutes. (Not in pigo: per-run config
    /// keeps tests independent of process-wide environment variables.)
    /// </summary>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>OnWait is called before a wait the user would notice.</summary>
    public WaitCallback? OnWait { get; init; }
}

/// <summary>
/// TransportException is the typed early failure of StreamRequestAsync: the
/// request could not be built, the connection failed, or the server answered
/// with an error status (StatusCode set).
/// </summary>
public sealed class TransportException(string message, Exception? inner = null, HttpStatusCode? statusCode = null)
    : Exception(message, inner)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

/// <summary>Transport runs HTTP requests as provider event streams.</summary>
public static partial class Transport
{
    /// <summary>The environment variable overriding the idle watchdog window (Go duration syntax, e.g. "3m").</summary>
    public const string IdleTimeoutEnvVar = "PINET_STREAM_IDLE_TIMEOUT";

    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);

    private static readonly HttpClient DefaultClient = new();

    // An error body may never end; the status alone is better than waiting on it.
    private static readonly TimeSpan MaxErrorBodyWait = TimeSpan.FromSeconds(5);

    // The longest Retry-After worth waiting for. Per-minute limits reset within
    // it; anything longer is reported so the user can decide.
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan NoticeableWait = TimeSpan.FromSeconds(5);

    private const int MaxReasonLength = 500;

    // Sentinel exceptions for watchdog classification.
    private static readonly TimeoutException StreamIdle = new("stream idle timeout");
    private static readonly TimeoutException StreamStall = new("stream content stall");

    /// <summary>
    /// StreamRequestAsync runs config as a transport stream. Per the dual failure
    /// model it throws only when the very first request cannot be built or the
    /// initial connection can never be established; every runtime failure once
    /// streaming begins rides the returned stream as a terminal StreamErrorEvent.
    /// </summary>
    /// <exception cref="ArgumentException">NewRequest or Decoder is null.</exception>
    /// <exception cref="TransportException">The stream could not be established.</exception>
    public static async Task<AssistantMessageEventStream> StreamRequestAsync(
        TransportConfig config, CancellationToken cancellationToken = default)
    {
        if (config.NewRequest is null)
        {
            throw new ArgumentException("transport: NewRequest is required", nameof(config));
        }
        if (config.Decoder is null)
        {
            throw new ArgumentException("transport: Decoder is required", nameof(config));
        }
        var client = config.Client ?? DefaultClient;
        var maxRetries = config.MaxConnectRetries == 0 ? 2 : config.MaxConnectRetries;
        var idle = config.IdleTimeout ?? ResolveIdleTimeout(Environment.GetEnvironmentVariable(IdleTimeoutEnvVar));

        // Connect once up front so a "cannot even build the stream" failure
        // surfaces as an exception (the only early-error case per FR-13).
        var response = await ConnectAsync(client, config.NewRequest, maxRetries, idle, config.OnWait, cancellationToken);

        var stream = ProviderStream.Create();
        _ = Task.Run(() => PumpAsync(stream, response, config.Decoder, idle, cancellationToken), CancellationToken.None);
        return stream;
    }

    // ConnectAsync performs the initial connection with retry. It only retries
    // when the server explicitly signals a retryable condition (429/503/529) or
    // the attempt timed out; it never replays a consumed stream, so retrying at
    // connect time is always safe.
    private static async Task<HttpResponseMessage> ConnectAsync(
        HttpClient client, Func<HttpRequestMessage> newRequest, int maxRetries, TimeSpan idle,
        WaitCallback? onWait, CancellationToken cancellationToken)
    {
        var bodyWait = idle < MaxErrorBodyWait ? idle : MaxErrorBodyWait;
        TransportException? lastError = null;
        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            HttpRequestMessage request;
            try
            {
                request = newRequest();
            }
            catch (Exception e)
            {
                throw new TransportException($"transport: build request: {e.Message}", e);
            }

            HttpResponseMessage response;
            try
            {
                // ResponseHeadersRead: return as soon as the headers arrive. The
                // default (ResponseContentRead) buffers the whole body first,
                // which for an endless SSE stream means never returning.
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ClassifyTransportError(e);
                if (!IsRetryableNetworkError(e) || attempt == maxRetries)
                {
                    throw lastError;
                }
                await SleepBackoffAsync(attempt, TimeSpan.Zero, cancellationToken);
                continue;
            }
            finally
            {
                request.Dispose();
            }

            var status = (int)response.StatusCode;
            if (status is 429 or 503 or 529)
            {
                // Not in pigo: the last attempt reports why, and a wait that is
                // too long makes this the last attempt.
                var body = await ReadPrefixAsync(response, 4096, bodyWait, cancellationToken);
                var wait = RetryAfter(response) is var asked && asked > TimeSpan.Zero ? asked : WaitInBody(body);
                var tooLong = wait > MaxRetryWait;
                if (attempt == maxRetries || tooLong)
                {
                    var reason = ErrorReason(body);
                    response.Dispose();
                    throw new TransportException(
                        $"transport: upstream {status}" + (reason.Length == 0 ? "" : ": " + reason)
                            + (tooLong ? $" (the server asks to wait {FormatWait(wait)}; not retrying)" : ""),
                        statusCode: response.StatusCode);
                }
                response.Dispose();
                if (wait > TimeSpan.Zero)
                {
                    // Sub-agents that hit a limit together are told the same time.
                    wait += TimeSpan.FromMilliseconds(Random.Shared.Next(1000));
                }
                if (wait >= NoticeableWait && onWait is not null)
                {
                    var why = ErrorReason(body);
                    await onWait(wait, $"upstream {status}" + (why.Length == 0 ? "" : ": " + why), cancellationToken);
                }
                await SleepBackoffAsync(attempt, wait, cancellationToken);
                continue;
            }
            if (status >= 400)
            {
                var body = await ReadPrefixAsync(response, 4096, bodyWait, cancellationToken);
                response.Dispose();
                throw new TransportException($"transport: upstream {status}: {body.Trim()}", statusCode: response.StatusCode);
            }
            return response;
        }
        throw lastError ?? new TransportException("transport: no connection attempt was made");
    }

    // PumpAsync drives the SSE read loop with dual watchdogs, decoding payloads
    // and forwarding events onto the stream. All runtime failures become a
    // terminal error event; PumpAsync always closes the stream.
    private static async Task PumpAsync(
        AssistantMessageEventStream stream, HttpResponseMessage response, IDecoder decoder,
        TimeSpan idle, CancellationToken cancellationToken)
    {
        // The content-stall watchdog is slightly slacker than idle (idle×1.2) so
        // a slow but progressing stream is not killed by the stall guard.
        var stall = idle * 1.2;

        // Each watchdog is a CancellationTokenSource on a timer; CancelAfter
        // re-arms it. Reads observe the linked token, so whichever fires first
        // (caller, idle, stall) cancels the pending read.
        using var idleCts = new CancellationTokenSource(idle);
        using var stallCts = new CancellationTokenSource(stall);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, idleCts.Token, stallCts.Token);

        var dataBuf = new System.Text.StringBuilder();

        async Task FailAsync(string message, Exception error) =>
            await stream.EmitAsync(new StreamErrorEvent(new AssistantMessage([])
            {
                StopReason = StopReasons.Error,
                ErrorMessage = message,
            }, error), CancellationToken.None);

        async Task EmitAllAsync(IReadOnlyList<AssistantMessageEvent> events)
        {
            foreach (var ev in events)
            {
                await stream.EmitAsync(ev, cancellationToken);
            }
        }

        // FlushAsync decodes the accumulated payload. Returns false after a
        // terminal failure was emitted.
        async Task<bool> FlushAsync()
        {
            if (dataBuf.Length == 0)
            {
                return true;
            }
            var payload = dataBuf.ToString();
            dataBuf.Clear();
            if (payload == "[DONE]")
            {
                return true;
            }
            IReadOnlyList<AssistantMessageEvent> events;
            try
            {
                events = decoder.Decode(payload);
            }
            catch (Exception e)
            {
                await FailAsync("decode error: " + e.Message, e);
                return false;
            }
            await EmitAllAsync(events);
            return true;
        }

        try
        {
            using (response)
            {
                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(body);
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(readCts.Token);
                    }
                    catch (OperationCanceledException e)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            await FailAsync("stream aborted", e);
                        }
                        else if (idleCts.IsCancellationRequested)
                        {
                            await FailAsync("idle timeout: no data received", StreamIdle);
                        }
                        else
                        {
                            await FailAsync("content stall timeout", StreamStall);
                        }
                        return;
                    }
                    catch (Exception e)
                    {
                        await FailAsync("read error: " + ClassifyTransportError(e).Message, e);
                        return;
                    }

                    if (line is null)
                    {
                        // Clean EOF: flush any buffered payload, then finish the decoder.
                        if (!await FlushAsync())
                        {
                            return;
                        }
                        IReadOnlyList<AssistantMessageEvent> finalEvents;
                        try
                        {
                            finalEvents = decoder.Finish();
                        }
                        catch (Exception e)
                        {
                            await FailAsync("finish error: " + e.Message, e);
                            return;
                        }
                        await EmitAllAsync(finalEvents);
                        return;
                    }

                    // Any line resets the idle watchdog; a flushed event resets stall.
                    idleCts.CancelAfter(idle);
                    if (line.Length == 0)
                    {
                        // Blank line = event boundary: flush accumulated data.
                        if (!await FlushAsync())
                        {
                            return;
                        }
                        stallCts.CancelAfter(stall);
                    }
                    else if (line.StartsWith(':'))
                    {
                        // Comment / keep-alive: ignore payload, idle already reset.
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        dataBuf.Append(line.AsSpan("data:".Length).Trim());
                    }
                    // Other fields (event:, id:, retry:) are ignored by our decoders.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled while an event was being handed to the
            // consumer; the stream is closed below without a result.
        }
        finally
        {
            stream.Close();
        }
    }

    /// <summary>
    /// ResolveIdleTimeout parses a Go-style duration ("100ms", "5s", "3m",
    /// "1h30m"), falling back to 5 minutes when absent, invalid or not positive.
    /// </summary>
    internal static TimeSpan ResolveIdleTimeout(string? value)
    {
        if (string.IsNullOrEmpty(value) || !GoDuration().IsMatch(value))
        {
            return DefaultIdleTimeout;
        }
        return Duration(value) is var total && total > TimeSpan.Zero ? total : DefaultIdleTimeout;
    }

    // Duration adds up the parts of a Go-style duration.
    private static TimeSpan Duration(string value)
    {
        var total = TimeSpan.Zero;
        foreach (Match m in GoDurationPart().Matches(value))
        {
            var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            total += m.Groups[2].Value switch
            {
                "ms" => TimeSpan.FromMilliseconds(n),
                "s" => TimeSpan.FromSeconds(n),
                "m" => TimeSpan.FromMinutes(n),
                _ => TimeSpan.FromHours(n),
            };
        }
        return total;
    }

    [GeneratedRegex(@"^(\d+(\.\d+)?(ms|s|m|h))+$")]
    private static partial Regex GoDuration();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)(ms|s|m|h)")]
    private static partial Regex GoDurationPart();

    /// <summary>
    /// RetryAfter reads a Retry-After header (seconds or HTTP-date), returning
    /// zero when absent or already in the past.
    /// </summary>
    internal static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            return delta;
        }
        if (header?.Date is { } date && date - DateTimeOffset.UtcNow is { } until && until > TimeSpan.Zero)
        {
            return until;
        }
        return TimeSpan.Zero;
    }

    /// <summary>
    /// WaitInBody finds how long to wait in an error body, zero when it does not
    /// say. Google sends no Retry-After, but a "retryDelay", which it rounds down, and
    /// a sentence with the exact time, so the longest one counts. OpenAI and Groq
    /// write "Please try again in 1.2s".
    /// </summary>
    internal static TimeSpan WaitInBody(string body) =>
        WaitWords().Matches(body).Select(m => Duration(m.Groups[1].Value)).DefaultIfEmpty().Max();

    // \\? because OpenRouter passes such a body on as text inside its own.
    [GeneratedRegex(@"(?:retryDelay\\?""\s*:\s*\\?""|(?:retry|try again) in )((?:\d{1,6}(?:\.\d+)?(?:ms|s|m|h))+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WaitWords();

    // FormatWait writes a wait of over a minute for people, rounded up to whole
    // minutes: "2m", "1h", "23h 5m", "3d 1h".
    internal static string FormatWait(TimeSpan wait)
    {
        var minutes = (long)Math.Ceiling(wait.TotalMinutes);
        var (d, h, m) = (minutes / 1440, minutes / 60 % 24, minutes % 60);
        var (big, small) = d > 0 ? ($"{d}d", h > 0 ? $"{h}h" : "")
            : h > 0 ? ($"{h}h", m > 0 ? $"{m}m" : "")
            : ($"{m}m", "");
        return small.Length == 0 ? big : big + " " + small;
    }

    // SleepBackoffAsync waits for the retry delay (Retry-After if given, else
    // exponential 1s, 2s, 4s…), honoring cancellation.
    private static Task SleepBackoffAsync(int attempt, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        var delay = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(1 << attempt);
        return Task.Delay(delay, cancellationToken);
    }

    // IsRetryableNetworkError reports whether a SendAsync failure is a transient
    // timeout worth reconnecting for (HttpClient.Timeout surfaces as a
    // TaskCanceledException that the caller did not request).
    private static bool IsRetryableNetworkError(Exception e) =>
        e is TaskCanceledException || e.InnerException is TimeoutException;

    // ClassifyTransportError maps a low-level exception to a typed, descriptive
    // TransportException.
    private static TransportException ClassifyTransportError(Exception e) => e switch
    {
        TransportException t => t,
        TaskCanceledException or TimeoutException => new($"transport: network timeout: {e.Message}", e),
        HttpRequestException or IOException => new($"transport: network error: {e.Message}", e),
        _ => new($"transport: {e.Message}", e),
    };

    /// <summary>
    /// ErrorReason picks the sentence meant for people out of an error body:
    /// {"error":{"message":…}}, {"error":"…"} or {"message":…}. OpenRouter wraps
    /// the model host's own error in error.metadata.raw and says only "Provider
    /// returned error" in message, so raw wins. Other text is returned as it is,
    /// on one line and cut short; an HTML page yields "".
    /// </summary>
    internal static string ErrorReason(string body)
    {
        var text = body.Trim();
        if (text.StartsWith('<'))
        {
            return "";
        }
        text = string.Join(' ', (FindReason(text) ?? text).Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        text = string.Concat(text.Where(c => !char.IsControl(c)));
        return text.Length <= MaxReasonLength ? text : text[..MaxReasonLength] + "…";
    }

    // FindReason returns null when text is not JSON or has no known field.
    private static string? FindReason(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0]; // Google wraps some errors in a list
            }
            if (Field(root, "error") is { } error)
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return Text(error);
                }
                root = error;
            }
            if (Field(root, "metadata") is { } metadata && Text(Field(metadata, "raw")) is { } raw)
            {
                return FindReason(raw) ?? raw; // raw may itself be a JSON error
            }
            return Text(Field(root, "message"));
        }
        catch (JsonException)
        {
            return null;
        }

        static JsonElement? Field(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : null;

        static string? Text(JsonElement? e) =>
            e is { ValueKind: JsonValueKind.String } s && s.GetString() is { } t && !string.IsNullOrWhiteSpace(t) ? t : null;
    }

    // ReadPrefixAsync reads at most maxChars characters of an error body, or ""
    // when it cannot be read within maxWait.
    private static async Task<string> ReadPrefixAsync(
        HttpResponseMessage response, int maxChars, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(maxWait);
        try
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            var buffer = new char[maxChars];
            var read = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token);
            return new string(buffer, 0, read);
        }
        catch (Exception e) when (e is IOException or HttpRequestException
            || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return "";
        }
    }
}
