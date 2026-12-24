// A service that speaks OpenAI's protocol and gives the prepared answers, so that the
// tests use the SDK as a program does: from outside, over HTTP.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace PiNet.Sdk.Tests;

internal sealed class FakeModel : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly Queue<string> _answers;

    public FakeModel(params string[] answers)
    {
        _answers = new(answers);
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }
        _server.Prefixes.Add(Url);
        _server.Start();
        _ = ServeAsync();
    }

    public string Url { get; }

    public List<JsonElement> Requests { get; } = [];

    public List<string?> Keys { get; } = [];

    /// <summary>The messages of request number i, each as "role: content".</summary>
    public string[] Messages(int i) => [.. Requests[i].GetProperty("messages").EnumerateArray()
        .Select(m => $"{m.GetProperty("role").GetString()}: {(m.TryGetProperty("content", out var c) ? c.ValueKind == JsonValueKind.String ? c.GetString() : c.ToString() : "")}")];

    public static string Text(params string[] parts) => string.Concat(parts.Select(p =>
        Chunk(new { choices = new[] { new { delta = new { content = p } } } })))
        + Chunk(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 10, completion_tokens = 3 } }) + "data: [DONE]\n\n";

    public static string Call(string name, object arguments, string id = "c1") => Chunk(new
    {
        choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id, function = new { name, arguments = JsonSerializer.Serialize(arguments) } } } } } },
    }) + Chunk(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 10, completion_tokens = 3 } }) + "data: [DONE]\n\n";

    /// <summary>An answer that never comes.</summary>
    public const string Silence = "silence";

    /// <summary>An answer that refuses.</summary>
    public const string Refusal = "refusal";

    private static string Chunk(object payload) => $"data: {JsonSerializer.Serialize(payload)}\n\n";

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext http;
            try
            {
                http = await _server.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            using (var body = new StreamReader(http.Request.InputStream))
            {
                Requests.Add(JsonElement.Parse(await body.ReadToEndAsync()));
            }
            Keys.Add(http.Request.Headers["Authorization"]);
            var answer = _answers.Count > 0 ? _answers.Dequeue() : Refusal;
            switch (answer)
            {
                case Silence:
                    continue;
                case Refusal:
                    http.Response.StatusCode = 400;
                    await using (var reason = new StreamWriter(http.Response.OutputStream))
                    {
                        await reason.WriteAsync("""{"error":{"message":"the service refuses"}}""");
                    }
                    continue;
            }
            http.Response.ContentType = "text/event-stream";
            await using var reply = new StreamWriter(http.Response.OutputStream);
            await reply.WriteAsync(answer);
        }
    }

    public void Dispose() => _server.Close();
}
