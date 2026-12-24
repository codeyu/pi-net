// Tests for reminders and for the limit on the results of one reply (Go: reminder_test.go).

using System.Text.Json;
using static PiNet.Runtime.Tests.Faux;

namespace PiNet.Runtime.Tests;

public sealed class RemindersTests
{
    private static UserMessage User(string text) => new([new TextContent(text)]);

    private static AssistantMessage Reply(string text = "ok") => new([new TextContent(text)]) { StopReason = StopReasons.EndTurn };

    private static string Text(Message message) => ((UserMessage)message).Content.ContentToText();

    private static ToolResultMessage List(params string[] statuses)
    {
        var items = statuses.Select((s, i) => new { content = $"step {i + 1}", status = s });
        var result = new TodoTool().ExecuteAsync("1", JsonSerializer.SerializeToElement(new { todos = items }), null, default).Result;
        return new("1", "todo", result.Content) { Details = result.Details };
    }

    private static AgentContext Context(params Message[] messages) => new() { Messages = [.. messages], Tools = [new TodoTool()] };

    private static async Task<List<AgentEvent>> Collect(LoopEventStream stream)
    {
        var events = new List<AgentEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var ev in stream.Events(timeout.Token))
        {
            events.Add(ev);
        }
        await stream.ResultAsync(timeout.Token);
        return events;
    }

    private static RunConfig With(RunConfig config, params ReminderSource[] sources) => new() { Loop = config.Loop, Batch = config.Batch, Reminders = sources };

    [Fact]
    public async Task AReminderIsSentAndStaysWhereItWas()
    {
        var provider = new FauxProvider(ToolCallTurn("c", "echo", "{}"), TextTurn("done"));
        var asked = 0;
        var context = new AgentContext { Messages = [User("go")] };

        var events = await Collect(AgentLoop.Start(context, With(NewRunConfig(provider, EchoTool()), _ => ++asked == 1 ? new("x", "news") : null)));

        Assert.Equal(2, asked); // before every request
        Assert.Equal([Roles.User, Roles.Reminder, Roles.Assistant, Roles.ToolResult, Roles.Assistant], context.Messages.Select(m => m.Role));
        var (first, second) = (provider.RequestAt(0).Context.Messages, provider.RequestAt(1).Context.Messages);
        Assert.Matches("^<system-reminder>\n.* not from the user\\. .*\n\nnews\n</system-reminder>$", Text(first[1]));
        // What came before a reply must not change afterwards.
        Assert.Equal(Text(first[1]), Text(second[1]));
        Assert.Equal(4, second.Count);
        Assert.Equal([EventTypes.AgentStart, EventTypes.Reminder, EventTypes.TurnStart], events.Take(3).Select(e => e.EventType));
        Assert.Contains(((AgentEndEvent)events[^1]).Messages, m => m is ReminderMessage);
    }

    [Fact]
    public async Task ItComesAfterTheSummaryThatHidesTheList()
    {
        // The list is old enough to be summarized.
        var context = Context(User("go"), List("completed", "pending"), Reply(new string('a', 24_000)), User(new string('u', 9_000)));
        var provider = new FauxProvider(TextTurn("the summary"), TextTurn("done"));
        var config = NewRunConfig(provider);
        config.Loop.ContextWindow = 8000;

        await Collect(AgentLoop.Start(context, With(config, Reminders.Todo)));

        Assert.Equal([Roles.User, Roles.User, Roles.User], provider.RequestAt(1).Context.Messages.Select(m => m.Role));
        Assert.Contains("the summary", Text(provider.RequestAt(1).Context.Messages[0]));
        Assert.Contains("has 1 open task:\n[x] step 1\n[ ] step 2\n", Text(provider.RequestAt(1).Context.Messages[2]));
    }

    [Fact]
    public void TheListIsShownAgainOnlyWhenItIsOutOfSight()
    {
        var list = List("in_progress", "pending");
        var summary = new CompactionMessage("sum");

        Assert.Null(Reminders.Todo(Context(User("q"))));
        Assert.Null(Reminders.Todo(Context(User("q"), list)));
        Assert.Null(Reminders.Todo(Context(summary, list)));
        var again = Reminders.Todo(Context(list, summary, User("q")));
        Assert.StartsWith("Your task list has 2 open tasks:\n[~] step 1\n[ ] step 2\n(0/2 completed)\n", again!.Text);
        Assert.Null(Reminders.Todo(Context(list, summary, again, User("q"))));
        Assert.NotNull(Reminders.Todo(Context(list, summary, again, summary)));
        Assert.NotNull(Reminders.Todo(Context(list, summary, new ReminderMessage("jobs", "other"))));
    }

    [Fact]
    public void ItIsShownAgainAfterALongSilence()
    {
        var list = List("pending");
        var silence = Enumerable.Repeat<Message>(Reply(), Reminders.TodoSilence).ToArray();

        Assert.Null(Reminders.Todo(Context([list, .. silence[1..]])));
        var again = Reminders.Todo(Context([list, .. silence]));
        Assert.NotNull(again);
        Assert.Null(Reminders.Todo(Context([list, .. silence, again, .. silence[1..]])));
        Assert.NotNull(Reminders.Todo(Context([list, .. silence, again, .. silence])));
    }

    [Fact]
    public void AListThatIsDoneOrCannotBeChangedIsNotShown()
    {
        var summary = new CompactionMessage("sum");
        var open = List("pending");

        Assert.Null(Reminders.Todo(Context(open, List("completed", "completed"), summary)));
        Assert.Null(Reminders.Todo(Context(open, List(), summary)));
        Assert.Null(Reminders.Todo(new AgentContext { Messages = [open, summary] })); // no such tool
        Assert.NotNull(Reminders.Todo(Context(open, List("completed") with { IsError = true }, summary)));
        Assert.Null(Reminders.Todo(Context(open with { Details = JsonSerializer.SerializeToElement(new { todos = 3 }) }, summary)));
        Assert.Null(Reminders.Todo(Context(open with { Details = null }, summary)));
    }

    [Fact]
    public void ReminderAndListSurviveTheSessionFile()
    {
        var folder = Directory.CreateTempSubdirectory("pinet-reminders-").FullName;
        try
        {
            var store = new SessionStore(folder);
            store.Save(new SessionHeader { Id = "s" }, [List("pending"), new CompactionMessage("sum"), new ReminderMessage("jobs", "bash_1 完")]);

            var messages = store.Load("s").Messages;

            Assert.Equal(new ReminderMessage("jobs", "bash_1 完"), messages[2]);
            Assert.StartsWith("Your task list has 1 open task:", Reminders.Todo(Context([.. messages]))!.Text);
        }
        finally
        {
            TempFolder.Delete(folder);
        }
    }

    [Fact]
    public void ARemindersSizeCountsButASummaryLeavesItOut()
    {
        var reminder = new ReminderMessage("x", new string('r', 4000));

        Assert.InRange(Compaction.Estimate(reminder), 1000, 1100);
        Assert.Equal("[User]: q", Compaction.Transcript([User("q"), reminder]));
    }

    [Fact]
    public async Task ACommandThatEndsIsReportedOnce()
    {
        var folder = Directory.CreateTempSubdirectory("pinet-ends-").FullName;
        using var jobs = new BashJobs();
        var bash = new BashTool { Jobs = jobs, Dir = folder };
        var told = "";
        async Task<BashJob> Start(string command)
        {
            var result = await bash.ExecuteAsync("1", JsonSerializer.SerializeToElement(new { command, run_in_background = true }), null, default);
            told = result.Content.ContentToText();
            return jobs.All[^1];
        }
        Task Output(BashJob job) => new BashOutputTool(jobs).ExecuteAsync("1", JsonSerializer.SerializeToElement(new { bash_id = job.Id }), null, default);
        var source = Reminders.Jobs(jobs);

        var first = await Start("exit 4");
        if (!told.Contains("exited with code 4", StringComparison.Ordinal))
        {
            // Mostly its first result has the end already, but not on a slow computer.
            await first.Ended.WaitAsync(TimeSpan.FromSeconds(20));
            await Output(first);
        }
        // They end when the test says so, however slow the computer is.
        var unseen = await Start("until [ -e go ]; do sleep 0.1; done; echo hi;\nexit 5");
        var read = await Start("until [ -e go ]; do sleep 0.1; done");
        var running = await Start("sleep 60 # " + new string('x', 300));
        await Output(running);
        Assert.Null(source(new AgentContext()));

        File.WriteAllText(Path.Combine(folder, "go"), "");
        await Task.WhenAll(unseen.Ended, read.Ended).WaitAsync(TimeSpan.FromSeconds(20));
        await Output(read);

        Assert.Equal("The background command bash_2 has ended (exited with code 5): until [ -e go ]; do sleep 0.1; done; echo hi; exit 5\nbash_output returns what it wrote.", source(new AgentContext())?.Text);
        Assert.Null(source(new AgentContext()));
        running.Stop();
        await running.Ended.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Matches("^The background command bash_4 has ended \\(stopped\\): sleep 60 # x{189}…\n", source(new AgentContext())!.Text);
        TempFolder.Delete(folder);
    }

    // ---- the results of one reply ----

    private static ToolResultMessage Result(string id, int tokens, params Content[] more) => new(id, "read", [new TextContent(new string('中', tokens * 4 / 3)), .. more]);

    private static async Task<int[]> Fit(LoopConfig config, params int[] sizes) =>
        [.. (await ToolResultBudget.FitAsync([.. sizes.Select((s, i) => Result($"{i}", s))], config, default)).Select(Compaction.Estimate)];

    [Fact]
    public async Task ShortResultsStayWholeAndLongOnesShareTheRest()
    {
        var config = new LoopConfig { ContextWindow = 20_000 };

        Assert.Equal<IEnumerable<int>>([3000, 1000, 6000], await Fit(config, 3000, 1000, 6000)); // exactly half
        var fitted = await Fit(config, 30_000, 1000, 9000, 2000);

        Assert.Equal((1000, 2000), (fitted[1], fitted[3]));
        Assert.InRange(fitted[0], 3450, 3550); // (10000 - 3000) / 2
        Assert.InRange(fitted[2], 3450, 3550);
    }

    [Fact]
    public async Task WithoutAWindowNothingIsCut()
    {
        Assert.Equal<IEnumerable<int>>([90_000], await Fit(new LoopConfig(), 90_000));

        var asked = 0;
        var config = new LoopConfig { GetContextWindow = _ => { asked++; return ValueTask.FromResult(8000); } };
        Assert.Equal<IEnumerable<int>>([3900], await Fit(config, 3900));
        Assert.Equal(0, asked); // it could take a request
        Assert.InRange(Assert.Single(await Fit(config, 5000)), 3900, 4050);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AnImageAndTheRestOfAResultStay()
    {
        var image = new ImageContent("AAAA", "image/png");
        var result = Result("7", 90_000, image) with { IsError = true };

        var fitted = Assert.Single(await ToolResultBudget.FitAsync([result], new LoopConfig { ContextWindow = 8000 }, default));

        Assert.Equal(("7", true, 2), (fitted.ToolCallId, fitted.IsError, fitted.Content.Count));
        Assert.Same(image, fitted.Content[1]);
        Assert.Contains("characters left out here", fitted.Content.ContentToText());
    }

    [Fact]
    public async Task ManyLargeResultsDoNotEndTheConversation()
    {
        // Four at once, each as large as the window.
        var calls = Enumerable.Range(0, 4).Select(i => new ToolCallContent($"c{i}", "big", JsonSerializer.SerializeToElement(new { }))).ToArray();
        var provider = new FauxProvider(ToolCallsTurn(StopReasons.ToolUse, calls), TextTurn("done"));
        var config = NewRunConfig(provider, new ExecTool("big", _ => Task.FromResult(new AgentToolResult([new TextContent(new string('x', 32_000))]))));
        config.Loop.ContextWindow = 8000;
        var context = new AgentContext { Messages = [User("go")] };

        var events = await Collect(AgentLoop.Start(context, config));

        Assert.InRange(provider.RequestAt(1).Context.Messages.Sum(Compaction.Estimate), 3000, 4200);
        // What is shown and stored is what the model got.
        Assert.Equal(context.Messages.OfType<ToolResultMessage>(), events.OfType<TurnEndEvent>().First().ToolResults);
    }
}
