// What the providers say about their models, asked for once and kept: for the list
// of /models, the context window, and the thinking levels (#566).
//
// Only the server that is used anyway is asked, with the key it gets anyway.

using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>ModelDirectory holds the lists of models. It is safe for concurrent use.</summary>
internal sealed class ModelDirectory(
    CredentialStore credentials, IReadOnlyDictionary<string, ProviderSettings> settings, HttpClient? client = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<IReadOnlyList<Model>>> _lists = [];

    /// <summary>Changed is called, on any thread, when a list has arrived.</summary>
    public Action? Changed { get; set; }

    /// <summary>
    /// ListAsync returns a provider's models. Those who ask at the same time share
    /// one request. After a failure the next one tries again, if retry is set.
    /// </summary>
    /// <exception cref="ProviderConfigException">There is no key or no list; the message is for the user.</exception>
    public Task<IReadOnlyList<Model>> ListAsync(string provider, bool retry = false)
    {
        lock (_gate)
        {
            if (!_lists.TryGetValue(provider, out var list) || (retry && list.IsFaulted))
            {
                _lists[provider] = list = Task.Run(() => FetchAsync(provider));
            }
            return list;
        }
    }

    private async Task<IReadOnlyList<Model>> FetchAsync(string provider)
    {
        var own = settings.GetValueOrDefault(provider);
        var key = await credentials.GetApiKeyAsync(provider, CancellationToken.None);
        if (key.Length == 0 && (own?.ApiKeyEnv is not null || ProviderRegistry.Find(provider) is { NeedsKey: true }))
        {
            throw Providers.MissingApiKey(provider, own?.ApiKeyEnv);
        }
        var list = await ModelCatalog.FetchAsync(provider, own?.Protocol, own?.BaseUrl, key, client);
        // Not from inside the task: whoever is told looks at its result.
        _ = Task.Run(async () =>
        {
            await ListAsync(provider);
            Changed?.Invoke();
        });
        return list;
    }

    /// <summary>Known is a provider's list if it is here already, else null.</summary>
    public IReadOnlyList<Model>? Known(string provider)
    {
        lock (_gate)
        {
            return _lists.GetValueOrDefault(provider) is { IsCompletedSuccessfully: true } list ? list.Result : null;
        }
    }

    /// <summary>Find looks a model up in what is here already.</summary>
    public Model? Find(string provider, string id)
    {
        var list = Known(provider);
        return list?.FirstOrDefault(m => m.Id == id)
            // "openai/gpt-4o:nitro" is openai/gpt-4o, run by the fastest.
            ?? (provider == "openrouter" && id.IndexOf(':') is > 0 and var colon ? list?.FirstOrDefault(m => m.Id == id[..colon]) : null);
    }

    /// <summary>LoadAsync waits until the list of a provider is here, or cannot be had.</summary>
    public async Task LoadAsync(string provider, CancellationToken cancellationToken = default)
    {
        try
        {
            await ListAsync(provider).WaitAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Without it pinet works as before. /models PROVIDER says what is wrong.
        }
    }
}
