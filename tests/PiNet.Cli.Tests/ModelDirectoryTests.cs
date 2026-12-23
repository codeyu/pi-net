// Tests for what pinet does with the lists of models: the window, the thinking
// level, /models, /think, and the search in the picker.

using System.Net;
using PiNet.Cli.Tui;

namespace PiNet.Cli.Tests;

public sealed class ModelDirectoryTests
{
    // Answers by host, each time with what is there then. Wait holds the answers back.
    private sealed class Servers : HttpMessageHandler
    {
        public Dictionary<string, string> Lists { get; } = [];

        public List<string> Asked { get; } = [];

        public Task Wait { get; set; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            lock (Asked)
            {
                Asked.Add(host);
            }
            await Wait;
            return Lists.TryGetValue(host, out var list)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list) }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }

    private const string OpenRouter = "openrouter.ai", Groq = "api.groq.com";

    private readonly Servers _servers = new()
    {
        Lists =
        {
            [OpenRouter] = """
                {"data":[
                  {"id":"a/small","context_length":8000,"reasoning":{"mandatory":true,"supported_efforts":["high","low"]},"supported_parameters":["tools"]},
                  {"id":"a/large","name":"Large One","context_length":1000000,"supported_parameters":["tools"]},
                  {"id":"a/silent","supported_parameters":["tools"]},
                  {"id":"a/painter","context_length":4000,"supported_parameters":["seed"]}]}
                """,
            [Groq] = """{"data":[{"id":"fast","context_window":32000}]}""",
        },
    };

    private readonly CredentialStore _credentials = new(getEnvironmentVariable: name => name is "OPENROUTER_API_KEY" or "GROQ_API_KEY" ? "fake" : null);

    private readonly SlashRegistry _slash = new();

    private ActiveModel Active(string model = "a/small", int? window = null, ThinkingLevel? thinking = null)
    {
        var settings = new Dictionary<string, ProviderSettings>();
        var active = new ActiveModel(model, settings)
        {
            Directory = new ModelDirectory(_credentials, settings, new HttpClient(_servers)), FixedWindow = window, Thinking = thinking,
        };
        SessionCommands.Add(_slash, active, new Approvals(new TrustStore("unused"), ".", true));
        return active;
    }

    private string Type(string line) => _slash.Resolve(line)!.Status!;

    // --- the context window ---------------------------------------------------

    [Theory]
    [InlineData("a/small", null, 8000)]
    [InlineData("a/small:nitro", null, 8000)]                          // the same model, by the fastest
    [InlineData("a/large", null, 200000)]                              // not a million without being asked
    [InlineData("a/large", 1000000, 1000000)]
    [InlineData("a/small", 0, 0)]
    [InlineData("a/silent", null, 128000)]
    [InlineData("a/unknown", null, 128000)]
    public async Task TheWindowIsTheModels(string model, int? set, int expected)
    {
        var active = Active(model, set);
        Assert.Equal(set ?? 128000, active.ContextWindow);
        await active.LoadAsync();
        Assert.Equal(expected, active.ContextWindow);
        Assert.Equal(expected, await active.NewLoop(_credentials).GetContextWindow!(default));
    }

    [Fact]
    public async Task ARunKeepsItsModelWhenTheUserSwitches()
    {
        var active = Active("a/small");
        var loop = active.NewLoop(_credentials);
        active.Switch("groq:fast");
        Assert.Equal(8000, await loop.GetContextWindow!(default));
        Assert.Equal(("a/small", "openrouter"), (loop.Model, loop.Provider));
        Assert.Equal(32000, await active.NewLoop(_credentials).GetContextWindow!(default));
    }

    [Fact]
    public async Task WithoutAListPinetWorksAsBefore()
    {
        _servers.Lists.Clear();
        var active = Active();
        Assert.Equal(128000, await active.NewLoop(_credentials).GetContextWindow!(default));
        Assert.Equal(128000, await active.NewLoop(_credentials).GetContextWindow!(default));
        Assert.Single(_servers.Asked); // not again before every request
    }

    [Fact]
    public async Task AWindowTheUserSetNeedsNoList()
    {
        await Active(window: 5000).NewLoop(_credentials).GetContextWindow!(default);
        Assert.Empty(_servers.Asked);
    }

    [Fact]
    public async Task ThoseWhoAskTogetherShareOneRequest()
    {
        var directory = Active().Directory!;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => directory.ListAsync("openrouter")));
        Assert.Single(_servers.Asked);
    }

    [Fact]
    public async Task WithoutAKeyNobodyIsAsked()
    {
        var e = await Assert.ThrowsAsync<ProviderConfigException>(() => Active().Directory!.ListAsync("mistral"));
        Assert.Contains("MISTRAL_API_KEY", e.Message);
        Assert.Empty(_servers.Asked);
    }

    // --- /model, /models, /think ----------------------------------------------

    [Fact]
    public async Task ModelTellsWhatIsKnown()
    {
        var active = Active("a/large");
        Assert.Contains("context: 128000 tokens, a guess: the provider has not said\nthinking: up to the model\n", Type("/model"));
        await active.LoadAsync();
        Assert.Contains("context: 200000 tokens; the model can take 1000000, set context_window to use more\n", Type("/model"));
        Assert.DoesNotContain("does not list", Type("/model a/small"));
        Assert.Contains("context: 8000 tokens\nthinking: up to the model; the model has: low, high\n", Type("/model"));
        Assert.EndsWith("\nopenrouter does not list this model, check the name", Type("/model a/smal"));
        Assert.DoesNotContain("does not list", Type("/model groq:slow")); // its list is not here yet
        Assert.Contains("context: 5 tokens, as you set it\n", Describe(5));

        string Describe(int window)
        {
            var registry = new SlashRegistry();
            SessionCommands.Add(registry, new ActiveModel("a/large") { FixedWindow = window }, new Approvals(new TrustStore("unused"), ".", true));
            return registry.Resolve("/model")!.Status!;
        }
    }

    [Fact]
    public void ModelsAsksTheProviderAndSearches()
    {
        Active();
        Assert.Equal("groq: 1 models; /model <model-id> switches\n  groq:fast · 32k", Type("/models GROQ"));
        Assert.Equal("openrouter: 3 models; /model <model-id> switches\n  a/small · 8k\n  a/large — Large One · 1000k\n  a/silent", Type("/models openrouter"));
        Assert.Equal("openrouter: 1 models; /model <model-id> switches\n  a/large — Large One · 1000k", Type("/models openrouter A/ one"));
        Assert.StartsWith("some models;", Type("/models"));
        Assert.StartsWith("no provider \"bogus\"", Type("/models bogus"));
    }

    [Fact]
    public void ALongListIsCut()
    {
        _servers.Lists[Groq] = $$"""{"data":[{{string.Join(",", Enumerable.Range(1, 45).Select(i => $$"""{"id":"m{{i}}-x"}"""))}}]}""";
        Active();
        var text = Type("/models groq");
        Assert.Equal(1 + 40 + 1, text.Split('\n').Length);
        Assert.EndsWith("\n  … and 5 more; add a word to search, as in /models groq m45", text);
    }

    [Fact]
    public void AFailureIsSaidAndTheNextTryAsksAgain()
    {
        var list = _servers.Lists[OpenRouter];
        _servers.Lists.Clear();
        Active();
        var text = Type("/models openrouter");
        Assert.StartsWith("openrouter: no list of models: the server answered 500\n", text);
        Assert.Contains("openrouter/free", text); // what pinet knows by itself
        _servers.Lists[OpenRouter] = list;
        Assert.StartsWith("openrouter: 3 models", Type("/models openrouter"));
    }

    [Fact]
    public async Task TheScreenDoesNotWaitForAList()
    {
        var answer = new TaskCompletionSource();
        _servers.Wait = answer.Task;
        var told = new TaskCompletionSource<string>();
        Active().Later = told.SetResult;
        Assert.Equal("asking groq for its models…", Type("/models groq"));
        answer.SetResult();
        Assert.StartsWith("groq: 1 models", await told.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.StartsWith("groq: 1 models", Type("/models groq")); // at once now
    }

    [Fact]
    public async Task ThinkSetsTheLevelAndSaysWhatTheModelGets()
    {
        var active = Active();
        Assert.StartsWith("thinking: up to the model\nchange it with /think <off|minimal|low|medium|high|xhigh|max|default>", Type("/think"));
        Assert.Equal("thinking: medium, from your next message", Type("/think Medium"));
        Assert.Equal(ThinkingLevel.Medium, active.NewLoop(_credentials).ThinkingLevel);

        await active.LoadAsync();
        Assert.Equal(ThinkingLevel.Low, active.NewLoop(_credentials).ThinkingLevel);
        Assert.StartsWith("thinking: low, the closest to medium; the model has: low, high", Type("/think"));

        Assert.Equal("thinking not changed: \"huge\" is not one of off|minimal|low|medium|high|xhigh|max|default", Type("/think huge"));
        Assert.Equal(ThinkingLevel.Medium, active.Thinking);
        active.Switch("groq:fast");
        Assert.Equal(ThinkingLevel.Medium, active.EffectiveThinking); // the choice, not what the last model made of it
        Assert.Equal("thinking: up to the model, from your next message", Type("/think default"));
        Assert.Null(active.NewLoop(_credentials).ThinkingLevel);
    }

    [Fact]
    public async Task ThePickerHasTheProvidersOwnModelsToo()
    {
        _servers.Lists[OpenRouter] = _servers.Lists[OpenRouter].Replace("a/silent", "openrouter/free"); // a preset too
        var active = Active();
        var picker = Interactive.NewModelPicker(active);
        Assert.DoesNotContain(picker.Items(), i => i.Id == "a/small");
        await active.LoadAsync();
        var ids = picker.Items().Select(i => i.Id).ToList();
        Assert.Contains("a/small", ids);
        Assert.DoesNotContain("a/painter", ids);
        Assert.Equal(ids.Distinct(), ids);
        active.Switch("groq:fast");
        await active.LoadAsync();
        Assert.Contains(picker.Items(), i => i is { Id: "groq:fast", Label: "groq · groq:fast · 32k" });
    }

    [Fact]
    public async Task WhoeverWatchesIsToldOnceTheListIsThere()
    {
        var active = Active();
        var told = new TaskCompletionSource<int>();
        active.Directory!.Changed = () => told.SetResult(active.ContextWindow);
        await active.LoadAsync();
        Assert.Equal(8000, await told.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // --- PickerList -------------------------------------------------------------

    [Fact]
    public void TypingSearchesTheList()
    {
        PickerItem[] items = [new("1", "openrouter · Claude Opus"), new("2", "openrouter · GPT"), new("3", "anthropic · Claude Opus")];
        var list = new PickerList(items, "2");
        Assert.Equal("2", list.Shown!.Current.Id);

        list.Type("OPUS cl");
        Assert.Equal(["1", "3"], list.Shown!.Items.Select(i => i.Id));
        Assert.Equal("1", list.Shown.Current.Id);
        list.Shown.Move(1);
        list.Replace([.. items, new("4", "x · claude opus 4")]);
        Assert.Equal(3, list.Shown!.Items.Count);
        Assert.Equal("3", list.Shown.Current.Id); // the highlight stays when the list grows

        list.Type("\r\nzz😀");
        Assert.Null(list.Shown);
        list.Erase();
        Assert.Equal("OPUS clzz", list.Search);
        for (var i = 0; i < 20; i++)
        {
            list.Erase();
        }
        Assert.Equal(("", 4), (list.Search, list.Shown!.Items.Count));
    }
}
