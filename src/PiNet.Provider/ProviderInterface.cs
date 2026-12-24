// This file defines the unified Provider interface and its dual failure model
// (US-007). A Provider turns a CompletionRequest into a stream of
// AssistantMessageEvents. Failures follow the same contract as StreamFn (FR-13):
//
//   - "cannot even build the stream" (bad config, missing model) → thrown exception.
//   - any runtime failure once streaming has begun → a terminal StreamErrorEvent
//     carrying an assistant message with stopReason=error/aborted, after which
//     the stream is closed. It is never thrown.
//
// Model carries provider-agnostic capability metadata so the loop and UI can
// reason about a model without knowing the concrete provider.

using System.Text.Json.Serialization;

namespace PiNet.Provider;

/// <summary>
/// Model is provider-agnostic metadata describing a single model's identity and
/// capabilities. Providers construct these; the loop/UI consume them.
/// </summary>
public sealed record Model
{
    /// <summary>Provider is the provider name (e.g. "anthropic", "openai").</summary>
    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    /// <summary>Id is the provider-specific model id (e.g. "claude-opus-4-8").</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>DisplayName is a human-friendly label; falls back to Id when empty.</summary>
    [JsonPropertyName("displayName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? DisplayName { get; init; }

    /// <summary>ContextWindow is the maximum input+output token window, 0 if unknown.</summary>
    [JsonPropertyName("contextWindow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ContextWindow { get; init; }

    /// <summary>MaxOutputTokens is the max tokens the model may emit per response, 0 if unknown.</summary>
    [JsonPropertyName("maxOutputTokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxOutputTokens { get; init; }

    /// <summary>SupportsThinking reports whether the model exposes a reasoning/thinking channel.</summary>
    [JsonPropertyName("supportsThinking"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsThinking { get; init; }

    /// <summary>SupportsTools reports whether the model can call tools.</summary>
    [JsonPropertyName("supportsTools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsTools { get; init; }

    /// <summary>SupportsImages reports whether the model can see images; null when that is not known.</summary>
    [JsonPropertyName("supportsImages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsImages { get; init; }

    /// <summary>
    /// ThinkingLevels are the levels the model has, Off if it can do without
    /// thinking. Empty when it has none, null when that is not known. Runtime-only:
    /// excluded from JSON.
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<ThinkingLevel>? ThinkingLevels { get; init; }
}

/// <summary>
/// CompletionRequest is the provider-agnostic input to StreamCompletionAsync: the
/// model id, the shaped LLM context, and per-request options.
/// </summary>
/// <param name="Model">The provider-specific model id to complete against.</param>
/// <param name="Context">The shaped request (system prompt, LLM-bound messages, tools).</param>
/// <param name="Config">Per-request options (API key, thinking level, extras).</param>
public sealed record CompletionRequest(string Model, LlmContext Context, StreamConfig Config);

/// <summary>
/// IProvider is the unified streaming interface implemented by every backend. It
/// hides per-vendor differences behind a single AssistantMessageEvent stream.
/// </summary>
public interface IProvider
{
    /// <summary>Name returns the provider's identifier (matches Model.Provider).</summary>
    string Name { get; }

    /// <summary>Models lists the models this provider can serve.</summary>
    IReadOnlyList<Model> Models { get; }

    /// <summary>
    /// StreamCompletionAsync streams a completion for request. Per the dual
    /// failure model it throws only for the earliest "cannot build the stream"
    /// case; all runtime failures ride the returned stream as a terminal error event.
    /// </summary>
    Task<AssistantMessageEventStream> StreamCompletionAsync(
        CompletionRequest request, CancellationToken cancellationToken);
}

/// <summary>Adapters between IProvider and the loop's StreamFn contract.</summary>
public static class ProviderExtensions
{
    extension(IProvider provider)
    {
        /// <summary>
        /// AsStreamFn adapts a provider to the loop's StreamFn contract so it can
        /// drive streamAssistantResponse directly (Go: StreamFnFromProvider). The
        /// two failure models are identical, so the adaptation is a straight delegation.
        /// </summary>
        public StreamFn AsStreamFn() => (model, llm, config, cancellationToken) =>
            provider.StreamCompletionAsync(new CompletionRequest(model, llm, config), cancellationToken);
    }
}
