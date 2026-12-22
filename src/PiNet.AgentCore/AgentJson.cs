using System.Text.Json;

namespace PiNet.AgentCore;

/// <summary>
/// AgentJson holds the serializer options every pi-net component must use when
/// reading agent data (messages, content blocks, sessions, provider payloads).
/// </summary>
public static class AgentJson
{
    /// <summary>
    /// Options lets the "type"/"role" discriminant appear anywhere in a JSON
    /// object. By default System.Text.Json requires it to be the first property,
    /// which payloads written by other programs (LLM APIs, older sessions) do not
    /// guarantee. The instance is read-only, so callers cannot mutate it.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { AllowOutOfOrderMetadataProperties = true };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
