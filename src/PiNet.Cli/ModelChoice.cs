// This file decides who runs a model: from its id, --provider, --base-url,
// --protocol and the [providers.*] tables of config.toml (Go:
// internal/provider/resolve.go and infer.go).
//
// One notation says it without doubt: "provider:model". The slash cannot, because
// "openai/gpt-4o" is the name OpenRouter has for that model.

using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>ModelChoice is a model id and the settings of the providers, both ready to use.</summary>
/// <param name="Model">The id, with the provider in it if that is not clear without.</param>
/// <param name="Settings">The tables of config.toml, with --base-url and --protocol in that of the start provider.</param>
internal sealed record ModelChoice(string Model, IReadOnlyDictionary<string, ProviderSettings> Settings)
{
    /// <summary>
    /// For puts together what the user asked for. Everything that can be wrong with
    /// it is reported here, before the start: after that, /model cannot fail.
    /// </summary>
    /// <exception cref="ConfigException">The provider is unknown, or does not fit the protocol or the model.</exception>
    internal static ModelChoice For(Config config, string baseUrl = "", string? protocol = null)
    {
        var settings = new Dictionary<string, ProviderSettings>(config.Providers);
        foreach (var name in settings.Keys)
        {
            Check(name, settings);
        }
        var model = Qualify(config, baseUrl, settings);
        var (provider, _) = Resolve(model, settings);
        if (baseUrl.Length > 0 || protocol is not null)
        {
            // Both flags are for this provider only. After /model, another one gets
            // its own address, and its key is not sent to this one, as pigo does.
            var own = settings.GetValueOrDefault(provider) ?? new ProviderSettings();
            settings[provider] = own with { BaseUrl = baseUrl.Length > 0 ? baseUrl : own.BaseUrl, Protocol = protocol ?? own.Protocol };
            Check(provider, settings);
        }
        return new ModelChoice(model, settings);
    }

    /// <summary>
    /// Resolve says which provider a model id means, and the id it knows the model by:
    /// <list type="number">
    /// <item>"PROVIDER:ID", if there is such a provider;</item>
    /// <item>"ollama/NAME", and "nvidia/ORG/NAME" with two slashes. With one, as in
    /// "nvidia/nemotron-3-super-120b-a12b", nvidia is the maker of a model on
    /// OpenRouter (pigo sends these to NVIDIA too);</item>
    /// <item>a bare name that tells its maker, such as "claude-opus-5-6";</item>
    /// <item>everything else is on OpenRouter.</item>
    /// </list>
    /// </summary>
    internal static (string Provider, string WireId) Resolve(string model, IReadOnlyDictionary<string, ProviderSettings> settings) =>
        Explicit(model, settings)
        ?? (ProviderRegistry.InferFrom(model) is { } maker ? (maker, model) : ("openrouter", model));

    private static (string, string)? Explicit(string model, IReadOnlyDictionary<string, ProviderSettings> settings)
    {
        const string ollama = "ollama/", nvidia = "nvidia/";
        var colon = model.IndexOf(':');
        if (colon > 0 && colon < model.Length - 1 && IsKnown(model[..colon], settings))
        {
            return (model[..colon], model[(colon + 1)..]);
        }
        if (model.StartsWith(ollama, StringComparison.Ordinal))
        {
            return ("ollama", model[ollama.Length..]);
        }
        return model.StartsWith(nvidia, StringComparison.Ordinal) && model.IndexOf('/', nvidia.Length) > 0
            ? ("nvidia", model[nvidia.Length..])
            : null;
    }

    /// <summary>
    /// Next is the id for /model. A bare name that says nothing about its provider
    /// ("qwen3") stays with the one in use, OpenRouter has no such names.
    /// </summary>
    internal static string Next(string model, string current, IReadOnlyDictionary<string, ProviderSettings> settings) =>
        !model.Contains('/') && Explicit(model, settings) is null && ProviderRegistry.InferFrom(model) is null
            ? With(current, model, settings)
            : model;

    /// <summary>Build makes the provider that a model id means.</summary>
    internal static (IProvider Provider, string Name, string WireId) Build(string model, IReadOnlyDictionary<string, ProviderSettings> settings)
    {
        var (name, wireId) = Resolve(model, settings);
        var own = settings.GetValueOrDefault(name);
        return (Providers.Create(name, own?.Protocol, own?.BaseUrl, [new Model { Provider = name, Id = wireId }]), name, wireId);
    }

    private static bool IsKnown(string provider, IReadOnlyDictionary<string, ProviderSettings> settings) =>
        settings.ContainsKey(provider) || ProviderRegistry.Find(provider) is not null;

    // With writes the provider into an id, unless the id means it already. So the
    // rest of pinet, the session file and /model have one way to say which model it is.
    internal static string With(string provider, string model, IReadOnlyDictionary<string, ProviderSettings> settings) =>
        Resolve(model, settings).Provider == provider ? model : $"{provider}:{model}";

    private static string Qualify(Config config, string baseUrl, Dictionary<string, ProviderSettings> settings)
    {
        var (model, provider) = (config.Model, config.Provider);
        if (provider.Length > 0)
        {
            if (!IsKnown(provider, settings))
            {
                // --base-url says where it is; otherwise Check reports it.
                settings[provider] = new ProviderSettings(baseUrl.Length > 0 ? baseUrl : null);
                Check(provider, settings);
            }
            if (model == Configuration.DefaultModel && provider != "openrouter")
            {
                throw new ConfigException($"provider {provider} needs a model: add --model, or model = \"...\" to config.toml");
            }
            return With(provider, model, settings);
        }
        if (baseUrl.Length == 0 || Explicit(model, settings) is not null && !baseUrl.Contains("11434", StringComparison.Ordinal))
        {
            // "--provider X" without a model says "needs a model"; so does "--model X".
            return IsKnown(model, settings)
                ? throw new ConfigException($"\"{model}\" is a provider, not a model: write {model}:MODEL-ID")
                : model;
        }
        // A server of the user's own. The name of the model says nothing about whose
        // key it may get, so there is no guessing: Ollama by its port, else OpenRouter's.
        return baseUrl.Contains("11434", StringComparison.Ordinal)
            ? model.StartsWith("ollama/", StringComparison.Ordinal) || model.StartsWith("ollama:", StringComparison.Ordinal) ? model : "ollama/" + model
            : With("openrouter", model, settings);
    }

    private static void Check(string name, Dictionary<string, ProviderSettings> settings)
    {
        var own = settings[name];
        if (ProviderRegistry.Find(name) is null && own.BaseUrl is null)
        {
            throw new ConfigException($"unknown provider \"{name}\" (there are: {string.Join(", ", ProviderRegistry.All.Select(s => s.Name))}); for another one, set base_url under [providers.{name}]");
        }
        try
        {
            Providers.Create(name, own.Protocol, own.BaseUrl);
        }
        catch (ProviderConfigException e)
        {
            throw new ConfigException(e.Message + (own.Protocol is null ? "" : $" (--base-url, or base_url under [providers.{name}])"), e);
        }
    }
}
