// This file is the one table of the providers pinet knows (Go:
// internal/provider/registry.go): name, address, protocol, and the variables
// that hold the key. Adding a provider is adding a row.
//
// A row has an address for each protocol, because many providers speak more than
// one, and not at the same address. pigo has one address per provider: asked for
// another protocol it posts to a path that does not exist.
//
// Every address here was tried in December 2026 with a wrong key: each answered
// with an authentication error, not with "not found". That found some of pigo's
// to be wrong (minimax), or to lack the "/v1" that pi-net's drivers expect.

namespace PiNet.Provider;

/// <summary>The wire formats pinet speaks, by the names --protocol takes.</summary>
public static class Protocols
{
    /// <summary>OpenAI's Chat Completions, which nearly everyone offers.</summary>
    public const string OpenAI = "openai";

    /// <summary>OpenAI's newer Responses API.</summary>
    public const string OpenAIResponses = "openai-responses";

    /// <summary>Anthropic's Messages API.</summary>
    public const string Anthropic = "anthropic";

    /// <summary>Google's Interactions API.</summary>
    public const string GeminiInteractions = "gemini-interactions";

    public static IReadOnlyList<string> All { get; } = [OpenAI, OpenAIResponses, Anthropic, GeminiInteractions];
}

/// <summary>ProviderSpec is one row of the table.</summary>
/// <param name="Name">What the user calls it.</param>
/// <param name="KeyVariables">The environment variables that can hold the key, the usual one first. Empty: it needs no key.</param>
/// <param name="Addresses">Protocol → base URL. The first one is used unless the user asks for another.</param>
public sealed record ProviderSpec(string Name, string[] KeyVariables, params (string Protocol, string BaseUrl)[] Addresses)
{
    public string DefaultProtocol => Addresses[0].Protocol;

    public bool NeedsKey => KeyVariables.Length > 0;

    /// <summary>AddressFor is the base URL for a protocol, or null when the provider does not speak it.</summary>
    public string? AddressFor(string protocol) => Addresses.FirstOrDefault(a => a.Protocol == protocol).BaseUrl;
}

/// <summary>ProviderRegistry is the table, and the rules that turn a model id into a provider.</summary>
public static class ProviderRegistry
{
    private const string Chat = Protocols.OpenAI, Responses = Protocols.OpenAIResponses, Messages = Protocols.Anthropic;

