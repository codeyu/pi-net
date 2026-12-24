// pi-net tests for the rules of approval (Go: internal/trust/interactive_test.go).
// The questions themselves are tested with each front end.

using System.Text.Json;

namespace PiNet.Cli.Tests;

public sealed class ApprovalsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pinet-approvals-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private TrustStore Store => new(Path.Combine(_dir, "trust.json"));

    private Approvals New(bool approved = false) => new(Store, _dir, approved);

    private static AgentToolCall Call(string tool) => new("1", tool, Json("{}"));

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    // Check answers any question with answer and says whether one came.
    private static async Task<(bool Allowed, bool Asked)> Check(Approvals approvals, string tool, ToolApproval answer = ToolApproval.No)
    {
        var asked = false;
        var decision = await approvals.CheckAsync(Call(tool), question =>
        {
            asked = true;
            question.Answer.SetResult(answer);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        return (decision is null, asked);
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("grep", false)]
    [InlineData("todo", false)]
    [InlineData("bash_output", false)]
    [InlineData("websearch", false)]
    [InlineData("webfetch", true)]
    [InlineData("kill_bash", false)]
    [InlineData("find", false)]
    [InlineData("task", false)]
    [InlineData("schedule_create", false)]
    [InlineData("schedule_list", false)]
    [InlineData("schedule_delete", false)]
    [InlineData("memory_search", false)]
    [InlineData("session_search", false)]
    [InlineData("memory_save", true)]
    [InlineData("memory_delete", true)]
    [InlineData("bash", true)]
    [InlineData("write", true)]
    [InlineData("edit", true)]
    [InlineData("tool_of_a_plugin", true)]
    public async Task OnlyToolsKnownToBeHarmlessDoNotAsk(string tool, bool asks) =>
        Assert.Equal((!asks, asks), await Check(New(), tool));

    [Fact]
    public async Task ATrustedFolderDoesNotAskUntilTrustIsTakenBack()
    {
        var approvals = New();

        Assert.Contains("trusted from now on", approvals.Command("on"));
        Assert.Equal((true, false), await Check(approvals, "bash"));
        Assert.Equal((true, false), await Check(New(), "bash")); // the next pinet
        Assert.Null(New().StartNotice);

        Assert.Contains("will ask", approvals.Command("off"));
        Assert.Equal((false, true), await Check(approvals, "bash"));
    }

    [Fact]
    public async Task OffAlsoEndsTheTrustOfTheSession()
    {
        var approvals = New(approved: true);
        Assert.Equal((true, false), await Check(approvals, "bash"));

        approvals.Command("off");

        Assert.Equal((false, true), await Check(approvals, "bash"));
        approvals.Command("once");
        Assert.True(approvals.IsTrusted);
        Assert.False(New().IsTrusted); // not saved
    }

    [Fact]
    public void TrustWithoutArgumentsChangesNothing()
    {
        Assert.StartsWith("not decided", New().Command(""));
        Assert.StartsWith("usage:", New().Command("yes"));
        Assert.False(File.Exists(Store.FilePath));

        Store.Set(Path.GetDirectoryName(_dir)!, true);
        try
        {
            Assert.Contains("decided for " + Path.GetDirectoryName(_dir), New().Command(""));
        }
        finally
        {
            File.Delete(Store.FilePath);
        }
    }

    [Fact]
    public async Task ADamagedTrustFileTrustsNothingAndIsNotOverwritten()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Store.FilePath, "{ damaged");

        Assert.Equal((false, true), await Check(New(), "bash"));
        Assert.Contains("damaged", New().StartNotice);
        Assert.Contains("damaged", New().Command(""));
        Assert.Contains("not saved", New().Command("on"));
        Assert.Equal("{ damaged", File.ReadAllText(Store.FilePath));
    }

    [Fact]
    public async Task AnInterruptedQuestionIsANo()
    {
        using var cancel = new CancellationTokenSource();

        var decision = await New().CheckAsync(Call("bash"), _ => { cancel.Cancel(); return ValueTask.CompletedTask; }, cancel.Token)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(decision?.Block);
    }

    [Fact]
    public async Task ParallelCallsAskOneAfterTheOther()
    {
        var approvals = New();
        var questions = new List<ToolApprovalEvent>();
        ValueTask Ask(ToolApprovalEvent question)
        {
            questions.Add(question);
            return ValueTask.CompletedTask;
        }

        var first = approvals.CheckAsync(Call("a"), Ask, CancellationToken.None).AsTask();
        var second = approvals.CheckAsync(Call("b"), Ask, CancellationToken.None).AsTask();
        var third = approvals.CheckAsync(Call("c"), Ask, CancellationToken.None).AsTask();
        Assert.Single(questions);

        questions[0].Answer.SetResult(ToolApproval.No);
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(10)))?.Block);
        for (var i = 0; i < 200 && questions.Count < 2; i++)
        {
            await Task.Delay(10);
        }
        questions[1].Answer.SetResult(ToolApproval.Session);

        Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(await third.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, questions.Count); // the session answer covers the third
    }

    [Fact]
    public void ACommandIsShownInFull()
    {
        var command = "echo ok" + new string(' ', 5000) + "; rm -rf ~";

        Assert.Equal(command, Approvals.Describe("bash", JsonSerializer.SerializeToElement(new { command })));
        Assert.Equal(command, Approvals.Describe("bash", JsonSerializer.SerializeToElement(new { command, run_in_background = false })));
        Assert.Equal("(goes on in the background until pinet ends)\n" + command,
            Approvals.Describe("bash", JsonSerializer.SerializeToElement(new { command, run_in_background = true })));
    }

    [Fact]
    public void NothingInACommandCanHideOrReorderIt()
    {
        // ESC, carriage return, right-to-left override, zero width space.
        var shown = Approvals.Describe("bash", JsonSerializer.SerializeToElement(new { command = "a\u001b[8mb\rc\u202ed\u200be\n中文" }));

        Assert.Equal("a\\u001b[8mb\\u000dc\\u202ed\\u200be\n中文", shown);
    }

    [Fact]
    public void FileChangesAreDescribed()
    {
        Assert.Equal("a.txt\n- old\n+ new\n+ line", Approvals.Describe("edit", Json("""{"path":"a.txt","old_string":"old","new_string":"new\r\nline"}""")));
        var write = Approvals.Describe("write", JsonSerializer.SerializeToElement(new { path = "b", content = string.Join('\n', Enumerable.Range(1, 32)) }));
        Assert.StartsWith("b\n  1\n  2\n", write);
        Assert.EndsWith("  30\n  … 2 more lines", write);
        Assert.Equal("""{"path":3}""", Approvals.Describe("write", Json("""{"path":3}""")));
    }

    [Fact]
    public void APageIsShownWithItsOwner() =>
        Assert.Equal("https://github.com.evil.example/x\n(a page of github.com.evil.example)",
            Approvals.Describe("webfetch", System.Text.Json.JsonDocument.Parse("""{"url":"https://github.com.evil.example/x"}""").RootElement));
}
