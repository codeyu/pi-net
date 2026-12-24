// Tests for /export and /import (US-008, #570; Go: export_test.go and share_test.go
// in internal/session).

using System.Text.Json;

namespace PiNet.Cli.Tests;

public sealed class SessionExportTests : IDisposable
{
    private const string Key = "fake-key-123456";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pinet-export-" + Guid.NewGuid().ToString("N"));
    private readonly SessionStore _store;
    private readonly SlashRegistry _slash = new();
    private readonly InteractiveSession _session;
    private readonly SessionExport _export;

    public SessionExportTests()
    {
        _store = new SessionStore(Path.Combine(_dir, "sessions"));
        _session = InteractiveSession.Create(_store, "m", "p", "secret system prompt", []);
        var secrets = new SecretRegistry();
        secrets.Register("MY_KEY", Key);
        _export = new SessionExport(secrets, @"C:\Users\someone");
        SessionExport.Add(_slash, _session, () => _export, _dir);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Type(string line)
    {
        var read = UserLine.Read(line, _slash);
        Assert.Equal(UserLineKind.Notice, read.Kind);
        return read.Text;
    }

    private void Say(params Message[] messages)
    {
        _session.Context.Messages.AddRange(messages);
        _session.Save("m", "p");
    }

    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(params Content[] content) => new(content);

    private static ToolCallContent Call(string name, object arguments) => new("1", name, JsonSerializer.SerializeToElement(arguments));

    private string Markdown => _export.Markdown(_session.Header, _session.Tree);

    private string Html => _export.Html(_session.Header, _session.Tree);

    [Fact]
    public void MarkdownShowsTheConversation()
    {
        Say(User("look\nat it"),
            Reply(new ThinkingContent("private thought"), new TextContent("I will."), Call("read", new { path = "a.md", limit = 3 })),
            new ToolResultMessage("1", "read", [new TextContent("```\ncode\n```\n")]),
            Reply(Call("bash", new { })),
            new ToolResultMessage("1", "bash", []) { IsError = true },
            new CompactionMessage("the summary"),
            new ReminderMessage("jobs", "bash_1 has ended:\nmore"),
            new AssistantMessage([new TextContent("Done.")]) { ErrorMessage = "cut off" },
            new UserMessage([new ImageContent("AAAA", "image/png")]));

        Assert.Equal($"""
            # look …

            {_session.Header.CreatedAt:yyyy-MM-dd} · m · pinet

            ## You

            look
            at it

            ## Assistant

            I will.

            **→ read**

            ```
            path: a.md
            limit: 3
            ```

            **← read**

            ````
            ```
            code
            ```
            ````

            **→ bash**

            **← bash failed**

            *From here on, the model had a summary instead of the messages above.*

            *told the model: bash_1 has ended*

            Done.

            *error: cut off*

            ## You

            *(an image)*

            """.ReplaceLineEndings("\n"), Markdown);
    }

    [Fact]
    public void HtmlRunsNothingAndAsksForNothing()
    {
        Say(User("<script>alert(1)</script>"),
            Reply(new TextContent("<img src=x onerror=a>"), Call("<b>", new { x = "</pre><i>" })),
            new ToolResultMessage("1", "\"><u>", [new TextContent("</details>&")]));

        var html = Html;

        foreach (var tag in new[] { "<script", "<img", "<b>", "<i>", "<u>", "</details>&" })
        {
            Assert.DoesNotContain(tag, html);
        }
        Assert.Contains("<title>&lt;script&gt;alert(1)&lt;/script&gt;</title>", html);
        Assert.Contains("<div>&lt;img src=x onerror=a&gt;</div>", html);
        Assert.Contains("<details><summary>→ &lt;b&gt;</summary><pre>x: &lt;/pre&gt;&lt;i&gt;</pre></details>", html);
        Assert.Contains("content=\"default-src 'none'; style-src 'unsafe-inline'\"", html);
        Assert.Contains("<h2 class=\"you\">You</h2>", html);
        Assert.DoesNotContain("\r", html);
    }

    [Fact]
    public void SecretsAreHiddenEverywhere()
    {
        Say(User("my key is " + Key),
            Reply(new TextContent($"{Key} \u001b[31m"), Call("bash", new { command = "curl -H 'x: " + Key + "'", env = new { password = "hunter2hunter2" } })),
            new ToolResultMessage("1", Key, [new TextContent($"API_KEY={Key}\nin C:\\Users\\someone\\x")]),
            new AssistantMessage([]) { ErrorMessage = "bad key " + Key });

        foreach (var text in new[] { Markdown, Html })
        {
            Assert.DoesNotContain(Key, text);
            Assert.DoesNotContain("hunter2", text);
            Assert.DoesNotContain("someone", text);
            Assert.DoesNotContain("secret system prompt", text);
            Assert.DoesNotContain('\u001b', text);
            Assert.Contains("[REDACTED:MY_KEY]", text);
            Assert.Contains(@"in ~\x", text);
        }
    }

    [Theory]
    [InlineData("OTHER_API_KEY=abcd1234efgh", "OTHER_API_KEY=[REDACTED:credential]")]
    [InlineData("export DB_PASSWORD='abcd1234efgh'", "export DB_PASSWORD='[REDACTED:credential]'")]
    [InlineData("{\"client_secret\": \"abcd1234efgh\"}", "{\"client_secret\": \"[REDACTED:credential]\"}")]
    [InlineData("{\\\"token\\\":\\\"abcd1234efgh\\\"}", "{\\\"token\\\":\\\"[REDACTED:credential]\\\"}")]
    [InlineData("password: abcd1234efgh", "password: [REDACTED:credential]")]
    [InlineData("postgres://me:pw@host/db", "postgres://me:[REDACTED:password]@host/db")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.abcdef", "[REDACTED:jwt]")]
    [InlineData("API_KEY=[REDACTED:OPENROUTER_API_KEY]", "API_KEY=[REDACTED:OPENROUTER_API_KEY]")]
    [InlineData("var token = parseToken(x);", "var token = parseToken(x);")]
    [InlineData("used 12345678 tokens; max_tokens: 64000000", "used 12345678 tokens; max_tokens: 64000000")]
    [InlineData("see http://localhost:8080/a@b", "see http://localhost:8080/a@b")]
    [InlineData("cd /c/Users/Someone/src && ls c:/users/someone", "cd ~/src && ls ~")]
    [InlineData("\"C:\\\\Users\\\\someone\\\\a\" /mnt/c/Users/someone/a", "\"~\\\\a\" ~/a")]
    [InlineData("C:\\Users\\someone2 x/c/Users/someone", "C:\\Users\\someone2 x/c/Users/someone")]
    public void SharingHidesWhatLooksLikeASecret(string text, string expected) =>
        Assert.Equal(expected, SecretRedactor.ScrubForSharing(text, null, @"C:\Users\someone"));

    [Fact]
    public void AUnixHomeIsHiddenToo()
    {
        Assert.Equal("~/a x/home/me /home/meg", SecretRedactor.ScrubForSharing("/home/me/a x/home/me /home/meg", null, "/home/me"));
        Assert.Equal("ls /root/", SecretRedactor.ScrubForSharing("ls /root/", null, "/root")); // nobody's name
        // An agent works on such code: only sharing hides it.
        Assert.Equal("password: abcd1234efgh", SecretRedactor.Scrub("password: abcd1234efgh", null));
    }

    [Fact]
    public void ADocumentHasOnlyThisBranchAndAFileHasAll()
    {
        Assert.Equal("nothing to export yet", Type("/export"));
        Say(User("q1"), Reply(new TextContent("a1")));
        Say(User("wrong way"), Reply(new TextContent(Key)));
        _session.GoTo("2");
        Say(User("q3"));

        var said = Type("/export");
        var path = Path.Combine(_dir, _session.Header.Id + ".md");
        Assert.Equal($"exported to {path}\nNo secrets were found. Read it before you share it: not every kind is recognized.", said);
        Assert.DoesNotContain("wrong way", File.ReadAllText(path));

        Assert.Contains("may hold keys", Type("/export \"all of it.jsonl\""));
        Assert.Contains("wrong way", File.ReadAllText(Path.Combine(_dir, "all of it.jsonl")));
        Assert.Contains(Key, File.ReadAllText(Path.Combine(_dir, "all of it.jsonl")));
        _session.GoTo("4");
        Assert.Contains("\nSecrets hidden: 1.", Type("/export a.HTML"));
    }

    [Theory]
    [InlineData("a.pdf")]
    [InlineData("a")]
    [InlineData("there.md")]
    [InlineData("no/such/folder.md")]
    public void WhatCannotBeExportedChangesNothing(string path)
    {
        Say(User("q1"));
        var there = Path.Combine(_dir, "there.md");
        File.WriteAllText(there, "mine");
        Assert.StartsWith("not exported: ", Type("/export " + path));
        Assert.Equal("mine", File.ReadAllText(there));
        Assert.Equal([there], Directory.GetFiles(_dir));
    }

    [Fact]
    public void ImportGoesOnInANewSession()
    {
        Say(User("q1"), new AssistantMessage([new ThinkingContent("t") { ThinkingSignature = "sig" }, new TextContent("a1")]) { Api = "anthropic" });
        Say(User("q2"), Reply(new TextContent("a2")));
        _session.GoTo("2");
        var old = _session.Header;
        Type("/export a.jsonl");
        var elsewhere = new SessionStore(Path.Combine(_dir, "elsewhere"));
        elsewhere.Save(new SessionHeader { Id = "o", SystemPrompt = "yesterday" }, [User("x")]);
        var other = InteractiveSession.Resume(elsewhere, "o", "today", []);
        Assert.Equal("yesterday", other.Context.SystemPrompt);
        var moved = 0;
        other.Moved = () => moved++;
        var slash = new SlashRegistry();
        SessionExport.Add(slash, other, () => _export, _dir);

        var path = Path.Combine(_dir, "a.jsonl");
        var said = slash.Resolve("/import a.jsonl").Status;

        Assert.Equal($"new session {other.Header.Id}, with 2 messages from {path}", said);
        Assert.NotEqual(old.Id, other.Header.Id);
        Assert.Equal((old.Id, "q1", "today", 1), (other.Header.ParentSession, other.Header.Title, other.Header.SystemPrompt, moved));
        Assert.Equal("today", other.Context.SystemPrompt);
        Assert.Equal((2, 4), (other.Context.Messages.Count, other.Tree.Entries.Count));
        Assert.DoesNotContain("\"sig\"", File.ReadAllText(other.File)); // saved at once
        Assert.Contains("\"sig\"", File.ReadAllText(_session.File));
    }

    [Theory]
    [InlineData("", "usage: /import")]
    [InlineData(" gone.jsonl", "not imported: session: ")]
    [InlineData(" text.md", "not imported: session: ")]
    [InlineData(" empty.jsonl", "not imported: session: no messages")]
    [InlineData(" newer.jsonl", "not imported: session: newer.jsonl: file schema version 99")]
    public void WhatCannotBeImportedChangesNothing(string path, string expected)
    {
        Say(User("q1"));
        var id = _session.Header.Id;
        File.WriteAllText(Path.Combine(_dir, "text.md"), "# hi\n");
        File.WriteAllText(Path.Combine(_dir, "empty.jsonl"), "{\"version\":3}\n");
        File.WriteAllText(Path.Combine(_dir, "newer.jsonl"), "{\"version\":99}\n");
        Assert.StartsWith(expected, Type("/import" + path));
        Assert.Equal((id, 1), (_session.Header.Id, _session.Context.Messages.Count));
        Assert.Single(_store.List());
    }
}
