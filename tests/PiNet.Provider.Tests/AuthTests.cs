using System.Security.Authentication;

namespace PiNet.Provider.Tests;

public class AuthTests
{
    // FakeEnv stands in for the process environment (Go: t.Setenv). Tests never
    // read or write real variables, so a developer's own ANTHROPIC_API_KEY cannot
    // change the outcome, and tests can run in parallel.
    private sealed class FakeEnv : Dictionary<string, string>
    {
        public string? Get(string name) => TryGetValue(name, out var v) ? v : null;
    }

    // FixedTime is a TimeProvider frozen at one instant (Go: src.Now = func...).
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EnvApiKey()
    {
        var env = new FakeEnv { ["ANTHROPIC_API_KEY"] = "sk-ant-env" };
        Assert.Equal("sk-ant-env", CredentialStore.EnvApiKey("anthropic", env.Get));

        // Unknown provider uses generic <PROVIDER>_API_KEY fallback.
        env["FOOBAR_API_KEY"] = "sk-foobar";
        Assert.Equal("sk-foobar", CredentialStore.EnvApiKey("foobar", env.Get));

        Assert.Equal("", CredentialStore.EnvApiKey("nonesuch", env.Get));
    }

    [Fact]
    public void LoadApiKeyConfig()
    {
        var cfg = ApiKeyConfig.Load("""{"keys":{"openai":"sk-openai-cfg"}}""");
        Assert.Equal("sk-openai-cfg", cfg.Keys["openai"]);

        Assert.Throws<FormatException>(() => ApiKeyConfig.Load("not json"));
    }

    [Fact]
    public void LoadApiKeyConfigFileMissing()
    {
        // A missing directory, not just a missing file (DirectoryNotFoundException).
        var cfg = ApiKeyConfig.LoadFile("/no/such/path/keys.json");
        Assert.Empty(cfg.Keys);

        // A missing file in a directory that exists (FileNotFoundException).
        cfg = ApiKeyConfig.LoadFile(Path.Combine(Path.GetTempPath(), $"pinet-missing-{Guid.NewGuid():N}.json"));
        Assert.Empty(cfg.Keys);
    }

    // CredentialStoreResolutionOrder verifies OAuth > env > config precedence.
    [Fact]
    public async Task CredentialStoreResolutionOrder()
    {
        var cfg = ApiKeyConfig.Load("""{"keys":{"anthropic":"sk-cfg","openai":"sk-openai-cfg"}}""");
        var env = new FakeEnv();
        var store = new CredentialStore(cfg, env.Get);
        var ct = CancellationToken.None;

        // Config-only provider resolves from config.
        Assert.Equal("sk-openai-cfg", await store.GetApiKeyAsync("openai", ct));

        // Env overrides config.
        env["ANTHROPIC_API_KEY"] = "sk-env";
        Assert.Equal("sk-env", await store.GetApiKeyAsync("anthropic", ct));

        // OAuth overrides env + config.
        store.RegisterOAuth("anthropic", new TokenSource(
            new OAuthToken("oauth-token", Expiry: DateTimeOffset.UtcNow.AddHours(1)), refresh: null));
        Assert.Equal("oauth-token", await store.GetApiKeyAsync("anthropic", ct));

        // Unknown provider → empty.
        Assert.Equal("", await store.GetApiKeyAsync("ghost", ct));
    }

