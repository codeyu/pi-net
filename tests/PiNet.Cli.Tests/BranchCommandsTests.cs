// Tests for /tree, /rewind, /fork, /clone, /session and /copy (Go: fork_test.go,
// tree_test.go, rewind_test.go and session_cmd_test.go in internal/cli/repl). Here without a front end; in the REPL
// and the TUI at the end.

using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Cli.Tests;

public sealed class BranchCommandsTests : IDisposable
{
    private readonly SessionStore _store = new(Path.Combine(Path.GetTempPath(), "pinet-branch-" + Guid.NewGuid().ToString("N")));
    private readonly SlashRegistry _slash = new();
    private readonly InteractiveSession _session;
    private int _moved;

    public BranchCommandsTests()
    {
        _session = InteractiveSession.Create(_store, "m", "p", "sys", []);
        _session.Moved = () => _moved++;
        BranchCommands.Add(_slash, new ActiveModel("m") { FixedWindow = 8000 }, _session);
    }

    public void Dispose()
    {
        if (Directory.Exists(_store.Directory))
        {
            Directory.Delete(_store.Directory, recursive: true);
        }
    }

    private string Type(string line)
    {
        var read = UserLine.Read(line, _slash);
        Assert.Equal(UserLineKind.Notice, read.Kind);
        return read.Text;
    }

    private void Turn(string question, string answer)
    {
        _session.Context.Messages.Add(new UserMessage([new TextContent(question)]));
        _session.Context.Messages.Add(new AssistantMessage([new TextContent(answer)]));
        _session.Save("m", "p");
    }

    private static string Texts(IEnumerable<Message> messages) => string.Join(' ', messages.Select(m => m switch
    {
        UserMessage u => RunReader.ContentText(u.Content),
        AssistantMessage a => RunReader.ContentText(a.Content),
        _ => "?",
    }));

    private string Context => Texts(_session.Context.Messages);

    [Fact]
    public void AnEmptySessionHasNothingToGoTo()
    {
        Assert.Equal("nothing here yet", Type("/tree"));
        Assert.Equal("nothing to fork yet", Type("/fork"));
        Assert.Equal("nothing to fork yet", Type("/fork 1"));
        Assert.Equal("nothing to clone yet", Type("/clone"));
        Assert.Equal("nothing to copy yet", Type("/copy"));
        Assert.Contains("(not written yet)", Type("/session"));
        Assert.Empty(_store.List());
    }

    [Fact]
    public void TreeGoesBackAndTheNextQuestionStartsABranch()
    {
        Turn("q1", "a1");
        Turn("q2", "a2");
        Assert.EndsWith("\n0. (the beginning)\n1. q1\n2. q2  ← here", Type("/tree"));

        Assert.Equal("at the end of 1: q1", Type("/tree 1"));
        Assert.Equal(("q1 a1", 1), (Context, _moved));
        Assert.Equal("q1 a1", Texts(_store.Load(_session.Header.Id).Messages)); // --resume comes back to here
        Turn("q3", "a3");

        Assert.EndsWith("\n0. (the beginning)\n1. q1\n2. ├─ q2\n3. └─ q3  ← here", Type("/tree"));
        Assert.Equal("q1 a1 q3 a3", Texts(_store.Load(_session.Header.Id).Messages));
        Type("/tree 2");
        Assert.Equal("q1 a1 q2 a2", Context);
        Assert.Equal("at the beginning", Type("/tree 0"));
        Assert.Equal("", Context);
        Assert.Contains("0. (the beginning)  ← here", Type("/tree"));
        Turn("q4", "a4");
        Assert.Contains("\n4. └─ q4  ← here", Type("/tree"));
        Assert.Single(_store.List());
    }

    [Theory]
    [InlineData("/tree 2")]
    [InlineData("/tree -1")]
    [InlineData("/tree x")]
    [InlineData("/tree 1 1")]
    [InlineData("/fork 0")]
    [InlineData("/fork 2")]
    public void AWrongNumberChangesNothing(string line)
    {
        Turn("q1", "a1");
        Assert.StartsWith($"no \"{line[6..]}\": {line[..5]} lists {(line[1] == 't' ? 0 : 1)} to 1", Type(line));
        Assert.Equal(("q1 a1", 0), (Context, _moved));
    }

