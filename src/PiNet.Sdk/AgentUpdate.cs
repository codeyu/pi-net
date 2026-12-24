// What happens while an agent works, for those who want to show it.

using System.Text.Json;

namespace PiNet;

/// <summary>Something that happened while the agent works; see the records in this file for what.</summary>
public abstract record AgentUpdate
{
    private protected AgentUpdate()
    {
    }
}

/// <summary>The next piece of what the model writes.</summary>
/// <param name="Text">Only the new part.</param>
public sealed record TextUpdate(string Text) : AgentUpdate;

/// <summary>The next piece of what the model thinks, where the service shows it.</summary>
/// <param name="Text">Only the new part.</param>
public sealed record ThinkingUpdate(string Text) : AgentUpdate;

/// <summary>
/// The model has finished a message; it can be followed by calls and further messages. Text is
/// the whole message, and counts if it differs from the pieces: after a broken connection it starts again.
/// </summary>
/// <param name="Text">The whole message, empty when it only calls tools.</param>
public sealed record MessageCompleted(string Text) : AgentUpdate;

/// <summary>A tool or function starts.</summary>
/// <param name="Id">The same as in its <see cref="ToolCompleted"/>.</param>
/// <param name="Name">The tool or function.</param>
/// <param name="Arguments">Its arguments, a JSON object.</param>
public sealed record ToolStarted(string Id, string Name, JsonElement Arguments) : AgentUpdate;

/// <summary>A tool or function has ended, or was not allowed to start.</summary>
/// <param name="Id">The same as in its <see cref="ToolStarted"/>, if it did start.</param>
/// <param name="Name">The tool or function.</param>
/// <param name="Result">What the model is told.</param>
/// <param name="IsError">Whether it failed.</param>
public sealed record ToolCompleted(string Id, string Name, string Result, bool IsError) : AgentUpdate;

/// <summary>The service is busy, and the request will be made again.</summary>
/// <param name="Delay">How long until then.</param>
/// <param name="Reason">What the service said.</param>
public sealed record WaitingUpdate(TimeSpan Delay, string Reason) : AgentUpdate;

/// <summary>The agent is done. This is always the last one.</summary>
/// <param name="Reply">The answer.</param>
public sealed record AgentCompleted(AgentReply Reply) : AgentUpdate;

/// <summary>The answer to a question.</summary>
/// <param name="Text">The last message of the model.</param>
/// <param name="InputTokens">Tokens sent for this question, in all requests together, if the service says.</param>
/// <param name="OutputTokens">Tokens received.</param>
public sealed record AgentReply(string Text, long InputTokens, long OutputTokens)
{
    /// <summary>The text.</summary>
    public override string ToString() => Text;
}

/// <summary>The agent could not finish: the service refused, the connection was lost, or it took too many turns.</summary>
public sealed class AgentException : Exception
{
    internal AgentException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
