// This file implements local JSONL session persistence and resume (US-024; Go:
// internal/session). A session is one JSONL file: the first line is a
// SessionHeader (schema version + metadata) and every following line is one
// SessionEntry: a message (user / assistant / toolResult / compaction) in the same
// "role"-discriminated encoding used everywhere else, and its place in the tree.
//
// The format is pi-net's own: it is versioned through SessionHeader.Version and
// not meant to be read by pi.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiNet.Runtime;

/// <summary>
/// SessionHeader is the first line of a session file: the schema version plus
/// what is needed to list and resume a session without reading its messages.
/// </summary>
public sealed record SessionHeader
{
    /// <summary>The schema version; Save always writes the current one.</summary>
    [JsonPropertyName("version")]
    public int Version { get; init; }

    /// <summary>The session id, also the file stem.</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    /// <summary>When the session was created (UTC).</summary>
    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; init; }

    /// <summary>When the session was last saved (UTC).</summary>
    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; init; }

    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    /// <summary>The system prompt the session ran under, so a resumed context is faithful.</summary>
    [JsonPropertyName("systemPrompt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPrompt { get; init; }

    /// <summary>The entry the conversation is at; "" before the first (<see cref="SessionTree.Leaf"/>).</summary>
    [JsonPropertyName("leaf"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Leaf { get; init; }

    /// <summary>The first question, on one line, for a list of sessions.</summary>
    [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>The session this one was forked or imported from.</summary>
    [JsonPropertyName("parentSession"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentSession { get; init; }

    /// <summary>The project it is about, see <see cref="MemoryStore.ProjectOf"/>.</summary>
    [JsonPropertyName("project"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Project { get; init; }
}

/// <summary>SessionException is any failure to read, write or resume a session.</summary>
public sealed class SessionException(string message, Exception? inner = null) : Exception("session: " + message, inner);

/// <summary>SessionStore keeps sessions as JSONL files in one directory.</summary>
public sealed class SessionStore
{
    /// <summary>
    /// SchemaVersion is the version this build writes. A file with a higher one
    /// is rejected, so an older build never silently misreads a newer file.
    /// </summary>
    public const int SchemaVersion = 4; // 2: CompactionMessage; 3: a tree of SessionEntry; 4: ReminderMessage

    private const string Extension = ".jsonl";

    // Conversations are often not English; the default encoder would write every
    // CJK character as \uXXXX, which is larger and unreadable.
    private static readonly JsonSerializerOptions Json = new(AgentJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Opens the store at directory, creating it if needed.</summary>
    public SessionStore(string directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            throw new SessionException("store directory must not be empty");
        }
        Directory = directory;
        Guard("create store directory", () => System.IO.Directory.CreateDirectory(directory));
    }

    /// <summary>The store's root directory.</summary>
    public string Directory { get; }

    /// <summary>
    /// NewId returns a time-ordered id such as "20260710-142530-123456": ids sort
    /// by creation time, and the microseconds separate sessions created within
    /// the same second.
    /// </summary>
    public static string NewId(DateTime now) =>
        now.ToUniversalTime().ToString("yyyyMMdd-HHmmss-ffffff", CultureInfo.InvariantCulture);

    /// <summary>Save writes a conversation without branches, replacing any existing file with the same id.</summary>
    public void Save(SessionHeader header, IEnumerable<Message> messages)
    {
        PathFor(header.Id);
        var tree = new SessionTree();
        Guard("save " + header.Id, () => tree.Record(messages, header.UpdatedAt));
        Save(header, tree);
    }

    /// <summary>
    /// Save writes the whole session, replacing any existing file with the same
    /// id. It writes a temporary file and renames it over the target, so neither
    /// a reader nor a crash ever sees a half-written session.
    /// </summary>
    public void Save(SessionHeader header, SessionTree tree)
    {
        var path = PathFor(header.Id);
        var tmp = path + ".tmp";
        Guard("save " + header.Id, () =>
        {
            try
            {
                using (var writer = new StreamWriter(tmp, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    Write(writer, header, tree);
                }
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
        });
    }

    /// <summary>ToText is a session as its file holds it; ReadFile reads it back.</summary>
    public static string ToText(SessionHeader header, SessionTree tree)
    {
        using var writer = new StringWriter();
        Write(writer, header, tree);
        return writer.ToString();
    }

    private static void Write(TextWriter writer, SessionHeader header, SessionTree tree)
    {
        writer.NewLine = "\n";
        writer.WriteLine(JsonSerializer.Serialize(header with { Version = SchemaVersion, Leaf = tree.Leaf }, Json));
        foreach (var entry in tree.Entries)
        {
            writer.WriteLine(JsonSerializer.Serialize(entry, Json));
        }
    }

    /// <summary>Load reads a session's header and its conversation, without the branches left behind.</summary>
    public (SessionHeader Header, List<Message> Messages) Load(string id)
    {
        var (header, tree) = LoadTree(id);
        return (header, [.. tree.Path.Select(e => e.Message)]);
    }

    /// <summary>LoadTree reads a whole session.</summary>
    public (SessionHeader Header, SessionTree Tree) LoadTree(string id) => Read(id, PathFor(id));

    /// <summary>ReadFile reads a session from anywhere.</summary>
    public static (SessionHeader Header, SessionTree Tree) ReadFile(string path) => Read(Path.GetFileName(path), path);

    private static (SessionHeader Header, SessionTree Tree) Read(string id, string path)
    {
        return Guard("load " + id, () =>
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            var header = ReadHeader(reader);
            if (header.Version > SchemaVersion)
            {
                throw new SessionException($"{id}: file schema version {header.Version} is newer than the supported {SchemaVersion}");
            }
            var entries = new List<SessionEntry>();
            for (var line = 2; reader.ReadLine() is { } text; line++)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }
                try
                {
                    entries.Add(header.Version >= 3
                        ? JsonSerializer.Deserialize<SessionEntry>(text, Json) is { Message: not null } entry ? entry : throw new JsonException("no message")
                        // Before, a line was a message, and each followed the one above.
                        : new SessionEntry($"{entries.Count + 1}", entries.Count > 0 ? entries[^1].Id : null, header.UpdatedAt,
                            JsonSerializer.Deserialize<Message>(text, Json) ?? throw new JsonException("message is null")));
                }
                catch (Exception e) when (e is JsonException or NotSupportedException)
                {
                    // NotSupportedException: an object with no "role" at all.
                    throw new SessionException($"{id}: parse message on line {line}: {e.Message}", e);
                }
            }
            try
            {
                return (header, new SessionTree(entries, header.Leaf));
            }
            catch (FormatException e)
            {
                throw new SessionException($"{id}: {e.Message}", e);
            }
        });
    }

    /// <summary>
    /// List returns every session's header, most recently updated first. A file
    /// that cannot be read is skipped: one corrupt session must not hide the rest.
    /// </summary>
    public IReadOnlyList<SessionHeader> List()
    {
        var headers = new List<SessionHeader>();
        foreach (var path in Guard("list", () => System.IO.Directory.GetFiles(Directory, "*" + Extension)))
        {
            try
            {
                using var reader = new StreamReader(path, Encoding.UTF8);
                headers.Add(ReadHeader(reader));
            }
            catch (Exception e) when (e is SessionException or JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }
        return [.. headers.OrderByDescending(h => h.UpdatedAt)];
    }

    /// <summary>
    /// Resume rebuilds an AgentContext ready for AgentRunner.ContinueRun. It
    /// fails when there is nothing to continue from: no messages, or a last
    /// message from the assistant (ContinueRun's own precondition). The TUI uses
    /// Load instead, because there the user always types a new prompt first.
    /// </summary>
    public (AgentContext Context, SessionHeader Header) Resume(string id)
    {
        var (header, messages) = Load(id);
        return messages switch
        {
            [] => throw new SessionException($"{id}: no messages to resume"),
            [.., AssistantMessage] => throw new SessionException($"{id}: last message is an assistant message, nothing to continue"),
            _ => (new AgentContext { SystemPrompt = header.SystemPrompt ?? "", Messages = messages }, header),
        };
    }

    /// <summary>
    /// Append adds messages to an existing session and sets its UpdatedAt. The
    /// header is the first line, so this loads and rewrites the whole file.
    /// </summary>
    public void Append(string id, DateTime updatedAt, IEnumerable<Message> messages)
    {
        var (header, tree) = LoadTree(id);
        tree.Record([.. tree.Path.Select(e => e.Message), .. messages], updatedAt);
        Save(header with { UpdatedAt = updatedAt }, tree);
    }

    private static SessionHeader ReadHeader(StreamReader reader)
    {
        var line = reader.ReadLine() ?? throw new SessionException("empty file (no header)");
        var header = JsonSerializer.Deserialize<SessionHeader>(line, Json);
        return header is { Version: > 0 } ? header : throw new SessionException("header has no version");
    }

    /// <summary>FileOf is where the session id is, or will be.</summary>
    public string FileOf(string id) => PathFor(id);

    // PathFor maps an id to its file. An id can come straight from the command
    // line (--resume), so one that would leave the directory is refused.
    private string PathFor(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['/', '\\', ':']) >= 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new SessionException($"invalid session id \"{id}\"");
        }
        return Path.Combine(Directory, id + Extension);
    }

    // Guard turns the file system's and serializer's exceptions into
    // SessionException, so callers have one type to catch.
    private static T Guard<T>(string action, Func<T> body)
    {
        try
        {
            return body();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new SessionException($"{action}: {e.Message}", e);
        }
    }

    private static void Guard(string action, Action body) => Guard<object?>(action, () =>
    {
        body();
        return null;
    });
}
