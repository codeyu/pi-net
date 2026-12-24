// This file implements the headless / stdio run modes (US-020, FR-18): a
// non-interactive driver that runs the agent loop over a single prompt for
// scripting and CI. Two output modes are supported, mirroring pi's print-mode
// and rpc/stream-json protocols:
//
//   - Print: run the loop to completion and write only the final assistant
//     text to the output (the "-p / --print" mode).
//   - StreamJson: serialize every AgentEvent as a line-delimited JSON object
//     as it is emitted (the "--output-format stream-json" mode), so a parent
//     process can consume the run incrementally.
//
// The run's success/failure is reported to the caller so the CLI can map it
// to a process exit code: a run whose final assistant message carries
// stopReason error/aborted throws RunFailedException; a run whose stream
// result fails rethrows that failure. The library never exits the process.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Runtime;

/// <summary>HeadlessMode selects how a headless run reports its progress and result.</summary>
public enum HeadlessMode
{
    /// <summary>Print runs the loop to completion and writes only the final assistant text.</summary>
    Print,

    /// <summary>StreamJson writes each AgentEvent as a line-delimited JSON object as it is emitted.</summary>
    StreamJson,
}

/// <summary>HeadlessConfig configures a headless run.</summary>
public sealed class HeadlessConfig
{
    /// <summary>Run is the loop configuration (provider stream, tools, hooks).</summary>
    public required RunConfig Run { get; init; }

    /// <summary>Mode selects print vs stream-json output. Defaults to Print.</summary>
    public HeadlessMode Mode { get; init; }

    /// <summary>SessionId goes out with the first event of StreamJson, for a later --resume. Null when nothing is saved.</summary>
    public string? SessionId { get; init; }

    /// <summary>Out receives the run output (final text or JSON lines). Required.</summary>
    public TextWriter? Out { get; init; }

    /// <summary>Observe sees every event, in both modes.</summary>
    public Action<AgentEvent>? Observe { get; init; }
}

/// <summary>
/// RunFailedException is thrown by RunAsync when the agent run ended in a
/// failure state (stopReason error/aborted). The CLI maps it to a non-zero
/// exit code.
/// </summary>
public sealed class RunFailedException(string reason) : Exception(reason.Length == 0 ? "agent run failed" : "agent run failed: " + reason)
{
    /// <summary>Reason is the stopReason (or error message) that marked the run as failed.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Headless runs the agent loop non-interactively.</summary>
public static class Headless
{
    // Go's json.Marshal escapes only HTML-significant characters; the default
    // .NET encoder would also escape every non-ASCII character (Chinese text
    // becomes \uXXXX). The relaxed encoder keeps the line readable; it is not
    // meant to be embedded in HTML.
    private static readonly JsonSerializerOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// RunAsync runs the agent loop for the already-assembled agentContext and
    /// drives output per config.Mode. It completes when the run ends: normally
    /// on success, or by throwing (RunFailedException, the stream's own failure,
    /// the first output write failure, or OperationCanceledException when
    /// cancellationToken was cancelled). It never returns before the event
    /// stream is fully drained, so the loop's producer is never left blocked.
    /// </summary>
    /// <exception cref="ArgumentException">config.Out is null.</exception>
    public static async Task RunAsync(AgentContext agentContext, HeadlessConfig config, CancellationToken cancellationToken = default)
    {
        var output = config.Out ?? throw new ArgumentException("headless: nil output writer", nameof(config));
        var stream = AgentLoop.Start(agentContext, config.Run, cancellationToken);

        AssistantMessage? lastAssistant = null;
        var stats = new RunStats();
        // writeError holds the first stream-json write failure. Draining goes on
        // after it so the loop's producer never blocks on an emit nobody reads
        // (the no-leak contract holds even on a broken pipe).
        Exception? writeError = null;
        await foreach (var ev in stream.Events(CancellationToken.None))
        {
            stats.Apply(ev);
            config.Observe?.Invoke(ev);
            if (config.Mode == HeadlessMode.StreamJson && writeError is null)
            {
                try
                {
                    await WriteEventJsonAsync(output, ev, config.SessionId, stats);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    writeError = e;
                }
            }
            if (ev is TurnEndEvent turnEnd)
            {
                lastAssistant = turnEnd.Message;
            }
        }
        if (writeError is not null)
        {
            throw writeError;
        }

        // Go reads the result with the run's context: once it is cancelled,
        // Result reports the cancellation, so a cancelled run never counts as a
        // success (even when it ended before any assistant message existed).
        cancellationToken.ThrowIfCancellationRequested();
        var messages = await stream.ResultAsync(CancellationToken.None);
        // The last turn_end message is the run's final reply. pigo prefers the
        // result's last assistant message, but in pi-net an error reply that
        // never entered the context (article 18.1) is not in the result: a run
        // whose last turn failed would then read as turn 1's success (seen live,
        // 24.1). The result only fills in when no turn ended.
        lastAssistant ??= messages.OfType<AssistantMessage>().LastOrDefault();

        if (config.Mode == HeadlessMode.Print)
        {
            var text = lastAssistant is null ? "" : lastAssistant.Content.ContentToText();
            await output.WriteAsync(text);
            if (text.Length > 0 && !text.EndsWith('\n'))
            {
                await output.WriteAsync('\n');
            }
            await output.FlushAsync(CancellationToken.None);
        }

        switch (lastAssistant?.StopReason)
        {
            case StopReasons.Error:
                throw new RunFailedException(lastAssistant.ErrorMessage is { Length: > 0 } reason ? reason : "error");
            case StopReasons.Aborted:
                throw new RunFailedException("aborted");
        }
    }