    // TokenSourceRefresh verifies an expired token triggers a refresh returning a
    // new token.
    [Fact]
    public async Task TokenSourceRefresh()
    {
        var refreshCount = 0;
        var src = new TokenSource(
            new OAuthToken("old", "refresh-1", Now.AddMinutes(-1)),
            (rt, ct) =>
            {
                refreshCount++;
                Assert.Equal("refresh-1", rt);
                return Task.FromResult(new OAuthToken("new", "refresh-2", Now.AddHours(1)));
            })
        { TimeProvider = new FixedTime(Now) };
        var ct = CancellationToken.None;

        Assert.Equal("new", await src.TokenAsync(ct));
        Assert.Equal(1, refreshCount);

        // Second call within validity does not refresh again.
        await src.TokenAsync(ct);
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task TokenSourceNoRefreshFunc()
    {
        var ct = CancellationToken.None;

        // Expired token with no refresh func → error.
        var src = new TokenSource(new OAuthToken("old", Expiry: Now.AddMinutes(-1)), refresh: null)
        { TimeProvider = new FixedTime(Now) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => src.TokenAsync(ct));

        // Static token (null expiry) never expires.
        var stat = new TokenSource(new OAuthToken("static"), refresh: null);
        Assert.Equal("static", await stat.TokenAsync(ct));
    }

    [Fact]
    public async Task TokenSourceRefreshError()
    {
        var src = new TokenSource(
            new OAuthToken("old", Expiry: Now.AddMinutes(-1)),
            (rt, ct) => Task.FromException<OAuthToken>(new TimeoutException("upstream timed out")))
        { TimeProvider = new FixedTime(Now) };

        var e = await Assert.ThrowsAsync<AuthenticationException>(() => src.TokenAsync(CancellationToken.None));
        // The message mentions the refresh, the cause is kept, the token is not leaked.
        Assert.Contains("refresh", e.Message);
        Assert.IsType<TimeoutException>(e.InnerException);
        Assert.DoesNotContain("old", e.Message);
    }

    // CredentialStoreOAuthRefreshFallback verifies a failing OAuth refresh falls
    // back to env/config rather than returning empty when a static key exists.
    [Fact]
    public async Task CredentialStoreOAuthRefreshFallback()
    {
        var store = new CredentialStore(
            ApiKeyConfig.Load("""{"keys":{"anthropic":"sk-cfg-fallback"}}"""), new FakeEnv().Get);
        store.RegisterOAuth("anthropic", new TokenSource(
            new OAuthToken("old", Expiry: Now.AddMinutes(-1)),
            (rt, ct) => Task.FromException<OAuthToken>(new TimeoutException()))
        { TimeProvider = new FixedTime(Now) });

        Assert.Equal("sk-cfg-fallback", await store.GetApiKeyAsync("anthropic", CancellationToken.None));
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public async Task LeewayRefreshesBeforeExpiry()
    {
        var refreshCount = 0;
        Func<string, CancellationToken, Task<OAuthToken>> refresh = (rt, ct) =>
        {
            refreshCount++;
            return Task.FromResult(new OAuthToken("new", Expiry: Now.AddHours(1)));
        };
        var ct = CancellationToken.None;

        // Expires in 20s: inside the default 30s leeway → refresh now.
        var src = new TokenSource(new OAuthToken("old", Expiry: Now.AddSeconds(20)), refresh)
        { TimeProvider = new FixedTime(Now) };
        Assert.Equal("new", await src.TokenAsync(ct));

        // Expires in 40s: outside the default leeway → keep the old token.
        src = new TokenSource(new OAuthToken("old", Expiry: Now.AddSeconds(40)), refresh)
        { TimeProvider = new FixedTime(Now) };
        Assert.Equal("old", await src.TokenAsync(ct));

        // A custom 1-minute leeway pulls the same token inside the window.
        src = new TokenSource(new OAuthToken("old", Expiry: Now.AddSeconds(40)), refresh)
        { TimeProvider = new FixedTime(Now), Leeway = TimeSpan.FromMinutes(1) };
        Assert.Equal("new", await src.TokenAsync(ct));

        Assert.Equal(2, refreshCount);
    }

    [Fact]
    public async Task ConcurrentCallersShareOneRefresh()
    {
        var refreshCount = 0;
        var src = new TokenSource(
            new OAuthToken("old", Expiry: Now.AddMinutes(-1)),
            async (rt, ct) =>
            {
                Interlocked.Increment(ref refreshCount);
                await Task.Delay(100, ct); // a slow network exchange
                return new OAuthToken("new", Expiry: Now.AddHours(1));
            })
        { TimeProvider = new FixedTime(Now) };
        var ct = CancellationToken.None;

        var tokens = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => src.TokenAsync(ct), ct)));

