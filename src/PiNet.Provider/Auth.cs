// This file implements credential resolution (US-012): API key lookup from
// environment variables and a config file (per provider), plus an OAuth token
// source that refreshes short-lived tokens on expiry. CredentialStore.GetApiKeyAsync
// has the LoopConfig.GetApiKey shape, so the agent loop can obtain a fresh key
// per request.
//
// Security: secret values are never logged or embedded in exception messages.
// Messages reference credentials by key name / provider only, and the types
// that hold secrets redact them from ToString().

using System.Collections.Frozen;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Provider;

/// <summary>
/// ApiKeyConfig is the on-disk config-file shape: a map of provider name to API
/// key. It holds only static keys (OAuth lives in TokenSource). Values are
/// secrets and must not be logged. It is a class rather than a record so it has
/// no generated ToString that could print the keys.
/// </summary>
public sealed class ApiKeyConfig
{
    /// <summary>Keys maps provider name → API key.</summary>
    [JsonPropertyName("keys")]
    public Dictionary<string, string> Keys { get; init; } = [];

    /// <summary>
    /// Load parses an ApiKeyConfig from JSON (e.g. a config file's contents).
    /// Go: LoadAPIKeyConfig.
    /// </summary>
    /// <exception cref="FormatException">The JSON is invalid.</exception>
    public static ApiKeyConfig Load(string json)
    {
        ApiKeyConfig? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ApiKeyConfig>(json);
        }
        catch (JsonException e)
        {
            throw new FormatException($"auth: parse api key config: {e.Message}", e);
        }
        // Both the literal null and {"keys": null} yield an empty map.
        return new ApiKeyConfig { Keys = parsed?.Keys ?? [] };
    }

    /// <summary>
    /// LoadFile reads and parses an ApiKeyConfig from a file path. A missing file
    /// is not an error: it returns an empty config so env/OAuth can still resolve
    /// keys. Go: LoadAPIKeyConfigFile.
    /// </summary>
    /// <exception cref="IOException">The file exists but cannot be read.</exception>
    /// <exception cref="FormatException">The file is not valid JSON.</exception>
    public static ApiKeyConfig LoadFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        // Go's os.IsNotExist covers both; .NET splits them into two types.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ApiKeyConfig();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"auth: read api key config \"{path}\": {e.Message}", e);
        }
        return Load(json);
    }
}

/// <summary>
/// OAuthToken is the result of an OAuth exchange/refresh. Values are secrets:
/// ToString() redacts them.
/// </summary>
/// <param name="AccessToken">The short-lived token sent with requests.</param>
/// <param name="RefreshToken">Exchanges for a new access token; may be empty.</param>
/// <param name="Expiry">When the access token expires; null means it never expires.</param>
public sealed record OAuthToken(string AccessToken, string RefreshToken = "", DateTimeOffset? Expiry = null)
{
    // A record's generated ToString prints every property. Override the member
    // printer so logging a token (or anything that contains one) never leaks it.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("AccessToken = ").Append(Redact(AccessToken));
        builder.Append(", RefreshToken = ").Append(Redact(RefreshToken));
        builder.Append(", Expiry = ").Append(Expiry?.ToString("O") ?? "never");
        return true;
    }

    private static string Redact(string secret) => secret.Length == 0 ? "(empty)" : "***";
}

