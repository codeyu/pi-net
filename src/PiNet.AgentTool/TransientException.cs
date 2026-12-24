// Trying a failed tool call again (Go: internal/agenttool/tool_retry.go).
//
// pigo decides from the outside, by the type and the words of any tool's error. A
// command's output is in its error, so a command that prints "connection refused"
// and fails is run three times, with everything it did before that. Here only the
// tool itself can say that another try does no harm, and bash never does.

using System.Net.Http.Headers;
using System.Net.Sockets;

namespace PiNet.AgentTool;

/// <summary>
/// TransientException is a failure that may be over in a moment. A tool that throws it
/// promises that this call has changed nothing, so that it can be made again.
/// </summary>
public sealed class TransientException(string message, Exception? inner = null) : IOException(message, inner)
{
    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);

    /// <summary>A server that wants to be left alone for longer than this is not asked again.</summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait first, when the other side has said so.</summary>
    public TimeSpan? Wait { get; init; }

    /// <summary>
    /// For is the exception to throw for cause: this one if it can pass by itself, else a
    /// plain one. An unknown host does not count, it is mostly a mistake in the name; nor
    /// does a timeout, which has cost enough time already.
    /// </summary>
    internal static IOException For(string message, Exception cause) =>
        CanPass(cause) ? new TransientException(message, cause) : new IOException(message, cause);

    private static bool CanPass(Exception? e) => e is not null && (e switch
    {
        SocketException s => s.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TryAgain,
        HttpRequestException h => h.HttpRequestError == HttpRequestError.ResponseEnded,
        HttpIOException h => h.HttpRequestError == HttpRequestError.ResponseEnded,
        // Windows: a virus scanner, an indexer or a build has the file open.
        IOException io => io.HResult is SharingViolation or LockViolation,
        _ => false,
    } || CanPass(e.InnerException));

    /// <summary>ForStatus is the exception for an answer that is not a success.</summary>
    internal static IOException ForStatus(string message, HttpResponseMessage response)
    {
        if ((int)response.StatusCode is not (429 or 502 or 503 or 504))
        {
            return new IOException(message);
        }
        return Delay(response.Headers.RetryAfter) switch
        {
            { } wait when wait > LongestWait => new IOException($"{message}; it asks to wait {Math.Ceiling(wait.TotalSeconds):0} seconds"),
            var wait => new TransientException(message) { Wait = wait },
        };
    }

    private static TimeSpan? Delay(RetryConditionHeaderValue? header) =>
        header?.Delta ?? (header?.Date is { } date && date > DateTimeOffset.UtcNow ? date - DateTimeOffset.UtcNow : null);

    /// <summary>Whether e, met while talking to a server, is about the connection.</summary>
    internal static bool IsConnection(Exception e) => e is HttpRequestException or HttpIOException or IOException { InnerException: SocketException };
}
