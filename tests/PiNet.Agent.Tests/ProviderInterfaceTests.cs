using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

public class ProviderInterfaceTests
{
    // FakeProvider is a minimal IProvider for interface tests.
    private sealed class FakeProvider(
        string name,
        IReadOnlyList<Model>? models = null,
        Exception? buildError = null,
        params AssistantMessageEvent[] events) : IProvider
    {
        public string Name => name;
        public IReadOnlyList<Model> Models => models ?? [];

        public Task<AssistantMessageEventStream> StreamCompletionAsync(
            CompletionRequest request, CancellationToken cancellationToken)
        {
            if (buildError is not null)
            {
                throw buildError;
            }
            var s = ProviderStream.Create();
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var ev in events)
                    {
                        await s.EmitAsync(ev, cancellationToken);
                    }
                }
                catch (Exception e)
                {
                    s.SetError(e);
                }
                finally
                {
                    s.Close();
                }
            }, CancellationToken.None);
            return Task.FromResult(s);
        }
    }

    private static readonly LlmContext EmptyContext = new("", [], []);

    private static CompletionRequest Request(string model) => new(model, EmptyContext, new StreamConfig());

    [Fact]
    public async Task EarlyBuildFailureThrows()
    {
        var p = new FakeProvider("test", buildError: new InvalidOperationException("no such model"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.StreamCompletionAsync(Request("ghost"), default));
    }

    [Fact]
    public async Task RuntimeFailureRidesStream()
    {
        var errMsg = new AssistantMessage([]) { StopReason = StopReasons.Error, ErrorMessage = "upstream 500" };
        var p = new FakeProvider("test", events: new StreamErrorEvent(errMsg));

        // A runtime failure must NOT be thrown from StreamCompletionAsync.
        var stream = await p.StreamCompletionAsync(Request("m"), default);
        var final = await stream.ResultAsync();

        Assert.Equal(StopReasons.Error, final.StopReason);
        Assert.Equal("upstream 500", final.ErrorMessage);
    }

    [Fact]
    public async Task AsStreamFnDelegates()
    {
        var done = new AssistantMessage([]) { StopReason = StopReasons.EndTurn };
        var p = new FakeProvider("test", events: new StreamDoneEvent(done));

        var fn = p.AsStreamFn();
        var stream = await fn("m", EmptyContext, new StreamConfig(), default);
        var final = await stream.ResultAsync();

        Assert.Equal(StopReasons.EndTurn, final.StopReason);
    }

    [Fact]
    public void ModelMetadata()
    {
        var m = new Model { Provider = "anthropic", Id = "claude-opus-4-8", SupportsThinking = true, ContextWindow = 200000 };
        Assert.Equal("anthropic", m.Provider);
        Assert.Equal("claude-opus-4-8", m.Id);
        Assert.True(m.SupportsThinking);
        Assert.Equal(200000, m.ContextWindow);
    }

    // Not in pigo: Go's omitempty / json:"-" tags are attributes in C#, and a
    // missing attribute compiles fine, so pin the wire format down.
    [Fact]
    public void ModelJsonOmitsDefaultsAndThinkingLevels()
    {
        var m = new Model
        {
            Provider = "anthropic",
            Id = "claude-opus-4-8",
            SupportsThinking = true,
            ThinkingLevels = new ThinkingLevelMap { [ThinkingLevel.High] = "high" },
        };
        Assert.Equal(
            """{"provider":"anthropic","id":"claude-opus-4-8","supportsThinking":true}""",
            JsonSerializer.Serialize(m, AgentJson.Options));
    }
}
