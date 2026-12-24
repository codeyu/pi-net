// What a program can choose about its agent. pigo has a With… function for each; here
// it is an object, as elsewhere in .NET.

using System.Text.Json;

namespace PiNet;

/// <summary>What an <see cref="Agent"/> is made of. Everything can be left out.</summary>
/// <remarks>Neither pinet's config.toml nor its sessions, skills and memories are used: the agent is the same on every computer.</remarks>
public sealed class AgentOptions
{
    /// <summary>
    /// The model, with who runs it, as in <c>anthropic:claude-opus-5-6</c>, <c>google:gemini-3.5-flash</c> or
    /// <c>ollama:qwen3</c>. A well-known name works alone; any other is a model of OpenRouter. The default,
    /// <c>openrouter/free</c>, is one of its free models.
    /// </summary>
    public string Model { get; init; } = "openrouter/free";

    /// <summary>The key of that service. Null reads the usual environment variable, such as ANTHROPIC_API_KEY.</summary>
    public string? ApiKey { get; init; }

    /// <summary>Another address for the service, such as a gateway of your own. It gets the key.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>What the service speaks if that is not clear: <c>openai</c>, <c>openai-responses</c>, <c>anthropic</c> or <c>gemini-interactions</c>.</summary>
    public string? Protocol { get; init; }

    /// <summary>How much the model thinks before it answers. Null leaves it to the model.</summary>
    public ThinkingEffort? Thinking { get; init; }

    /// <summary>What the agent is and how it should behave. Null makes it a coding agent.</summary>
    public string? Instructions { get; init; }

    /// <summary>Whether the AGENTS.md of <see cref="WorkingDirectory"/> is added to the instructions. Whoever can write that file can then instruct the agent.</summary>
    public bool ReadAgentsFile { get; init; }

    /// <summary>The folder that the built-in tools work in. Null means the current one.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// The built-in tools, see <see cref="BuiltInTools"/>. By default those that can only read files of
    /// <see cref="WorkingDirectory"/>. The others change files, run any command or use the network: with them,
    /// set <see cref="Approve"/>, or be sure who writes the prompts and what the agent reads.
    /// </summary>
    public IReadOnlyList<string> Tools { get; init; } = BuiltInTools.ReadOnly;

    /// <summary>Your own functions that the model can call.</summary>
    public IReadOnlyList<AgentFunction> Functions { get; init; } = [];

    /// <summary>Asked before every call of a tool or function, one at a time; false stops the call, and the model is told; an exception also ends the question. Null allows everything.</summary>
    public Func<ToolRequest, CancellationToken, ValueTask<bool>>? Approve { get; init; }

    /// <summary>How many requests to the model one question may take. An agent that nobody watches must not go on for ever.</summary>
    public int MaxTurns { get; init; } = 50;
}

/// <summary>A call that the model wants to make.</summary>
/// <param name="Name">The tool or function.</param>
/// <param name="Arguments">Its arguments, a JSON object.</param>
public sealed record ToolRequest(string Name, JsonElement Arguments);

/// <summary>How much a model thinks. One that does not have a level takes the next lower one.</summary>
public enum ThinkingEffort
{
    /// <summary>Not at all.</summary>
    Off,

    /// <summary>As little as possible.</summary>
    Minimal,

    /// <summary>A little.</summary>
    Low,

    /// <summary>The middle.</summary>
    Medium,

    /// <summary>Much.</summary>
    High,

    /// <summary>Very much.</summary>
    XHigh,

    /// <summary>As much as the model can.</summary>
    Max,
}

/// <summary>The names of the built-in tools.</summary>
public static class BuiltInTools
{
    /// <summary>Reads a file.</summary>
    public const string Read = "read";

    /// <summary>Searches in files.</summary>
    public const string Grep = "grep";

    /// <summary>Finds files by name.</summary>
    public const string Find = "find";

    /// <summary>Writes a file.</summary>
    public const string Write = "write";

    /// <summary>Changes a part of a file.</summary>
    public const string Edit = "edit";

    /// <summary>Runs a command, which can do whatever your program can. On Windows it needs Git Bash.</summary>
    public const string Bash = "bash";

    /// <summary>Gets a web page. What is in the address is sent there.</summary>
    public const string WebFetch = "webfetch";

    /// <summary>Searches the web.</summary>
    public const string WebSearch = "websearch";

    /// <summary>Keeps a list of steps, for long tasks.</summary>
    public const string Todo = "todo";

    /// <summary>No tools.</summary>
    public static IReadOnlyList<string> None { get; } = [];

    /// <summary>Those that only read files of the working directory.</summary>
    public static IReadOnlyList<string> ReadOnly { get; } = [Read, Grep, Find];

    /// <summary>All of them.</summary>
    public static IReadOnlyList<string> All { get; } = [Read, Grep, Find, Write, Edit, Bash, WebFetch, WebSearch, Todo];
}
