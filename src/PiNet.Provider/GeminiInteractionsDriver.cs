// This file sends requests to Google's Interactions API (pi-net 61.2); the answers
// are read by GeminiInteractionsDecoder, which has been there since 21.1. pigo has
// neither.
//
// The conversation is a flat list of steps, much like the items of the Responses
// API: user_input, thought, model_output, function_call, function_result.
//
// What the specification does not say, tried in December 2026:
//
//   - The key is only taken in x-goog-api-key; as a Bearer token it gives 401.
//   - A function call after the last user message needs the signed thought that came
//     before it, or the request fails with 400. Older ones do not, so a conversation
//     that began with another model can go on here.
//   - An empty text is refused in model_output, and allowed as a function's result.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiNet.Provider;

/// <summary>GeminiInteractionsDriver POSTs to {baseUrl}/interactions.</summary>
internal sealed class GeminiInteractionsDriver(
    string name, string baseUrl, IReadOnlyList<Model> models, bool requiresAuth,
    IReadOnlyDictionary<string, string>? extraHeaders, HttpClient? client) : IProvider
{
    /// <summary>The header Google wants the key in.</summary>
    internal const string KeyHeader = "x-goog-api-key";

    public string Name => name;

    public IReadOnlyList<Model> Models => models;

    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken) =>
        Providers.PostAsync(name, baseUrl + "/interactions", requiresAuth, extraHeaders, client, request,
            () => EncodeRequest(request, name), new GeminiInteractionsDecoder { Provider = name, Model = request.Model },
            cancellationToken, KeyHeader);

    internal static byte[] EncodeRequest(CompletionRequest request, string provider)
    {
        var steps = new JsonArray();
        foreach (var message in request.Context.Messages)
        {
            AddSteps(steps, message, provider, request.Model);
        }
        // The summaries are what a person can read of the thinking; the rest is
        // encrypted in the signature.
        var config = new JsonObject { ["thinking_summaries"] = "auto" };
        if (request.Config.ThinkingLevel is { } level)
        {
            config["thinking_level"] = level switch
            {
                ThinkingLevel.Off => "minimal", // there is no off
                ThinkingLevel.Max => "xhigh",   // nor a max
                _ => level.ToWire(),
            };
        }
        if (AnthropicCompatDriver.MaxOutputTokensFor(request) is > 0 and var limit)
        {
            config["max_output_tokens"] = limit;
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["input"] = steps,
            ["stream"] = true,
            // As with the Responses API: the history is in the session file only.
            ["store"] = false,
            ["generation_config"] = config,
        };
        if (request.Context.SystemPrompt is { Length: > 0 } systemPrompt)
        {
            body["system_instruction"] = systemPrompt;
        }
        if (request.Context.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([.. request.Context.Tools.Select(tool => new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = Providers.SchemaNode(tool),
            })]);
        }
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    private static void AddSteps(JsonArray steps, Message message, string provider, string model)
    {
        switch (message)
        {
            case UserMessage user:
                steps.Add(new JsonObject { ["type"] = "user_input", ["content"] = user.Content.Any(c => c is ImageContent)
                    ? Providers.UserContent(user, "text", image => new JsonObject { ["type"] = "image", ["data"] = image.Data, ["mime_type"] = image.MimeType })
                    : Text(user.Content.ContentToText()) });
                break;
            case AssistantMessage assistant:
                var replay = Providers.IsFrom(assistant, Protocols.GeminiInteractions, provider, model);
                foreach (var content in assistant.Content)
                {
                    switch (content)
                    {
                        case ThinkingContent { ThinkingSignature.Length: > 0 } thinking when replay:
                            var thought = new JsonObject { ["type"] = "thought", ["signature"] = thinking.ThinkingSignature };
                            if (thinking.Thinking.Length > 0)
                            {
                                thought["summary"] = Text(thinking.Thinking);
                            }
                            steps.Add(thought);
                            break;
                        case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                            steps.Add(new JsonObject { ["type"] = "model_output", ["content"] = Text(text.Text) });
                            break;
                        case ToolCallContent call:
                            steps.Add(new JsonObject
                            {
                                ["type"] = "function_call",
                                ["id"] = call.Id,
                                ["name"] = call.Name,
                                ["arguments"] = AnthropicCompatDriver.InputObject(call.Arguments),
                            });
                            break;
                    }
                }
                break;
            case ToolResultMessage result:
                var step = new JsonObject
                {
                    ["type"] = "function_result",
                    ["call_id"] = result.ToolCallId,
                    ["name"] = result.ToolName,
                    ["result"] = result.Content.ContentToText(),
                };
                if (result.IsError)
                {
                    step["is_error"] = true;
                }
                steps.Add(step);
                break;
        }
    }

    private static JsonArray Text(string text) => [new JsonObject { ["type"] = "text", ["text"] = text }];
}