/// <summary>
/// TokenSource yields an access token, refreshing it when expired. It models an
/// OAuth credential whose access token is short-lived (getApiKey refreshes on
/// expiry). It is safe for concurrent use: concurrent callers share a single
/// refresh.
/// </summary>
/// <param name="initial">The initial token.</param>
/// <param name="refresh">
/// Exchanges the current refresh token for a new token (access token, expiry and
/// optionally a rotated refresh token). Null means the token is static and is
/// never refreshed.
/// </param>
public sealed class TokenSource(
    OAuthToken initial,
    Func<string, CancellationToken, Task<OAuthToken>>? refresh)
{
    private static readonly TimeSpan DefaultLeeway = TimeSpan.FromSeconds(30);

    // A SemaphoreSlim, not a lock: the refresh is awaited while it is held, and
    // a lock cannot be held across an await.
    private readonly SemaphoreSlim gate = new(1, 1);
    private string accessToken = initial.AccessToken;
    private DateTimeOffset? expiry = initial.Expiry;
    private string refreshToken = initial.RefreshToken;

    /// <summary>TimeProvider supplies the current time; injectable for tests. Go: Now.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Leeway refreshes the token this long before its actual expiry to avoid
    /// racing the boundary. Zero or negative means the default, 30 seconds.
    /// </summary>
    public TimeSpan Leeway { get; init; }

    // Expired reports whether the access token is missing or within leeway of
    // its expiry. A null expiry means "never expires" (static token).
    private bool Expired()
    {
        if (accessToken.Length == 0)
        {
            return true;
        }
        if (expiry is not { } at)
        {
            return false;
        }
        var leeway = Leeway > TimeSpan.Zero ? Leeway : DefaultLeeway;
        return TimeProvider.GetUtcNow() >= at - leeway;
    }

    /// <summary>
    /// TokenAsync returns a valid access token, refreshing it when expired. The
    /// exception message never contains the token value.
    /// </summary>
    /// <exception cref="InvalidOperationException">A refresh is needed but no refresh function is set.</exception>
    /// <exception cref="AuthenticationException">The refresh function failed (see InnerException).</exception>
    public async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Checked under the gate: a caller that waited while another refreshed
            // sees the new token here and does not refresh again.
            if (!Expired())
            {
                return accessToken;
            }
            if (refresh is null)
            {
                throw new InvalidOperationException("auth: token expired and no refresh function configured");
            }
            OAuthToken token;
            try
            {
                token = await refresh(refreshToken, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new AuthenticationException("auth: token refresh failed", e);
            }
            accessToken = token.AccessToken;
            expiry = token.Expiry;
            if (token.RefreshToken.Length > 0)
            {
                refreshToken = token.RefreshToken;
            }
            return accessToken;
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>
/// CredentialStore resolves API keys per provider, in order: a key given for
/// this run (--api-key), OAuth token source (if registered), environment
/// variable, config file. It is safe for concurrent use.
/// </summary>
/// <param name="config">The config-file keys; null is treated as empty.</param>
/// <param name="getEnvironmentVariable">
/// Reads an environment variable; defaults to Environment.GetEnvironmentVariable.
/// Injectable so tests never touch (or see) the real process environment.
/// </param>
public sealed class CredentialStore(
    ApiKeyConfig? config = null,
    Func<string, string?>? getEnvironmentVariable = null)
{
    // ProviderEnvVars maps a provider name to the environment variables checked
    // (in order) for its API key. The first non-empty value wins.
    internal static readonly FrozenDictionary<string, string[]> ProviderEnvVars = new Dictionary<string, string[]>
    {
        ["anthropic"] = ["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"],
        ["openai"] = ["OPENAI_API_KEY"],
        ["google"] = ["GOOGLE_API_KEY", "GEMINI_API_KEY"],
        ["deepseek"] = ["DEEPSEEK_API_KEY"],
        ["xai"] = ["XAI_API_KEY"],
        ["groq"] = ["GROQ_API_KEY"],
        ["openrouter"] = ["OPENROUTER_API_KEY"],
        ["nvidia"] = ["NVIDIA_API_KEY", "NVIDIA_NIM_API_KEY"],
        ["mistral"] = ["MISTRAL_API_KEY"],
    }.ToFrozenDictionary();

    private readonly Lock gate = new();
    private readonly ApiKeyConfig config = config ?? new ApiKeyConfig();
    private readonly Func<string, string?> getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    private readonly Dictionary<string, TokenSource> sources = [];  // provider → OAuth token source
    private readonly Dictionary<string, string> given = [];         // provider → key for this run
    private readonly Dictionary<string, string> variables = [];     // provider → variable to read instead of the usual ones

    /// <summary>UseKey sets the key of a provider for this run, before all other sources.</summary>
    public void UseKey(string provider, string key)
    {
        lock (gate)
        {
            given[provider] = key;
        }
    }

    /// <summary>
    /// UseVariable makes variable the only one that is read for a provider. The
    /// usual ones are not a fallback: they may hold the key of another account.
    /// </summary>
    public void UseVariable(string provider, string variable)
    {
        lock (gate)
        {
            variables[provider] = variable;
        }
    }

    /// <summary>ChosenVariable is the variable set with <see cref="UseVariable"/>, or null.</summary>
    public string? ChosenVariable(string provider)
    {
        lock (gate)
        {
            return variables.GetValueOrDefault(provider);
        }
    }

    /// <summary>
    /// VariablesFor lists every environment variable that can hold the API key of
    /// a provider, so callers can keep them from child processes.
    /// </summary>
    public IReadOnlyList<string> VariablesFor(string provider) =>
        ChosenVariable(provider) is { } chosen ? [chosen, .. EnvironmentVariablesFor(provider)] : EnvironmentVariablesFor(provider);

    /// <summary>
    /// EnvApiKey returns the API key for a provider from the environment,
    /// checking the provider's known variable names in order, then a generic
    /// &lt;PROVIDER&gt;_API_KEY fallback. Returns "" when none is set.
    /// </summary>
    internal static string EnvApiKey(string provider, Func<string, string?> getEnv)
    {
        if (ProviderEnvVars.TryGetValue(provider, out var names))
        {
            foreach (var name in names)
            {
                if (getEnv(name) is { Length: > 0 } value)
                {
                    return value;
                }
            }
        }
        return getEnv(GenericEnvVar(provider)) ?? "";
    }

    // Generic fallback for providers not in the table. Invariant culture: in
    // Turkish, "i".ToUpper() is "İ", which would name the wrong variable.
    private static string GenericEnvVar(string provider) => provider.ToUpperInvariant() + "_API_KEY";

    /// <summary>
    /// EnvironmentVariablesFor lists the environment variables that hold the API
    /// key of a provider unless the user chose another one, the usual one first.
    /// </summary>
    public static IReadOnlyList<string> EnvironmentVariablesFor(string provider) =>
        [.. ProviderEnvVars.GetValueOrDefault(provider, []).Append(GenericEnvVar(provider)).Distinct()];

    /// <summary>
    /// KnownSecrets returns the API keys of all known providers that are set in
    /// the environment, by variable name, and those given for this run. The
    /// values are secrets: they are meant for a redactor, never for output.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> KnownSecrets()
    {
        lock (gate)
        {
            return [.. ProviderEnvVars.Values.SelectMany(names => names).Concat(variables.Values).Distinct()
                .Select(name => KeyValuePair.Create(name, getEnv(name) ?? ""))
                .Concat(given.Select(key => KeyValuePair.Create(key.Key + "-api-key", key.Value)))
                .Where(secret => secret.Value.Length > 0)];
        }
    }

    /// <summary>
    /// RegisterOAuth registers an OAuth TokenSource for a provider. Once
    /// registered, GetApiKeyAsync prefers the (auto-refreshing) OAuth token over
    /// static keys.
    /// </summary>
    public void RegisterOAuth(string provider, TokenSource source)
    {
        lock (gate)
        {
            sources[provider] = source;
        }
    }

    /// <summary>
    /// GetApiKeyAsync resolves the API key for a provider. Resolution order: key
    /// given for this run → OAuth token (refreshed on expiry) → environment
    /// variable → config file. Returns
    /// "" when no credential is available. Matches LoopConfig.GetApiKey so it can
    /// be assigned directly.
    /// <para>
    /// When the OAuth refresh fails it falls back to env/config rather than
    /// failing: the contract is "best effort to return a usable key". The
    /// failure is still observable through TokenSource.TokenAsync. Cancellation
    /// is not swallowed.
    /// </para>
    /// </summary>
    public async ValueTask<string> GetApiKeyAsync(string provider, CancellationToken cancellationToken)
    {
        TokenSource? source;
        string configKey;
        string? chosen;
        lock (gate)
        {
            if (given.TryGetValue(provider, out var key))
            {
                return key;
            }
            chosen = variables.GetValueOrDefault(provider);
            sources.TryGetValue(provider, out source);
            configKey = config.Keys.GetValueOrDefault(provider, "");
        }

        if (source is not null)
        {
            try
            {
                if (await source.TokenAsync(cancellationToken) is { Length: > 0 } token)
                {
                    return token;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Refresh failed → fall through to the static layers.
            }
        }
        if (chosen is not null)
        {
            return getEnv(chosen) ?? "";
        }
        if (EnvApiKey(provider, getEnv) is { Length: > 0 } envKey)
        {
            return envKey;
        }
        return configKey;
    }

    /// <summary>
    /// HasCredentialAsync reports whether any credential (OAuth/env/config) is
    /// available for a provider, without exposing the value.
    /// </summary>
    public async ValueTask<bool> HasCredentialAsync(string provider, CancellationToken cancellationToken) =>
        (await GetApiKeyAsync(provider, cancellationToken)).Length > 0;
}
