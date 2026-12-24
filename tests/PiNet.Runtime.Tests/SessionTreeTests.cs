// Tests for sessions with branches (US-005..007; Go: session_test.go and
// tree_test.go in internal/session).

namespace PiNet.Runtime.Tests;

public sealed class SessionTreeTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 7, 10, 14, 25, 30, DateTimeKind.Utc);

    private readonly SessionStore _store = new(Path.Combine(Path.GetTempPath(), "pinet-tree-" + Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        if (Directory.Exists(_store.Directory))
        {
            Directory.Delete(_store.Directory, recursive: true);
        }
    }

    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]) { StopReason = StopReasons.EndTurn };

    private static string Text(Message message) => message switch
    {
        UserMessage u => ((TextContent)u.Content[0]).Text,
        AssistantMessage a => ((TextContent)a.Content[0]).Text,
        CompactionMessage c => c.Summary,
        _ => "?",
    };

    private static string Path_(SessionTree tree) => string.Join(' ', tree.Path.Select(e => Text(e.Message)));

    private static string[] Drawn(SessionTree tree) =>
        [.. tree.Turns().Select(t => t.Prefix + string.Join(' ', t.Entries.Select(e => Text(e.Message))))];

    private static string IdOf(SessionTree tree, string text) => tree.Entries.First(e => Text(e.Message) == text).Id;

    // q1 a1 q2 a2, then back to a1 and q3 a3.
    private static SessionTree Branched()
    {
        var tree = new SessionTree();
        List<Message> first = [User("q1"), Reply("a1")];
        tree.Record([.. first, User("q2"), Reply("a2")], Now);
        tree.GoTo(IdOf(tree, "a1"));
        tree.Record([.. first, User("q3"), Reply("a3")], Now.AddMinutes(1));
        return tree;
    }

    [Fact]
    public void ABranchKeepsWhatWasThere()
    {
        var tree = Branched();

        Assert.Equal(6, tree.Entries.Count);
        Assert.Equal("q1 a1 q3 a3", Path_(tree));
        Assert.Equal(["q1 a1", "├─ q2 a2", "└─ q3 a3"], Drawn(tree));
        tree.GoTo(IdOf(tree, "a2"));
        Assert.Equal("q1 a1 q2 a2", Path_(tree));
        Assert.Equal([Now, Now.AddMinutes(1)], tree.Entries.Select(e => e.Timestamp).Distinct());
        Assert.Equal(6, tree.Entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void RecordingAgainChangesNothing()
    {
        var tree = Branched();
        var before = tree.Entries.ToArray();

        tree.Record([.. tree.Path.Select(e => e.Message)], Now.AddDays(1));

        Assert.Equal(before, tree.Entries);
    }

    [Fact]
    public void TheSameWordsTwiceAreTwoEntries()
    {
        var tree = new SessionTree();
        tree.Record([User("go on"), Reply("ok"), User("go on"), Reply("ok")], Now);
        Assert.Equal("go on ok go on ok", Path_(tree));

        // These two are equal as records.
        tree.Record([User("q"), new CompactionMessage("sum"), User("r"), new CompactionMessage("sum")], Now);
        Assert.Equal("q sum r sum", Path_(tree));
    }

    [Fact]
    public void ASummaryGoesInBetween()
    {
        var tree = Branched();
        var messages = tree.Path.Select(e => e.Message).ToList();
        messages.Insert(1, new CompactionMessage("sum"));

        tree.Record(messages, Now);

        Assert.Equal("q1 sum a1 q3 a3", Path_(tree));
        Assert.Equal(["q1 sum a1", "├─ q2 a2", "└─ q3 a3"], Drawn(tree)); // for the other branch as well
        Assert.Equal(7, tree.Entries.Count);
    }

    [Fact]
    public void FromTheBeginningThereCanBeSeveral()
    {
        var tree = Branched();
        tree.GoTo("");
        Assert.Empty(tree.Path);
        tree.Record([User("other")], Now);

        Assert.Equal("other", Path_(tree));
        Assert.Equal(["├─ q1 a1", "│  ├─ q2 a2", "│  └─ q3 a3", "└─ other"], Drawn(tree));
        Assert.Throws<ArgumentException>(() => tree.GoTo("nope"));
        Assert.Equal("other", Path_(tree));
    }

    [Fact]
    public void ALongConversationIsAPlainListAndNeedsNoStack()
    {
        var tree = new SessionTree();
        tree.Record(Enumerable.Range(0, 40000).Select(i => i % 2 == 0 ? (Message)User("q") : Reply("a")), Now);

        var turns = tree.Turns();

        Assert.Equal(20000, turns.Count);
        Assert.All(turns, t => Assert.Equal(("", 2), (t.Prefix, t.Entries.Count)));
        Assert.Same(tree.Entries[^1], turns[^1].Last);
    }

    [Fact]
    public void ABranchInsideATurnEndsIt()
    {
        var question = User("q");
        var tree = new SessionTree();
        tree.Record([question, Reply("one")], Now);
        tree.Record([question, Reply("two"), Reply("more")], Now);

        Assert.Equal(["q", "├─ one", "└─ two more"], Drawn(tree));
    }

    [Fact]
    public void TheFileKeepsAllBranchesAndThePlace()
    {
        var tree = Branched();
        tree.GoTo(IdOf(tree, "a2"));

        _store.Save(new SessionHeader { Id = "s", UpdatedAt = Now, ParentSession = "p" }, tree);
        var (header, loaded) = _store.LoadTree("s");

        Assert.Equal("p", header.ParentSession);
        Assert.Equal(Drawn(tree), Drawn(loaded));
        Assert.Equal(tree.Entries.Select(e => (e.Id, e.ParentId, e.Timestamp)), loaded.Entries.Select(e => (e.Id, e.ParentId, e.Timestamp)));
        Assert.Equal("q1 a1 q2 a2", Path_(loaded));
        // Only the conversation, not pigo's two branches after one another.
        Assert.Equal(["q1", "a1", "q2", "a2"], _store.Load("s").Messages.Select(Text));

        _store.Append("s", Now, [User("q4")]);
        Assert.Equal(["q1 a1", "├─ q2 a2", "│  q4", "└─ q3 a3"], Drawn(_store.LoadTree("s").Tree));

        tree.GoTo("");
        _store.Save(new SessionHeader { Id = "s" }, tree);
        Assert.Empty(_store.LoadTree("s").Tree.Path);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OlderFilesAreReadAndBecomeTrees(int version)
    {
        Directory.CreateDirectory(_store.Directory);
        File.WriteAllText(_store.FileOf("old"), $$"""{"version":{{version}},"id":"old","createdAt":"2026-07-10T00:00:00Z","updatedAt":"2026-07-10T01:00:00Z"}""" + "\n"
            + """{"role":"user","content":[{"type":"text","text":"q1"}]}""" + "\n"
            + """{"role":"assistant","content":[{"type":"text","text":"a1"}]}""" + "\n"
            + """{"role":"user","content":[{"type":"text","text":"q2"}]}""" + "\n");

        var (header, tree) = _store.LoadTree("old");

        Assert.Equal("q1 a1 q2", Path_(tree));
        Assert.Equal(["q1 a1", "q2"], Drawn(tree));
        Assert.All(tree.Entries, e => Assert.Equal(header.UpdatedAt, e.Timestamp));
        _store.Save(header, tree);
        Assert.StartsWith("{\"version\":4,", File.ReadAllText(_store.FileOf("old")));
        Assert.Equal("q1 a1 q2", Path_(_store.LoadTree("old").Tree));
    }

    private SessionTree Read(string leaf, params string[] entries)
    {
        Directory.CreateDirectory(_store.Directory);
        File.WriteAllText(_store.FileOf("x"), "{\"version\":3,\"id\":\"x\"" + leaf + "}\n" + string.Concat(entries.Select(e => e + "\n")));
        return _store.LoadTree("x").Tree;
    }

    private static string Line(string id, string? parent) =>
        $$$"""{"id":"{{{id}}}",{{{(parent is null ? "" : $"\"parentId\":\"{parent}\",")}}}"message":{"role":"user","content":[{"type":"text","text":"{{{id}}}"}]}}""";

    [Fact]
    public void DamagedTreesAreReadAsFarAsPossible()
    {
        Assert.Equal("a b", Path_(Read("", Line("a", null), Line("b", "a")))); // no leaf: the last
        Assert.Equal("a b", Path_(Read(",\"leaf\":\"gone\"", Line("a", null), Line("b", "a"))));
        Assert.Equal("a", Path_(Read(",\"leaf\":\"a\"", Line("a", null), Line("b", "a"))));
        var orphan = Read("", Line("a", null), Line("b", "gone"));
        Assert.Equal("b", Path_(orphan));
        Assert.Equal(["├─ a", "└─ b"], Drawn(orphan));
        Assert.Equal(2, Read("", Line("a", "b"), Line("b", "a")).Path.Count); // a circle
        Assert.Contains("used twice", Assert.Throws<SessionException>(() => Read("", Line("a", null), Line("a", null))).Message);
        Assert.Contains("line 2", Assert.Throws<SessionException>(() => Read("", """{"id":"a"}""")).Message);
        // Ids of another program: the new ones differ.
        var numbered = Read("", Line("2", null));
        numbered.Record([.. numbered.Path.Select(e => e.Message), User("new")], Now);
        Assert.Equal("2 new", Path_(numbered));
        Assert.Equal(["2", "3"], numbered.Entries.Select(e => e.Id));
    }
}
