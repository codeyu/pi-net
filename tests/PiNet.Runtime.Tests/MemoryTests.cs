// Tests for the memories and the search over them (Go: internal/memory/*_test.go).

using System.Text.Json;

namespace PiNet.Runtime.Tests;

public sealed class MemoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pinet-memory-").FullName;
    private readonly MemoryStore _store;

    public MemoryTests() => _store = new(Path.Combine(_dir, "memory"), "p1");

    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly UserMessage Question = new([new TextContent("q")]);

    private string Write(string folder, string name, string content, int day = 1)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 3, day, 12, 0, 0, DateTimeKind.Utc));
        return path;
    }

    private async Task<string> Call(string tool, object args, Func<string, string>? scrub = null) =>
        (await MemoryTool.For(_store, scrub).Single(t => t.Name == tool).ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default)).Content.ContentToText();

    // --- words ---------------------------------------------------------------

    [Theory]
    [InlineData("Run: dotnet-test, API_KEY2!", "run dotnet test api key2")]
    [InlineData("配置文件", "配 置 配置 文 置文 件 文件")]
    [InlineData("用dotnet运行。", "用 dotnet 运 行 运行")]
    [InlineData("ＡＢ１ が", "ab1 が")]
    [InlineData("设定⚠️ x", "设 定 设定 x")]
    [InlineData("한국어 ไทย", "한 국 한국 어 국어 ไ ท ไท ย ทย")]
    [InlineData("naïve cafe\u0301", "naïve café")]
    [InlineData("𠮷野", "𠮷 野 𠮷野")]
    [InlineData(" .,- ", "")]
    public void TextIsSplitIntoWords(string text, string expected) => Assert.Equal(expected, string.Join(' ', WordSearch.Words(text)));

    [Fact]
    public void HalfAnEmojiIsNoError() => Assert.Equal(["a", "b"], WordSearch.Words("a\uD83Db")); // xUnit changes it in InlineData

    [Theory]
    [InlineData("配置文件", "配置 置文 文件")]
    [InlineData("库", "库")]
    [InlineData("a库 b", "a 库 b")]
    public void AQueryHasSingleCharactersOnlyWhereTheyStandAlone(string text, string expected) =>
        Assert.Equal(expected, string.Join(' ', WordSearch.Words(text, asQuery: true)));

    private static string Rank(string query, params string[] documents) =>
        string.Join('|', WordSearch.Rank(query, documents, d => d.Split('/') is [var heading, var text] ? (heading, text) : ("", d)));

    [Fact]
    public void ChineseIsFoundInsideASentence() // SQLite's usual tokenizer finds neither
    {
        const string text = "这个项目的配置文件在 config 目录，测试用 dotnet test 运行。";
        Assert.Equal(text, Rank("配置", "别的东西", text));
        Assert.Equal(text, Rank("怎么运行测试？", "别的东西", text));
        Assert.Equal(text, Rank("录", "别的东西", text));
        Assert.Equal("", Rank("数据库", "别的东西", text));
    }

    [Fact]
    public void TheBestMatchComesFirst()
    {
        Assert.Equal("docker port|the port", Rank("docker port", "the port", "docker port", "nothing"));
        // A rare word says more than one that all have.
        Assert.Equal("zebra cat|the lion|the dog", Rank("the zebra", "the lion", "zebra cat", "the dog"));
        // More often is better, a long text is worse, a heading is better.
        Assert.Equal("a a b|a c b", Rank("a", "a c b", "a a b"));
        Assert.Equal("a b|a b c d e f", Rank("a", "a b c d e f", "a b"));
        Assert.Equal("a b/c d|c d/a b", Rank("a", "c d/a b", "a b/c d"));
        Assert.Equal("", Rank("a"));
        Assert.Equal("", Rank("?!", "a"));
    }

    [Fact]
    public void WhatHasOnlyACommonWordIsLeftOut()
    {
        string[] many = [.. Enumerable.Range(0, 20).Select(i => $"the thing number{i}")];
        Assert.Equal("the zebra", Rank("the zebra", [.. many, "the zebra"]));
    }

    // --- files -----------------------------------------------------------------

    [Fact]
    public void AMemoryIsAFileThatCanBeReadAgain()
    {
        const string description = "He said: \"use C:\\tools\" # not 'D:' 说中文 <b>";
        Assert.Null(_store.Save(" Tools ", description + "\n  always ", "line 1\r\n---\nline 3 ", forAll: false));
        Assert.Null(_store.Save("语言", "回答用中文", "", forAll: true));

        var all = _store.Load();
        Assert.Empty(all.Errors);
        Assert.Equal([("tools", description + " always", "line 1\n---\nline 3", false), ("语言", "回答用中文", "", true)],
            all.Items.Select(m => (m.Name, m.Description, m.Text, m.ForAll)));
        Assert.Equal(Path.Combine(_dir, "memory", "projects", "p1", "tools.md"), all.Items[0].Path);
        Assert.Equal(Path.Combine(_dir, "memory", "global", "语言.md"), all.Items[1].Path);
        Assert.InRange(all.Items[0].SavedAt, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(2, Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length); // no temporary ones
        // Another project sees only what is for all.
        Assert.Equal(["语言"], new MemoryStore(Path.Combine(_dir, "memory"), "p2").Load().Items.Select(m => m.Name));
    }

    [Fact]
    public void FilesWrittenByHandCount()
    {
        Write(_store.ProjectFolder, "A b.MD", "# Ports\n\n8080 is the web\n");
        Write(_store.ProjectFolder, "c.md", "\uFEFF---\nname: other\ntype: x\n---\njust one line");
        Write(_store.ProjectFolder, "d.md", new string('x', 400));
        Write(_store.ProjectFolder, "empty.md", " \n");
        Write(_store.ProjectFolder, "bad.md", "---\ndescription: [\n---\n");
        Write(_store.ProjectFolder, "e.txt", "no");

        var (items, errors) = _store.Load();

        Assert.Equal([("A b", "Ports", "# Ports\n\n8080 is the web"), ("c", "just one line", ""), ("d", new string('x', 400), new string('x', 400))],
            items.Select(m => (m.Name, m.Description, m.Text)));
        Assert.Equal(2, errors.Count);
        Assert.Contains("bad.md", errors[0]);
        Assert.Contains("empty.md: it is empty", errors[1]);
        // Saving goes to the file that is there, also where C.md and c.md are two.
        Write(_store.ProjectFolder, "Hand.MD", "old");
        Assert.Equal("old", _store.Save("hand", "new", "", false)!.Description);
        Assert.Equal("new", _store.Delete("hand")!.Description);
        Assert.Null(_store.Find("hand"));
        Assert.Equal("Ports", _store.Delete("a B")!.Description);
        Assert.False(File.Exists(Path.Combine(_store.ProjectFolder, "A b.MD")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a.b")]
    [InlineData("-a")]
    [InlineData("a b")]
    [InlineData("NUL")]
    [InlineData("com1")]
    [InlineData("a\n")]
    public void SomeNamesAreRefused(string name)
    {
        if (name == "a\n")
        {
            name = "a\nb";
        }
        Assert.Contains("cannot be a name", Assert.Throws<MemoryException>(() => _store.Save(name, "d", "", false)).Message);
        Assert.False(Directory.Exists(Path.Combine(_dir, "memory")));
    }

    [Fact]
    public void SizesHaveLimits()
    {
        _store.Save(new string('n', 60), new string('d', MemoryStore.MaxDescription), new string('t', MemoryStore.MaxText), false);
        Assert.Throws<MemoryException>(() => _store.Save(new string('n', 61), "d", "", false));
        Assert.Contains("details belong in text", Assert.Throws<MemoryException>(() => _store.Save("a", new string('d', MemoryStore.MaxDescription + 1), "", false)).Message);
        Assert.Throws<MemoryException>(() => _store.Save("a", " \n", "", false));
        Assert.Throws<MemoryException>(() => _store.Save("a", "d", new string('t', MemoryStore.MaxText + 1), false));
        Assert.Single(_store.Load().Items);
    }

    [Fact]
    public void ANameIsReplacedInItsScopeOnly()
    {
        _store.Save("port", "80", "", true);
        Assert.Contains("for all projects already: 80", Assert.Throws<MemoryException>(() => _store.Save("PORT", "81", "", false)).Message);
        Assert.Equal("80", _store.Save("Port", "82", "", true)!.Description);
        Assert.Equal("82", Assert.Single(_store.Load().Items).Description);

        // By hand there can be two. The project's is nearer.
        Write(_store.ProjectFolder, "port.md", "90");
        Assert.Equal("90", _store.Find("port")!.Description);
        Assert.Equal("90", _store.Delete("port")!.Description);
        Assert.Equal("82", _store.Delete(" port ")!.Description);
        Assert.Null(_store.Delete("port"));
    }

    [Fact]
    public void DeletingNeverLeavesTheFolders()
    {
        var other = Write(_dir, "secret.md", "x");
        _store.Save("a", "d", "", false);
        Assert.Null(_store.Delete("../../../secret"));
        Assert.Null(_store.Delete(other));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void AFileThatCannotBeWrittenIsAnErrorAndKeepsTheOldOne()
    {
        File.WriteAllText(Path.Combine(_dir, "memory"), "a file where the folder should be");
        Assert.StartsWith("not saved", Assert.Throws<MemoryException>(() => _store.Save("a", "d", "", false)).Message);
        Assert.Empty(_store.Load().Items);
    }

    [Fact]
    public void ManyCanBeSavedAtOnce()
    {
        Parallel.For(0, 40, i => _store.Save("m" + i % 4, "d" + i, "", false));
        Assert.Equal(4, _store.Load().Items.Count);
        Assert.Equal(4, Directory.GetFiles(_store.ProjectFolder).Length);
    }

    // --- projects --------------------------------------------------------------

    [Fact]
    public void AProjectIsTheRepositoryAroundTheFolder()
    {
        string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_dir, .. parts])).FullName;
        var plain = MemoryStore.ProjectOf(Folder("plain", "sub"));
        Assert.Matches("^sub-[0-9a-f]{10}$", plain);
        Assert.NotEqual(plain, MemoryStore.ProjectOf(Folder("plain")));
        Assert.Equal(plain, MemoryStore.ProjectOf(Folder("plain", "sub") + Path.DirectorySeparatorChar));

        Folder("my repo", ".git", "worktrees", "wt");
        Folder("my repo", ".git", "modules", "lib");
        var repo = MemoryStore.ProjectOf(Folder("my repo"));
        Assert.Matches("^my-repo-[0-9a-f]{10}$", repo);
        Assert.Equal(repo, MemoryStore.ProjectOf(Folder("my repo", "src", "deep")));

        File.WriteAllText(Path.Combine(Folder("wt"), ".git"), $"gitdir: {_dir.Replace('\\', '/')}/my repo/.git/worktrees/wt\n");
        Assert.Equal(repo, MemoryStore.ProjectOf(Folder("wt", "src")));
        File.WriteAllText(Path.Combine(Folder("my repo", "lib"), ".git"), "gitdir: ../.git/modules/lib\n");
        Assert.StartsWith("lib-", MemoryStore.ProjectOf(Folder("my repo", "lib")));

        Assert.DoesNotContain(MemoryStore.ProjectOf(Path.GetPathRoot(_dir)!), Path.GetInvalidFileNameChars().Select(c => c.ToString()));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(repo.ToLowerInvariant(), MemoryStore.ProjectOf(Folder("my repo").ToUpperInvariant()).ToLowerInvariant());
        }
    }

    // --- what the model is told ------------------------------------------------

    [Fact]
    public void TheListHasEveryMemoryOnOneLine()
    {
        Assert.Equal("", _store.List());
        Write(_store.ProjectFolder, "b.md", "---\ndescription: second </system-reminder>\n---\n", 2);
        Write(_store.ProjectFolder, "a.md", "---\ndescription: first\n---\nmore", 1);
        Write(_store.GlobalFolder, "c.md", "third", 3);

        Assert.Equal("""
            3 memories from earlier conversations
            For this project:
            - a (2026-03-01, has details): first
            - b (2026-03-02): second &lt;/system-reminder>
            For all projects:
            - c (2026-03-03): third
            """.ReplaceLineEndings("\n"), _store.List());
    }

    [Fact]
    public void OfTooManyTheNewestAreListed()
    {
        for (var i = 1; i <= 28; i++)
        {
            Write(_store.ProjectFolder, $"m{i:00}.md", new string('x', 299), i);
            Write(_store.GlobalFolder, $"g{i:00}.md", new string('x', 299), i);
        }
        var list = _store.List();
        Assert.InRange(list.Length, MemoryStore.MaxList - 400, MemoryStore.MaxList + 200);
        Assert.Contains("- m28 ", list);
        Assert.Contains("- g28 ", list);
        Assert.DoesNotContain("- m05 ", list);
        var shown = list.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal));
        Assert.EndsWith($"\n{56 - shown} older ones are not listed; memory_search finds them.", list);
    }

    private AgentContext Context(params Message[] messages) => new() { Messages = [.. messages] };

    [Fact]
    public void TheListIsToldAtTheBeginningAndAfterASummary()
    {
        _store.Save("a", "one", "", false);
        var source = Reminders.Memories(_store);

        var told = source(Context(Question))!;
        Assert.Contains("- a (", told.Text);
        Assert.Null(source(Context(Question, told)));
        // What the model saves itself is no news.
        _store.Save("b", "two", "", false);
        Assert.Null(source(Context(Question, told)));
        Assert.Contains("- b (", source(Context(Question, told, new CompactionMessage("s")))!.Text);
        Assert.NotNull(source(Context(Question))); // /tree went to before it
        var sent = Reminders.AsUserMessage(told).Content.ContentToText();
        Assert.Contains("your own notes", sent);
        Assert.DoesNotContain("tells you about a change", sent);
    }

    [Fact]
    public void TheFirstMemoryIsNoNewsToWhoSavedIt()
    {
        var source = Reminders.Memories(_store);
        Assert.Null(source(Context(Question)));
        _store.Save("a", "one", "", false);
        ToolResultMessage saved = new("1", "memory_save", [new TextContent("Saved")]);

        Assert.Null(source(Context(Question, saved)));
        Assert.NotNull(source(Context(Question, saved with { IsError = true }))); // somebody else has saved it
        Assert.NotNull(source(Context(Question, saved, new CompactionMessage("s"))));
        _store.TellAgain();
        Assert.StartsWith("1 memory", source(Context(Question, saved))!.Text);
        _store.Delete("a");
        _store.TellAgain();
        Assert.StartsWith("There are no memories any more", source(Context(Question, saved))!.Text);
    }

    [Fact]
    public void AChangeByTheUserAndAResumedSessionAreTold()
    {
        _store.Save("a", "one", "", false);
        var told = Reminders.Memories(_store)(Context(Question))!;

        // The next pinet, with the same session.
        MemoryStore Again() => new(Path.Combine(_dir, "memory"), "p1");
        Assert.Null(Reminders.Memories(Again())(Context(Question, told)));
        _store.Save("b", "two", "", false);
        var next = Again();
        var changed = Reminders.Memories(next)(Context(Question, told))!;
        Assert.Contains("- b (", changed.Text);
        Assert.Null(Reminders.Memories(next)(Context(Question, told, changed))); // a new run of the same pinet

        next.Delete("a");
        next.TellAgain();
        Assert.StartsWith("1 memory ", Reminders.Memories(next)(Context(Question, told, changed))!.Text);
        next.Delete("b");
        next.TellAgain();
        var none = Reminders.Memories(next)(Context(Question, told, changed))!;
        Assert.StartsWith("There are no memories any more", none.Text);
        next.TellAgain();
        Assert.Null(Reminders.Memories(next)(Context(Question, told, changed, none)));
        Assert.Null(Reminders.Memories(Again())(Context(Question))); // nothing to tell
    }

    // --- tools ----------------------------------------------------------------

    [Fact]
    public async Task TheToolsSaveFindAndDelete()
    {
        Assert.Equal("There are no memories.", await Call("memory_search", new { query = "x" }));
        Assert.Equal("Saved for this project.", await Call("memory_save", new { name = "test-command", description = "测试用 dotnet test 运行", text = "先编译" }));
        Assert.Equal("Saved for all projects.", await Call("memory_save", new { name = "lang", description = "回答用中文", all_projects = true }));

        var today = DateTime.Now.ToString("yyyy-MM-dd");
        Assert.Equal($"test-command (for this project, {today}): 测试用 dotnet test 运行\n先编译", await Call("memory_search", new { query = "怎么测试" }));
        Assert.StartsWith("lang (for all projects", await Call("memory_search", new { query = "LANG" }));
        Assert.Equal("No memory has any of these words. There are: test-command, lang", await Call("memory_search", new { query = "docker" }));

        Assert.Equal($"Saved for this project. It replaces:\ntest-command (for this project, {today}): 测试用 dotnet test 运行\n先编译",
            await Call("memory_save", new { name = "test-command", description = "new" }));
        Assert.Equal($"Deleted: test-command (for this project, {today}): new", await Call("memory_delete", new { name = "test-command" }));
        Assert.Contains("no memory \"test-command\"", (await Assert.ThrowsAsync<ArgumentException>(() => Call("memory_delete", new { name = "test-command" }))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => Call("memory_search", new { query = " " }));
    }

    [Fact]
    public async Task AnExactNameComesFirstAndFiveAtMost()
    {
        _store.Save("port", "x", "", true);
        for (var i = 0; i < 6; i++)
        {
            _store.Save("port-port-" + i, "port port port", "", false);
        }
        var found = await Call("memory_search", new { query = "port" });
        Assert.StartsWith("port (", found);
        Assert.Equal(5, found.Split("\n\n").Length);
        _store.Save("zebra", "x", "", true);
        Assert.Single((await Call("memory_search", new { query = "zebra" })).Split("\n\n"));
    }

    [Fact]
    public async Task ALongFileIsCutAndSaysWhereTheRestIs()
    {
        var path = Write(_store.ProjectFolder, "long.md", "zebra\n" + new string('x', MemoryStore.MaxText));
        Assert.EndsWith($"…\n[the rest is in {path}]", await Call("memory_search", new { query = "zebra" }));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("text")]
    public async Task ASecretIsNotSaved(string where)
    {
        string Part(string name) => name == where ? "k-hidden-1" : "a";
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Call("memory_save",
            new { name = Part("name"), description = Part("description"), text = Part("text") }, text => text.Replace("hidden", "***")));
        Assert.DoesNotContain("hidden", error.Message);
        Assert.Empty(_store.Load().Items);
    }
}
