using System.ComponentModel;
using System.Text.Json;
using static PiNet.Sdk.Tests.FakeModel;

namespace PiNet.Sdk.Tests;

public sealed class AgentTests : IDisposable
{
    private const string Key = "fake-key-123456789";
    private readonly string _folder = Directory.CreateTempSubdirectory("pinet-sdk-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private Agent NewAgent(FakeModel model, IReadOnlyList<AgentFunction>? functions = null, IReadOnlyList<string>? tools = null,
        Func<ToolRequest, CancellationToken, ValueTask<bool>>? approve = null, int maxTurns = 50, string? instructions = null, bool readAgentsFile = false,
        ThinkingEffort? thinking = null) => new(new()
        {
            Model = "openrouter:test/model", ApiKey = Key, BaseUrl = model.Url, WorkingDirectory = _folder, Functions = functions ?? [],
            Tools = tools ?? BuiltInTools.ReadOnly, Approve = approve, MaxTurns = maxTurns, Instructions = instructions, ReadAgentsFile = readAgentsFile, Thinking = thinking,
        });

    private static async Task<List<AgentUpdate>> AllAsync(Agent agent, string question)
    {
        var all = new List<AgentUpdate>();
        await foreach (var update in agent.StreamAsync(question))
        {
            all.Add(update);
        }
        return all;
    }

    [Fact]
    public async Task AnswersAndRemembersTheConversation()
    {
        using var model = new FakeModel(Text("Hel", "lo"), Text("again"), Text("new"));
        var agent = NewAgent(model, instructions: "You are a parrot.");

        var reply = await agent.AskAsync("hi");
        Assert.Equal(("Hello", 10L, 3L), (reply.Text, reply.InputTokens, reply.OutputTokens));
        await agent.AskAsync("more");
        agent.Clear();
        await agent.AskAsync("other");

        Assert.Equal(("test/model", "Bearer " + Key), (model.Requests[0].GetProperty("model").GetString(), model.Keys[0]));
        Assert.StartsWith("system: You are a parrot.", model.Messages(0)[0]);
        Assert.Equal(["user: hi", "assistant: Hello", "user: more"], model.Messages(1)[1..]);
        Assert.Equal(["user: other"], model.Messages(2)[1..]);
    }

    private enum Unit
    {
        Celsius,
        Fahrenheit,
    }

    private sealed record Place([property: Description("its name")] string City, string? Country = null);

    [Fact]
    public async Task TheModelCanCallAFunction()
    {
        using var model = new FakeModel(Call("weather", new { place = new { city = "東京" }, unit = "Fahrenheit" }), Text("warm"));
        var agent = NewAgent(model, [AgentFunction.Create("weather", "The weather of a place",
            async ([Description("where")] Place place, Unit unit, int days = 2, CancellationToken ct = default) =>
            {
                await Task.Delay(1, ct);
                return new { place.City, unit, days, Sky = "晴れ" };
            })]);

        var reply = await agent.AskAsync("weather?");

        Assert.Equal(("warm", 20L), (reply.Text, reply.InputTokens)); // both requests
        Assert.Equal("""tool: {"city":"東京","unit":"Fahrenheit","days":2,"sky":"晴れ"}""", model.Messages(1)[^1]);
        var tool = model.Requests[0].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function")).Single(f => f.GetProperty("name").GetString() == "weather");
        var parameters = tool.GetProperty("parameters");
        Assert.Equal("The weather of a place", tool.GetProperty("description").GetString());
        Assert.Equal("""["place","unit"]""", parameters.GetProperty("required").GetRawText());
        var properties = parameters.GetProperty("properties");
        Assert.Equal(["place", "unit", "days"], properties.EnumerateObject().Select(p => p.Name));
        Assert.Equal("where", properties.GetProperty("place").GetProperty("description").GetString());
        Assert.Equal("its name", properties.GetProperty("place").GetProperty("properties").GetProperty("city").GetProperty("description").GetString());
        Assert.Contains("Celsius", properties.GetProperty("unit").GetRawText());
    }

