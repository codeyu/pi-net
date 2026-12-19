using System.Net;
using System.Text;
using System.Text.Json;
using PiNet.Agent;

namespace PiNet.Agent.Tests;

// SseFixtures holds the helpers the provider decoder tests share (Go: feedSSE
// in anthropic_test.go and sseServer in transport_test.go, same package).
internal static class SseFixtures
{
    // FeedSse splits a recorded SSE body into events (blank-line separated),
    // extracts each data: payload, and drives the decoder as the transport pump
    // would, returning every emitted event plus the final message.
    public static (List<AssistantMessageEvent> Events, AssistantMessage? Final) FeedSse(IDecoder decoder, string body)
    {
        var events = new List<AssistantMessageEvent>();
        foreach (var block in body.Replace("\r\n", "\n").Split("\n\n"))
        {
            var payload = new StringBuilder();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    payload.Append(line["data:".Length..].Trim());
                }
            }
            // [DONE] is a transport-level terminator, not a decoder payload.
            if (payload.Length > 0 && payload.ToString() != "[DONE]")
            {
                events.AddRange(decoder.Decode(payload.ToString()));
            }
        }
        events.AddRange(decoder.Finish());
        return (events, events.OfType<StreamDoneEvent>().LastOrDefault()?.Message);
    }

    // Lines turns payloads into an SSE body, one data: event each.
    public static string Lines(params string[] payloads) => string.Concat(payloads.Select(p => "data: " + p + "\n\n"));

    // TransportFor builds a transport config whose HTTP client answers every
    // request with the recorded body (Go: httptest.Server). No sockets.
    public static TransportConfig TransportFor(IDecoder decoder, string body) => new()
    {
        Client = new HttpClient(new StubHandler(body)),
        NewRequest = () => new HttpRequestMessage(HttpMethod.Post, "http://stub.test/v1/stream") { Content = new StringContent("{}") },
        Decoder = decoder,
        IdleTimeout = TimeSpan.FromSeconds(5),
    };

    // SchemaTool is a tool with a schema and no behaviour, for validation.
    public sealed class SchemaTool(string name, string schema) : IAgentTool
    {
        public string Name => name;
        public string Description => "schema only";
        public JsonElement Schema { get; } = JsonDocument.Parse(schema).RootElement.Clone();
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Parallel;

        public Task<AgentToolResult> ExecuteAsync(string id, JsonElement args, ToolUpdateCallback? onUpdate, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("must not run");
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
    }
}
