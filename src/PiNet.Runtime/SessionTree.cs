// This file makes a session a tree (US-005..007, #121..#123; Go: Entry, PathToLeaf
// and RenderTreeLines in internal/session/session.go). Going back to an earlier
// place and asking something else starts a branch; what was there stays.
//
// pigo keeps the current place only in memory, and reads a file back as one long
// conversation, all branches after one another. Here the file says where the
// conversation is (SessionHeader.Leaf), and only the way there is read.

using System.Globalization;
using System.Text.Json.Serialization;

namespace PiNet.Runtime;

/// <summary>SessionEntry is one message and its place in the tree: what it follows.</summary>
/// <param name="Id">Unique within the session.</param>
/// <param name="ParentId">The entry before it; null for the first of a conversation.</param>
public sealed record SessionEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("parentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentId,
    [property: JsonPropertyName("timestamp")] DateTime Timestamp,
    [property: JsonPropertyName("message")] Message Message);

/// <summary>
/// SessionTurn is a question and all that came of it, up to the next question or to
/// where the conversation branches. Prefix draws its place in the tree.
/// </summary>
public sealed record SessionTurn(string Prefix, IReadOnlyList<SessionEntry> Entries)
{
    public SessionEntry First => Entries[0];

    public SessionEntry Last => Entries[^1];
}

/// <summary>SessionTree is all messages of a session, and which of them the conversation is at.</summary>
public sealed class SessionTree
{
    // Entries never change place. The two maps say where one is, by its id and by
    // its very message: two messages can say the same.
    private readonly List<SessionEntry> _entries = [];
    private readonly Dictionary<string, int> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<Message, int> _byMessage = new(ReferenceEqualityComparer.Instance);

    public SessionTree()
    {
    }

    /// <summary>A tree read from a file. A leaf that is not there means the last entry.</summary>
    /// <exception cref="FormatException">Two entries have the same id.</exception>
    public SessionTree(IEnumerable<SessionEntry> entries, string? leaf)
    {
        foreach (var entry in entries)
        {
            Add(entry);
        }
        Leaf = leaf is not null && (leaf.Length == 0 || _byId.ContainsKey(leaf)) ? leaf
            : _entries.Count > 0 ? _entries[^1].Id : "";
    }

    /// <summary>All entries, in the order they were added.</summary>
    public IReadOnlyList<SessionEntry> Entries => _entries;

    /// <summary>The id of the last entry of the conversation; "" before the first.</summary>
    public string Leaf { get; private set; } = "";

    /// <summary>The conversation: from its first message to Leaf.</summary>
    public IReadOnlyList<SessionEntry> Path => PathTo(Leaf);

    /// <summary>PathTo is the conversation that ends with the entry id. "" gives none.</summary>
    public IReadOnlyList<SessionEntry> PathTo(string? id)
    {
        var path = new List<SessionEntry>();
        // The count ends a circle, which only a damaged file has.
        while (id is not null && _byId.TryGetValue(id, out var at) && path.Count < _entries.Count)
        {
            path.Add(_entries[at]);
            id = _entries[at].ParentId;
        }
        path.Reverse();
        return path;
    }

    /// <summary>GoTo makes the entry id the end of the conversation; "" goes to before the first.</summary>
    public void GoTo(string id) =>
        Leaf = id.Length == 0 || _byId.ContainsKey(id) ? id : throw new ArgumentException($"no entry \"{id}\"", nameof(id));

    /// <summary>
    /// Record makes messages the conversation. Those that are new become entries. One
    /// that was put in between others (a summary, by a compaction) goes there in the
    /// tree too: what follows it now has it as its parent.
    /// </summary>
    public void Record(IEnumerable<Message> messages, DateTime now)
    {
        string? parent = null;
        foreach (var message in messages)
        {
            if (!_byMessage.TryGetValue(message, out var at))
            {
                at = _entries.Count;
                Add(new SessionEntry(NewId(), parent, now, message));
            }
            else if (_entries[at].ParentId != parent)
            {
                _entries[at] = _entries[at] with { ParentId = parent };
            }
            parent = _entries[at].Id;
        }
        Leaf = parent ?? "";
    }

    /// <summary>
    /// Turns lists the tree from top to bottom. A conversation that never branched is a
    /// plain list: only a branch is set in. (pigo sets in every message below the one
    /// before, so a hundred of them go off the screen.)
    /// </summary>
    public IReadOnlyList<SessionTurn> Turns()
    {
        var children = _entries.ToLookup(e => e.ParentId is { } id && _byId.ContainsKey(id) ? id : "");
        var turns = new List<SessionTurn>();
        // Not recursive: a file can be as deep as it likes.
        var open = new Stack<(SessionEntry Start, string Prefix, string Below)>();
        void Open(string parent, string below)
        {
            var next = children[parent].ToList();
            for (var i = next.Count - 1; i >= 0; i--)
            {
                open.Push(next.Count == 1 ? (next[i], below, below)
                    : i == next.Count - 1 ? (next[i], below + "└─ ", below + "   ")
                    : (next[i], below + "├─ ", below + "│  "));
            }
        }

        Open("", "");
        while (open.TryPop(out var branch))
        {
            var turn = new List<SessionEntry> { branch.Start };
            while (children[turn[^1].Id].Take(2).ToList() is [{ Message: not UserMessage } only])
            {
                turn.Add(only);
            }
            turns.Add(new(branch.Prefix, turn));
            Open(turn[^1].Id, branch.Below);
        }
        return turns;
    }

    private void Add(SessionEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Id) || !_byId.TryAdd(entry.Id, _entries.Count))
        {
            throw new FormatException($"entry id \"{entry.Id}\" is missing or used twice");
        }
        _byMessage[entry.Message] = _entries.Count;
        _entries.Add(entry);
    }

    // A number, for whoever reads the file. pigo's are random.
    private string NewId()
    {
        var number = _entries.Count + 1;
        while (_byId.ContainsKey(number.ToString(CultureInfo.InvariantCulture)))
        {
            number++;
        }
        return number.ToString(CultureInfo.InvariantCulture);
    }
}
