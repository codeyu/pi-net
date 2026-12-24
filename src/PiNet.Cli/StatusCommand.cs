// /status: what pinet is set to and what it has used, on one screen (Go:
// internal/cli/status/status.go). It answers "why does it not work": which model,
// where, with the key from which variable.

using System.Globalization;
using PiNet.AgentTool;
using PiNet.Provider;
using PiNet.Runtime;

namespace PiNet.Cli;

/// <summary>Counts are the numbers of this pinet since it started, and of its last run.</summary>
internal sealed class Counts
{
    public RunStats All { get; } = new();

    public RunStats? Last { get; private set; }

    private readonly Lock _lock = new();

    public void Apply(AgentCore.AgentEvent ev)
    {
        lock (_lock)
        {
            if (ev is AgentCore.AgentStartEvent)
            {
                Last = new RunStats();
            }
            All.Apply(ev);
            Last?.Apply(ev);
        }
    }

    /// <summary>ApplyAside counts a question on the side, which can go on beside a run.</summary>
    public void ApplyAside(AgentCore.AgentEvent ev)
    {
        lock (_lock)
        {
            All.Apply(ev);
        }
    }
}

internal static class StatusCommand
{
    private const int MaxNames = 8;

    /// <summary>Add adds /status. It waits for the end of a run, whose thread writes what it reads.</summary>
    internal static void Add(
        SlashRegistry registry, ActiveModel active, CredentialStore credentials, Approvals approvals, InteractiveSession session, BashJobs jobs, Counts counts) =>
        registry.AddBuiltin(new SlashCommand("status", "show the model, its key, the context, this folder and what was used", SlashCommandSource.Builtin,
            _ => string.Join('\n',
            [
                $"pinet {CliApp.Version}, session {session.Header.Id}",
                .. Model(active, credentials),
                .. Context(active, session),
                .. Folder(approvals, registry, jobs),
                .. Used(counts),
            ]), IsAction: true, NeedsIdle: true));

    private static IEnumerable<string> Model(ActiveModel active, CredentialStore credentials)
    {
        var (protocol, address) = active.Address;
        yield return "";
        yield return $"model: {active.Model} (provider: {active.ProviderName})";
        yield return $"  address: {Harmless(address)} (protocol: {protocol})";
        yield return "  API key: " + (credentials.KeySource(active.ProviderName) is { } source ? "from " + source
            : ProviderRegistry.Find(active.ProviderName)?.NeedsKey == true
                ? $"none; set {(credentials.ChosenVariable(active.ProviderName) ?? CredentialStore.EnvironmentVariablesFor(active.ProviderName)[0])}, then start pinet again"
            : "none, and none is needed");
        yield return "  thinking: " + SessionCommands.ThinkingText(active);
    }

    private static IEnumerable<string> Context(ActiveModel active, InteractiveSession session)
    {
        var (tokens, window) = (new ContextMeter(session.Context).Tokens, active.ContextWindow);
        yield return "";
        yield return window > 0 ? $"context: about {tokens} of {window} tokens ({Percent(tokens, window)}%)"
            + (active.FixedWindow is null && active.Info?.ContextWindow is not > 0 ? "; the limit is a guess, the provider has not said" : "") : $"context: about {tokens} tokens";
        yield return ContextMeter.SummarizesAbove(window) is { } limit
            ? $"  older messages are summarized above {limit}" : "  older messages are only summarized when you use /compact";
    }

    private static IEnumerable<string> Folder(Approvals approvals, SlashRegistry registry, BashJobs jobs)
    {
        yield return "";
        yield return "folder: " + approvals.Status();
        var own = registry.List().Where(c => c.Source != SlashCommandSource.Builtin).Select(c => "/" + c.Name).ToList();
        yield return "  skills and commands from files: " + (own.Count == 0 ? "none"
            : string.Join(", ", own.Take(MaxNames)) + (own.Count > MaxNames ? $" and {own.Count - MaxNames} more" : ""));
        if (jobs.All.Count(j => !j.Ended.IsCompleted) is var running and > 0)
        {
            yield return $"  commands in the background: {running}, see /jobs";
        }
    }

    private static IEnumerable<string> Used(Counts counts)
    {
        yield return "";
        if (counts.All.Requests == 0)
        {
            yield return "used since pinet started: nothing yet";
            yield break;
        }
        yield return "used since pinet started: " + Tokens(counts.All);
        if (counts.All.Summaries > 0)
        {
            yield return $"  summaries: {counts.All.Summaries}";
        }
        if (counts.All.CutOff > 0)
        {
            yield return $"  replies cut off at the output limit: {counts.All.CutOff}";
        }
        foreach (var (name, tool) in counts.All.Tools)
        {
            yield return $"  {name}: {tool.Calls} {(tool.Calls == 1 ? "call" : "calls")}{(tool.Failed > 0 ? $", {tool.Failed} failed" : "")}, {Time(tool.Time)}";
        }
        if (counts.Last is { } last)
        {
            yield return "used for your last message: " + Tokens(last);
        }
    }

    private static string Tokens(RunStats stats) =>
        $"{stats.Requests} {(stats.Requests == 1 ? "request" : "requests")}"
        + (stats.Counted == 0 ? ", tokens unknown" : $", {Number(stats.InputTokens)} tokens sent, {Number(stats.OutputTokens)} received")
        + (stats.Counted > 0 && stats.Counted < stats.Requests ? $" ({stats.Requests - stats.Counted} without a count)" : "");

    private static string Number(long n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    private static int Percent(int part, int whole) => (int)(100L * part / whole);

    internal static string Time(TimeSpan time) =>
        time.TotalSeconds < 1 ? $"{(int)time.TotalMilliseconds} ms"
        : time.TotalMinutes < 1 ? string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(time.TotalSeconds * 10) / 10:0.0} s")
        : $"{(int)time.TotalMinutes} min {time.Seconds} s";

    // An address can carry a password or a key.
    internal static string Harmless(string address) => Uri.TryCreate(address, UriKind.Absolute, out var url)
        ? url.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped) : "(not a full URL)";
}