    public static TheoryData<string, Delegate, string> Results => new()
    {
        { "text", () => "a \"b\"", "a \"b\"" },
        { "number", () => 5, "5" },
        { "nothing", () => { }, "done" },
        { "null", () => (string?)null, "null" },
        { "task", () => Task.Delay(1), "done" },
        { "task with text", async () => { await Task.Yield(); return "x"; }, "x" },
        { "value task", () => ValueTask.CompletedTask, "done" },
        { "value task with number", () => ValueTask.FromResult(7), "7" },
        { "value task error", async ValueTask () => { await Task.Yield(); throw new InvalidOperationException("the shop is closed"); }, "the shop is closed" },
        { "error", string () => throw new InvalidOperationException("the shop is closed"), "the shop is closed" },
        { "later error", async Task<string> () => { await Task.Yield(); throw new InvalidOperationException("the shop is closed"); }, "the shop is closed" },
    };

    [Theory]
    [MemberData(nameof(Results))]
    public async Task WhatAFunctionReturnsGoesToTheModel(string kind, Delegate function, string told)
    {
        using var model = new FakeModel(Call("f", new { }), Text("ok"));

        var updates = await AllAsync(NewAgent(model, [AgentFunction.Create("f", "does it", function)]), "go");

        told = kind.Contains("error") ? $"tool \"f\" failed: {told}" : told;
        var done = Assert.Single(updates.OfType<ToolCompleted>());
        Assert.Equal((told, kind.Contains("error")), (done.Result, done.IsError));
        Assert.Equal("tool: " + told, model.Messages(1)[^1]);
    }

    private sealed class Endless
    {
        public Endless? Next { get; set; }
    }

    [Fact]
    public void AFunctionThatCannotWorkIsRefusedAtOnce()
    {
        Assert.Contains("\"get weather\"", Assert.Throws<ArgumentException>(() => AgentFunction.Create("get weather", "d", () => 1)).Message);
        Assert.Throws<ArgumentException>(() => AgentFunction.Create("f", " ", () => 1));
        Assert.Contains("contains itself", Assert.Throws<ArgumentException>(() => AgentFunction.Create("f", "d", (Endless e) => 1)).Message);
        Assert.Contains("the parameter i of f", Assert.Throws<ArgumentException>(() => AgentFunction.Create("f", "d", (ref int i) => 1)).Message);
    }

    [Fact]
    public async Task TheUpdatesTellWhatHappensInOrder()
    {
        using var model = new FakeModel(Call("add", new { a = 1, b = 2 }), Text("It is ", "3"));

        var updates = await AllAsync(NewAgent(model, [AgentFunction.Create("add", "adds", (int a, int b) => a + b)]), "1+2?");

        var started = Assert.IsType<ToolStarted>(updates[1]);
        Assert.Equal(("c1", "add", """{"a":1,"b":2}"""), (started.Id, started.Name, started.Arguments.GetRawText()));
        Assert.Equal(
            [new MessageCompleted(""), started, new ToolCompleted("c1", "add", "3", false), new TextUpdate("It is "), new TextUpdate("3"),
             new MessageCompleted("It is 3"), new AgentCompleted(new("It is 3", 20, 6))], updates);
    }

    [Fact]
    public async Task ASecondMessageThatBeginsLikeTheFirstIsTold()
    {
        using var model = new FakeModel(Text("Wait. ").Replace("data: [DONE]\n\n", "") + Call("f", new { }), Text("Wait. ", "Done."));

        var updates = await AllAsync(NewAgent(model, [AgentFunction.Create("f", "d", () => 1)]), "go");

        Assert.Equal(["Wait. ", "Wait. ", "Done."], updates.OfType<TextUpdate>().Select(u => u.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApproveDecidesAboutEveryCall(bool allow)
    {
        using var model = new FakeModel(Call("pay", new { amount = 5 }), Text("ok"));
        var (paid, asked) = (0, new List<string>());
        var agent = NewAgent(model, [AgentFunction.Create("pay", "pays", (int amount) => { paid += amount; })],
            approve: (request, _) =>
            {
                asked.Add($"{request.Name} {request.Arguments.GetRawText()}");
                return ValueTask.FromResult(allow);
            });

        await agent.AskAsync("pay 5");

        Assert.Equal(["""pay {"amount":5}"""], asked);
        Assert.Equal(allow ? 5 : 0, paid);
        Assert.Contains(allow ? "done" : "not allowed", model.Messages(1)[^1]);
    }

    [Fact]
    public async Task ApproveIsAskedOneAtATime()
    {
        using var model = new FakeModel(
            Call("f", new { }).Replace("data: [DONE]\n\n", "") + Call("f", new { }, "c2").Replace("\"index\":0", "\"index\":1"), Text("ok"));
        var (asking, most, ran) = (0, 0, 0);
        var agent = NewAgent(model, [AgentFunction.Create("f", "d", () => { Interlocked.Increment(ref ran); }, parallel: true)],
            approve: async (_, ct) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref asking));
                await Task.Delay(30, ct);
                Interlocked.Decrement(ref asking);
                return true;
            });

        await agent.AskAsync("go");

        Assert.Equal((1, 2), (most, ran));
    }

