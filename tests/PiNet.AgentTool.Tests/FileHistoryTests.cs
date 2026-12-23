// Tests for the memory of /rewind (Go: file_snapshot_test.go).

using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public sealed class FileHistoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pinet-history-").FullName;
    private readonly FileHistory _history = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(string name) => Path.Combine(_root, name);

    private static UserMessage Question(string text) => new([new TextContent(text)]);

    private Task Write(string name, string content) =>
        new WriteTool { Root = _root, History = _history }.ExecuteAsync("1", JsonSerializer.SerializeToElement(new { path = name, content }), null, default);

    private Task Edit(string name, string from, string to) =>
        new EditTool { Root = _root, History = _history }.ExecuteAsync("1", JsonSerializer.SerializeToElement(new { path = name, old_string = from, new_string = to }), null, default);

    [Fact]
    public async Task ATurnIsUndoneInAllItsFiles()
    {
        byte[] original = [0xEF, 0xBB, 0xBF, .. "one\r\n"u8]; // a BOM and CRLF come back too
        File.WriteAllBytes(At("old.txt"), original);
        await Edit("old.txt", "one", "two");
        await Edit("old.txt", "two", "three");
        await Write("sub/new.txt", "new");
        var question = Question("q");
        _history.End(question);

        var turn = Assert.Single(_history.Turns);
        Assert.Same(question, turn.Question);
        Assert.Equal([At("old.txt"), Path.Combine(_root, "sub", "new.txt")], turn.Files);
        var done = _history.Rewind(0);

        Assert.Same(question, done.Question);
        Assert.Equal(turn.Files, done.Restored);
        Assert.Empty(done.Skipped);
        Assert.Equal(original, File.ReadAllBytes(At("old.txt")));
        Assert.False(File.Exists(At("sub/new.txt")));
        Assert.Empty(_history.Turns);
    }

    [Fact]
    public async Task LaterTurnsAreUndoneWithIt()
    {
        File.WriteAllText(At("a"), "0");
        foreach (var n in new[] { "1", "2", "3" })
        {
            await Write("a", n);
            await Write("only" + n, n);
            _history.End(Question(n));
        }

        Assert.Equal([At("a"), At("only2"), At("only3")], _history.Rewind(1).Restored);
        Assert.Equal("1", File.ReadAllText(At("a")));
        Assert.True(File.Exists(At("only1")));
        Assert.Single(_history.Turns);
        _history.Rewind(0);
        Assert.Equal("0", File.ReadAllText(At("a")));
    }

    [Fact]
    public async Task WhatTheUserWroteSinceIsKept()
    {
        await Write("after", "agent");
        await Write("between", "agent");
        await Write("gone", "agent");
        _history.End(Question("1"));
        File.WriteAllText(At("between"), "user");
        await Edit("between", "user", "user and agent");
        _history.End(Question("2"));
        File.WriteAllText(At("after"), "user");
        File.Delete(At("gone"));

        var done = _history.Rewind(0);

        Assert.Equal([(At("after"), "changed since, not by pinet"), (At("between"), "changed since, not by pinet")], done.Skipped);
        Assert.Equal([At("gone")], done.Restored); // was not there before either
        Assert.Equal(("user", "user and agent"), (File.ReadAllText(At("after")), File.ReadAllText(At("between"))));
    }

    [Fact]
    public async Task WhatCommandsDidInTheTurnCountsAsTheAgents()
    {
        File.WriteAllText(At("a"), "old");
        File.WriteAllText(At("sub.txt"), "old");
        await Write("a", "new");
        File.WriteAllText(At("a"), "formatted");
        await Write("sub.txt", "new");
        File.Delete(At("sub.txt"));
        _history.End(Question("q"));

        Assert.Equal(2, _history.Rewind(0).Restored.Count);
        Assert.Equal(("old", "old"), (File.ReadAllText(At("a")), File.ReadAllText(At("sub.txt"))));
    }

    [Fact]
    public async Task ATurnThatChangedNothingIsNoTurn()
    {
        File.WriteAllText(At("a"), "same");
        await Write("a", "same");
        await Assert.ThrowsAnyAsync<Exception>(() => Edit("a", "missing", "x"));
        _history.End(Question("q"));

        Assert.Empty(_history.Turns);
        await Write("a", "x"); // the next turn begins anew
        _history.End(Question("q2"));
        Assert.Single(_history.Turns);
    }

    [Fact]
    public void AFileTooLargeToKeepIsLeftAlone()
    {
        var history = new FileHistory { MaxBytes = 3 };
        File.WriteAllText(At("big"), "1234");
        File.WriteAllText(At("fits"), "123");
        history.Before(At("big"));
        history.Before(At("fits"));
        File.WriteAllText(At("big"), "x");
        File.WriteAllText(At("fits"), "x");
        history.End(Question("q"));

        var done = history.Rewind(0);

        Assert.Equal([(At("big"), "too large to keep, or it could not be read")], done.Skipped);
        Assert.Equal(("x", "123"), (File.ReadAllText(At("big")), File.ReadAllText(At("fits"))));
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenIsReported()
    {
        File.WriteAllText(At("a"), "old");
        await Write("a", "new");
        await Write("b", "new");
        _history.End(Question("q"));
        File.SetAttributes(At("a"), FileAttributes.ReadOnly);
        try
        {
            var done = _history.Rewind(0);
            Assert.Equal(At("a"), Assert.Single(done.Skipped).File);
            Assert.Equal([At("b")], done.Restored);
        }
        finally
        {
            File.SetAttributes(At("a"), FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task AFolderThatACommandRemovedComesBack()
    {
        Directory.CreateDirectory(At("d"));
        File.WriteAllText(At("d/a"), "old");
        await Write("d/a", "new");
        Directory.Delete(At("d"), recursive: true);
        _history.End(Question("q"));

        _history.Rewind(0);

        Assert.Equal("old", File.ReadAllText(At("d/a")));
    }

    [Fact]
    public async Task NamesAreComparedAsTheFileSystemDoes()
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }
        File.WriteAllText(At("a"), "old");
        await Write("a", "1");
        await Write("A", "2");
        _history.End(Question("q"));

        Assert.Empty(_history.Rewind(0).Skipped);
        Assert.Equal("old", File.ReadAllText(At("a")));
    }

    [Fact]
    public void AFileThatCouldNotBeReadIsNotCalledRestored()
    {
        File.WriteAllText(At("a"), "old");
        using (File.Open(At("a"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _history.Before(At("a"));
        }
        File.WriteAllText(At("a"), "new");
        _history.End(Question("q"));

        using (File.Open(At("a"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Single(_history.Rewind(0).Skipped);
        }
    }
}
