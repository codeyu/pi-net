// Tests for JSON-RPC over the standard streams (#116; Go:
// internal/jsonrpc/jsonrpc_test.go), with a real child process.

using System.Diagnostics;
using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public sealed class JsonRpcClientTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

    private static JsonRpcClient Start(string mode = "serve", int maxLine = 16 << 20, double grace = 5) =>
        JsonRpcClient.Start(new() { Command = JsonRpcTestProgram.Path, Args = [mode], MaxLine = maxLine, Grace = TimeSpan.FromSeconds(grace) });

    private static Task<JsonElement> Call(JsonRpcClient client, string method, object? parameters = null, CancellationToken ct = default) =>
        client.CallAsync(method, parameters, ct).WaitAsync(Soon);

    [Fact]
    public async Task ACallIsOneLineAndItsResultComesBack()
    {
        await using var client = Start();

        Assert.Equal("""{"jsonrpc":"2.0","id":1,"method":"line"}""", (await Call(client, "line")).GetString());
        Assert.Equal("""{"jsonrpc":"2.0","id":2,"method":"line","params":{"text":"一\n二"}}""", (await Call(client, "line", new { text = "一\n二" })).GetString());
        client.Notify("unknown", 1); // gets no number and no reply
        Assert.Contains("\"id\":3", (await Call(client, "line")).GetString());

        var big = string.Concat(Enumerable.Repeat("日本語😀", 80_000));
        Assert.Equal(big, (await Call(client, "echo", big)).GetString());
    }

    [Fact]
    public async Task ManyCallsAtOnceEachGetTheirOwnReply()
    {
        await using var client = Start();

        var held = Call(client, "hold");
        Assert.Equal("released", (await Call(client, "release")).GetString());
        Assert.Equal("held", (await held).GetString());

        var numbers = Enumerable.Range(0, 200).ToArray();
        var replies = await Task.WhenAll(numbers.Select(n => Task.Run(() => Call(client, "echo", n))));
        Assert.Equal(numbers, replies.Select(r => r.GetInt32()));
    }

    [Fact]
    public async Task AnErrorIsTheEndOfOneCallOnly()
    {
        await using var client = Start();

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => Call(client, "fail"));
        Assert.Equal((-32000, "boom (code -32000)"), (error.Code, error.Message));
        Assert.Contains("neither", (await Assert.ThrowsAsync<JsonRpcException>(() => Call(client, "nothing"))).Message);
        Assert.Equal(5, (await Call(client, "echo", 5)).GetInt32());
    }

    [Fact]
    public async Task AQuestionOfTheProgramIsNotTakenForItsReply()
    {
        // pigo: the call returns null, without an error.
        await using var client = Start();

        var reply = await Call(client, "ask");

        Assert.Equal("""{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"method not found: ping"}}""", reply.GetRawText());
    }

    [Fact]
    public async Task WhatIsNoReplyIsPassedOver()
    {
        await using var client = Start();

        Assert.Equal("right", (await Call(client, "chatter")).GetString());
    }

    [Fact]
    public async Task AProgramThatEndsSaysWhyToEveryCall()
    {
        await using var client = Start("crash");

        var calls = Enumerable.Range(0, 3).Select(_ => Call(client, "echo", 1)).ToList();
        foreach (var call in calls)
        {
            var message = (await Assert.ThrowsAsync<JsonRpcClosedException>(() => call)).Message;
            Assert.StartsWith($"\"{Path.GetFileName(JsonRpcTestProgram.Path)}\" has ended with code 3: xxx", message);
            Assert.EndsWith("config file missing", message);
            Assert.InRange(message.Length, 1500, 2100);
        }
        // Also to those that come later, at once.
        Assert.Contains("code 3", (await Assert.ThrowsAsync<JsonRpcClosedException>(() => Call(client, "echo", 1))).Message);
    }

    [Fact]
    public async Task TheReasonMayComeAfterTheEndOfTheOutput()
    {
        await using var client = Start("slow-crash");

        Assert.EndsWith("has ended with code 4: disk full", (await Assert.ThrowsAsync<JsonRpcClosedException>(() => Call(client, "x"))).Message);
    }

    [Fact]
    public async Task ACancelledCallReturnsAtOnceAndDisturbsNoOther()
    {
        await using var client = Start();
        using var cancel = new CancellationTokenSource();

        var held = Call(client, "hold", ct: cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);
        Assert.Equal(0, client.Waiting);
        Assert.Equal("released", (await Call(client, "release")).GetString()); // and then the late reply
        Assert.Equal(1, (await Call(client, "echo", 1)).GetInt32());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(client, "echo", 1, cancel.Token));
        Assert.Contains("\"id\":4", (await Call(client, "line")).GetString()); // that one was not even sent
    }

    [Fact]
    public async Task AProgramThatDoesNotReadHoldsNobodyUp()
    {
        // More than fits into the pipe. pigo waits until the program ends.
        var client = Start("deaf", grace: 0.2);
        using var cancel = new CancellationTokenSource(200);
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CallAsync("echo", new string('x', 1 << 20), cancel.Token));
        await client.DisposeAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task DisposeEndsTheProgramAndWhatItHasStarted()
    {
        var client = Start("stubborn", grace: 0.2);
        using var other = Process.GetProcessById((await Call(client, "x")).GetInt32());
        var waiting = Call(client, "x");

        await Task.WhenAll(client.DisposeAsync().AsTask(), client.DisposeAsync().AsTask()).WaitAsync(Soon);

        Assert.Contains("was closed", (await Assert.ThrowsAsync<JsonRpcClosedException>(() => waiting)).Message);
        await other.WaitForExitAsync().WaitAsync(Soon);
        await client.DisposeAsync();
        client.Notify("x", null); // does nothing
        Assert.Contains("was closed", (await Assert.ThrowsAsync<JsonRpcClosedException>(() => Call(client, "x"))).Message);
    }

    [Fact]
    public async Task AWellBehavedProgramEndsByItself()
    {
        var file = Path.GetTempFileName();
        var client = JsonRpcClient.Start(new()
        {
            Command = JsonRpcTestProgram.Path, Args = ["serve"], Grace = TimeSpan.FromSeconds(12),
            Environment = new Dictionary<string, string> { ["FAREWELL"] = file },
        });
        await Call(client, "echo", 1);
        var watch = Stopwatch.StartNew();

        await client.DisposeAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"{watch.Elapsed}");
        Assert.Equal("saved", File.ReadAllText(file)); // it had the time to finish
        File.Delete(file);
    }

    [Fact]
    public async Task AMessageWithoutAnEndEndsTheProgram()
    {
        await using var client = Start("flood", maxLine: 100_000);

        Assert.Contains("more than 100000 characters", (await Assert.ThrowsAsync<JsonRpcClosedException>(() => Call(client, "x"))).Message);
    }

    [Fact]
    public void AProgramThatIsNotThereIsAnError() =>
        Assert.Contains("cannot start \"no-such-program\"", Assert.Throws<InvalidOperationException>(() => JsonRpcClient.Start(new() { Command = "no-such-program" })).Message);

    [Fact]
    public void AProgramIsLookedForInPathOnly()
    {
        var here = Directory.CreateTempSubdirectory("pinet-path-").FullName;
        var (one, two) = (Directory.CreateDirectory(Path.Combine(here, "one")).FullName, Directory.CreateDirectory(Path.Combine(here, "two")).FullName);
        string Put(string dir, string name)
        {
            var file = Path.Combine(dir, name);
            File.WriteAllText(file, "");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            return file;
        }
        try
        {
            var ending = OperatingSystem.IsWindows() ? ".cmd" : "";
            Put(one, OperatingSystem.IsWindows() ? "tool" : "other"); // npm's script for other systems
            var file = Put(two, "tool" + ending);
            var path = string.Join(Path.PathSeparator, ".", "", one, two);
            Assert.Equal(file, ProgramPath.Find("tool", path));
            Assert.Equal(file, ProgramPath.Find("tool" + ending, path));
            Assert.Equal(file, ProgramPath.Find(Path.Combine(two, "tool"), null));
            Assert.Null(ProgramPath.Find("tool", one));
            Assert.Null(ProgramPath.Find("tool", null));
            Assert.Null(ProgramPath.Find("one", here)); // a folder

            // What lies in the folder pinet was started in does not count, not even with "." in PATH.
            var program = Path.GetFileName(JsonRpcTestProgram.Path);
            Assert.True(File.Exists(program));
            Assert.Null(ProgramPath.Find(program, "."));
        }
        finally
        {
            Directory.Delete(here, true);
        }
    }

    [Fact]
    public async Task AScriptGetsItsArgumentsAsTheyAre()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var dir = Directory.CreateTempSubdirectory("pinet a&b ").FullName;
        var script = Path.Combine(dir, "run.cmd");
        File.WriteAllText(script, $"@\"{JsonRpcTestProgram.Path}\" args %*\r\n");
        string[] args = ["a b", "x&echo y", "<|>^", "!PATH!", @"C:\", "", "日本"];
        try
        {
            await using (var client = JsonRpcClient.Start(new() { Command = script, Args = args, Grace = TimeSpan.FromSeconds(5) }))
            {
                Assert.Equal(args, (await Call(client, "x")).EnumerateArray().Select(a => a.GetString()));
            }
            foreach (var wrong in new[] { "a\"b", "%PATH%", "a\nb" })
            {
                Assert.Contains("cannot be given", Assert.Throws<InvalidOperationException>(() => JsonRpcClient.Start(new() { Command = script, Args = [wrong] })).Message);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task TheProgramInheritsNoSecretsButGetsWhatItIsGiven()
    {
        // Names of this test only: the variables belong to the whole process.
        Environment.SetEnvironmentVariable("PINETTEST_API_KEY", "a");
        Environment.SetEnvironmentVariable("PINETTEST_CHOSEN", "b");
        Environment.SetEnvironmentVariable("PINETTEST_PLAIN", "c");
        var dir = Directory.CreateTempSubdirectory("pinet-rpc-");
        try
        {
            var client = JsonRpcClient.Start(new()
            {
                Command = JsonRpcTestProgram.Path, Args = ["serve"], Dir = dir.FullName,
                HiddenEnvironment = ["PINETTEST_CHOSEN"], Environment = new Dictionary<string, string> { ["PINETTEST_TOKEN"] = "given" },
            });
            await using (client)
            {
                async Task<string?> Env(string name) => (await Call(client, "env", name)).GetString();
                Assert.Null(await Env("PINETTEST_API_KEY"));
                Assert.Null(await Env("PINETTEST_CHOSEN"));
                Assert.Equal("c", await Env("PINETTEST_PLAIN"));
                Assert.Equal("given", await Env("PINETTEST_TOKEN"));
                Assert.EndsWith(dir.Name, (await Call(client, "where")).GetString());
            }
        }
        finally
        {
            foreach (var name in new[] { "API_KEY", "CHOSEN", "PLAIN" })
            {
                Environment.SetEnvironmentVariable("PINETTEST_" + name, null);
            }
            dir.Delete();
        }
    }

    [Theory]
    [InlineData("OPENROUTER_API_KEY", true)]
    [InlineData("openai_key", true)]
    [InlineData("MYAPIKEY", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("GATEWAY_TOKEN_FILE", true)]
    [InlineData("SSH_PRIVATE_KEY_PATH", true)]
    [InlineData("PGPASSWORD", true)]
    [InlineData("MYSQL_PASSWD", true)]
    [InlineData("GPG_PASSPHRASE", true)]
    [InlineData("DB_PASS", true)]
    [InlineData("GITHUB_PAT", true)]
    [InlineData("NPM_AUTH", true)]
    [InlineData("GOOGLE_APPLICATION_CREDENTIALS", true)]
    [InlineData("PINET_HOME", true)]
    [InlineData("PATH", false)]
    [InlineData("HOME", false)]
    [InlineData("OLDPWD", false)]
    [InlineData("SSH_AUTH_SOCK", false)]
    [InlineData("KEYBOARD", false)]
    [InlineData("MY_PINET_X", false)]
    public void ASecretIsKnownByItsName(string name, bool secret) => Assert.Equal(secret, ChildEnvironment.IsSecret(name, "value"));

    [Theory]
    [InlineData("postgres://app:hunter2@db/x", true)]
    [InlineData("redis://:hunter2@db", true)]
    [InlineData("https://example.com:8080/a@b", false)]
    [InlineData("https://user@example.com", false)]
    [InlineData("http://localhost:3000", false)]
    [InlineData(null, false)]
    public void ASecretIsKnownByAPasswordInAnAddress(string? value, bool secret) => Assert.Equal(secret, ChildEnvironment.IsSecret("DATABASE_URL", value));
}