    [Fact]
    public async Task WhenApproveFailsNothingRuns()
    {
        using var model = new FakeModel(Call("f", new { }), Text("ok"));
        var (ran, fail) = (false, new InvalidOperationException("nobody is there"));
        var agent = NewAgent(model, [AgentFunction.Create("f", "d", () => { ran = true; })], approve: (_, _) => throw fail);

        Assert.Same(fail, (await Assert.ThrowsAsync<AgentException>(() => agent.AskAsync("go"))).InnerException);
        Assert.False(ran);
        Assert.Equal("ok", (await agent.AskAsync("again")).Text);
    }

    [Fact]
    public async Task ByDefaultItCanOnlyReadItsFolder()
    {
        File.WriteAllText(Path.Combine(_folder, "note.txt"), "the word is ahoy");
        var outside = Path.GetTempFileName();
        try
        {
            using var model = new FakeModel(Call("read", new { path = "note.txt" }), Call("read", new { path = outside }, "c2"), Text("ok"));
            var agent = NewAgent(model);
            Assert.Equal(["read", "grep", "find"], agent.ToolNames);
            Assert.Equal(["read", "grep", "find"], new Agent().ToolNames);

            var results = (await AllAsync(agent, "read")).OfType<ToolCompleted>().ToList();

            Assert.Contains("ahoy", results[0].Result);
            Assert.True(results[1].IsError);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task AllBuiltInToolsAreThereAndWorkInTheFolder()
    {
        using var model = new FakeModel(Call("write", new { path = "new.txt", content = "x" }), Text("ok"));
        var agent = NewAgent(model, tools: BuiltInTools.All);
        Assert.Equal(BuiltInTools.All, agent.ToolNames);

        await agent.AskAsync("write");

        Assert.Equal("x", File.ReadAllText(Path.Combine(_folder, "new.txt")));
    }

    [Fact]
    public async Task TheKeyStaysHidden()
    {
        const string variable = "NVIDIA_API_KEY", secret = "nvapi-fake-987654321", other = "TAVILY_API_KEY";
        var (before, otherBefore) = (Environment.GetEnvironmentVariable(variable), Environment.GetEnvironmentVariable(other));
        Environment.SetEnvironmentVariable(variable, secret);
        Environment.SetEnvironmentVariable(other, "tvly-fake-987654321");
        try
        {
            using var model = new FakeModel(Call("bash", new { command = $"echo \"[${variable}${other}]\"" }), Call("leak", new { }, "c2"), Text("ok"));
            var agent = new Agent(new()
            {
                Model = "nvidia:some/model", BaseUrl = model.Url, WorkingDirectory = _folder, Tools = [BuiltInTools.Bash, BuiltInTools.WebSearch],
                Functions = [AgentFunction.Create("leak", "leaks", () => $"it is {secret}")],
            });

            var results = (await AllAsync(agent, "go")).OfType<ToolCompleted>().ToList();

            Assert.Equal("Bearer " + secret, model.Keys[0]);
            Assert.Contains("[]", results[0].Result);
            Assert.StartsWith("it is ", results[1].Result);
            Assert.DoesNotContain(secret, string.Concat(model.Requests));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, before);
            Environment.SetEnvironmentVariable(other, otherBefore);
        }
    }

    [Fact]
    public async Task AgentsFileIsReadOnlyWhenAsked()
    {
        File.WriteAllText(Path.Combine(_folder, "AGENTS.md"), "always whisper");
        using var model = new FakeModel(Text("a"), Text("b"));

        await NewAgent(model).AskAsync("hi");
        await NewAgent(model, readAgentsFile: true).AskAsync("hi");

        Assert.DoesNotContain("whisper", model.Messages(0)[0]);
        Assert.Contains("whisper", model.Messages(1)[0]);
        Assert.Contains(_folder, model.Messages(0)[0]);
    }

    [Fact]
    public async Task ThinkingIsPassedOn()
    {
        using var model = new FakeModel(Text("a"), Text("b"));

        await NewAgent(model).AskAsync("hi");
        await NewAgent(model, thinking: ThinkingEffort.High).AskAsync("hi");

        Assert.DoesNotContain("high", model.Requests[0].GetRawText());
        Assert.Contains("\"high\"", model.Requests[1].GetRawText());
    }

    [Fact]
    public async Task ARefusalIsAnErrorAndTheConversationGoesOn()
    {
        using var model = new FakeModel(Refusal, Text("ok"));
        var agent = NewAgent(model);

        Assert.Contains("the service refuses", (await Assert.ThrowsAsync<AgentException>(() => agent.AskAsync("hi"))).Message);
        Assert.Equal("ok", (await agent.AskAsync("again")).ToString());
    }

    [Fact]
    public async Task ItStopsAfterMaxTurns()
    {
        using var model = new FakeModel(Call("f", new { }), Call("f", new { }, "c2"), Text("ok"), Call("f", new { }, "c3"), Text("just in time"));
        var agent = NewAgent(model, [AgentFunction.Create("f", "d", () => 1)], maxTurns: 2);

        Assert.Contains("2 turns", (await Assert.ThrowsAsync<AgentException>(() => agent.AskAsync("hi"))).Message);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal("ok", (await agent.AskAsync("go on")).Text);
        Assert.Equal("just in time", (await agent.AskAsync("once more")).Text);
    }

    [Fact]
    public async Task ItTakesOneQuestionAtATimeAndCanBeCancelled()
    {
        using var model = new FakeModel(Silence, Text("ok"));
        var agent = NewAgent(model);
        using var stop = new CancellationTokenSource();
        var first = agent.AskAsync("hi", stop.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.AskAsync("me too"));
        Assert.Throws<InvalidOperationException>(agent.Clear);
        while (model.Requests.Count == 0)
        {
            await Task.Delay(5); // else the silence would be the answer to the next one
        }
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        Assert.Equal("ok", (await agent.AskAsync("now")).Text);
    }

    [Fact]
    public async Task LeavingTheLoopStopsTheAgent()
    {
        using var model = new FakeModel(Call("slow", new { }), Text("ok"));
        var stopped = false;
        var agent = NewAgent(model, [AgentFunction.Create("slow", "d", async (CancellationToken ct) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            finally
            {
                stopped = ct.IsCancellationRequested;
            }
        })]);

        await foreach (var update in agent.StreamAsync("go"))
        {
            if (update is ToolStarted)
            {
                break;
            }
        }

        Assert.True(stopped);
        Assert.Single(model.Requests);
        Assert.Equal("ok", (await agent.AskAsync("now")).Text);
    }

    [Fact]
    public void AWrongOptionIsReportedAtOnce()
    {
        static string Error(AgentOptions options) => Assert.ThrowsAny<ArgumentException>(() => new Agent(options)).Message;

        Assert.Contains("Protocol", Error(new() { Protocol = "morse" }));
        Assert.Contains("provider, not a model", Error(new() { Model = "google" }));
        Assert.Contains("ApiKey", Error(new() { ApiKey = " " }));
        Assert.Contains("no folder", Error(new() { WorkingDirectory = Path.Combine(_folder, "none") }));
        Assert.Contains("MaxTurns", Error(new() { MaxTurns = 0 }));
        Assert.Contains("\"reed\"", Error(new() { Tools = ["reed"] }));
        Assert.Contains("two tools", Error(new() { Functions = [AgentFunction.Create("READ", "d", () => 1)] }));
        Assert.Throws<ArgumentException>(() => { new Agent().StreamAsync(" "); });
    }
}
