// This file is the preset catalog: a menu of models known to work with pinet's
// tools, for /models (Go: internal/provider/presets.go).
//
// It is only a menu. Which provider serves an id is decided by the id itself, so
// taking an entry out never changes what an id means. pigo looks ids up here
// first, and "meta/llama-3.3-70b-instruct" goes to NVIDIA only while listed.
//
// Models disappear: of pigo's 18 hosted entries, 13 were gone by December 2026.
// So the entries are OpenRouter's "latest" aliases where there are any.

namespace PiNet.Provider;

/// <summary>PresetModel is one entry: the id to give to --model or /model, and a name for people.</summary>
public sealed record PresetModel(string Provider, string Id, string DisplayName);

/// <summary>Presets is the built-in catalog. It is a selection; other ids work too.</summary>
public static class Presets
{
    /// <summary>All entries, grouped by provider in display order.</summary>
    public static IReadOnlyList<PresetModel> All { get; } =
    [
        // Free: no charge, but a daily limit, and often busy (429). Listed only
        // after a try with pinet: some free models answer with garbage, and
        // some can only call tools, never answer.
        new("openrouter", "openrouter/free", "free, a model picked by OpenRouter (default)"),
        new("openrouter", "~z-ai/glm-latest:free", "free, GLM"),
        new("openrouter", "nvidia/nemotron-3-ultra-550b-a55b:free", "free, Nemotron 3 Ultra"),
        new("openrouter", "nvidia/nemotron-3.5-lightning:free", "free, Nemotron 3.5 Lightning"),

        new("openrouter", "~anthropic/claude-opus-latest", "Claude Opus"),
        new("openrouter", "~anthropic/claude-sonnet-latest", "Claude Sonnet"),
        new("openrouter", "~anthropic/claude-haiku-latest", "Claude Haiku"),
        new("openrouter", "~openai/gpt-sol-latest", "GPT Sol"),
        new("openrouter", "~openai/gpt-mini-latest", "GPT Mini"),
        new("openrouter", "~google/gemini-pro-latest", "Gemini Pro"),
        new("openrouter", "~google/gemini-flash-latest", "Gemini Flash"),
        new("openrouter", "~deepseek/deepseek-pro-latest", "DeepSeek Pro"),
        new("openrouter", "~x-ai/grok-latest", "Grok"),
        new("openrouter", "~z-ai/glm-latest", "GLM"),
        new("openrouter", "qwen/qwen4-max", "Qwen4 Max"),
        new("openrouter", "mistralai/mistral-large-4-0", "Mistral Large 4"),

        new("anthropic", "claude-opus-5-6", "Claude Opus 5.6"),
        new("anthropic", "claude-sonnet-5-6", "Claude Sonnet 5.6"),
        new("anthropic", "claude-haiku-5-5", "Claude Haiku 5.5"),

        new("nvidia", "nvidia/nvidia/nemotron-3-ultra-550b-a55b", "Nemotron 3 Ultra"),
        new("nvidia", "nvidia/nvidia/nemotron-3.5-lightning-30b-a3b", "Nemotron 3.5 Lightning"),
        new("nvidia", "nvidia/moonshotai/kimi-k3.1-pro", "Kimi K3.1 Pro"),
        new("nvidia", "nvidia/z-ai/glm-5.3-flash", "GLM 5.3 Flash"),
        new("nvidia", "nvidia/qwen/qwen4-35b-a3b", "Qwen4 35B"),

        new("ollama", "ollama/llama3.3", "Llama 3.3"),
        new("ollama", "ollama/qwen3-coder", "Qwen3 Coder"),
        new("ollama", "ollama/qwen2.5-coder", "Qwen2.5 Coder"),
    ];
}
