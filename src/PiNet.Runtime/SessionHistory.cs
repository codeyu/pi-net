// Finding what was said in earlier conversations of this project.
//
// pigo writes the summary of a compaction to a file of its own, checkpoint.md, among the
// memories, and /rebuild makes the conversation from it again. Here nothing needs to be
// made again: a session file has every message, also those that were summarized, and
// --resume starts from the last summary. What was missing is a way to look things up.

using System.Text;
using System.Text.Json;

namespace PiNet.Runtime;

/// <summary>PastTurn is a question of the user and what the model said to it. Tool calls and their results are left out.</summary>
public sealed record PastTurn(SessionHeader Session, DateTime At, string Question, string Answer);

/// <summary>SessionHistory reads the stored sessions of one project.</summary>
public sealed class SessionHistory(string directory, string project)
{
    private readonly Lock _lock = new();

    // What was read, until the file changes. Images make a session large.
    private readonly Dictionary<string, (DateTime Changed, long Size, IReadOnlyList<PastTurn> Turns)> _read = new(StringComparer.Ordinal);

    /// <summary>The session the user is in, which the model can see, except for what was summarized.</summary>
    public Func<string?> Current { get; set; } = () => null;

    /// <summary>Sessions are the project's sessions, the latest first, without the current one.</summary>
    public IReadOnlyList<SessionHeader> Sessions() => [.. All().Where(h => h.Id != Current())];

