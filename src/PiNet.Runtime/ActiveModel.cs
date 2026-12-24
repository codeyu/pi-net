// The model in use and how it is reached, for every program that runs the agent: the
// front ends of pinet and the SDK.

namespace PiNet.Runtime;

/// <summary>
/// ActiveModel is the model the next run uses, which /model can change (Go:
/// liveRunConfig). It has no lock: only the front end's thread uses it, where a run
/// takes its values as it starts and keeps them.
/// </summary>
public sealed class ActiveModel
{
    /// <summary>Starts with a model id and the provider settings, both from <see cref="ModelChoice.For"/>.</summary>
    public ActiveModel(string model, IReadOnlyDictionary<string, ProviderSettings>? settings = null)
    {
        Settings = settings ?? new Dictionary<string, ProviderSettings>();
        Model = model;
        (Provider, ProviderName, WireId) = ModelChoice.Build(model, Settings);
    }

    /// <summary>Starts with a given provider. Its credentials are looked up under providerName.</summary>
    public ActiveModel(string model, string providerName, IProvider provider)
    {
        Settings = new Dictionary<string, ProviderSettings>();
        Model = model;
        (Provider, ProviderName, WireId) = (provider, providerName, model);
    }

    /// <summary>The model as the user names it.</summary>
    public string Model { get; private set; }

    /// <summary>The same model as the provider names it: without pinet's "ollama/" or "openai:".</summary>
    public string WireId { get; private set; }

    public string ProviderName { get; private set; }

    public IProvider Provider { get; private set; }

    /// <summary>How the provider is reached.</summary>
    public (string Protocol, string BaseUrl) Address =>
        Providers.Address(ProviderName, Settings.GetValueOrDefault(ProviderName)?.Protocol, Settings.GetValueOrDefault(ProviderName)?.BaseUrl);

    /// <summary>What the providers say about their models; null knows nothing.</summary>
    public ModelDirectory? Directory { get; init; }

    /// <summary>The context window the user chose, for all models; 0 = never summarize.</summary>
    public int? FixedWindow { get; init; }

    /// <summary>The thinking level the user chose; null leaves it to the model.</summary>
    public ThinkingLevel? Thinking { get; set; }

    /// <summary>What the provider says about the model, once it has.</summary>
    public Model? Info => Directory?.Find(ProviderName, WireId);

    /// <summary>The level the model gets: the chosen one, or the closest it has.</summary>
    public ThinkingLevel? EffectiveThinking => Thinking is { } level ? PiNet.Provider.Thinking.Fit(Info?.ThinkingLevels, level) : null;

    /// <summary>How many tokens to use at most, as far as is known now.</summary>
    public int ContextWindow => WindowFor(ProviderName, WireId);

    private int WindowFor(string provider, string id) => FixedWindow
        ?? (Directory?.Find(provider, id)?.ContextWindow is > 0 and var tokens
            ? Math.Min(tokens, Configuration.LargestDefaultWindow)
            : Configuration.DefaultContextWindow);

    /// <summary>LoadAsync gets the provider's list of models, if it can be had.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default) => Directory?.LoadAsync(ProviderName, cancellationToken) ?? Task.CompletedTask;

    /// <summary>NewLoop is a run's configuration for the model as it is now; a later switch does not change it.</summary>
    public LoopConfig NewLoop(CredentialStore credentials)
    {
        var (provider, id) = (ProviderName, WireId);
        return new LoopConfig
        {
            Model = id,
            Provider = provider,
            Stream = WithoutUnseenImages(RunParts.NewStreamFn(Provider, provider, credentials), () => Directory?.Find(provider, id)),
            GetApiKey = credentials.GetApiKeyAsync,
            ThinkingLevel = EffectiveThinking,
            GetContextWindow = async cancellationToken =>
            {
                if (FixedWindow is null && Directory is not null)
                {
                    await Directory.LoadAsync(provider, cancellationToken);
                }
                return WindowFor(provider, id);
            },
        };
    }

    /// <summary>Why the model cannot take an image; null when it can, or when its provider does not say.</summary>
    public string? ImageObjection => Info?.SupportsImages == false ? $"{Model} cannot see images; /model or --model chooses one that can" : null;

    // An earlier image stays in the conversation when the user goes on with a model
    // that cannot see. The provider would refuse every request from then on, as pigo
    // does itself.
    private static StreamFn WithoutUnseenImages(StreamFn stream, Func<Model?> info) => (model, context, config, cancellationToken) =>
        stream(model, info()?.SupportsImages != false ? context : context with
        {
            Messages = [.. context.Messages.Select(m => m is UserMessage user && user.Content.Any(c => c is ImageContent)
                ? user with { Content = [.. user.Content.Select(c => c is ImageContent ? new TextContent("[an image that you cannot see]") : c)] }
                : m)],
        }, config, cancellationToken);

    /// <summary>The settings of each provider.</summary>
    public IReadOnlyDictionary<string, ProviderSettings> Settings { get; }

    /// <summary>Later shows a text that a command could not return at once, from any thread. Null when the front end waits.</summary>
    public Action<string>? Later { get; set; }

    /// <summary>Switch changes the model, and the provider with it when the id says so.</summary>
    public void Switch(string model)
    {
        Model = ModelChoice.Next(model, ProviderName, Settings);
        (Provider, ProviderName, WireId) = ModelChoice.Build(Model, Settings);
    }
}
