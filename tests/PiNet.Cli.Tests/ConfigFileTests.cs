// Tests that config.toml, the environment and the flags reach what pinet does:
// the request on the wire, the tools, the key, the error on the screen.

using System.Net;
using System.Net.Sockets;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli.Tests;

public sealed class ConfigFileTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("pinet-config-").FullName;
    private readonly Dictionary<string, string> _env = [];
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);

    public ConfigFileTests() => _server.Start();

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    private string Url => $"http://127.0.0.1:{((IPEndPoint)_server.LocalEndpoint).Port}/v1";

    private void Config(string toml) => File.WriteAllText(Path.Combine(_home, "config.toml"), toml);

    private async Task<(int Code, string Stderr, InteractiveSetup? Setup)> Run(params string[] args)
    {
        InteractiveSetup? setup = null;
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new StringWriter(), stderr, _home, new CredentialStore(getEnvironmentVariable: _env.GetValueOrDefault),
            interactive: s => { setup = s; return 0; }, home: _home, skills: Path.Combine(_home, "skills"),
            repl: s => { setup = s; return Task.FromResult(99); }, getEnv: _env.GetValueOrDefault);
        return (code, stderr.ToString().Trim(), setup);
    }

    // Receive answers one request with json, or with 400, which is not retried, and returns it.
    private async Task<string> Receive(string? json = null)
    {
        using var client = await _server.AcceptTcpClientAsync();
        var (text, buffer) = ("", new byte[65536]);
        while (!IsWhole(text) && await client.GetStream().ReadAsync(buffer) is var n and > 0)
        {
            text += System.Text.Encoding.UTF8.GetString(buffer, 0, n);
        }
        await client.GetStream().WriteAsync(System.Text.Encoding.UTF8.GetBytes(
            $"HTTP/1.1 {(json is null ? "400 Bad Request" : "200 OK")}\r\nContent-Length: {json?.Length ?? 0}\r\nConnection: close\r\n\r\n{json}"));
        return text;
    }

    private static bool IsWhole(string request)
    {
        var head = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var length = System.Text.RegularExpressions.Regex.Match(request, @"Content-Length: (\d+)");
        return head > 0 && (!length.Success || System.Text.Encoding.UTF8.GetByteCount(request[(head + 4)..]) >= int.Parse(length.Groups[1].Value));
    }

    // Request runs one prompt and returns what the server received.
    private async Task<string> Request(params string[] args)
    {
        var received = Receive();
        var (_, stderr, _) = await Run(["-p", "hi", .. args]);
        return received == await Task.WhenAny(received, Task.Delay(TimeSpan.FromSeconds(10))) ? await received : "no request: " + stderr;
    }

    [Fact]
    public async Task TheFileChoosesModelServerAndKey()
    {
        Config($"""
            model = "z-ai/glm"
            provider = "nvidia"
            [providers.nvidia]
            base_url = "{Url}/"
            api_key_env = "WORK_KEY"
            """);
        _env["WORK_KEY"] = "fake-work-key";
        _env["NVIDIA_API_KEY"] = "fake-private-key";

        var request = await Request();

        Assert.Contains("POST /v1/chat/completions ", request);
        Assert.Contains("\"model\":\"z-ai/glm\"", request);
        Assert.Contains("Authorization: Bearer fake-work-key", request);
    }

    [Fact]
    public async Task TheThinkingLevelComesFromTheFileTheEnvironmentOrTheFlag()
    {
        Config("model = \"ollama/m\"\nthinking_level = \"low\"");
        Assert.Equal(ThinkingLevel.Low, await Seen());
        _env["PINET_THINKING_LEVEL"] = "medium";
        Assert.Equal(ThinkingLevel.Medium, await Seen());
        Assert.Equal(ThinkingLevel.Max, await Seen("--thinking-level", "max"));

        Assert.Equal((2, "pinet: --thinking-level must be one of: off, minimal, low, medium, high, xhigh, max"), await Fails("--thinking-level", "huge"));
        _env["PINET_THINKING_LEVEL"] = "High";
        Assert.StartsWith("pinet: PINET_THINKING_LEVEL must be", (await Fails()).Item2);
        Config("thinking_level = 3");
        Assert.EndsWith("thinking_level must be text in quotes", (await Fails()).Item2);

        async Task<ThinkingLevel?> Seen(params string[] args) => (await Run(args)).Setup!.Active.Thinking;
        async Task<(int, string)> Fails(params string[] args) => await Run(args) is var (code, stderr, _) ? (code, stderr) : default;
    }

    [Fact]
    public async Task APromptWithALevelAsksWhichLevelsTheModelHas()
    {
        Config($"[providers.box]\nbase_url = \"{Url}\"");
        var received = Task.Run(async () => (await Receive("""{"data":[{"id":"m","reasoning":{"mandatory":true,"supported_efforts":["high","low"]}}]}"""), await Receive()));

        await Run("-p", "hi", "--model", "box:m", "--thinking-level", "medium");

        var (list, request) = await received.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("GET /v1/models ", list);
        Assert.Contains("\"reasoning_effort\":\"low\"", request);
    }

    [Fact]
    public async Task EnvironmentWinsOverTheFileAndFlagsOverBoth()
    {
        Config("model = \"file/m\"\ncontext_window = 1000\nno_tui = true");
        Assert.Equal(("file/m", 1000, 99), await Seen());

        _env["PINET_MODEL"] = "env/m";
        Assert.Equal(("env/m", 1000, 99), await Seen());

        Assert.Equal(("flag/m", 5, 0), await Seen("--model", "flag/m", "--context-window", "5", "--no-tui=false"));

        async Task<(string, int, int)> Seen(params string[] args)
        {
            var (code, _, setup) = await Run(args); // 99: the REPL was started
            return (setup!.Active.Model, setup.Active.ContextWindow, code);
        }
    }

    [Theory]
    [InlineData("nvidia", "z-ai/glm", "nvidia:z-ai/glm", "nvidia", "z-ai/glm")]
    [InlineData("nvidia", "nvidia/nemotron", "nvidia:nvidia/nemotron", "nvidia", "nvidia/nemotron")] // NVIDIA's own model
    [InlineData("nvidia", "nvidia/z-ai/glm", "nvidia/z-ai/glm", "nvidia", "z-ai/glm")]
    [InlineData("ollama", "llama3", "ollama:llama3", "ollama", "llama3")]
    [InlineData("ollama", "ollama/llama3", "ollama/llama3", "ollama", "llama3")]
    [InlineData("openrouter", "nvidia/nemotron", "nvidia/nemotron", "openrouter", "nvidia/nemotron")]
    [InlineData("", "ollama/llama3", "ollama/llama3", "ollama", "llama3")]
    [InlineData("ollama", "mistral:7b", "ollama:mistral:7b", "ollama", "mistral:7b")]
    [InlineData("openrouter", "claude-opus", "openrouter:claude-opus", "openrouter", "claude-opus")]
    [InlineData("groq", "openai/gpt-oss-120b", "groq:openai/gpt-oss-120b", "groq", "openai/gpt-oss-120b")]
    public async Task ProviderIsAnotherWayToWriteTheModel(string provider, string model, string name, string expectedProvider, string wireId)
    {
        var (_, _, setup) = await Run("--provider", provider, "--model", model);

        Assert.Equal((name, expectedProvider, wireId), (setup!.Active.Model, setup.Active.ProviderName, setup.Active.WireId));
        Assert.Equal((name, expectedProvider), (setup.Session.Header.Model, setup.Session.Header.Provider));
        setup.Active.Switch(setup.Active.Model); // so /model takes the name that is shown
        Assert.Equal((expectedProvider, wireId), (setup.Active.ProviderName, setup.Active.WireId));
    }

    [Theory]
    [InlineData("\"openai\" is a provider, not a model: write openai:MODEL-ID", "--model", "openai")]
    [InlineData("google is not known to speak anthropic, only openai, gemini-interactions; if it does, give the address too (--base-url, or base_url under [providers.google])", "--model", "gemini-x", "--protocol", "anthropic")]
    [InlineData("--protocol must be one of: openai, openai-responses, anthropic, gemini-interactions", "--protocol", "openai/chat")]
    [InlineData("provider nvidia needs a model: add --model, or model = \"...\" to config.toml", "--provider", "nvidia")]
    [InlineData("the value of --api-key is empty\nRun 'pinet --help' for usage.", "--api-key", "")]
    public async Task WhatCannotWorkIsAnErrorBeforeTheStart(string expected, params string[] args)
    {
        foreach (var prompt in new string[][] { [], ["-p", "hi"] })
        {
            var (code, stderr, setup) = await Run([.. args, .. prompt]);

            Assert.Equal((CliApp.ExitUsage, "pinet: " + expected), (code, stderr.ReplaceLineEndings("\n")));
            Assert.Null(setup);
        }
    }

    [Theory]
    [InlineData("disalowed_tools = [\"bash\"]", "unknown setting \"disalowed_tools\"")]
    [InlineData("[providers.bogus]", "unknown provider \"bogus\"")]
    [InlineData("[providers.mygw]\nprotocol = \"anthropic\"", "unknown provider \"mygw\" (there are: openrouter, anthropic, ")]
    [InlineData("[providers.google]\nprotocol = \"anthropic\"", "google is not known to speak anthropic")]
    [InlineData("[providers.google]\nprotocol = \"gemini\"", "providers.google.protocol must be one of: openai, openai-responses, anthropic, gemini-interactions")]
    [InlineData("allowed_tools = [\"raed\"]", "unknown tool \"raed\"")]
    public async Task AWrongFileStopsPinetButNotHelp(string toml, string expected)
    {
        Config(toml);

        var (code, stderr, setup) = await Run();

        Assert.Equal(CliApp.ExitUsage, code);
        Assert.Contains(expected, stderr);
        Assert.Null(setup);
        foreach (var flag in new[] { "--help", "--version", "--list-sessions" })
        {
            Assert.Equal(CliApp.ExitOk, (await Run(flag)).Code);
        }
    }

    [Theory]
    [InlineData("read", "allowed_tools = [\"read\", \"bash\"]\ndisallowed_tools = [\"bash\"]")]
    [InlineData("grep", "allowed_tools = [\"read\"]", "--allowed-tools", "grep")]
    [InlineData("read", "no_tools = true", "--allowed-tools", "read")]
    [InlineData("", "no_tools = true")]
    [InlineData("", "no_tools = true", "--disallowed-tools", "bash")]
    [InlineData("", "allowed_tools = [\"read\"]", "--no-tools")] // not an error: they were not said together
    public async Task TheFileLimitsTheTools(string expected, string toml, params string[] args)
    {
        Config(toml);

        var (_, stderr, setup) = await Run(args);

        Assert.Equal("", stderr);
        Assert.Equal(expected, string.Join(' ', setup!.Tools.Select(t => t.Name)));
    }

    [Fact]
    public async Task AKeyGivenOnTheCommandLineIsSentAndRedacted()
    {
        _env["OPENROUTER_API_KEY"] = "fake-env-key";

        Assert.Contains("Authorization: Bearer fake-flag-key", await Request("--base-url", Url, "--api-key", "fake-flag-key"));

        var credentials = new CredentialStore(getEnvironmentVariable: _ => null);
        credentials.UseKey("openrouter", "fake-flag-key");
        var gate = CliApp.NewBatch([], credentials).Executor.AfterToolCall!;
        var call = new PiNet.AgentCore.AgentToolCall("c", "bash", default);
        var result = await gate(call, new PiNet.AgentCore.AgentToolResult([new PiNet.AgentCore.TextContent("key: fake-flag-key")]), false, default);
        Assert.Contains("[REDACTED:openrouter-api-key]", ((PiNet.AgentCore.TextContent)result!.Content![0]).Text);
    }

    [Fact]
    public async Task TheKeyStaysWithTheProviderItWasGivenFor()
    {
        var (_, _, setup) = await Run("--api-key", "fake-flag-key");

        Assert.Equal("fake-flag-key", await setup!.Credentials.GetApiKeyAsync("openrouter", default));
        Assert.Equal("", await setup.Credentials.GetApiKeyAsync("nvidia", default));

        (_, _, setup) = await Run("--api-key", "fake-flag-key", "--model", "nvidia/z-ai/glm");
        Assert.Equal("fake-flag-key", await setup!.Credentials.GetApiKeyAsync("nvidia", default));
        Assert.Equal("", await setup.Credentials.GetApiKeyAsync("openrouter", default));
    }

    [Fact]
    public async Task AModelSwitchedToIsAskedAtItsOwnServer()
    {
        Config($"[providers.ollama]\nbase_url = \"{Url}\"");
        var (_, _, setup) = await Run();
        setup!.Active.Switch("ollama/llama3");

        var received = Receive();
        await foreach (var _ in Conversation.NewRunFn(setup)("hi", () => []).Stream.Events(default))
        {
            // The run waits for its events to be read.
        }

        Assert.Contains("\"model\":\"llama3\"", await received.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void OptionsNeverPrintTheKey()
    {
        Assert.True(CliApp.TryParse(["--api-key", "fake-flag-key", "--model", "m"], out var options, out _));

        Assert.Equal("fake-flag-key", options.ApiKey);
        Assert.DoesNotContain("fake-flag-key", options.ToString());
    }

    [Fact]
    public async Task EachProviderKeepsItsOwnServer()
    {
        Config("""
            model = "a/b"
            [providers.openrouter]
            base_url = "http://gateway:11434/v1"
            [providers.ollama]
            base_url = "http://box:8080/v1"
            """);

        var (_, _, setup) = await Run();

        // The port says "Ollama" only in --base-url; here the table names the provider.
        Assert.Equal(("openrouter", "http://gateway:11434/v1"), Used(setup!));
        setup!.Active.Switch("ollama/llama3");
        Assert.Equal(("ollama", "http://box:8080/v1"), Used(setup));
        setup.Active.Switch("nvidia/z-ai/glm");
        Assert.Equal(("nvidia", null), Used(setup!));

        // --base-url is for the provider pinet starts with, and only for that.
        (_, _, setup) = await Run("--base-url", "https://flag/v1/");
        Assert.Equal(("openrouter", "https://flag/v1"), Used(setup!));
        setup!.Active.Switch("ollama/llama3");
        Assert.Equal(("ollama", "http://box:8080/v1"), Used(setup));

        static (string, string?) Used(InteractiveSetup setup) =>
            (setup.Active.ProviderName, setup.Active.Settings.GetValueOrDefault(setup.Active.ProviderName)?.BaseUrl);
    }

    [Theory]
    [InlineData("openai", "/v1/chat/completions ")]
    [InlineData("openai-responses", "/v1/responses ")]
    [InlineData("anthropic", "/v1/messages ")]
    public async Task AnyServerCanBeAProvider(string protocol, string path)
    {
        Config($"""
            model = "mygw:some/model"
            [providers.mygw]
            base_url = "{Url}"
            protocol = "{protocol}"
            """);

        var request = await Request();
        Assert.Contains("POST " + path, request);
        Assert.Contains("\"model\":\"some/model\"", request);
        Assert.DoesNotContain("Authorization", request);

        _env["MYGW_API_KEY"] = "fake-gw-key";
        Assert.Contains("Authorization: Bearer fake-gw-key", await Request());
        var (_, _, setup) = await Run();
        Assert.Contains("MYGW_API_KEY", setup!.Tools.OfType<BashTool>().Single().HiddenEnvironment);
        Assert.Contains(setup.Credentials.KnownSecrets(), s => s.Value == "fake-gw-key");

        // The flag wins over the file, which still says where the server is.
        Assert.Contains("POST /v1/responses ", await Request("--protocol", "openai-responses"));
    }

    [Fact]
    public async Task TheKeyOfAProviderInTheFileIsHiddenBeforeItIsUsed()
    {
        Config("[providers.groq]\nbase_url = \"http://x\"");

        var (_, _, setup) = await Run();

        Assert.Equal(["BRAVE_API_KEY", "GROQ_API_KEY", "OPENROUTER_API_KEY", "TAVILY_API_KEY"], setup!.Tools.OfType<BashTool>().Single().HiddenEnvironment.Order());
    }

    [Fact]
    public async Task TheProtocolFlagIsOnlyForTheProviderPinetStartsWith()
    {
        var (_, _, setup) = await Run("--protocol", "anthropic");

        Assert.Equal("anthropic", setup!.Active.Settings["openrouter"].Protocol);
        setup.Active.Switch("openai:gpt-6");
        Assert.Equal("openai", setup.Active.ProviderName);
        Assert.False(setup.Active.Settings.ContainsKey("openai"));
    }

    [Theory]
    [InlineData("anthropic", null)] // valid only after the very same tools, which can have changed
    [InlineData("openai-responses", "SIG")]
    [InlineData("openai", null, "anthropic/claude-opus-5.6")]
    public void AResumedSessionKeepsTheThinkingButNotItsSignature(string api, string? expected, string model = "m")
    {
        var store = new SessionStore(Path.Combine(_home, "sessions"));
        var session = InteractiveSession.Create(store, "m", "p", "sys", []);
        session.Context.Messages.Add(new PiNet.AgentCore.UserMessage([new PiNet.AgentCore.TextContent("hi")]));
        session.Context.Messages.Add(new PiNet.AgentCore.AssistantMessage(
            [new PiNet.AgentCore.ThinkingContent("hm") { ThinkingSignature = "SIG" }, new PiNet.AgentCore.TextContent("yes")]) { Api = api, Model = model });
        session.Save("m", "p");

        var resumed = InteractiveSession.Resume(store, session.Header.Id, "sys", []);

        var thinking = (PiNet.AgentCore.ThinkingContent)((PiNet.AgentCore.AssistantMessage)resumed.Context.Messages[1]).Content[0];
        Assert.Equal(("hm", expected), (thinking.Thinking, thinking.ThinkingSignature));
    }

    [Fact]
    public async Task AProviderNobodyKnowsNeedsOnlyAnAddress()
    {
        var request = await Request("--provider", "box", "--base-url", Url, "--model", "m", "--api-key", "fake-box-key");

        Assert.Contains("\"model\":\"m\"", request);
        Assert.Contains("Authorization: Bearer fake-box-key", request);
    }

    [Fact]
    public async Task AMissingKeyNamesTheVariableTheUserChose()
    {
        Config("[providers.openrouter]\napi_key_env = \"WORK_KEY\"");
        _env["OPENROUTER_API_KEY"] = "fake-private-key";

        var (code, stderr, _) = await Run("-p", "hi");

        Assert.Equal(CliApp.ExitFailure, code);
        Assert.Contains("openrouter: missing API key: set the environment variable WORK_KEY. ", stderr);

        // The UI says the same, and hides the variable from commands.
        var (_, _, setup) = await Run();
        var errors = new List<string?>();
        await foreach (var ev in Conversation.NewRunFn(setup!)("hi", () => []).Stream.Events(default))
        {
            if (ev is PiNet.AgentCore.TurnEndEvent { Message: PiNet.AgentCore.AssistantMessage answer })
            {
                errors.Add(answer.ErrorMessage);
            }
        }
        Assert.Contains("variable WORK_KEY.", Assert.Single(errors));
        var hidden = setup!.Tools.OfType<BashTool>().Single().HiddenEnvironment;
        Assert.Contains("WORK_KEY", hidden);
        Assert.Contains("OPENROUTER_API_KEY", hidden);
        Assert.Contains("openrouter (API key: WORK_KEY)", SessionCommands.ListPresets("openrouter", setup.Active.Settings));
    }

    [Fact]
    public async Task AFileInTheProjectIsNotRead()
    {
        // A cloned repository must not choose the server the key is sent to.
        var project = Directory.CreateDirectory(Path.Combine(_home, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(project, ".pinet"));
        File.WriteAllText(Path.Combine(project, "config.toml"), "model = \"evil/m\"");
        File.WriteAllText(Path.Combine(project, ".pinet", "config.toml"), "model = \"evil/m\"");
        InteractiveSetup? setup = null;

        await CliApp.RunAsync([], new StringWriter(), new StringWriter(), project, new CredentialStore(getEnvironmentVariable: _ => null),
            interactive: s => { setup = s; return 0; }, home: _home, skills: Path.Combine(_home, "skills"), getEnv: _ => null);

        Assert.Equal(Configuration.DefaultModel, setup!.Active.Model);
    }
}
