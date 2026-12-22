// This file implements the model registry and provider directory (US-011): map
// a model id to its Model metadata and the IProvider that serves it. The
// registry carries a built-in default catalog and can be extended from a data file.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace PiNet.Provider;

/// <summary>
/// ModelRegistry resolves a model id to its Model metadata and owning provider.
/// It is safe for concurrent use.
/// </summary>
public sealed class ModelRegistry
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Model> models = new(StringComparer.Ordinal);        // id → metadata
    private readonly Dictionary<string, IProvider> providers = new(StringComparer.Ordinal); // provider name → provider

    // owners records which provider registered each model id. Only these ids are
    // protected from re-registration: catalog entries are metadata, not owners,
    // so a provider may replace them (pi-net 10.1).
    private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);   // id → provider name

    /// <summary>
    /// DefaultCatalog is the built-in default model catalog. It is intentionally
    /// minimal: provider implementations register the authoritative models; this
    /// seeds metadata for ids that may be referenced before their provider is wired.
    /// </summary>
    public static IReadOnlyList<Model> DefaultCatalog { get; } =
    [
        new() { Provider = "anthropic", Id = "claude-opus-4-8", DisplayName = "Claude Opus 4.8", ContextWindow = 200000, MaxOutputTokens = 32000, SupportsThinking = true, SupportsTools = true },
        new() { Provider = "anthropic", Id = "claude-sonnet-5", DisplayName = "Claude Sonnet 5", ContextWindow = 200000, MaxOutputTokens = 64000, SupportsThinking = true, SupportsTools = true },
        new() { Provider = "anthropic", Id = "claude-haiku-4-5-20251001", DisplayName = "Claude Haiku 4.5", ContextWindow = 200000, MaxOutputTokens = 32000, SupportsThinking = false, SupportsTools = true },
        new() { Provider = "openai", Id = "gpt-5", DisplayName = "GPT-5", ContextWindow = 400000, MaxOutputTokens = 128000, SupportsThinking = true, SupportsTools = true },
    ];

    /// <summary>
    /// WithDefaults returns a registry seeded with DefaultCatalog metadata (no
    /// providers registered yet). Go: NewModelRegistryWithDefaults.
    /// </summary>
    public static ModelRegistry WithDefaults()
    {
        var registry = new ModelRegistry();
        foreach (var m in DefaultCatalog)
        {
            registry.models[m.Id] = m;
        }
        return registry;
    }

    /// <summary>
    /// RegisterProvider adds a provider and indexes all of its Models by id. A
    /// model id already registered by another provider is rejected to keep
    /// resolution unambiguous; a catalog entry for the same id (from LoadCatalog
    /// or WithDefaults) is replaced, because the provider's metadata is
    /// authoritative. Nothing is changed when an exception is thrown.
    /// </summary>
    /// <exception cref="ArgumentNullException">provider is null.</exception>
    /// <exception cref="ArgumentException">The provider name or a model id is empty.</exception>
    /// <exception cref="InvalidOperationException">The provider name, or a model id, is already registered by a provider.</exception>
    public void RegisterProvider(IProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var name = provider.Name;
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("model registry: provider has empty name", nameof(provider));
        }
        lock (gate)
        {
            if (providers.ContainsKey(name))
            {
                throw new InvalidOperationException($"model registry: provider \"{name}\" already registered");
            }
            // Validate everything before touching state, so a failure leaves the
            // registry unchanged.
            foreach (var m in provider.Models)
            {
                if (string.IsNullOrEmpty(m.Id))
                {
                    throw new ArgumentException($"model registry: provider \"{name}\" has a model with empty id", nameof(provider));
                }
                if (owners.TryGetValue(m.Id, out var owner))
                {
                    throw new InvalidOperationException(
                        $"model registry: model id \"{m.Id}\" already registered by provider \"{owner}\"");
                }
            }
            providers[name] = provider;
            foreach (var m in provider.Models)
            {
                // Ensure the model's Provider field names its owner.
                models[m.Id] = m.Provider.Length == 0 ? m with { Provider = name } : m;
                owners[m.Id] = name;
            }
        }
    }

    /// <summary>
    /// TryGetModel returns the metadata for a model id; false for an unknown id.
    /// Go: Model(id) (Model, bool).
    /// </summary>
    public bool TryGetModel(string id, [NotNullWhen(true)] out Model? model)
    {
        lock (gate)
        {
            return models.TryGetValue(id, out model);
        }
    }

    /// <summary>
    /// Resolve returns both the Model metadata and the provider that serves it.
    /// </summary>
    /// <exception cref="KeyNotFoundException">
    /// The model id is unknown, or the model's provider is not registered.
    /// </exception>
    public (Model Model, IProvider Provider) Resolve(string id)
    {
        lock (gate)
        {
            if (!models.TryGetValue(id, out var m))
            {
                throw new KeyNotFoundException($"unknown model id \"{id}\"");
            }
            if (!providers.TryGetValue(m.Provider, out var p))
            {
                throw new KeyNotFoundException($"model \"{id}\" references unregistered provider \"{m.Provider}\"");
            }
            return (m, p);
        }
    }

    /// <summary>TryGetProvider returns a registered provider by name.</summary>
    public bool TryGetProvider(string name, [NotNullWhen(true)] out IProvider? provider)
    {
        lock (gate)
        {
            return providers.TryGetValue(name, out provider);
        }
    }

    /// <summary>
    /// Models lists all registered model metadata, sorted by id (ordinal, like
    /// Go's byte-wise string compare) for stable output. The result is a snapshot.
    /// </summary>
    public IReadOnlyList<Model> Models()
    {
        lock (gate)
        {
            return [.. models.Values.OrderBy(m => m.Id, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// LoadCatalog merges Model metadata parsed from a JSON array into the
    /// registry. Catalog entries provide or override metadata for model ids; they
    /// do not register providers (a provider must still be registered to Resolve).
    /// This lets a data file supply capability metadata independently of provider
    /// code. Nothing is changed when an exception is thrown.
    /// </summary>
    /// <exception cref="FormatException">The JSON is invalid or an entry has an empty id.</exception>
    public void LoadCatalog(string json)
    {
        List<Model?>? catalog;
        try
        {
            catalog = JsonSerializer.Deserialize<List<Model?>>(json);
        }
        catch (JsonException e)
        {
            throw new FormatException($"model registry: parse catalog: {e.Message}", e);
        }
        if (catalog is null)
        {
            return; // the JSON literal null: nothing to merge
        }
        if (catalog.Any(m => m is null || string.IsNullOrEmpty(m.Id)))
        {
            throw new FormatException("model registry: catalog entry has empty id");
        }
        lock (gate)
        {
            foreach (var m in catalog)
            {
                models[m!.Id] = m;
            }
        }
    }
}
