// This file implements streamAssistantResponse (US-003): it shapes the context
// into a provider request, resolves the API key dynamically, drives the
// provider stream, and back-fills the partial assistant message into the
// context while emitting message_start / message_update / message_end events.

namespace PiNet.Runtime;

/// <summary>
/// LoopConfig holds the pluggable behavior of the agent loop. Every hook is
/// optional (null = use the default), mirroring pi's optional callbacks.
/// </summary>
public sealed class LoopConfig
{
    /// <summary>Model is the model id passed to Stream.</summary>
    public string Model { get; set; } = "";

    /// <summary>ApiKey is the static fallback key when GetApiKey is null or returns empty.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>ThinkingLevel is the reasoning effort for requests; null leaves it to the model.</summary>
    public ThinkingLevel? ThinkingLevel { get; set; }

    /// <summary>
    /// Stream produces the provider stream. Required (defaults are wired by
    /// callers/tests, e.g. a fake provider).
    /// </summary>
    public StreamFn? Stream { get; set; }

    /// <summary>
    /// TransformContext optionally rewrites the message list before conversion
    /// (context trimming/injection). Contract: must not throw; on failure return
    /// a safe fallback. Runs first.
    /// </summary>
    public Func<IReadOnlyList<Message>, CancellationToken, IReadOnlyList<Message>>? TransformContext { get; set; }

    /// <summary>ConvertToLlm optionally filters UI-only messages. Defaults to identity. Must not throw.</summary>
    public Func<IReadOnlyList<Message>, IReadOnlyList<Message>>? ConvertToLlm { get; set; }

    /// <summary>
    /// GetApiKey optionally resolves a fresh key per request (handles short-lived
    /// token expiry). Falls back to ApiKey when null or it returns empty. It is
    /// asynchronous because resolving may refresh an OAuth token over the network;
    /// CredentialStore.GetApiKeyAsync can be assigned directly.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<string>>? GetApiKey { get; set; }

    /// <summary>Provider is the provider name passed to GetApiKey.</summary>
    public string Provider { get; set; } = "";

    /// <summary>
    /// ContextWindow is how many tokens the model can take. Before a request comes
    /// close to it, older messages are summarized. 0 = unknown, never.
    /// </summary>
    public int ContextWindow { get; set; }

    /// <summary>
    /// GetContextWindow optionally finds out the ContextWindow. It may take a
    /// request, so it is called only once the context is large enough to matter.
    /// Must not throw.
    /// </summary>
    public Func<CancellationToken, ValueTask<int>>? GetContextWindow { get; set; }

    /// <summary>Extra is forwarded to StreamConfig.Extra.</summary>
    public IReadOnlyDictionary<string, object?>? Extra { get; set; }

    // The key for one request: a fresh one, else the static one.
    internal async ValueTask<string> ResolveApiKeyAsync(CancellationToken cancellationToken) =>
        GetApiKey is not null && await GetApiKey(Provider, cancellationToken) is { Length: > 0 } fresh ? fresh : ApiKey;

    /// <summary>
    /// Clone returns a shallow copy. Go copies a struct when it is passed by
    /// value; a C# class is shared by reference, so the loop clones before it
    /// changes Model or ThinkingLevel for a run.
    /// </summary>
    internal LoopConfig Clone() => (LoopConfig)MemberwiseClone();
}

internal static class StreamResponse
{
    /// <summary>
    /// StreamAssistantResponseAsync runs one assistant turn: it builds the request
    /// from agentContext, streams the provider response, back-fills the partial
    /// into agentContext.Messages, and returns the final assistant message. The
    /// sequence (transformContext → convertToLlm → resolve key → stream → drain)
    /// is kept identical to pi. A request failure never throws — it arrives as a
    /// terminal assistant message with stopReason error/aborted. Only emit
    /// failures and caller cancellation propagate.
    /// </summary>
    internal static async Task<AssistantMessage> StreamAssistantResponseAsync(
        AgentContext agentContext, LoopConfig config, EmitFunc emit, CancellationToken cancellationToken)
    {
        // 1. transformContext (optional, must not throw).
        IReadOnlyList<Message> messages = agentContext.Messages;
        if (config.TransformContext is not null)
        {
            messages = config.TransformContext(messages, cancellationToken);
        }
        // 2. convertToLlm (filter UI-only; default identity).
        if (config.ConvertToLlm is not null)
        {
            messages = config.ConvertToLlm(messages);
        }
        // 3. shape the LLM context. ForRequest also makes the copy we need (the
        // back-fill below appends to agentContext.Messages while the provider may
        // still read) and drops what an interrupted run left behind (28.1).
        var llm = new LlmContext(agentContext.SystemPrompt, ContextRepair.ForRequest(messages), [.. agentContext.Tools]);

        // 4. resolve API key dynamically, fall back to static.
        var key = await config.ResolveApiKeyAsync(cancellationToken);

        // 5. build the provider stream.
        AssistantMessageEventStream stream;
        try
        {
            var streamFn = config.Stream ?? throw new InvalidOperationException("agent: LoopConfig.Stream is not set");
            stream = await streamFn(config.Model, llm, new StreamConfig
            {
                ApiKey = key,
                ThinkingLevel = config.ThinkingLevel,
                Extra = config.Extra,
                OnWait = (wait, reason, ct) => emit(new WaitEvent(wait, reason), ct),
            }, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Early "cannot build stream" failure: synthesize a terminal message so
            // the loop has a uniform assistant message to record.
            return NewErrorAssistantMessage(config, e);
        }

        // 6. drain the stream, back-filling the partial into the context.
        var addedPartial = false;
        void Backfill(AssistantMessage message)
        {
            if (!addedPartial)
            {
                agentContext.Messages.Add(message);
                addedPartial = true;
            }
            else
            {
                agentContext.Messages[^1] = message;
            }
        }

        await foreach (var ev in stream.Events(cancellationToken))
        {
            switch (ev)
            {
                case StreamStartEvent e:
                    Backfill(e.Partial);
                    await emit(new MessageStartEvent(e.Partial), cancellationToken);
                    break;
                case StreamTextEvent e:
                    Backfill(e.Partial);
                    await emit(new MessageUpdateEvent(e.Partial, e), cancellationToken);
                    break;
                case StreamThinkingEvent e:
                    Backfill(e.Partial);
                    await emit(new MessageUpdateEvent(e.Partial, e), cancellationToken);
                    break;
                case StreamToolCallEvent e:
                    Backfill(e.Partial);
                    await emit(new MessageUpdateEvent(e.Partial, e), cancellationToken);
                    break;
                case StreamDoneEvent e:
                    // Finalize: replace the placeholder partial, or append it if the
                    // provider sent done/error without a prior start.
                    Backfill(e.Message);
                    await emit(new MessageEndEvent(e.Message), cancellationToken);
                    return e.Message;
                case StreamErrorEvent e:
                    Backfill(e.Message);
                    await emit(new MessageEndEvent(e.Message), cancellationToken);
                    return e.Message;
            }
        }

        // 7. stream ended without done/error: fall back to the stream result.
        AssistantMessage final;
        try
        {
            final = await stream.ResultAsync(cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return NewErrorAssistantMessage(config, e);
        }
        Backfill(final);
        await emit(new MessageEndEvent(final), cancellationToken);
        return final;
    }

    // NewErrorAssistantMessage builds a terminal assistant message for a failure
    // that never produced a provider result.
    private static AssistantMessage NewErrorAssistantMessage(LoopConfig config, Exception error) => new([])
    {
        Model = config.Model,
        Provider = config.Provider,
        StopReason = StopReasons.Error,
        ErrorMessage = error.Message,
    };
}
