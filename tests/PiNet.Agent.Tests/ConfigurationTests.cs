// Tests for the layered configuration system (US-023; Go:
// internal/agent/config_test.go): precedence default < global < project <
// env/CLI, per-provider credential merge, and the hard-error paths. The first
// six are ported from pigo; the rest are pi-net additions.

using PiNet.Agent;

namespace PiNet.Agent.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pinet-config-" + Guid.NewGuid().ToString("N"));

    public ConfigurationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string json)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, json);
        return path;
    }

    // --- ported from pigo ------------------------------------------------------------

    [Fact]
    public void ResolvePrecedence()
    {
        // The acceptance-critical test: the highest layer that sets a field wins.
        var global = new ConfigLayer { Model = "global/model", ThinkingLevel = "low" };
        var project = new ConfigLayer { Model = "project/model" };
        var env = new ConfigLayer { Model = "env/model", Provider = "bedrock" };

        var config = Configuration.Resolve(Configuration.DefaultLayer(), global, project, env);

        Assert.Equal("env/model", config.Model);                          // set in all four → env
        Assert.Equal("bedrock", config.Provider);                         // set only in env
        Assert.Equal(ThinkingLevel.Low, config.ThinkingLevel);             // global shows through
        Assert.Equal(ToolExecutionMode.Parallel, config.ToolExecutionMode); // default shows through
    }

    [Fact]
    public void ResolveCredentialMerge()
    {
        var global = new ConfigLayer { Credentials = new() { ["openrouter"] = "or-low", ["ollama"] = "ol-key" } };
        var project = new ConfigLayer { Credentials = new() { ["openrouter"] = "or-high" } };

        var config = Configuration.Resolve(Configuration.DefaultLayer(), global, project);

        Assert.Equal("or-high", config.Credentials["openrouter"]); // project overrides global
        Assert.Equal("ol-key", config.Credentials["ollama"]);      // retained from global
    }

    [Theory]
    [InlineData("bad mode", null, "concurrent", null)]
    [InlineData("bad thinking", null, null, "ultra")]
    [InlineData("empty model", "", null, null)]
    public void ResolveInvalidValues(string name, string? model, string? mode, string? level)
    {
        var layer = new ConfigLayer { Model = model, ToolExecutionMode = mode, ThinkingLevel = level };

        var e = Record.Exception(() => Configuration.Resolve(Configuration.DefaultLayer(), layer));

        Assert.True(e is ConfigException, $"{name} must be a hard error");
    }

    [Fact]
    public void LoadLayerMissingAndMalformed()
    {
        Assert.Null(Configuration.LoadLayer(Path.Combine(_dir, "nope.json")));

        Assert.Throws<FormatException>(() => Configuration.LoadLayer(Write("bad.json", "{not json")));

        var layer = Configuration.LoadLayer(Write("good.json", """{"model":"m","provider":"p"}"""));
        Assert.Equal("m", layer?.Model);
        Assert.Equal("p", layer?.Provider);
    }

    [Fact]
    public void EnvLayer()
    {
        var env = new Dictionary<string, string>
        {
            ["PINET_MODEL"] = "env/m",
            ["PINET_THINKING_LEVEL"] = "high",
            ["PINET_TOOL_EXECUTION_MODE"] = "sequential",
        };

        var layer = Configuration.EnvLayer(name => env.GetValueOrDefault(name));

        Assert.Equal("env/m", layer.Model);
        Assert.Equal("high", layer.ThinkingLevel);
        Assert.Equal("sequential", layer.ToolExecutionMode);
        Assert.Null(layer.Provider); // unset → null, lower layers show through
    }

    [Fact]
    public void ResolveDefaultsAlone()
    {
        var config = Configuration.Resolve(Configuration.DefaultLayer());

        Assert.Equal("openai/gpt-4o", config.Model);
        Assert.Equal("openrouter", config.Provider);
        Assert.Equal(ToolExecutionMode.Parallel, config.ToolExecutionMode);
        Assert.Equal(ThinkingLevel.Medium, config.ThinkingLevel);
        Assert.Empty(config.Credentials);
    }

    // --- pi-net additions ----------------------------------------------------------------

    [Fact]
    public void NullLayersAreSkipped()
    {
        // LoadLayer's "missing file" result goes straight into Resolve.
        var missing = Configuration.LoadLayer(Path.Combine(_dir, "nope.json"));

        var config = Configuration.Resolve(Configuration.DefaultLayer(), missing, new ConfigLayer { Model = "m" }, null);

        Assert.Equal("m", config.Model);
    }

    [Fact]
    public void EmptyStringIsAnExplicitValue()
    {
        // null = not set; "" = set to empty. An explicit empty provider
        // overrides the default (it is not validated, as in pigo).
        var config = Configuration.Resolve(Configuration.DefaultLayer(), new ConfigLayer { Provider = "" });

        Assert.Equal("", config.Provider);
    }

    [Fact]
    public void AnOverriddenBadValueIsNotAnError()
    {
        // Validation runs on the merged result, not on each layer.
        var config = Configuration.Resolve(
            Configuration.DefaultLayer(),
            new ConfigLayer { ThinkingLevel = "ultra" },
            new ConfigLayer { ThinkingLevel = "xhigh" });

        Assert.Equal(ThinkingLevel.XHigh, config.ThinkingLevel);
    }

    [Theory]
    [InlineData("High")]
    [InlineData("4")]
    [InlineData("999")]
    [InlineData(" high")]
    public void OnlyExactLevelNamesAreAccepted(string level)
    {
        // Enum.TryParse would take all of these.
        var e = Assert.Throws<ConfigException>(() =>
            Configuration.Resolve(Configuration.DefaultLayer(), new ConfigLayer { ThinkingLevel = level }));

        Assert.Equal($"config: invalid thinkingLevel \"{level}\"", e.Message);
    }

    [Theory]
    [InlineData("off", ThinkingLevel.Off)]
    [InlineData("minimal", ThinkingLevel.Minimal)]
    [InlineData("low", ThinkingLevel.Low)]
    [InlineData("medium", ThinkingLevel.Medium)]
    [InlineData("high", ThinkingLevel.High)]
    [InlineData("xhigh", ThinkingLevel.XHigh)]
    public void EveryLevelNameResolves(string text, ThinkingLevel expected)
    {
        var config = Configuration.Resolve(Configuration.DefaultLayer(), new ConfigLayer { ThinkingLevel = text });

        Assert.Equal(expected, config.ThinkingLevel);
    }

    [Fact]
    public void ErrorMessagesNameTheField()
    {
        var mode = Assert.Throws<ConfigException>(() =>
            Configuration.Resolve(Configuration.DefaultLayer(), new ConfigLayer { ToolExecutionMode = "concurrent" }));
        var model = Assert.Throws<ConfigException>(() => Configuration.Resolve(new ConfigLayer()));

        Assert.Equal("config: invalid toolExecutionMode \"concurrent\" (want parallel|sequential)", mode.Message);
        Assert.Equal("config: model must not be empty", model.Message);
    }

    [Fact]
    public void ResolvedCredentialsAreACopy()
    {
        var layer = new ConfigLayer { Credentials = new() { ["openrouter"] = "k1" } };
        var config = Configuration.Resolve(Configuration.DefaultLayer(), layer);

        layer.Credentials["openrouter"] = "changed";
        layer.Credentials["ollama"] = "added";

        Assert.Equal("k1", config.Credentials["openrouter"]);
        Assert.False(config.Credentials.ContainsKey("ollama"));
    }

    [Fact]
    public void SecretsNeverReachToString()
    {
        var layer = new ConfigLayer { Credentials = new() { ["openrouter"] = "sk-secret" } };
        var config = Configuration.Resolve(Configuration.DefaultLayer(), layer);

        Assert.DoesNotContain("sk-secret", config.ToString());
        Assert.DoesNotContain("sk-secret", layer.ToString());
    }

    [Fact]
    public void EnvLayerTreatsEmptyAsUnsetAndIgnoresKeys()
    {
        var env = new Dictionary<string, string>
        {
            ["PINET_MODEL"] = "",
            ["OPENROUTER_API_KEY"] = "sk-env",
        };

        var layer = Configuration.EnvLayer(name => env.GetValueOrDefault(name));

        Assert.Null(layer.Model);
        Assert.Null(layer.Credentials);
    }

    [Fact]
    public void LoadLayerReadsEveryFieldLikeGo()
    {
        // Go's encoding/json: case-insensitive keys, unknown keys ignored.
        var path = Write("full.json", """
            {
              "Model": "m",
              "PROVIDER": "p",
              "credentials": {"openrouter": "k"},
              "toolExecutionMode": "sequential",
              "thinkingLevel": "high",
              "unknownField": 42
            }
            """);

        var layer = Configuration.LoadLayer(path)!;

        Assert.Equal(("m", "p", "sequential", "high"), (layer.Model, layer.Provider, layer.ToolExecutionMode, layer.ThinkingLevel));
        Assert.Equal("k", layer.Credentials!["openrouter"]);
    }

    [Fact]
    public void LoadLayerOfNullIsAnEmptyLayer()
    {
        var layer = Configuration.LoadLayer(Write("null.json", "null"));

        Assert.NotNull(layer);
        Assert.Null(layer.Model);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"model": 5}""")]
    [InlineData("""{"model": "m",}""")]
    public void LoadLayerRejectsBadJson(string json)
    {
        var path = Write("bad.json", json);

        var e = Assert.Throws<FormatException>(() => Configuration.LoadLayer(path));

        Assert.StartsWith($"parse config {path}: ", e.Message);
    }

    [Fact]
    public void LoadLayerOfADirectoryIsAReadError()
    {
        var path = Path.Combine(_dir, "config.json");
        Directory.CreateDirectory(path);

        var e = Assert.Throws<IOException>(() => Configuration.LoadLayer(path));

        Assert.StartsWith($"read config {path}: ", e.Message);
    }

    [Fact]
    public void GlobalAndProjectFilesEndToEnd()
    {
        // Real files through the whole chain: default < global < project < env.
        var global = Configuration.LoadLayer(Write("global.json", """{"model":"g","credentials":{"openrouter":"g-key","ollama":"o-key"}}"""));
        var project = Configuration.LoadLayer(Write("project.json", """{"thinkingLevel":"low","credentials":{"openrouter":"p-key"}}"""));
        var env = Configuration.EnvLayer(name => name == "PINET_TOOL_EXECUTION_MODE" ? "sequential" : null);

        var config = Configuration.Resolve(Configuration.DefaultLayer(), global, project, env);

        Assert.Equal("g", config.Model);
        Assert.Equal(ThinkingLevel.Low, config.ThinkingLevel);
        Assert.Equal(ToolExecutionMode.Sequential, config.ToolExecutionMode);
        Assert.Equal(new Dictionary<string, string> { ["openrouter"] = "p-key", ["ollama"] = "o-key" }, config.Credentials);
    }
}
