using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class ModelRegistryTests
{
    // DirProvider is a minimal IProvider for registry tests.
    private sealed class DirProvider(string name, params Model[] models) : IProvider
    {
        public string Name => name;
        public IReadOnlyList<Model> Models => models;

        public Task<AssistantMessageEventStream> StreamCompletionAsync(
            CompletionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderStream.Create());
    }

    [Fact]
    public void ModelRegistryResolve()
    {
        var r = new ModelRegistry();
        r.RegisterProvider(new DirProvider("anthropic",
            new Model { Provider = "anthropic", Id = "claude-opus-4-8", ContextWindow = 200000 }));

        var (m, prov) = r.Resolve("claude-opus-4-8");

        Assert.Equal(200000, m.ContextWindow);
        Assert.Equal("anthropic", prov.Name);
    }

    [Fact]
    public void ModelRegistryUnknownId()
    {
        var r = new ModelRegistry();
        Assert.Throws<KeyNotFoundException>(() => r.Resolve("ghost"));
        Assert.False(r.TryGetModel("ghost", out _));
    }

    [Fact]
    public void ModelRegistryDuplicateId()
    {
        var r = new ModelRegistry();
        r.RegisterProvider(new DirProvider("a", new Model { Provider = "a", Id = "shared" }));

        Assert.Throws<InvalidOperationException>(() =>
            r.RegisterProvider(new DirProvider("b", new Model { Provider = "b", Id = "shared" })));
    }

    [Fact]
    public void ModelRegistryDuplicateProvider()
    {
        var r = new ModelRegistry();
        r.RegisterProvider(new DirProvider("a", new Model { Provider = "a", Id = "x" }));

        Assert.Throws<InvalidOperationException>(() => r.RegisterProvider(new DirProvider("a")));
    }

    [Fact]
    public void ModelRegistryLoadCatalog()
    {
        var r = new ModelRegistry();
        r.LoadCatalog("""[{"provider":"openai","id":"gpt-5","contextWindow":400000,"supportsTools":true}]""");

        Assert.True(r.TryGetModel("gpt-5", out var m));
        Assert.Equal(400000, m.ContextWindow);
        Assert.True(m.SupportsTools);
        // Catalog alone does not register a provider → Resolve fails cleanly.
        Assert.Throws<KeyNotFoundException>(() => r.Resolve("gpt-5"));
    }

    [Fact]
    public void ModelRegistryLoadCatalogBadJson()
    {
        var r = new ModelRegistry();
        Assert.Throws<FormatException>(() => r.LoadCatalog("not json"));
    }

    [Fact]
    public void ModelRegistryDefaults()
    {
        var r = ModelRegistry.WithDefaults();
        Assert.True(r.TryGetModel("claude-opus-4-8", out _));

        var models = r.Models();
        Assert.Equal(ModelRegistry.DefaultCatalog.Count, models.Count);
        // Sorted by id.
        for (var i = 1; i < models.Count; i++)
        {
            Assert.True(string.CompareOrdinal(models[i - 1].Id, models[i].Id) < 0,
                $"Models() not sorted: \"{models[i - 1].Id}\" > \"{models[i].Id}\"");
        }
    }

    // --- pi-net additions -------------------------------------------------

    [Fact]
    public void RegisterFillsEmptyProviderField()
    {
        var r = new ModelRegistry();
        r.RegisterProvider(new DirProvider("anthropic", new Model { Provider = "", Id = "m" }));

        Assert.True(r.TryGetModel("m", out var m));
        Assert.Equal("anthropic", m.Provider);
        Assert.Equal("anthropic", r.Resolve("m").Provider.Name);
    }

    [Fact]
    public void FailedOperationsLeaveRegistryUnchanged()
    {
        var r = new ModelRegistry();
        r.RegisterProvider(new DirProvider("a", new Model { Provider = "a", Id = "taken" }));

        // The second model collides, so the first must not be indexed either.
        Assert.Throws<InvalidOperationException>(() => r.RegisterProvider(new DirProvider("b",
            new Model { Provider = "b", Id = "fresh" },
            new Model { Provider = "b", Id = "taken" })));
        Assert.False(r.TryGetModel("fresh", out _));
        Assert.False(r.TryGetProvider("b", out _));

        // A bad catalog entry rejects the whole catalog.
        Assert.Throws<FormatException>(() =>
            r.LoadCatalog("""[{"provider":"x","id":"good"},{"provider":"x","id":""}]"""));
        Assert.False(r.TryGetModel("good", out _));
    }

    [Fact]
    public void ModelsSortOrdinal()
    {
        // Ordinal puts uppercase before lowercase, like Go; culture-aware
        // comparison would interleave them ("a" < "B" < "c").
        var r = new ModelRegistry();
        r.LoadCatalog("""[{"provider":"p","id":"c"},{"provider":"p","id":"B"},{"provider":"p","id":"a"}]""");

        Assert.Equal(["B", "a", "c"], r.Models().Select(m => m.Id));
    }

    // --- 10.1: catalog entries may be overridden by a provider ------------

    [Fact]
    public void ProviderOverridesCatalogEntry()
    {
        var r = ModelRegistry.WithDefaults();

        // The default catalog already has claude-opus-4-8; the provider's own
        // metadata is authoritative and replaces it.
        r.RegisterProvider(new DirProvider("anthropic",
            new Model { Provider = "anthropic", Id = "claude-opus-4-8", ContextWindow = 1 }));

        var (m, prov) = r.Resolve("claude-opus-4-8");
        Assert.Equal(1, m.ContextWindow);
        Assert.Equal("anthropic", prov.Name);
        // Catalog entries the provider does not list stay metadata-only.
        Assert.True(r.TryGetModel("claude-sonnet-5", out _));
        Assert.Throws<KeyNotFoundException>(() => r.Resolve("gpt-5"));
    }

    [Fact]
    public void ProviderOwnedIdStillRejectedAfterCatalog()
    {
        var r = new ModelRegistry();
        r.LoadCatalog("""[{"provider":"b","id":"shared"}]""");
        r.RegisterProvider(new DirProvider("a", new Model { Provider = "a", Id = "shared" }));

        // "shared" is now owned by provider a, even though the catalog entry
        // claimed b: a second provider must still be rejected.
        var e = Assert.Throws<InvalidOperationException>(() =>
            r.RegisterProvider(new DirProvider("b", new Model { Provider = "b", Id = "shared" })));
        Assert.Contains("provider \"a\"", e.Message);
    }
}
