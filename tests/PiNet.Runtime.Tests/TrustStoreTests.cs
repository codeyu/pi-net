// Tests for the trust file (Go: internal/trust/manager_test.go).

namespace PiNet.Runtime.Tests;

public sealed class TrustStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pinet-trust-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private TrustStore Store => new(Path.Combine(_dir, "home", "trust.json"));

    private string Sub(params string[] parts) => Path.Combine([_dir, .. parts]);

    [Fact]
    public void NothingIsDecidedWithoutAFile()
    {
        Assert.Null(Store.Find(_dir));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void TheNearestDecisionCounts()
    {
        Store.Set(Sub("work"), true);
        Store.Set(Sub("work", "downloads"), false);

        Assert.Equal((true, Sub("work")), Store.Find(Sub("work", "app", "src")));
        Assert.Equal((false, Sub("work", "downloads")), Store.Find(Sub("work", "downloads", "x")));
        Assert.Null(Store.Find(Sub("workshop"))); // a name that only starts the same
        Assert.Null(Store.Find(_dir));
    }

    [Fact]
    public void ADecisionCanBeChangedAndOneDirectoryHasOneEntry()
    {
        Store.Set(Sub("a"), true);
        Store.Set(Sub("a") + Path.DirectorySeparatorChar, false);
        Store.Set(Sub("b", "..", "a"), false);

        Assert.Equal((false, Sub("a")), Store.Find(Sub("a")));
        Assert.Single(File.ReadAllLines(Store.FilePath), l => l.Contains(": false", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(false, Store.Find(Sub("a").ToUpperInvariant())?.Trusted);
        }
    }

    [Fact]
    public void TwoProcessesKeepEachOthersDecisions()
    {
        var (one, two) = (Store, Store);

        one.Set(Sub("a"), true);
        two.Set(Sub("b"), true);
        one.Set(Sub("c"), true);

        Assert.True(two.Find(Sub("a"))?.Trusted);
        Assert.True(one.Find(Sub("b"))?.Trusted);
        Assert.True(two.Find(Sub("c"))?.Trusted);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Store.FilePath)!)); // no temporary files left
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ damaged")]
    [InlineData("{\"C:/x\": \"yes\"}")]
    [InlineData("[]")]
    public void ADamagedFileIsAnErrorAndStaysAsItIs(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Store.FilePath)!);
        File.WriteAllText(Store.FilePath, content);

        Assert.Throws<TrustException>(() => Store.Find(_dir));
        Assert.Throws<TrustException>(() => Store.Set(_dir, true));
        Assert.Equal(content, File.ReadAllText(Store.FilePath));
    }
}
