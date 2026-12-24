// This file has no counterpart in pigo (pi-net 28.1). A run that is interrupted
// or fails leaves whatever it had in the context: a reply cut off in the middle
// of a tool call, a tool call whose result never came, an empty reply. While
// every prompt had its own context that did not matter; once a conversation is
// shared across prompts and saved to disk (article 28), each later request would
// carry the leftovers, and provider protocols do not allow them.

namespace PiNet.Runtime;

/// <summary>
/// ContextRepair makes a message list valid to send. It never changes the
/// conversation itself: the stored history stays what really happened, and a
/// session saved before this existed is repaired on its next request too.
/// </summary>
internal static class ContextRepair
{
    internal const string InterruptedToolCallMessage =
        "The run was interrupted before this tool call returned a result. " +
        "It may or may not have taken effect; check before repeating it.";

    /// <summary>
    /// ForRequest returns the messages from the last compaction on, which becomes a
    /// user message with the summary, with each reminder as a user message, and with, for every assistant reply:
    ///   - tool calls that have no result removed when the reply itself was cut
    ///     off (they never ran, and their arguments may be incomplete), or
    ///     answered with an error result when the reply was complete (the tool
    ///     may have run);
    ///   - no signed thinking when the reply was cut off, or when it is from before
    ///     the last compaction: Anthropic's models since Opus 5.5 check that what
    ///     came before their thinking is still the same, and refuse the request;
    ///   - the whole reply left out when neither text nor a tool call remains.
    /// </summary>
    internal static List<Message> ForRequest(IReadOnlyList<Message> messages)
    {
        var repaired = new List<Message>(messages.Count);
        var last = Compaction.LastMarker(messages);
        var keptUntil = last < 0 ? -1 : last + ((CompactionMessage)messages[last]).KeptCount;
        for (var i = Math.Max(last, 0); i < messages.Count; i++)
        {
            if (messages[i] is CompactionMessage marker)
            {
                repaired.Add(Compaction.AsUserMessage(marker));
                continue;
            }
            if (messages[i] is ReminderMessage reminder)
            {
                repaired.Add(Reminders.AsUserMessage(reminder));
                continue;
            }
            if (messages[i] is not AssistantMessage assistant)
            {
                repaired.Add(messages[i]);
                continue;
            }

            // The results of a reply are the tool results directly after it. Ids
            // are only matched within that group: some gateways reuse them.
            var results = messages.Skip(i + 1).TakeWhile(m => m is ToolResultMessage).Cast<ToolResultMessage>().ToList();
            var answered = results.Select(r => r.ToolCallId).ToHashSet();
            var unanswered = assistant.ToolCalls().Where(c => !answered.Contains(c.Id)).ToList();

            if (WasCutOff(assistant) || (i <= keptUntil && assistant.ThinkingNeedsItsPast))
            {
                assistant = assistant.WithoutSignatures();
            }
            if (unanswered.Count > 0 && WasCutOff(assistant))
            {
                assistant = assistant with
                {
                    Content = [.. assistant.Content.Where(c => c is not ToolCallContent call || answered.Contains(call.Id))],
                };
                unanswered.Clear();
            }
            if (HasSomethingToSend(assistant))
            {
                repaired.Add(assistant);
            }
            repaired.AddRange(results);
            repaired.AddRange(unanswered.Select(c =>
                new ToolResultMessage(c.Id, c.Name, [new TextContent(InterruptedToolCallMessage)]) { IsError = true }));
            i += results.Count;
        }
        return repaired;
    }

    // A finished reply always has the provider's stop reason. A partial one,
    // back-filled while streaming, has none.
    private static bool WasCutOff(AssistantMessage message) =>
        message.StopReason is null or "" or StopReasons.Error or StopReasons.Aborted;

    private static bool HasSomethingToSend(AssistantMessage message) =>
        message.Content.Any(c => c is ToolCallContent || (c is TextContent text && !string.IsNullOrWhiteSpace(text.Text)));
}