    // WriteEventJsonAsync serializes one AgentEvent as a single line of JSON,
    // terminated by a newline. The envelope always carries a "type"
    // discriminant so a consumer can dispatch without positional knowledge.
    private static async Task WriteEventJsonAsync(TextWriter output, AgentEvent ev, string? sessionId, RunStats stats)
    {
        var envelope = EventEnvelope(ev);
        if (ev is AgentStartEvent && sessionId is not null)
        {
            envelope["sessionId"] = sessionId;
        }
        if (ev is AgentEndEvent)
        {
            envelope["stats"] = StatsJson(stats);
        }
        await output.WriteAsync(envelope.ToJsonString(LineOptions) + "\n");
        await output.FlushAsync(CancellationToken.None);
    }

    private static JsonObject StatsJson(RunStats stats) => new()
    {
        ["requests"] = stats.Requests,
        ["requestsCounted"] = stats.Counted, // the tokens are of these
        ["inputTokens"] = stats.InputTokens,
        ["outputTokens"] = stats.OutputTokens,
        ["cutOff"] = stats.CutOff,
        ["summaries"] = stats.Summaries,
        ["tools"] = new JsonObject(stats.Tools.Select(t => KeyValuePair.Create<string, JsonNode?>(t.Key, new JsonObject
        {
            ["calls"] = t.Value.Calls, ["failed"] = t.Value.Failed, ["elapsedMs"] = (long)t.Value.Time.TotalMilliseconds,
        }))),
    };

    /// <summary>
    /// EventEnvelope maps an AgentEvent onto a JSON object with a "type"
    /// discriminant plus the event's observable payload. Only fields that are
    /// safe and useful over the wire are included (assistant text, tool
    /// ids/names, stop reasons) — never secrets.
    /// </summary>
    internal static JsonObject EventEnvelope(AgentEvent ev)
    {
        var envelope = new JsonObject { ["type"] = ev.EventType };
        switch (ev)
        {
            case AgentEndEvent e:
                envelope["messageCount"] = e.Messages.Count;
                break;
            case TurnEndEvent e:
                envelope["stopReason"] = e.Message.StopReason;
                if (e.Message.Content.ContentToText() is { Length: > 0 } turnText)
                {
                    envelope["text"] = turnText;
                }
                if (e.Message.ToolCalls() is { Count: > 0 } calls)
                {
                    envelope["toolCalls"] = new JsonArray([.. calls.Select(c => JsonValue.Create(c.Name))]);
                }
                break;
            case MessageUpdateEvent { Message: AssistantMessage assistant }:
                if (assistant.Content.ContentToText() is { Length: > 0 } updateText)
                {
                    envelope["text"] = updateText;
                }
                break;
            case HookEvent e:
                envelope["hook"] = e.Hook;
                envelope["text"] = e.Text;
                break;
            case GoalEvent e:
                envelope["status"] = e.Status;
                envelope["text"] = e.Text;
                break;
            case WaitEvent e:
                envelope["waitMs"] = (long)e.Wait.TotalMilliseconds;
                envelope["reason"] = e.Reason;
                break;
            case ReminderEvent e:
                envelope["about"] = e.Message.About;
                envelope["text"] = e.Message.Text;
                break;
            case CompactionStartEvent e:
                envelope["tokens"] = e.Tokens;
                break;
            case CompactionEndEvent e:
                envelope["tokensBefore"] = e.TokensBefore;
                envelope["tokensAfter"] = e.TokensAfter;
                envelope["summarized"] = e.Summarized;
                envelope["kept"] = e.Kept;
                if (e.Error is not null)
                {
                    envelope["error"] = e.Error;
                }
                break;
            case ToolExecutionStartEvent e:
                envelope["toolCallId"] = e.ToolCallId;
                envelope["toolName"] = e.ToolName;
                break;
            case ToolExecutionUpdateEvent e:
                envelope["toolCallId"] = e.ToolCallId;
                envelope["toolName"] = e.ToolName;
                if (e.PartialResult.Details is SubAgentProgress of)
                {
                    envelope["event"] = EventEnvelope(of.Event);
                }
                break;
            case ToolExecutionEndEvent e:
                envelope["toolCallId"] = e.ToolCallId;
                envelope["toolName"] = e.ToolName;
                envelope["isError"] = e.IsError;
                if (e.Elapsed is { } elapsed)
                {
                    envelope["elapsedMs"] = (long)elapsed.TotalMilliseconds;
                }
                break;
        }
        return envelope;
    }
}
