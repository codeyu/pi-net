// Tests for the search in earlier conversations.

using System.Text.Json;

namespace PiNet.Runtime.Tests;

public sealed class SessionHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-history-").FullName;
    private readonly SessionHistory _history;

    public SessionHistoryTests() => _history = new(Sessions, "p1");

    private string Sessions => Path.Combine(_dir, "sessions");

    public void Dispose() => Directory.Delete(_dir, true);

    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(string text) => new([new TextContent(text)]);

    private void Save(string id, int day, params Message[] messages) => Save(id, day, "p1", messages);

    private void Save(string id, int day, string? project, Message[] messages, string? prompt = null) => new SessionStore(Sessions).Save(
        new SessionHeader { Id = id, UpdatedAt = new DateTime(2026, 5, day, 12, 0, 0, DateTimeKind.Utc), Project = project, SystemPrompt = prompt, Title = "title " + id }, messages);

    private async Task<string> Call(object args) =>
        (await new SessionSearchTool(_history).ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default)).Content.ContentToText();

    private string Found(string query, string? id = null) => string.Join('|', _history.Search(query, 10, id).Select(t => $"{t.Session.Id}:{t.Question}>{t.Answer}"));

    [Fact]
    public void QuestionsAndAnswersAreFoundButNotWhatToolsSaid()
    {
        Save("a", 1, User("我们用哪个数据库？"),
            new AssistantMessage([new ThinkingContent("zebra"), new TextContent("我看一下"), new ToolCallContent("c", "read", JsonSerializer.SerializeToElement(new { path = "lion" }))]),
            new ToolResultMessage("c", "read", [new TextContent("tiger")]), Reply("决定用 PostgreSQL"), User("thanks"), Reply("ok"));
        Save("b", 2, User("else"), Reply("nothing"));

        Assert.Equal("a:我们用哪个数据库？>我看一下\n决定用 PostgreSQL", Found("数据库"));
        Assert.Equal("a:我们用哪个数据库？>我看一下\n决定用 PostgreSQL", Found("postgresql"));
        Assert.Equal("", Found("zebra lion tiger"));
        Assert.Equal("a:thanks>ok", Found("ok"));
        Assert.Equal("", Found("ok", "b"));
        Assert.Equal("b:else>nothing", Found("nothing", "b"));
    }

    [Fact]
    public void WhatHasNoWordsIsNoTurn()
    {
        Save("a", 1, new ReminderMessage("hook", "zebra"), User("q"), Reply("a"));
        Assert.Equal("q", Assert.Single(_history.Turns(_history.Sessions()[0])).Question);
    }

    [Fact]
    public void OnlyThisProjectCounts()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "web")).FullName;
        var history = new SessionHistory(Sessions, MemoryStore.ProjectOf(folder));
        string Prompt(string at) => $"You are.\n\nEnvironment:\n- Working directory: {at}\n- OS: x";
        Save("mine", 1, MemoryStore.ProjectOf(folder), [User("q")]);
        Save("other", 2, "p2", [User("q")], Prompt(folder)); // what the session says itself wins
        Save("old", 3, null, [User("q")], Prompt(folder));
        Save("old-other", 4, null, [User("q")], Prompt(_dir));
        Save("strange", 5, null, [User("q")], Prompt("\0"));
        Save("end", 6, null, [User("q")], "\n- Working directory: " + folder);
        Save("none", 7, null, [User("q")]);

        Assert.Equal(["end", "old", "mine"], history.Sessions().Select(s => s.Id));
    }

    [Fact]
    public void OfTheCurrentConversationOnlyWhatWasSummarizedIsSearched()
    {
        _history.Current = () => "now";
        Save("now", 1, User("first zebra"), Reply("a"), new CompactionMessage("zebra zebra"), User("second zebra"), Reply("b"));
        Save("plain", 2, User("third zebra"), Reply("c"));

        Assert.Equal(["plain"], _history.Sessions().Select(s => s.Id));
        Assert.Equal(["first zebra", "third zebra"], _history.Search("zebra", 10).Select(t => t.Question).Order());

        // Nothing was summarized: all of it is in sight. And another session is the current one now.
        _history.Current = () => "plain";
        Assert.Equal(["first zebra", "second zebra"], _history.Search("zebra", 10).Select(t => t.Question).Order());
    }

    [Fact]
    public void ForksAreNotFoundTwiceAndBranchesAreFound()
    {
        var store = new SessionStore(Sessions);
        var tree = new SessionTree();
        Message[] common = [User("zebra one"), Reply("a")];
        tree.Record([.. common, User("zebra left"), Reply("b")], DateTime.UtcNow);
        tree.Record([.. common, User("zebra right"), Reply("c")], DateTime.UtcNow);
        store.Save(new SessionHeader { Id = "a", Project = "p1", UpdatedAt = new(2026, 5, 1) }, tree);
        Save("fork", 2, User("zebra one"), Reply("a"), User("zebra new"), Reply("d"));

        Assert.Equal(["zebra left", "zebra new", "zebra one", "zebra right"], _history.Search("zebra", 10).Select(t => t.Question).Order());
    }

    [Fact]
    public void AChangedFileIsReadAgainAndADamagedOneSkipped()
    {
        Save("a", 1, User("zebra"));
        File.WriteAllText(Path.Combine(Sessions, "bad.jsonl"), File.ReadLines(Path.Combine(Sessions, "a.jsonl")).First().Replace("\"a\"", "\"bad\"") + "\nno json\n");
        Assert.Equal("a:zebra>", Found("zebra"));
        Save("a", 1, User("zebra"), Reply("and lion"));
        Assert.Equal("a:zebra>and lion", Found("lion"));
        Assert.Same(_history.Turns(_history.Sessions().Single(s => s.Id == "a")), _history.Turns(_history.Sessions().Single(s => s.Id == "a")));
    }

    [Fact]
    public async Task WithoutSessionsNothingIsCreated()
    {
        Assert.Empty(_history.Sessions());
        Assert.Equal("There are no earlier conversations about this project.", await Call(new { }));
        Assert.StartsWith("Nothing found", await Call(new { query = "x" }));
        Assert.False(Directory.Exists(Sessions));
    }

    [Fact]
    public async Task TheToolListsConversationsAndShowsOne()
    {
        for (var i = 1; i <= 22; i++)
        {
            Save($"s{i:00}", i, User("question " + i), Reply("answer " + i));
        }
        var time = new DateTime(2026, 5, 22, 12, 0, 0, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var list = (await Call(new { })).Split('\n');
        Assert.Equal($"{time}  session s22  title s22", list[0]);
        Assert.Equal(21, list.Length);
        Assert.StartsWith("2 older ones are not listed", list[^1]);

        Assert.Equal($"{time}  session s22  title s22\n\nuser: question 22\nyou: answer 22", await Call(new { session = "s22" }));
        Assert.Equal($"{time}  session s22  title s22\nuser: question 22\nyou: answer 22", await Call(new { query = "22" }));
        Assert.StartsWith("Nothing", await Call(new { query = "22", session = "s21" }));
        Assert.Equal(5, (await Call(new { query = "question" })).Split("\n\n").Length);
        await Assert.ThrowsAsync<ArgumentException>(() => Call(new { session = "s99" }));
    }

    [Fact]
    public async Task ALongConversationIsShortened()
    {
        Save("long", 1, [.. Enumerable.Range(1, 60).SelectMany(i => new Message[] { User($"q{i} " + new string('x', 5000)), Reply($"a{i} " + new string('y', 5000)) })]);

        var text = await Call(new { session = "long" });

        Assert.InRange(text.Length, SessionSearchTool.MostConversation - 2000, SessionSearchTool.MostConversation + 2000);
        Assert.Contains("[10 earlier questions are left out", text);
        Assert.DoesNotContain("user: q10 ", text);
        Assert.Contains("user: q11 ", text);
        Assert.Contains("you: a60 ", text);
    }

    [Theory]
    [InlineData("0123456789", "x", 10, "0123456789")]
    [InlineData("0123456789", "", 4, "0123…")]
    [InlineData("0123456789 Zebra 0123456789", "lion zebra", 8, "…9 Zebra …")]
    [InlineData("0123456789 zebra", "zebra", 8, "…89 zebra")]
    [InlineData("0123456789", "nothing", 4, "0123…")]
    public void ALongTextIsCutAroundTheWord(string text, string query, int most, string expected) => Assert.Equal(expected, SessionSearchTool.Around(text, query, most));

    [Fact]
    public void NoEmojiIsCutInHalf()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 20)) + "zebra" + string.Concat(Enumerable.Repeat("😀", 20));
        for (var most = 5; most < 30; most++)
        {
            Assert.DoesNotContain('\uFFFD', string.Concat(SessionSearchTool.Around(text, "zebra", most).EnumerateRunes()));
        }
    }
}