        Assert.All(tokens, t => Assert.Equal("new", t));
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task CancellationIsNotSwallowed()
    {
        var store = new CredentialStore(
            ApiKeyConfig.Load("""{"keys":{"anthropic":"sk-cfg"}}"""), new FakeEnv().Get);
        store.RegisterOAuth("anthropic", new TokenSource(
            new OAuthToken("old", Expiry: Now.AddMinutes(-1)),
            async (rt, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new OAuthToken("never");
            })
        { TimeProvider = new FixedTime(Now) });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        // A cancelled request must not quietly fall back to the config key.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetApiKeyAsync("anthropic", cts.Token).AsTask());
    }

    [Fact]
    public void SecretsAreRedacted()
    {
        var text = new OAuthToken("sk-live-access", "sk-live-refresh", Now).ToString();

        Assert.DoesNotContain("sk-live", text);
        Assert.Contains("***", text);
        Assert.Equal("OAuthToken { AccessToken = (empty), RefreshToken = (empty), Expiry = never }",
            new OAuthToken("").ToString());
    }

    [Fact]
    public void EnvironmentVariablesForListsEveryNameThatIsRead()
    {
        Assert.Equal(["OPENROUTER_API_KEY"], CredentialStore.EnvironmentVariablesFor("openrouter"));
        Assert.Equal(["NVIDIA_API_KEY", "NVIDIA_NIM_API_KEY"], CredentialStore.EnvironmentVariablesFor("nvidia"));
        Assert.Equal(["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"], CredentialStore.EnvironmentVariablesFor("anthropic"));
        // The generic fallback is read as well, for known and unknown providers.
        Assert.Equal(["GOOGLE_API_KEY", "GEMINI_API_KEY"], CredentialStore.EnvironmentVariablesFor("google"));
        Assert.Equal(["OLLAMA_API_KEY"], CredentialStore.EnvironmentVariablesFor("ollama"));
        Assert.Equal(["MY_GW_API_KEY"], CredentialStore.EnvironmentVariablesFor("my-gw")); // no shell can set MY-GW_API_KEY
    }

    [Fact]
    public void KnownSecretsAreTheKeysThatAreSet()
    {
        var env = new FakeEnv { ["GEMINI_API_KEY"] = "fake-gemini", ["OPENAI_API_KEY"] = "", ["HOME"] = "/home/x" };

        Assert.Equal([KeyValuePair.Create("GEMINI_API_KEY", "fake-gemini")], new CredentialStore(null, env.Get).KnownSecrets());
    }

    [Fact]
    public async Task AKeyForThisRunComesFirstAndIsASecret()
    {
        var env = new FakeEnv { ["OPENROUTER_API_KEY"] = "fake-env" };
        var store = new CredentialStore(null, env.Get);
        store.RegisterOAuth("openrouter", new TokenSource(new OAuthToken("fake-oauth"), null));

        store.UseKey("openrouter", "fake-given");

        Assert.Equal("fake-given", await store.GetApiKeyAsync("openrouter", default));
        Assert.Equal("", await store.GetApiKeyAsync("nvidia", default)); // only for the provider it was given for
        Assert.Equal(["fake-env", "fake-given"], store.KnownSecrets().Select(s => s.Value));
    }

    [Fact]
    public async Task AChosenVariableIsTheOnlyOneRead()
    {
        var env = new FakeEnv { ["OPENROUTER_API_KEY"] = "fake-private" };
        var store = new CredentialStore(null, env.Get);
        store.UseVariable("openrouter", "WORK_KEY");

        // Not the usual variable: it may be the key of another account.
        Assert.Equal("", await store.GetApiKeyAsync("openrouter", default));

        env["WORK_KEY"] = "fake-work";
        Assert.Equal("fake-work", await store.GetApiKeyAsync("openrouter", default));
        Assert.Equal(["WORK_KEY", "OPENROUTER_API_KEY"], store.VariablesFor("openrouter"));
        Assert.Equal(["fake-private", "fake-work"], store.KnownSecrets().Select(s => s.Value).Order());
        Assert.Equal(["NVIDIA_API_KEY", "NVIDIA_NIM_API_KEY"], store.VariablesFor("nvidia"));
    }
}
