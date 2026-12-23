// This file implements secret redaction for tool outputs (US-026) and the
// SandboxGate adapters that wire the pure SandboxPolicy into the executor's
// beforeToolCall / afterToolCall hooks. Redaction rewrites every text block of
// every result before it reaches the model, replacing detected secrets with a
// "[REDACTED:<label>]" marker: secret values are never surfaced, only the label.
// Detection combines a registry of known values (from the environment or
// config) with precision-first regexes for well-known token shapes; matches are
// applied longest-first so a broad pattern never clobbers a more specific one.

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiNet.AgentTool;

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

/// <summary>
/// SecretRedactor replaces secrets in tool output with "[REDACTED:&lt;label&gt;]".
/// Overlapping matches merge into one marker, so no part of a secret survives.
/// </summary>
public static class SecretRedactor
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
        // With the key itself, which follows as base64, also when read numbers the
        // lines or JSON escapes them, and when the end is cut off (65; pigo hides the
        // first line only).
        ("private-key-block", new Regex(
            @"-----BEGIN (?:[A-Z]+ )*PRIVATE KEY(?: BLOCK)?-----(?:\s|\\r|\\n|\d+\t|[A-Za-z0-9+/=]{16,}|[A-Za-z0-9+/=]+(?=(?:\s|\\r|\\n|\d+\t)*-----END))*(?:-----END [A-Z ]*-----)?",
            RegexOptions.CultureInvariant)),
    ];

    // What only looks like a secret from the words around it. In a file the agent
    // works on, hiding "token = parseToken" would be in the way, so these are for
    // sharing only. The group v is the secret, where that is not the whole match.
    private static readonly (string Label, Regex Pattern)[] SharingPatterns =
    [
        ("credential", new Regex(
            @"(?i)(?:api[_-]?key|access[_-]?key|token|secret|passw(?:or)?d|credentials?)\\?[""']?\s*[:=]\s*\\?[""']?(?<v>(?!\[REDACTED:)[^\s""'(){}<>,;$]{8,}(?<!\\))(?![\w(])",
            RegexOptions.CultureInvariant)),
        ("password", new Regex(@"://[^\s/:@]+:(?<v>[^\s/@]+)@", RegexOptions.CultureInvariant)),
        ("jwt", new Regex(@"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{5,}", RegexOptions.CultureInvariant)),
    ];

    /// <summary>
    /// ContainsMarker reports whether text holds a marker Scrub can produce with
    /// this registry. Only real labels count, so prose about "[REDACTED:…]" does not.
    /// </summary>
    public static bool ContainsMarker(string text, SecretRegistry? registry) =>
        text.Contains("[REDACTED:", StringComparison.Ordinal)
        && Patterns.Select(p => p.Label).Concat(registry?.Entries.Select(e => e.Key) ?? [])
            .Any(label => text.Contains($"[REDACTED:{label}]", StringComparison.Ordinal));

    /// <summary>
    /// Scrub returns text with every registered or recognized secret replaced by
    /// "[REDACTED:&lt;label&gt;]", longest match first.
    /// </summary>
    public static string Scrub(string text, SecretRegistry? registry) => Scrub(text, registry, Patterns);

    /// <summary>
    /// ScrubForSharing is Scrub for a text that leaves this computer: it also replaces
    /// what is probably a password, and the user's folder home, which has their name in
    /// it, becomes "~".
    /// </summary>
    public static string ScrubForSharing(string text, SecretRegistry? registry, string home)
    {
        // As Windows, Git Bash and JSON write it.
        var folders = home.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (folders.Length > 1)
        {
            var start = folders[0] is [var drive, ':'] ? $"(?:{drive}:|(?<![\\w.])/(?:mnt/)?{drive})" : @"(?<![\w.])/" + Regex.Escape(folders[0]);
            text = Regex.Replace(text, start + @"[\\/]+" + string.Join(@"[\\/]+", folders[1..].Select(Regex.Escape)) + @"(?![\w.-])", "~",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return Scrub(text, registry, [.. Patterns, .. SharingPatterns]);
    }

    private static string Scrub(string text, SecretRegistry? registry, IReadOnlyList<(string Label, Regex Pattern)> patterns)
    {
        if (text.Length == 0)
        {
            return text;
        }
        // Every match is a span of the ORIGINAL text. pigo replaces the values one
        // after another; once one is replaced, an overlapping one no longer
        // occurs and its other half stays in clear text, and a value may even
        // match inside a marker written earlier (pi-net 17.1).
        var spans = new List<Span>();
        // 1. Registered exact values (we know these are secret): every occurrence.
        if (registry is not null)
        {
            foreach (var (label, value) in registry.Entries)
            {
                for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0;
                     at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
                {
                    spans.Add(new Span(at, at + value.Length, label, spans.Count));
                }
            }
        }
        // 2. Shape-based matches.
        foreach (var (label, pattern) in patterns)
        {
            foreach (Match match in pattern.Matches(text))
            {
                var m = match.Groups["v"] is { Success: true } value ? value : (Capture)match;
                spans.Add(new Span(m.Index, m.Index + m.Length, label, spans.Count));
            }
        }
        if (spans.Count == 0)
        {
            return text;
        }

        // Merge overlapping spans; each merged run becomes one marker named after
        // its longest span (ties: the earlier found, so registered values beat
        // patterns and anthropic-key beats openai-key).
        spans.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Order.CompareTo(b.Order));
        var sb = new StringBuilder(text.Length);
        var copied = 0;
        var k = 0;
        while (k < spans.Count)
        {
            var start = spans[k].Start;
            var end = spans[k].End;
            var best = spans[k];
            for (k++; k < spans.Count && spans[k].Start < end; k++)
            {
                end = Math.Max(end, spans[k].End);
                if (spans[k].Length > best.Length || (spans[k].Length == best.Length && spans[k].Order < best.Order))
                {
                    best = spans[k];
                }
            }
            sb.Append(text, copied, start - copied).Append("[REDACTED:").Append(best.Label).Append(']');
            copied = end;
        }
        return sb.Append(text, copied, text.Length - copied).ToString();
    }

    // Span is one match: [Start, End) of the original text, its label, and the
    // order it was found in (the tie-breaker).
    private readonly record struct Span(int Start, int End, string Label, int Order)
    {
        public int Length => End - Start;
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

    /// <summary>
    /// BeforeToolCallAsync is a BeforeToolCallFunc that enforces the policy. With
    /// or without one, it blocks a write or edit whose text holds a redaction
    /// marker: the model read a scrubbed file, and writing it back would replace
    /// the user's real secret with the marker (33.1).
    /// </summary>
    public async ValueTask<BeforeToolCallDecision?> BeforeToolCallAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (call.Name is "write" or "edit" && HoldsMarker(call.Arguments))
        {
            return Block("the text contains a [REDACTED:...] marker, which stands for a secret you were not shown; " +
                "writing it would destroy the real value. Edit only the lines around it, or ask the user to make this change");
        }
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

    private bool HoldsMarker(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object
        && args.EnumerateObject().Any(p =>
            p.Value.ValueKind == JsonValueKind.String && SecretRedactor.ContainsMarker(p.Value.GetString()!, Secrets));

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
    /// result content, and from the diff an edit keeps in its Details: the model
    /// never sees Details, but the session file stores them (33.1). Terminate and
    /// IsError are left as they are.
    /// </summary>
    public ValueTask<AfterToolCallResult?> AfterToolCallAsync(
        AgentToolCall call, AgentToolResult result, bool isError, CancellationToken cancellationToken) =>
        ValueTask.FromResult<AfterToolCallResult?>(new AfterToolCallResult
        {
            Content = SecretRedactor.ScrubContent(result.Content, Secrets),
            Details = result.Details is EditDetails edit
                ? edit with { Diff = SecretRedactor.Scrub(edit.Diff, Secrets) }
                : default(Optional<object?>),
        });

    private static BeforeToolCallDecision Block(string message) =>
        new() { Block = true, Content = [new TextContent(message)] };
}
