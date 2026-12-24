// Tests for the lists of models (Go: internal/provider/modelfetch_test.go). The
// entries are shortened from what the servers sent in December 2026; Anthropic's
// is from its documentation.

using System.Net;
using PiNet.Provider;

namespace PiNet.Provider.Tests;

public class ModelCatalogTests
{
    private sealed class Server(string body, HttpStatusCode status = HttpStatusCode.OK, Exception? fails = null) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return fails is not null ? throw fails : Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private const string Empty = """{"data":[]}""";

    [Theory]
    [InlineData("groq", null, "https://api.groq.com/openai/v1/models", "Authorization", "Bearer fake")]
    [InlineData("openai", null, "https://api.openai.com/v1/models", "Authorization", "Bearer fake")]
    [InlineData("anthropic", null, "https://api.anthropic.com/v1/models?limit=1000", "Authorization", "Bearer fake")]
    [InlineData("google", null, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", "x-goog-api-key", "fake")]
    [InlineData("google", null, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", "x-goog-api-key", "fake", "gemini-interactions")]
    [InlineData("google", "http://proxy/v1", "http://proxy/v1/models", "Authorization", "Bearer fake")] // not Google itself
    [InlineData("mygw", "http://box/v1", "http://box/v1/models", "Authorization", "Bearer fake")]
    public async Task TheListIsNextToTheProtocol(string provider, string? baseUrl, string expected, string header, string value, string? protocol = null)
    {
        var server = new Server(Empty);
        await ModelCatalog.FetchAsync(provider, protocol, baseUrl, "fake", new HttpClient(server));
        Assert.Equal(expected, server.Request!.RequestUri!.ToString());
        Assert.Equal(value, string.Join(",", server.Request.Headers.GetValues(header)));
        Assert.Equal(provider == "anthropic", server.Request.Headers.Contains("anthropic-version"));
        Assert.Equal(provider != "google" || baseUrl is not null, server.Request.Headers.Contains("Authorization"));

        await ModelCatalog.FetchAsync(provider, protocol, baseUrl, "", new HttpClient(server));
        Assert.False(server.Request.Headers.Contains(header));
    }

    [Theory]
    [InlineData("""{"id":"m","architecture":{"input_modalities":["text","image"]}}""", true)]
    [InlineData("""{"id":"m","architecture":{"input_modalities":["text"]}}""", false)]
    [InlineData("""{"id":"m","capabilities":{"vision":true}}""", true)]
    [InlineData("""{"id":"m","capabilities":{"vision":false}}""", false)]
    [InlineData("""{"id":"m","capabilities":{"image_input":{"supported":true}}}""", true)]
    [InlineData("""{"id":"m","capabilities":{"image_input":{"supported":false}}}""", false)]
    [InlineData("""{"id":"m","capabilities":{}}""", null)]
    [InlineData("""{"id":"m"}""", null)]
    public void WhetherItSeesImagesMayBeUnknown(string entry, bool? expected) => Assert.Equal(expected, One(entry).SupportsImages);

    [Theory]
    [InlineData("""{"id":"m","context_length":1000}""", 1000)]
    [InlineData("""{"id":"m","context_window":1000}""", 1000)]
    [InlineData("""{"id":"m","context_size":1000}""", 1000)]
    [InlineData("""{"id":"m","max_context_length":1000}""", 1000)]
    [InlineData("""{"id":"m","max_input_tokens":1000}""", 1000)]
    [InlineData("""{"id":"m","inputTokenLimit":1000}""", 1000)]
    [InlineData("""{"id":"m","max_model_len":1000}""", 1000)]
    [InlineData("""{"id":"m","providers":[{"context_length":3000},{"context_length":1000},{"provider":"x"}]}""", 1000)]
    [InlineData("""{"id":"m","providers":[]}""", 0)]
    [InlineData("""{"id":"m","context_length":null}""", 0)]
    [InlineData("""{"id":"m","context_length":"1000"}""", 0)]
    [InlineData("""{"id":"m","context_length":99999999999}""", 0)]
    [InlineData("""{"id":"m"}""", 0)]
    public void TheWindowHasManyNames(string entry, int expected) => Assert.Equal(expected, One(entry).ContextWindow);

    [Theory]
    [InlineData("""{"id":"m","reasoning":{"mandatory":true,"supported_efforts":["max","high","low"]}}""", "low,high,max")]
    [InlineData("""{"id":"m","reasoning":{"mandatory":false,"supported_efforts":["high","none"]}}""", "off,high")]
    [InlineData("""{"id":"m","reasoning":{"mandatory":false,"supported_efforts":["high","brand-new"]}}""", "off,high")]
    [InlineData("""{"id":"m","reasoning":{"mandatory":false}}""", null)]
    [InlineData("""{"id":"m","reasoning":{"mandatory":false,"supported_efforts":null}}""", null)]
    [InlineData("""{"id":"m","reasoning":null}""", null)]
    [InlineData("""{"id":"m"}""", null)]
    [InlineData("""{"id":"m","capabilities":{"effort":{"supported":true,"low":{"supported":true},"max":{"supported":false},"high":{"supported":true}},"thinking":{"types":{"disabled":{"supported":true}}}}}""", "off,low,high")]
    [InlineData("""{"id":"m","capabilities":{"effort":{"supported":true,"high":{"supported":true}},"thinking":{"types":{"disabled":{"supported":false}}}}}""", "high")]
    [InlineData("""{"id":"m","capabilities":{"effort":{"supported":false,"high":{"supported":false}}}}""", "")]
    [InlineData("""{"id":"m","capabilities":["chat"]}""", null)]
    public void TheLevelsAreThoseTheServerNames(string entry, string? expected) =>
        Assert.Equal(expected, One(entry).ThinkingLevels is { } levels ? string.Join(",", levels.Order().Select(l => l.ToWire())) : null);

    [Theory]
    [InlineData("""{"id":"m"}""", true)]
    [InlineData("""{"id":"m","supported_parameters":["tools","seed"]}""", true)]
    [InlineData("""{"id":"m","supported_parameters":["seed"]}""", false)]
    [InlineData("""{"name":"m","supportedGenerationMethods":["generateContent"]}""", true)]
    [InlineData("""{"name":"m","supportedGenerationMethods":["embedContent"]}""", false)]
    public void ModelsWithoutToolsAreMarked(string entry, bool expected) => Assert.Equal(expected, One(entry).SupportsTools);

    private static Model One(string entry) => Assert.Single(ModelCatalog.Parse("p", $$"""{"data":[{{entry}}]}"""));

    [Fact]
    public void NamesAndOrderAreTheServers()
    {
        var models = ModelCatalog.Parse("p", """{"data":[{"id":"b","name":"Bee"},{"id":"a","display_name":"Ay"},{"id":"b"},{"id":""},{},7,{"id":"c"}]}""");
        Assert.Equal([("b", "Bee"), ("a", "Ay"), ("c", null)], models.Select(m => (m.Id, m.DisplayName)));

        var google = Assert.Single(ModelCatalog.Parse("google", """{"models":[{"name":"models/gemini-x","displayName":"Gemini X"}]}"""));
        Assert.Equal(("gemini-x", "Gemini X"), (google.Id, google.DisplayName));
        Assert.Null(Assert.Single(ModelCatalog.Parse("p", """[{"name":"n"}]""")).DisplayName); // together: no object around it
    }

    [Theory]
    [InlineData("<html>", 200, "groq: no list of models: the answer is not one")]
    [InlineData("""{"data":7}""", 200, "groq: no list of models: the answer is not one")]
    [InlineData("""{"ok":true}""", 200, "groq: no list of models: the answer is not one")]
    [InlineData("secret details", 401, "groq: no list of models: the server answered 401")]
    public async Task WhatGoesWrongIsSaid(string body, int status, string expected) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<ProviderConfigException>(
            () => ModelCatalog.FetchAsync("groq", null, null, "k", new HttpClient(new Server(body, (HttpStatusCode)status))))).Message);

    [Fact]
    public async Task NoConnectionAndNoAnswerAreSaidToo()
    {
        async Task<string> Message(Exception e) => (await Assert.ThrowsAsync<ProviderConfigException>(
            () => ModelCatalog.FetchAsync("groq", null, null, "k", new HttpClient(new Server("", fails: e))))).Message;

        Assert.Equal("groq: no list of models: refused", await Message(new HttpRequestException("refused")));
        Assert.Equal("groq: no list of models: no answer within 10 seconds", await Message(new TaskCanceledException()));
    }
}