    [Fact]
    public void ForkStartsANewSessionBeforeTheQuestion()
    {
        Turn("q1", "a1");
        Turn("q2", "a2");
        var old = _session.Header;
        Assert.EndsWith("/fork <n>\n1. q1\n2. q2", Type("/fork"));

        var said = Type("/fork 2");

        Assert.Equal($"new session {_session.Header.Id}, with 2 messages of {old.Id}\nbefore: q2", said);
        Assert.Equal(("q1 a1", 1), (Context, _moved));
        Assert.Equal((old.Id, "sys"), (_session.Header.ParentSession, _session.Header.SystemPrompt));
        Assert.True(_session.Header.CreatedAt > old.CreatedAt);
        Turn("q3", "a3");
        Assert.Equal("q1 a1 q2 a2", Texts(_store.Load(old.Id).Messages));
        Assert.Equal("q1 a1 q3 a3", Texts(_store.Load(_session.Header.Id).Messages));
        Assert.Contains($"\nstarted from: {old.Id}\n", Type("/session"));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public void ForkBeforeTheFirstQuestionIsAnEmptySession()
    {
        Turn("q1", "a1");
        Assert.Contains("with 0 messages", Type("/fork 1"));
        Assert.Equal("", Context);
        Assert.Single(_store.List()); // as with any new session: written with its first reply
        Turn("q2", "a2");
        Assert.Equal("q2 a2", Texts(_store.Load(_session.Header.Id).Messages));
    }

    [Fact]
    public void ForkAndCloneTakeOnlyThisBranch()
    {
        Turn("q1", "a1");
        Turn("q2", "a2");
        Type("/tree 1");
        Turn("q3", "a3");
        var old = _session.Header.Id;
        Assert.EndsWith("\n1. q1\n2. q3", Type("/fork"));

        Assert.Contains("with 4 messages", Type("/clone"));

        Assert.Equal("q1 a1 q3 a3", Context);
        Assert.Equal(4, _store.LoadTree(_session.Header.Id).Tree.Entries.Count);
        Assert.Equal(6, _store.LoadTree(old).Tree.Entries.Count);
        Assert.Equal("usage: /clone", Type("/clone 2"));
    }

    [Fact]
    public void WhatCannotBeSavedIsSaid()
    {
        Turn("q1", "a1");
        Turn("q2", "a2");
        var id = _session.Header.Id;
        Directory.Delete(_store.Directory, recursive: true);
        File.WriteAllText(_store.Directory, "in the way");
        try
        {
            Assert.StartsWith("still in the old session: ", Type("/clone"));
            Assert.Equal((id, "q1 a1 q2 a2", 0), (_session.Header.Id, Context, _moved));
            Assert.StartsWith("moved, but it could not be saved: ", Type("/tree 1"));
            Assert.Equal("q1 a1", Context);
        }
        finally
        {
            File.Delete(_store.Directory);
        }
    }

    [Fact]
    public void ResumeDropsSignaturesOnAllBranches()
    {
        static AssistantMessage Signed(string text) =>
            new([new ThinkingContent("hm") { ThinkingSignature = "sig" }, new TextContent(text)]) { Api = "anthropic" };
        var q1 = new UserMessage([new TextContent("q1")]);
        var tree = new SessionTree();
        tree.Record([q1, Signed("a1")], DateTime.UtcNow);
        tree.Record([q1, Signed("a2")], DateTime.UtcNow);
        _store.Save(new SessionHeader { Id = "signed" }, tree);

        var resumed = InteractiveSession.Resume(_store, "signed", "", []);
        Assert.Equal("q1 a2", Texts(resumed.Context.Messages));
        Assert.Null(resumed.GoTo("2"));
        Assert.Equal("q1 a1", Texts(resumed.Context.Messages));
        resumed.Save("m", "p");

        Assert.Equal(3, resumed.Tree.Entries.Count); // the same messages, not new ones
        Assert.DoesNotContain("\"sig\"", File.ReadAllText(resumed.File));
    }

    [Fact]
    public void SessionTellsItsSize()
    {
        Turn("q1", "a1");
        Turn("q2", "a2");
        Type("/tree 1");
        _session.Context.Messages.Insert(0, new CompactionMessage("sum"));
        var text = Type("/session");
        Assert.Contains($"session: {_session.Header.Id}\nfile: {_session.File}\nmessages: 3, and 1 on other branches\nsummaries: 1\ncontext: about ", text);
        Assert.Contains(" of 8000 tokens\nmodel: m (provider: ", text);
        Assert.DoesNotContain("started from", text);
    }

    [Fact]
    public void CopyTakesTheLastReplyWithText()
    {
        var copied = new List<string>();
        Turn("q1", "a1");
        Turn("q2", " 你好👍\n");
        _session.Context.Messages.Add(new AssistantMessage([new ToolCallContent("1", "read", default)]));

        Assert.Equal("the clipboard is not available; the last reply is:\n你好👍", Type("/copy"));
        _session.Clipboard = text => { copied.Add(text); return false; };
        Assert.StartsWith("the clipboard is not available", Type("/copy"));
        _session.Clipboard = text => { copied.Add(text); return true; };
        Assert.Equal("copied the last reply, 3 characters", Type("/copy"));
        Assert.Equal(["你好👍", "你好👍"], copied);
    }

    [Fact]
    public void ATurnWithoutAnyTextStillHasARow()
    {
        _session.Context.Messages.Add(new UserMessage([new ImageContent("AAAA", "image/png")]));
        _session.Save("m", "p");
        Assert.EndsWith("1. (no text)  ← here", Type("/tree"));
    }

    // --- /rewind --------------------------------------------------------------

    // A turn in which the agent writes files.
    private string TurnThatWrites(string question, string answer, params string[] names)
    {
        Directory.CreateDirectory(_store.Directory);
        var asked = new UserMessage([new TextContent(question)]);
        _session.Context.Messages.Add(asked);
        foreach (var name in names)
        {
            _session.Files.Before(Path.Combine(_store.Directory, name));
            File.WriteAllText(Path.Combine(_store.Directory, name), question);
        }
        _session.Context.Messages.Add(new AssistantMessage([new TextContent(answer)]));
        _session.Files.End(asked);
        _session.Save("m", "p");
        return Path.Combine(_store.Directory, names[0]);
    }

    [Fact]
    public void RewindUndoesFilesAndConversation()
    {
        Assert.StartsWith("nothing to undo", Type("/rewind"));
        Assert.StartsWith("nothing to undo", Type("/rewind 1"));
        var a = TurnThatWrites("q1", "a1", "a.txt");
        Turn("q2", "a2");
        TurnThatWrites("q3", "a3", "b", "c", "d", "e", "a.txt");

        Assert.EndsWith("the last one:\n1. q3  (b, c, d and 2 more)\n2. q1  (a.txt)", Type("/rewind"));
        Assert.Equal("no \"3\": /rewind lists 1 to 2", Type("/rewind 3"));
        Assert.Equal("no \"0\": /rewind lists 1 to 2", Type("/rewind 0"));
        var said = Type("/rewind 1");

        Assert.StartsWith("back to before: q3\nremoved: ", said);
        Assert.Contains($"\nrestored: {a}\n", said);
        Assert.EndsWith("\nwhat commands did is not undone", said);
        Assert.Equal("q1", File.ReadAllText(a));
        Assert.Equal("q1 a1 q2 a2", Context);
        Assert.Equal("q1 a1 q2 a2", Texts(_store.Load(_session.Header.Id).Messages));
        File.WriteAllText(a, "mine");
        Assert.Contains($"back to before: q1\nNOT restored: {a}: changed since", Type("/rewind 1"));
        Assert.Equal("", Context);
        Assert.StartsWith("nothing to undo", Type("/rewind"));
    }

    [Fact]
    public void RewindFindsTheMessageAndNotTheNumber()
    {
        Turn("q1", "a1");
        var a = TurnThatWrites("q2", "a2", "a.txt");
        Type("/fork 2"); // the new session has no q2; its next message gets the same id
        Turn("other", "reply");
        Turn("more", "reply");

        var said = Type("/rewind 1");

        Assert.StartsWith($"that message is not in this session, so the conversation stays as it is\nremoved: {a}", said);
        Assert.False(File.Exists(a));
        Assert.Equal("q1 a1 other reply more reply", Context);

        TurnThatWrites("q3", "a3", "a.txt");
        Type("/clone"); // this one has it
        Assert.StartsWith("back to before: q3", Type("/rewind 1"));
        Assert.Equal("q1 a1 other reply more reply", Context);
    }
}
