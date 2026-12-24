// This file asks a provider which models it has (#566; Go:
// internal/provider/modelfetch.go). pigo reads the ids alone. What it leaves out
// is the reason to ask here: how much a model can take, and how it can think.
//
// There is no standard beyond {"data":[{"id":…}]}, so each number is looked for
// under every name that a provider uses for it. What is not said stays unknown.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>ModelCatalog reads the list of models of a provider.</summary>
public static class ModelCatalog
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // OpenRouter's list has 1 MB, compressed a tenth of that.
    private static readonly HttpClient Shared = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        MaxResponseContentBufferSize = 20_000_000,
    };

    /// <summary>
    /// FetchAsync returns the models in the provider's own order. protocol and
    /// baseUrl are as for <see cref="Providers.Create"/>; without a key none is sent.
    /// </summary>
    /// <exception cref="ProviderConfigException">There is no address, or the list could not be read.</exception>
    public static async Task<IReadOnlyList<Model>> FetchAsync(
        string provider, string? protocol, string? baseUrl, string apiKey, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        (protocol, baseUrl) = Providers.Address(provider, protocol, baseUrl);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
        var compatible = provider == "google" && baseUrl.EndsWith("/openai", StringComparison.Ordinal);
        var google = compatible || protocol == Protocols.GeminiInteractions;
        if (google)
        {
            // The OpenAI-compatible list has names only; Google's own has the limits.
            // It takes the key in a header of its own.
            request.RequestUri = new Uri((compatible ? baseUrl[..^"/openai".Length] : baseUrl) + "/models?pageSize=1000");
        }
        else if (provider == "anthropic")
        {
            request.RequestUri = new Uri(baseUrl + "/models?limit=1000"); // 20 otherwise
        }
        if (protocol == Protocols.Anthropic)
        {
            request.Headers.Add("anthropic-version", AnthropicCompatDriver.Version);
        }
        if (apiKey.Length > 0)
        {
            if (google)
            {
                request.Headers.TryAddWithoutValidation(GeminiInteractionsDriver.KeyHeader, apiKey);
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
        }
        try
        {
            using var response = await (client ?? Shared).SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderConfigException($"{provider}: no list of models: the server answered {(int)response.StatusCode}");
            }
            return Parse(provider, await response.Content.ReadAsStringAsync(limit.Token));
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderConfigException($"{provider}: no list of models: no answer within {Timeout.TotalSeconds:0} seconds", e);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            throw new ProviderConfigException($"{provider}: no list of models: {(e is JsonException ? "the answer is not one" : e.Message)}", e);
        }
    }

    /// <summary>Parse reads a list. Entries without an id are skipped.</summary>
    /// <exception cref="JsonException">It is not a list of models.</exception>
    internal static IReadOnlyList<Model> Parse(string provider, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var list = root.ValueKind == JsonValueKind.Array ? root // together
            : Get(root, "data") ?? Get(root, "models") ?? throw new JsonException("no list");
        if (list.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("no list");
        }
        var models = new List<Model>();
        var seen = new HashSet<string>();
        foreach (var entry in list.EnumerateArray())
        {
            var id = Text(entry, "id") ?? Text(entry, "name") ?? "";
            if (provider == "google" && id.StartsWith("models/", StringComparison.Ordinal))
            {
                id = id["models/".Length..];
            }
            if (id.Length > 0 && seen.Add(id))
            {
                models.Add(new Model
                {
                    Provider = provider,
                    Id = id,
                    DisplayName = Text(entry, "display_name") ?? Text(entry, "displayName") ?? (Text(entry, "id") is null ? null : Text(entry, "name")),
                    ContextWindow = Window(entry),
                    SupportsTools = SupportsTools(entry),
                    SupportsImages = SupportsImages(entry),
                    ThinkingLevels = Levels(entry),
                });
            }
        }
        return models;
    }

    private static int Window(JsonElement entry)
    {
        // OpenRouter, Moonshot; Groq, Vercel; Novita; Mistral; Anthropic; Google; vLLM.
        foreach (var name in (string[])["context_length", "context_window", "context_size", "max_context_length", "max_input_tokens", "inputTokenLimit", "max_model_len"])
        {
            if (Get(entry, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var tokens) && tokens > 0)
            {
                return tokens;
            }
        }
        // Hugging Face has one per company that runs the model, and may choose any.
        return Get(entry, "providers") is { ValueKind: JsonValueKind.Array } hosts
            ? hosts.EnumerateArray().Select(Window).Where(tokens => tokens > 0).DefaultIfEmpty().Min()
            : 0;
    }

    // True unless the list says no: pinet is of little use without tools.
    private static bool SupportsTools(JsonElement entry) =>
        Get(entry, "supported_parameters") is { ValueKind: JsonValueKind.Array } parameters ? Has(parameters, "tools")
        : Get(entry, "supportedGenerationMethods") is not { ValueKind: JsonValueKind.Array } methods || Has(methods, "generateContent");

    // OpenRouter; Mistral; Anthropic. Null when the list does not say.
    private static bool? SupportsImages(JsonElement entry) =>
        Get(entry, "architecture") is { } architecture && Get(architecture, "input_modalities") is { ValueKind: JsonValueKind.Array } inputs ? Has(inputs, "image")
        : Get(entry, "capabilities") is not { } capabilities ? null
        : Get(capabilities, "vision") is { ValueKind: JsonValueKind.True or JsonValueKind.False } vision ? vision.GetBoolean()
        : Get(capabilities, "image_input") is { } input ? Supported(input) : null;

    // Null when the list does not say.
    private static IReadOnlySet<ThinkingLevel>? Levels(JsonElement entry)
    {
        if (Get(entry, "reasoning") is { ValueKind: JsonValueKind.Object } reasoning) // OpenRouter, Hugging Face
        {
            if (Get(reasoning, "supported_efforts") is not { ValueKind: JsonValueKind.Array } efforts)
            {
                return null;
            }
            var levels = efforts.EnumerateArray().Select(e => Thinking.FromWire(e.GetString())).OfType<ThinkingLevel>().ToHashSet();
            if (Get(reasoning, "mandatory") is { ValueKind: JsonValueKind.False })
            {
                levels.Add(ThinkingLevel.Off);
            }
            return levels;
        }
        if (Get(entry, "capabilities") is { } capabilities && Get(capabilities, "effort") is { ValueKind: JsonValueKind.Object } effort) // Anthropic
        {
            var levels = effort.EnumerateObject().Where(p => Supported(p.Value)).Select(p => Thinking.FromWire(p.Name)).OfType<ThinkingLevel>().ToHashSet();
            if (Get(capabilities, "thinking") is { } thinking && Get(thinking, "types") is { } types && Get(types, "disabled") is { } off && Supported(off))
            {
                levels.Add(ThinkingLevel.Off);
            }
            return levels;
        }
        return null;
    }

    private static bool Supported(JsonElement capability) => Get(capability, "supported") is { ValueKind: JsonValueKind.True };

    private static bool Has(JsonElement array, string text) =>
        array.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(text));

    private static JsonElement? Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.String } text && text.GetString() is { Length: > 0 } value ? value : null;
}
