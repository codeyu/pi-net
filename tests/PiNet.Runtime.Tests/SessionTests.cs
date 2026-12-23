// Tests for local JSONL session persistence and resume (US-024; Go:
// internal/session/session_test.go), against the real file system in a
// temporary directory.

using System.Text;
using System.Text.Json;

using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class SessionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 7, 10, 14, 25, 30, DateTimeKind.Utc);

    private readonly SessionStore _store = new(Path.Combine(Path.GetTempPath(), "pinet-session-" + Guid.NewGuid().ToString("N"), "sessions"));

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_store.Directory)!, recursive: true);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]) { StopReason = StopReasons.EndTurn };

    private static SessionHeader Header(string id) => new() { Id = id, CreatedAt = Now, UpdatedAt = Now };

    private string FileOf(string id) => Path.Combine(_store.Directory, id + ".jsonl");

    // ---- ported from pigo ----

    [Fact]
    public void ACompactionIsStoredWithTheWholeConversation()
    {
        var marker = new CompactionMessage("摘要") { KeptCount = 1, TokensBefore = 9, ReadFiles = ["a"], ModifiedFiles = ["b"] };

        _store.Save(new SessionHeader { Id = "compacted" }, [new UserMessage([new TextContent("old")]), marker, new UserMessage([new TextContent("new")])]);

        var messages = _store.Load("compacted").Messages;
        Assert.Equal(3, messages.Count);
        Assert.Equivalent(marker, messages[1], strict: true);
    }

    [Fact]
    public void SaveLoadRoundTrip()
    {
        var header = Header(SessionStore.NewId(Now)) with { Model = "anthropic/claude-opus-4", Provider = "anthropic", SystemPrompt = "You are pinet." };

        _store.Save(header, SampleMessages());
        var (gotHeader, got) = _store.Load(header.Id);

        Assert.Equal(header with { Version = SessionStore.SchemaVersion, Leaf = "4" }, gotHeader);
        Assert.Equal([Roles.User, Roles.Assistant, Roles.ToolResult, Roles.Assistant], got.Select(m => m.Role));
        var call = Assert.Single(Assert.IsType<AssistantMessage>(got[1]).ToolCalls());
        Assert.Equal(("call-1", "read", "main.go"), (call.Id, call.Name, call.Arguments.GetProperty("path").GetString()));
    }

    [Fact]
    public void SaveOverwrites()
    {
        _store.Save(Header("fixed"), SampleMessages());
        _store.Save(Header("fixed"), [User("hi")]);

        Assert.Single(_store.Load("fixed").Messages);
        Assert.Equal([FileOf("fixed")], Directory.GetFiles(_store.Directory)); // no .tmp left behind
    }

    [Fact]
    public void ListSortedByUpdatedDesc()
    {
        // Saved out of order, so neither file order nor save order gives the answer.
        foreach (var (id, hour) in new[] { ("mid", 1), ("new", 2), ("old", 0) })
        {
            _store.Save(Header(id) with { UpdatedAt = Now.AddHours(hour) }, SampleMessages());
        }

        Assert.Equal(["new", "mid", "old"], _store.List().Select(h => h.Id));
    }

    [Fact]
    public void ResumeReconstructsContext()
    {
        _store.Save(Header("resumable") with { SystemPrompt = "sys" }, SampleMessages().Take(3));

        var (context, header) = _store.Resume("resumable");

        Assert.Equal("sys", context.SystemPrompt);
        Assert.Equal(3, context.Messages.Count);
        Assert.Equal("resumable", header.Id);
    }

    [Fact]
    public void ResumeRejectsTrailingAssistant()
    {
        _store.Save(Header("done"), [User("q"), Reply("a")]);

        var e = Assert.Throws<SessionException>(() => _store.Resume("done"));

        Assert.Contains("nothing to continue", e.Message);
    }

    [Fact]
    public void LoadRejectsNewerSchema()
    {
        File.WriteAllText(FileOf("future"), """{"version":9999,"id":"future","createdAt":"2026-07-10T00:00:00Z","updatedAt":"2026-07-10T00:00:00Z"}""" + "\n");

        var e = Assert.Throws<SessionException>(() => _store.Load("future"));

        Assert.Contains("newer than the supported 3", e.Message);
    }

    [Fact]
    public void AppendGrowsSession()
    {
        _store.Save(Header("grow"), [User("first")]);

        _store.Append("grow", Now.AddHours(1), [Reply("reply")]);

        var (header, messages) = _store.Load("grow");
        Assert.Equal(2, messages.Count);
        Assert.Equal((Now, Now.AddHours(1)), (header.CreatedAt, header.UpdatedAt));
    }

    // ---- pi-net additions ----

    [Fact]
    public void FileIsOneHeaderLineThenOneLinePerEntry()
    {
        _store.Save(Header("shape"), [User("第一行\n第二行"), Reply("好")]);

        var bytes = File.ReadAllBytes(FileOf("shape"));
        Assert.Equal((byte)'{', bytes[0]); // no BOM
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain('\r', text);
        var lines = text.Split('\n');
        Assert.Equal(4, lines.Length); // header, two messages, end of file
        Assert.StartsWith("""{"version":3,"id":"shape","createdAt":"2026-07-10T14:25:30Z",""", lines[0]);
        Assert.StartsWith("""{"id":"1","timestamp":"2026-07-10T14:25:30Z","message":{"role":"user",""", lines[1]);
        Assert.StartsWith("""{"id":"2","parentId":"1",""", lines[2]);
        Assert.Contains("第一行\\n第二行", lines[1]); // readable, and the newline is escaped
        Assert.Equal("", lines[3]);
    }

    [Fact]
    public void EveryMessageFieldSurvives()
    {
        // Losing thoughtSignature would make Gemini reject the resumed
        // conversation (24.1).
        var messages = new List<Message>
        {
            new AssistantMessage(
            [
                new ThinkingContent("hmm") { ThinkingSignature = "sig-t" },
                new ToolCallContent("c", "read", Args("{}")) { ThoughtSignature = "sig-g" },
            ])
            {
                Provider = "p", Model = "m", Usage = new Usage(1, 2), StopReason = StopReasons.Error, ErrorMessage = "boom",
            },
            new ToolResultMessage("c", "read", [new ImageContent("AAAA", "image/png")]) { IsError = true, Details = new { Lines = 3 } },
        };
        _store.Save(Header("full"), messages);
        var first = File.ReadAllText(FileOf("full"));

        var loaded = _store.Load("full").Messages;
        _store.Save(Header("full"), loaded);

        Assert.Equal(first, File.ReadAllText(FileOf("full")));
        var call = Assert.Single(Assert.IsType<AssistantMessage>(loaded[0]).ToolCalls());
        Assert.Equal("sig-g", call.ThoughtSignature);
        Assert.Contains("\"Lines\":3", first);
    }

    [Fact]
    public void NewIdsSortByCreationTime()
    {
        Assert.Equal("20260710-142530-000000", SessionStore.NewId(Now));
        var ids = new[] { Now, Now.AddMicroseconds(1), Now.AddSeconds(1), Now.AddDays(30) }.Select(SessionStore.NewId).ToArray();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        Assert.Equal(4, ids.Distinct().Count());
    }

    [Fact]
    public void ListSkipsCorruptSessions()
    {
        _store.Save(Header("good"), SampleMessages());
        File.WriteAllText(FileOf("empty"), "");
        File.WriteAllText(FileOf("garbage"), "not json\n");
        File.WriteAllText(FileOf("no-version"), "{\"id\":\"x\"}\n");
        File.WriteAllText(Path.Combine(_store.Directory, "notes.txt"), "{}");

        Assert.Equal(["good"], _store.List().Select(h => h.Id));
    }

    [Theory]
    [InlineData("", "no header")]
    [InlineData("null\n", "no version")]
    [InlineData("{\"id\":\"x\"}\n", "no version")]
    [InlineData("oops\n", "load bad")]
    [InlineData("{\"version\":1}\n\n{\"role\":\"user\",\"content\":[]}\noops\n", "line 4")]
    [InlineData("{\"version\":1}\n{\"content\":[]}\n", "line 2")]
    [InlineData("{\"version\":1}\nnull\n", "line 2")]
    public void LoadReportsWhatIsWrong(string content, string expected)
    {
        File.WriteAllText(FileOf("bad"), content);

        Assert.Contains(expected, Assert.Throws<SessionException>(() => _store.Load("bad")).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("C:outside")]
    public void IdsCannotLeaveTheStore(string id)
    {
        Assert.Contains("invalid session id", Assert.Throws<SessionException>(() => _store.Load(id)).Message);
        Assert.Contains("invalid session id", Assert.Throws<SessionException>(() => _store.Save(Header(id), [])).Message);
    }

    [Fact]
    public void AFailedSaveKeepsTheOldFile()
    {
        _store.Save(Header("keep"), [User("precious")]);
        static IEnumerable<Message> Failing()
        {
            yield return User("half");
            throw new IOException("disk full");
        }

        var e = Assert.Throws<SessionException>(() => _store.Save(Header("keep"), Failing()));

        Assert.Contains("disk full", e.Message);
        Assert.Equal("precious", ((TextContent)((UserMessage)Assert.Single(_store.Load("keep").Messages)).Content[0]).Text);
        Assert.Single(Directory.GetFiles(_store.Directory));
    }

    [Fact]
    public void ResumeAndLoadOfNothing()
    {
        _store.Save(Header("blank"), []);

        Assert.Contains("no messages", Assert.Throws<SessionException>(() => _store.Resume("blank")).Message);
        Assert.StartsWith("session: load missing", Assert.Throws<SessionException>(() => _store.Load("missing")).Message);
    }
}