    /// <summary>All rows, in display order.</summary>
    public static IReadOnlyList<ProviderSpec> All { get; } =
    [
        new("openrouter", ["OPENROUTER_API_KEY"],
            (Chat, "https://openrouter.ai/api/v1"), (Responses, "https://openrouter.ai/api/v1"), (Messages, "https://openrouter.ai/api/v1")),
        new("anthropic", ["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"], (Messages, "https://api.anthropic.com/v1")),
        // Responses first: only there do OpenAI's reasoning models keep their
        // reasoning from one tool call to the next.
        new("openai", ["OPENAI_API_KEY"], (Responses, "https://api.openai.com/v1"), (Chat, "https://api.openai.com/v1")),
        new("google", ["GOOGLE_API_KEY", "GEMINI_API_KEY"],
            (Chat, "https://generativelanguage.googleapis.com/v1beta/openai"),
            (Protocols.GeminiInteractions, "https://generativelanguage.googleapis.com/v1beta")),
        new("deepseek", ["DEEPSEEK_API_KEY"],
            (Chat, "https://api.deepseek.com"), (Responses, "https://api.deepseek.com"), (Messages, "https://api.deepseek.com/anthropic/v1")),
        new("xai", ["XAI_API_KEY"], (Chat, "https://api.x.ai/v1"), (Responses, "https://api.x.ai/v1")),
        new("mistral", ["MISTRAL_API_KEY"], (Chat, "https://api.mistral.ai/v1")),
        new("groq", ["GROQ_API_KEY"], (Chat, "https://api.groq.com/openai/v1"), (Responses, "https://api.groq.com/openai/v1")),
        new("cerebras", ["CEREBRAS_API_KEY"], (Chat, "https://api.cerebras.ai/v1")),
        new("nvidia", ["NVIDIA_API_KEY", "NVIDIA_NIM_API_KEY"], (Chat, "https://integrate.api.nvidia.com/v1")),
        new("huggingface", ["HF_TOKEN"], (Chat, "https://router.huggingface.co/v1")),
        new("fireworks", ["FIREWORKS_API_KEY"], (Chat, "https://api.fireworks.ai/inference/v1")),
        new("together", ["TOGETHER_API_KEY"], (Chat, "https://api.together.ai/v1")),
        new("novita", ["NOVITA_API_KEY"], (Chat, "https://api.novita.ai/openai/v1")),
        new("vercel-ai-gateway", ["AI_GATEWAY_API_KEY"], (Chat, "https://ai-gateway.vercel.sh/v1")),

        // China. A "-coding" row is a subscription, whose keys do not work at the
        // pay-per-use address, nor the other way round.
        new("zai", ["ZAI_API_KEY"], (Chat, "https://api.z.ai/api/paas/v4"), (Messages, "https://api.z.ai/api/anthropic/v1")),
        new("zai-coding", ["ZAI_API_KEY"], (Chat, "https://api.z.ai/api/coding/paas/v4"), (Messages, "https://api.z.ai/api/anthropic/v1")),
        new("bigmodel", ["ZHIPUAI_API_KEY"], (Chat, "https://open.bigmodel.cn/api/paas/v4")),
        new("bigmodel-coding", ["ZHIPUAI_API_KEY"], (Chat, "https://open.bigmodel.cn/api/coding/paas/v4")),
        new("moonshotai", ["MOONSHOT_API_KEY"], (Chat, "https://api.moonshot.ai/v1")),
        new("moonshotai-cn", ["MOONSHOT_API_KEY"], (Chat, "https://api.moonshot.cn/v1")),
        new("kimi-coding", ["KIMI_API_KEY"], (Chat, "https://api.kimi.com/coding/v1"), (Messages, "https://api.kimi.com/coding/v1")),
        new("minimax", ["MINIMAX_API_KEY"], (Messages, "https://api.minimax.io/anthropic/v1"), (Chat, "https://api.minimax.io/v1")),
        new("minimax-cn", ["MINIMAX_CN_API_KEY"], (Messages, "https://api.minimaxi.com/anthropic/v1")),
        new("dashscope", ["DASHSCOPE_API_KEY"], (Chat, "https://dashscope.aliyuncs.com/compatible-mode/v1")),
        new("volcengine", ["ARK_API_KEY", "VOLCENGINE_API_KEY"], (Chat, "https://ark.cn-beijing.volces.com/api/v3")),
        new("qianfan", ["QIANFAN_API_KEY"], (Chat, "https://qianfan.baidubce.com/v2")),
        new("hunyuan", ["HUNYUAN_API_KEY"], (Chat, "https://api.hunyuan.cloud.tencent.com/v1")),

        // On this machine, so not tried.
        new("ollama", [], (Chat, "http://localhost:11434/v1"), (Responses, "http://localhost:11434/v1"), (Messages, "http://localhost:11434/v1")),
    ];

    /// <summary>Find returns the row of a provider, or null.</summary>
    public static ProviderSpec? Find(string name) => All.FirstOrDefault(spec => spec.Name == name);

    // The makers whose model names say who they are. Only ids without "/" are
    // looked at: "openai/gpt-..." is how OpenRouter and others name them.
    private static readonly (string Prefix, string Provider)[] Makers =
    [
        ("claude-", "anthropic"),
        ("gpt-", "openai"), ("o1", "openai"), ("o3", "openai"), ("o4-", "openai"),
        ("gemini-", "google"),
        ("deepseek-", "deepseek"),
        ("grok-", "xai"),
        ("mistral-", "mistral"), ("codestral-", "mistral"), ("devstral-", "mistral"),
        ("glm-", "zai"),
        ("kimi-", "moonshotai"), ("moonshot-", "moonshotai"),
        ("minimax-", "minimax"),
    ];

    /// <summary>InferFrom guesses the provider from a bare model name such as "claude-opus-5-6", or returns null.</summary>
    public static string? InferFrom(string model) =>
        model.Contains('/') || model.Contains(':')
            ? null // "deepseek-r1:8b" is how Ollama writes a size
            : Makers.FirstOrDefault(m => model.StartsWith(m.Prefix, StringComparison.OrdinalIgnoreCase)).Provider;
}
