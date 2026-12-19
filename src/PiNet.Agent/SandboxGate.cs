// This file implements secret redaction for tool outputs (US-026) and the
// SandboxGate adapters that wire the pure SandboxPolicy into the executor's
// beforeToolCall / afterToolCall hooks. Redaction rewrites every text block of
// every result before it reaches the model, replacing detected secrets with a
// "[REDACTED:<label>]" marker: secret values are never surfaced, only the label.
// Detection combines a registry of known values (from the environment or
// config) with precision-first regexes for well-known token shapes; matches are
// applied longest-first so a broad pattern never clobbers a more specific one.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace PiNet.Agent;

/// <summary>
/// SecretRegistry holds known secret values keyed by a label (e.g. the env-var
/// name). Registered values are redacted verbatim wherever they appear, which
/// catches keys whose shape no regex knows. Values are only matched and
/// replaced, never logged. Safe for concurrent use (parallel tool calls).
/// </summary>
public sealed class SecretRegistry
{
    private readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal);

    /// <summary>
    /// Register records value under label. Values shorter than 6 characters are
    /// ignored so a blank or tiny env var cannot redact half the output.
    /// </summary>
    public void Register(string label, string value)
    {
        if (value.Length < 6)
        {
            return;
        }
        values[label] = value;
    }

    internal IEnumerable<KeyValuePair<string, string>> Entries => values;
}

/// <summary>SecretRedactor replaces secrets in tool output with "[REDACTED:&lt;label&gt;]".</summary>
internal static class SecretRedactor
{
    // Each pattern is a distinctive prefix plus a bounded token body, so prose is
    // rarely mangled. anthropic-key precedes openai-key: "sk-ant-…" matches both
    // with the same length, and the stable longest-first ordering keeps this
    // order on ties, so the more specific label wins.
    private static readonly (string Label, Regex Pattern)[] Patterns =
    [
        ("anthropic-key", new Regex(@"sk-ant-[A-Za-z0-9_-]{20,}", RegexOptions.CultureInvariant)),
        ("openai-key", new Regex(@"sk-(?:proj-)?[A-Za-z0-9_-]{20,}", RegexOptions.CultureInvariant)),
        ("aws-access-key", new Regex(@"AKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant)),
        ("github-token", new Regex(@"gh[posru]_[A-Za-z0-9]{20,}", RegexOptions.CultureInvariant)),
        ("google-api-key", new Regex(@"AIza[0-9A-Za-z_-]{35}", RegexOptions.CultureInvariant)),
        ("slack-token", new Regex(@"xox[baprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant)),
        ("bearer-token", new Regex(@"(?i)bearer\s+[A-Za-z0-9._~+/=-]{20,}", RegexOptions.CultureInvariant)),
        ("private-key-block", new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY-----", RegexOptions.CultureInvariant)),
    ];

    /// <summary>
    /// Scrub returns text with every registered or recognized secret replaced by
    /// "[REDACTED:&lt;label&gt;]", longest match first.
    /// </summary>
    public static string Scrub(string text, SecretRegistry? registry)
    {
        if (text.Length == 0)
        {
            return text;
        }
        var found = new List<(string Value, string Label)>();
        // 1. Registered exact values (we know these are secret).
        if (registry is not null)
        {
            foreach (var (label, value) in registry.Entries)
            {
                if (text.Contains(value, StringComparison.Ordinal))
                {
                    found.Add((value, label));
                }
            }
        }
        // 2. Shape-based matches.
        foreach (var (label, pattern) in Patterns)
        {
            foreach (Match m in pattern.Matches(text))
            {
                found.Add((m.Value, label));
            }
        }
        if (found.Count == 0)
        {
            return text;
        }
        // Longest first, so a substring never pre-empts its superset. OrderBy is a
        // stable sort (List.Sort is not), so ties keep the order above (Go: sort.SliceStable).
        foreach (var (value, label) in found.OrderByDescending(f => f.Value.Length))
        {
            text = text.Replace(value, $"[REDACTED:{label}]", StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>ScrubContent scrubs every text block; other blocks pass through.</summary>
    public static IReadOnlyList<Content> ScrubContent(IReadOnlyList<Content> content, SecretRegistry? registry) =>
        [.. content.Select(c => c is TextContent t ? t with { Text = Scrub(t.Text, registry) } : c)];
}

/// <summary>
/// SandboxGate binds a SandboxPolicy and a SecretRegistry to the executor hooks:
/// <c>config.BeforeToolCall = gate.BeforeToolCallAsync</c> enforces the policy
/// (a deny, or a prompt nobody approves, blocks), and
/// <c>config.AfterToolCall = gate.AfterToolCallAsync</c> scrubs secrets from
/// every result, error results included.
/// </summary>
public sealed class SandboxGate
{
    /// <summary>Policy decides; null = no permission check (redaction still runs).</summary>
    public SandboxPolicy? Policy { get; init; }

    /// <summary>Secrets are the registered values to redact.</summary>
    public SecretRegistry? Secrets { get; init; }

    /// <summary>
    /// Classify maps a tool call to a sandbox request; null means "this tool is
    /// not gated". Without a classifier no permission check runs.
    /// </summary>
    public Func<AgentToolCall, SandboxRequest?>? Classify { get; init; }

    /// <summary>
    /// PromptApprover is asked when the policy says Prompt; true allows. Without
    /// one a prompt blocks: a prompt-required action never runs unapproved.
    /// Async, because the answer comes from a person.
    /// </summary>
    public Func<AgentToolCall, SandboxRequest, CancellationToken, ValueTask<bool>>? PromptApprover { get; init; }

    /// <summary>BeforeToolCallAsync is a BeforeToolCallFunc that enforces the policy.</summary>
    public async ValueTask<BeforeToolCallDecision?> BeforeToolCallAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (Policy is null || Classify?.Invoke(call) is not { } request)
        {
            return null;
        }
        switch (Policy.Evaluate(request))
        {
            case SandboxDecision.Allow:
                return null;
            case SandboxDecision.Prompt:
                if (PromptApprover is not null && await AskAsync(call, request, cancellationToken))
                {
                    return null;
                }
                return Block("sandbox: operation requires approval and was not granted");
            default:
                return Block("sandbox: operation denied by policy");
        }
    }

    // AskAsync treats a failing approver (an exception, a cancelled wait) as "no":
    // the executor does not catch hook exceptions, and a crash is not an answer.
    private async ValueTask<bool> AskAsync(AgentToolCall call, SandboxRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await PromptApprover!(call, request, cancellationToken);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// AfterToolCallAsync is an AfterToolCallFunc that scrubs secrets from the
    /// result content. Details, Terminate and IsError are left as they are.
    /// </summary>
    public ValueTask<AfterToolCallResult?> AfterToolCallAsync(
        AgentToolCall call, AgentToolResult result, bool isError, CancellationToken cancellationToken) =>
        ValueTask.FromResult<AfterToolCallResult?>(new AfterToolCallResult
        {
            Content = SecretRedactor.ScrubContent(result.Content, Secrets),
        });

    private static BeforeToolCallDecision Block(string message) =>
        new() { Block = true, Content = [new TextContent(message)] };
}
