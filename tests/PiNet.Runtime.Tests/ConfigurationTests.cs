// Tests for the layered configuration (US-023) and config.toml. The first three
// follow pigo's internal/agent/config_test.go and internal/cli/config/config_test.go.

namespace PiNet.Runtime.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pinet-config-" + Guid.NewGuid().ToString("N"));

    public ConfigurationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Config Resolve(params ConfigLayer?[] layers) => Configuration.Resolve([Configuration.DefaultLayer(), .. layers]);

    [Fact]
    public void TheHighestLayerThatSetsAFieldWins()
    {
        var file = new ConfigLayer { Model = "file/model", ContextWindow = 1000, NoTui = true };
        var env = new ConfigLayer { Model = "env/model" };
        var flags = new ConfigLayer { NoTui = false };

        var config = Resolve(file, env, flags);

        Assert.Equal(("env/model", 1000, false, false), (config.Model, config.ContextWindow, config.NoTui, config.NoSkills));
    }

    [Fact]
    public void AMissingFileIsNoLayer()
    {
        Assert.Null(Configuration.LoadFile(Path.Combine(_dir, "nope.toml")));
        Assert.Null(Configuration.LoadFile(Path.Combine(_dir, "no-directory", "config.toml")));

        var config = Resolve([null]);

        Assert.Equal((Configuration.DefaultModel, "", null as int?), (config.Model, config.Provider, config.ContextWindow));
        Assert.Null(config.AllowedTools);
        Assert.Empty(config.Providers);
    }

    [Fact]
    public void EverySettingIsRead()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, """
            # a comment
            model = "a/b"
            provider = "nvidia"
            context_window = 32_000
            no_tools = false
            no_skills = true
            no_memory = true
            no_tui = true
            allowed_tools = ["read", "grep"]
            disallowed_tools = ["bash"]

            [providers.openrouter]
            base_url = "https://gateway.example/v1/"
            api_key_env = "WORK_KEY_2"

            [providers.nvidia]
            """);

        var layer = Configuration.LoadFile(path)!;

        Assert.Equal(("a/b", "nvidia", 32000), (layer.Model, layer.Provider, layer.ContextWindow));
        Assert.Equal((false, true, true, true), (layer.NoTools, layer.NoSkills, layer.NoMemory, layer.NoTui));
        Assert.Equal(["read", "grep"], layer.AllowedTools!);
        Assert.Equal(["bash"], layer.DisallowedTools!);
        Assert.Equal(new ProviderSettings("https://gateway.example/v1", "WORK_KEY_2"), layer.Providers!["openrouter"]);
        Assert.Equal(new ProviderSettings(), layer.Providers["nvidia"]);
    }

    [Fact]
    public void AnEmptyFileSetsNothing() => Assert.Equal(new ConfigLayer(), Configuration.Parse("# nothing yet\n"));

    [Theory]
    [InlineData("modle = \"x\"", "unknown setting \"modle\"")]
    [InlineData("model = 5", "model must be text in quotes")]
    [InlineData("no_tui = \"yes\"", "no_tui must be true or false, without quotes")]
    [InlineData("context_window = -1", "context_window must be a number of tokens, such as 32000")]
    [InlineData("context_window = 9999999999", "context_window must be a number of tokens, such as 32000")]
    [InlineData("disallowed_tools = \"bash\"", "disallowed_tools must be a list of names, as in [\"read\", \"grep\"]")]
    [InlineData("disallowed_tools = [1]", "disallowed_tools must be a list of names, as in [\"read\", \"grep\"]")]
    [InlineData("providers = \"x\"", "providers must be a table, as in [providers.openrouter]")]
    [InlineData("[providers]\nopenrouter = \"x\"", "providers.openrouter must be a table, as in [providers.openrouter]")]
    [InlineData("[providers.openrouter]\nurl = \"x\"", "unknown setting \"providers.openrouter.url\"")]
    [InlineData("[providers.openrouter]\nbase_url = \"gateway/v1\"", "providers.openrouter.base_url must be an address that starts with https:// or http://")]
    [InlineData("[providers.openrouter]\nbase_url = \"file:///etc\"", "providers.openrouter.base_url must be an address that starts with https:// or http://")]
    [InlineData("mcp_servers = 1", "mcp_servers must be a table, as in [mcp_servers.docs]")]
    [InlineData("[mcp_servers.a]", "mcp_servers.a needs a command")]
    [InlineData("[mcp_servers.a__b]\ncommand = \"x\"", "mcp_servers.a__b: the name may have up to 30 letters, digits, - and single _, as it becomes a part of the names of the tools")]
    [InlineData("[mcp_servers.\"a.b\"]\ncommand = \"x\"", "mcp_servers.a.b: the name may have up to 30 letters, digits, - and single _, as it becomes a part of the names of the tools")]
    [InlineData("[mcp_servers.a]\nurl = \"https://x\"", "mcp_servers.a.url: pinet can use only servers that are programs on this computer, with a command")]
    [InlineData("[mcp_servers.a]\ncomand = \"x\"", "unknown setting \"mcp_servers.a.comand\"")]
    [InlineData("[mcp_servers.a]\ncommand = \"x\"\ntimeout = 0", "mcp_servers.a.timeout must be a number of seconds from 1 to 3600")]
    [InlineData("[mcp_servers.a]\ncommand = \"x\"\nenv = { PORT = 1 }", "mcp_servers.a.env.PORT must be text in quotes")]
    [InlineData("approve = true", "approve cannot be set for every directory: use /trust on in the directories you trust, or --approve for one session")]
    public void AWrongSettingIsAnErrorThatNamesIt(string toml, string expected) =>
        Assert.Equal(expected, Assert.Throws<ConfigException>(() => Configuration.Parse(toml)).Message);

    [Theory]
    [InlineData("api_key = \"SECRET\"")]
    [InlineData("[mcp_servers.a]\ncommand = \"x\"\nenv = { GITHUB_TOKEN = \"SECRET\" }")]
    [InlineData("[mcp_servers.a]\ncommand = \"x\"\nenv = { DB = \"postgres://u:SECRET@h\" }")]
    [InlineData("[mcp_servers.a]\ncommand = \"x\"\nenv_vars = [\"ghp-SECRET\"]")]
    [InlineData("api_key = SECRET")]
    [InlineData("context_window = \"SECRET\"")]
    [InlineData("[providers.openrouter]\napi_key = \"SECRET\"")]
    [InlineData("[providers.openrouter]\napi_key_env = \"SECRET\"")]
    [InlineData("[providers.openrouter]\napi_key_env = SECRET")]
    [InlineData("[providers.openrouter]\nbase_url = \"SECRET\"")]
    public void AKeyInTheFileIsRefusedAndNeverShown(string toml)
    {
        foreach (var key in new[] { "sk-or-v1-0123456789", "gsk_abcDEF0123", "AIzaSyFAKE", "0123456789ABCDEF" })
        {
            var e = Assert.Throws<ConfigException>(() => Configuration.Parse(toml.Replace("SECRET", key)));

            for (Exception? at = e; at is not null; at = at.InnerException)
            {
                Assert.DoesNotContain(key, at.Message);
                Assert.DoesNotContain(key.Split('-', '_')[^1], at.Message); // nor the token Tomlyn stopped at
            }
        }
    }

    [Theory]
    [InlineData("model = \"a\"\nmodel = \"b\"", "line 2, column ")]
    [InlineData("[providers.nvidia]\nbase_url = \"http://x\"\n[providers.nvidia.base_url]", "not valid TOML")] // Tomlyn gives no position
    public void ANameCanBeSetOnlyOnce(string toml, string expected) =>
        Assert.StartsWith(expected, Assert.Throws<ConfigException>(() => Configuration.Parse(toml)).Message);

    [Fact]
    public void AFileProblemSaysWhichFileAndWhere()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, "no_tui = true\nmodel = a\n");
        Assert.StartsWith($"{path}: line 2, column ", Assert.Throws<ConfigException>(() => Configuration.LoadFile(path)).Message);

        File.WriteAllText(path, "nope = 1");
        Assert.Equal($"{path}: unknown setting \"nope\"", Assert.Throws<ConfigException>(() => Configuration.LoadFile(path)).Message);

        // A directory exists but cannot be read.
        Assert.StartsWith(_dir + ": ", Assert.Throws<ConfigException>(() => Configuration.LoadFile(_dir)).Message);
    }

    [Fact]
    public void AModelBringsItsOwnProvider()
    {
        var file = new ConfigLayer { Model = "z-ai/glm", Provider = "nvidia" };

        Assert.Equal("nvidia", Resolve(file).Provider);
        // --model ollama/x: the provider in the file was for the file's model.
        Assert.Equal(("ollama/x", ""), (Resolve(file, new ConfigLayer { Model = "ollama/x" }) is var c ? (c.Model, c.Provider) : default));
        // --provider alone keeps the model.
        Assert.Equal(("z-ai/glm", "openrouter"), (Resolve(file, new ConfigLayer { Provider = "openrouter" }) is var d ? (d.Model, d.Provider) : default));
    }

    [Fact]
    public void AskingForToolsTurnsOffNoTools()
    {
        var file = new ConfigLayer { NoTools = true };

        Assert.True(Resolve(file).NoTools);
        Assert.False(Resolve(file, new ConfigLayer { AllowedTools = ["read"] }).NoTools);
        Assert.True(Resolve(file, new ConfigLayer { DisallowedTools = ["bash"] }).NoTools);
        Assert.True(Resolve(new ConfigLayer { AllowedTools = ["read"] }, file).NoTools);
    }

    [Fact]
    public void ToolListsAreReplacedOnTheirOwn()
    {
        var file = new ConfigLayer { AllowedTools = ["read"], DisallowedTools = ["bash"] };

        var config = Resolve(file, new ConfigLayer { AllowedTools = ["bash", "grep"] });

        Assert.Equal(["bash", "grep"], config.AllowedTools!);
        Assert.Equal(["bash"], config.DisallowedTools!); // still forbidden
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void TheModelMustNotBeEmpty(string model) =>
        Assert.Equal("the model must not be empty", Assert.Throws<ConfigException>(() => Resolve(new ConfigLayer { Model = model })).Message);

    [Fact]
    public void TheEnvironmentSetsModelAndProvider()
    {
        var env = new Dictionary<string, string> { ["PINET_MODEL"] = "env/m", ["PINET_PROVIDER"] = "", ["OPENROUTER_API_KEY"] = "fake" };

        Assert.Equal(new ConfigLayer { Model = "env/m" }, Configuration.EnvLayer(env.GetValueOrDefault)); // "" is not set
        Assert.Equal("nvidia", Configuration.EnvLayer(name => name == "PINET_PROVIDER" ? "nvidia" : null).Provider);
    }

    [Fact]
    public void McpServersAreRead()
    {
        var config = Configuration.Resolve(Configuration.DefaultLayer(), Configuration.Parse("""
            [mcp_servers.git-hub]
            command = "npx"
            args = ["-y", "server"]
            env = { LOG = "1" }
            env_vars = ["GITHUB_TOKEN"]
            cwd = "."
            timeout = 9
            start_timeout = 8
            free_tools = ["search"]
            tools = ["search", "read"]
            [mcp_servers.b]
            command = "b"
            """), new ConfigLayer());

        var server = config.McpServers[0];
        Assert.Equal(("git-hub", "npx", "-y server", "1", "GITHUB_TOKEN", ".", "search"),
            (server.Name, server.Command, string.Join(' ', server.Args), server.Env["LOG"], server.EnvVars.Single(), server.Cwd, server.FreeTools.Single()));
        Assert.Equal((9, 8), (server.Timeout.TotalSeconds, server.StartTimeout.TotalSeconds));
        Assert.Equal(["search", "read"], server.Tools!);
        Assert.Null(config.McpServers[1].Cwd);
        Assert.Null(config.McpServers[1].Tools);
        Assert.Empty(Configuration.Resolve(Configuration.DefaultLayer()).McpServers);
    }
}