    /// <summary>Search returns the turns that have words of query in them, the best match first; only those of the session id if it is given.</summary>
    public IReadOnlyList<PastTurn> Search(string query, int most, string? id = null, CancellationToken cancellationToken = default)
    {
        var turns = new List<PastTurn>();
        // After /fork two sessions begin with the same turns.
        HashSet<(string, string)> seen = [];
        foreach (var session in All().Where(h => id is null || h.Id == id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            turns.AddRange(Turns(session).Where(t => seen.Add((t.Question, t.Answer))));
        }
        return [.. WordSearch.Rank(query, turns, t => (t.Question, t.Answer)).Take(most)];
    }

    /// <summary>Turns are those of a session, with the branches left behind; of the current one, only what was summarized. None if the file cannot be read.</summary>
    public IReadOnlyList<PastTurn> Turns(SessionHeader session)
    {
        lock (_lock)
        {
            try
            {
                var store = new SessionStore(directory);
                var file = new FileInfo(store.FileOf(session.Id));
                var current = session.Id == Current();
                var key = (current ? "now " : "") + session.Id;
                if (_read.TryGetValue(key, out var known) && known.Changed == file.LastWriteTimeUtc && known.Size == file.Length)
                {
                    return known.Turns;
                }
                var (header, tree) = store.LoadTree(session.Id);
                if (current)
                {
                    var path = tree.Path;
                    var marker = Compaction.LastMarker([.. path.Select(e => e.Message)]);
                    tree = new SessionTree(path.Take(Math.Max(marker, 0)), null);
                }
                List<PastTurn> turns = [.. tree.Turns().Select(t => Read(header, t)).Where(t => t.Question.Length + t.Answer.Length > 0)];
                _read[key] = (file.LastWriteTimeUtc, file.Length, turns);
                return turns;
            }
            catch (Exception e) when (e is SessionException or IOException or UnauthorizedAccessException)
            {
                return []; // one damaged file must not hide the others
            }
        }
    }

    private IEnumerable<SessionHeader> All()
    {
        if (!Directory.Exists(directory)) // SessionStore would create it
        {
            return [];
        }
        try
        {
            return new SessionStore(directory).List().Where(h => ProjectOf(h) == project);
        }
        catch (SessionException)
        {
            return [];
        }
    }

    // Before article 81 a session did not say where it was; its system prompt does.
    private static string? ProjectOf(SessionHeader session)
    {
        if (session.Project is not null)
        {
            return session.Project;
        }
        const string start = "\n- Working directory: ";
        if (session.SystemPrompt is not { } prompt || prompt.IndexOf(start, StringComparison.Ordinal) is not (>= 0 and var at))
        {
            return null;
        }
        at += start.Length;
        var end = prompt.IndexOf('\n', at);
        try
        {
            return MemoryStore.ProjectOf(end < 0 ? prompt[at..] : prompt[at..end]);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return null; // of another computer, imported
        }
    }

    private static PastTurn Read(SessionHeader session, SessionTurn turn) => new(session, turn.First.Timestamp,
        string.Join("\n", turn.Entries.Select(e => e.Message).OfType<UserMessage>().Select(m => m.Content.ContentToText().Trim())),
        string.Join("\n", turn.Entries.Select(e => e.Message).OfType<AssistantMessage>().Select(m => m.Content.ContentToText().Trim()).Where(t => t.Length > 0)));
}

/// <summary>SessionSearchTool lets the model look things up in earlier conversations.</summary>
public sealed class SessionSearchTool(SessionHistory history) : MemoryTool("""
    {
      "type": "object",
      "properties": {
        "query":   {"type": "string", "description": "Words that were said, in the language of the user. Without it, you get the latest conversations, by date."},
        "session": {"type": "string", "description": "The id of a conversation. Alone, you get that conversation; with query, only what matches in it."}
      },
      "additionalProperties": false
    }
    """)
{
    private const int MostTurns = 5;
    private const int MostSessions = 20;
    private const int MostQuestion = 600;
    private const int MostAnswer = 2000;

    /// <summary>How many characters a whole conversation may have.</summary>
    internal const int MostConversation = 20_000;

    /// <summary>What it searches.</summary>
    public SessionHistory History => history;

    /// <inheritdoc/>
    public override string Name => "session_search";

    /// <inheritdoc/>
    public override string Description =>
        "Look things up in the earlier conversations about this project, and in the part of this one that was summarized. " +
        "Use it when the user speaks of something from before (\"what did we decide about…\", \"what did we do yesterday\") and your memories do not say it. " +
        "What was said then may be out of date.";

    private protected override string Run(JsonElement args)
    {
        var (query, id) = (Text(args, "query").Trim(), Text(args, "session").Trim());
        if (query.Length > 0)
        {
            return history.Search(query, MostTurns, id.Length > 0 ? id : null) is { Count: > 0 } found
                ? string.Join("\n\n", found.Select(t => $"{Line(t.Session)}\n{Show(t, MostQuestion, MostAnswer, query)}"))
                : "Nothing found. Without query you get a list of the conversations.";
        }
        var sessions = history.Sessions();
        if (id.Length > 0)
        {
            return sessions.FirstOrDefault(s => s.Id == id) is { } session ? Conversation(session)
                : throw new ArgumentException($"there is no earlier conversation \"{id}\" about this project");
        }
        return sessions.Count == 0 ? "There are no earlier conversations about this project."
            : string.Join('\n', sessions.Take(MostSessions).Select(Line)) + (sessions.Count > MostSessions ? $"\n{sessions.Count - MostSessions} older ones are not listed; query finds what was said in them." : "");
    }

    private string Conversation(SessionHeader session)
    {
        var turns = history.Turns(session);
        // Every turn gets the same share, but a few words of each of 500 help nobody.
        const int least = 400;
        var shown = turns.TakeLast(MostConversation / least).ToList();
        var share = MostConversation / Math.Max(1, shown.Count);
        return Line(session) + (shown.Count < turns.Count ? $"\n[{turns.Count - shown.Count} earlier questions are left out; query finds them]" : "")
            + string.Concat(shown.Select(t => "\n\n" + Show(t, share / 4, share * 3 / 4, "")));
    }

    private static string Line(SessionHeader s) => $"{s.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}  session {s.Id}  {MemoryStore.Cut(s.Title ?? "(no title)", 120)}";

    private static string Show(PastTurn turn, int question, int answer, string query)
    {
        string Part(string who, string text, int most) => text.Length == 0 ? "" : $"{who}: {Around(text, query, most)}";
        return string.Join('\n', new[] { Part("user", turn.Question, question), Part("you", turn.Answer, answer) }.Where(p => p.Length > 0));
    }

    /// <summary>Around cuts a text to most characters, so that the first word of query that is in it stays.</summary>
    public static string Around(string text, string query, int most)
    {
        if (text.Length <= most)
        {
            return text;
        }
        var at = WordSearch.Words(query, asQuery: true).Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Clamp(at - most / 4, 0, text.Length - most);
        start += start > 0 && char.IsLowSurrogate(text[start]) ? 1 : 0;
        var end = Math.Min(start + most, text.Length);
        end -= end < text.Length && char.IsLowSurrogate(text[end]) ? 1 : 0;
        return new StringBuilder(start > 0 ? "…" : "").Append(text, start, end - start).Append(end < text.Length ? "…" : "").ToString();
    }
}
