// The other side of JsonRpcClientTests: started as a program, this test project
// is a JSON-RPC server with the bad habits real ones have (Go's TestMain does the
// same). It writes its messages by hand, so that it shares no mistake with the
// client.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PiNet.AgentTool.Tests;

internal static class JsonRpcTestProgram
{
    internal static readonly string Path = System.IO.Path.Combine(
        AppContext.BaseDirectory, "PiNet.AgentTool.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private static readonly Stream Out = Console.OpenStandardOutput();

    private static void Say(string line)
    {
        lock (Out)
        {
            Out.Write(Encoding.UTF8.GetBytes(line + "\n"));
            Out.Flush();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int which);

    private static void CloseOutput() => new SafeFileHandle(OperatingSystem.IsWindows() ? GetStdHandle(-11) : 1, ownsHandle: true).Dispose();

    public static int Main(string[] args)
    {
        var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        switch (args.FirstOrDefault())
        {
            case "serve":
                Serve(input);
                if (Environment.GetEnvironmentVariable("FAREWELL") is { } file)
                {
                    Thread.Sleep(150);
                    File.WriteAllText(file, "saved");
                }
                return 0;
            case "mcp":
                Mcp(input, args[1..]);
                return 0;
            case "args":
                input.ReadLine();
                Say($$"""{"id":1,"result":{{JsonSerializer.Serialize(args[1..])}}}""");
                return 0;
            case "crash":
                input.ReadLine();
                Console.Error.WriteLine(new string('x', 5000) + "\nconfig file missing");
                return 3;
            case "slow-crash": // its output ends before it has said why
                CloseOutput();
                Thread.Sleep(150);
                Console.Error.WriteLine("disk full");
                return 4;
            case "deaf": // reads nothing
                Thread.Sleep(30_000);
                return 0;
            case "stubborn": // goes on when its input ends, and has started another program
                using (var child = Process.Start(new ProcessStartInfo(Path, ["deaf"]) { UseShellExecute = false })!)
                {
                    Say($$"""{"id":1,"result":{{child.Id}}}""");
                    Thread.Sleep(30_000);
                }
                return 0;
            case "flood": // one message without an end
                var block = new string('x', 10_000);
                try
                {
                    while (true)
                    {
                        Out.Write(Encoding.UTF8.GetBytes(block));
                    }
                }
                catch (IOException)
                {
                }
                return 0;
        }
        return 1;
    }

    // An MCP server. ways: "new" speaks the version of 2026, "old" those before it; "silent",
    // "fragile" (ends), "late" (starts slowly) and "future" (speaks neither) say how.
    private static void Mcp(StreamReader input, string[] ways)
    {
        bool Is(string way) => ways.Contains(way);
        var log = Environment.GetEnvironmentVariable("MCP_LOG");
        void Log(string text)
        {
            // Several servers can share a log, and on Windows only one can have it open.
            for (var tries = 0; log is not null; tries++)
            {
                try
                {
                    File.AppendAllText(log, text + "\n");
                    return;
                }
                catch (IOException) when (tries < 500)
                {
                    Thread.Sleep(2);
                }
            }
        }
        Log("start");
        Thread.Sleep(Is("late") ? 700 : 0);
        while (input.ReadLine() is { } line)
        {
            Log(line);
            var message = JsonDocument.Parse(line).RootElement;
            var id = message.TryGetProperty("id", out var i) ? i.GetRawText() : null;
            var method = message.TryGetProperty("method", out var m) ? m.GetString() : null;
            void Result(string result) => Say("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":" + result + "}");
            void Error(int code, string data = "{}") => Say("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":" + code + ",\"message\":\"no\",\"data\":" + data + "}}");
            void Text(string text) => Result("""{"resultType":"complete","content":[{"type":"text","text":""" + JsonSerializer.Serialize(text) + "}]}");
            var parameters = message.TryGetProperty("params", out var p) ? p : default;
            if (id is null || method is null)
            {
                continue;
            }
            if (method == "server/discover")
            {
                if (Is("future"))
                {
                    Error(-32022, """{"supported":["2030-01-01"],"requested":"2026-07-28"}""");
                }
                else if (Is("future-list"))
                {
                    Result("""{"supportedVersions":["2030-01-01"],"capabilities":{}}""");
                }
                else if (Is("new"))
                {
                    Result("""{"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}}}""");
                }
                else if (Is("fragile"))
                {
                    return;
                }
                else if (!Is("silent"))
                {
                    Error(-32602);
                }
                continue;
            }
            if (method == "initialize")
            {
                if (Is("new"))
                {
                    if (!Is("mute"))
                    {
                        Error(-32601);
                    }
                }
                else
                {
                    Result("""{"protocolVersion":""" + (Is("ancient") ? "\"2023-01-01\"" : "\"2025-03-26\"") + ""","capabilities":{"tools":{}},"serverInfo":{"name":"t","version":"1"}}""");
                }
                continue;
            }
            if (Is("new") && parameters.GetProperty("_meta").GetProperty("io.modelcontextprotocol/protocolVersion").GetString() != "2026-07-28")
            {
                Error(-32602);
                continue;
            }
            if (method == "tools/list")
            {
                if (Is("endless"))
                {
                    Result("""{"tools":[],"nextCursor":"more"}""");
                }
                else if (Is("no-list"))
                {
                    Result("{}");
                }
                else if (!parameters.TryGetProperty("cursor", out _))
                {
                    Result("""
                        {"tools":[{"name":"echo","description":"says it again","inputSchema":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}},
                        {"name":"files.list","title":"Lists files"},{"name":"files_list"},{"description":"nameless"},
                        {"name":"broken","inputSchema":{"type":17}}],"nextCursor":""}
                        """.ReplaceLineEndings(""));
                }
                else
                {
                    Result("{\"tools\":[" + string.Join(',', new[] { "parts", "data", "nothing", "fail", "ask", "odd", "die", "sleep", "ping", "env", "a_tool_with_a_name_that_is_much_longer_than_the_models_take" }.Select(n => $"{{\"name\":\"{n}\"}}")) + "]}");
                }
                continue;
            }
            switch (parameters.GetProperty("name").GetString())
            {
                case "echo":
                    Text(parameters.GetProperty("arguments").GetProperty("text").GetString()!);
                    break;
                case "files.list":
                    Text(parameters.GetProperty("arguments").GetRawText());
                    break;
                case "parts":
                    Result("""
                        {"content":[{"type":"text","text":"one"},{"type":"image","data":"AAAA","mimeType":"image/png"},{"type":"audio","data":"AAAAAAAA"},
                        {"type":"resource_link","uri":"file:///a","name":"a","description":"about a"},{"type":"resource","resource":{"uri":"file:///b","text":"text of b"}},
                        {"type":"resource","resource":{"uri":"file:///c","mimeType":"x/y","blob":"AAAA"}},{"type":"new"}],"structuredContent":{"a":1}}
                        """.ReplaceLineEndings(""));
                    break;
                case "data":
                    Result("""{"content":[],"structuredContent":{"a":1}}""");
                    break;
                case "nothing":
                    Result("""{"content":[]}""");
                    break;
                case "fail":
                    Result("""{"content":[{"type":"text","text":"disk full"}],"isError":true}""");
                    break;
                case "ask":
                    Result("""{"resultType":"input_required","inputRequests":{}}""");
                    break;
                case "odd":
                    Result("""{"resultType":"odd"}""");
                    break;
                case "die":
                    Console.Error.WriteLine("out of memory");
                    Environment.Exit(5);
                    break;
                case "ping":
                    Say("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
                    Text(input.ReadLine()!);
                    break;
                case "env":
                    Text($"{Environment.GetEnvironmentVariable("PINETTEST_MCP_CHOSEN")}|{Environment.GetEnvironmentVariable("PLAIN")}|{Environment.CurrentDirectory}");
                    break;
            }
        }
    }

    private static void Serve(StreamReader input)
    {
        string? held = null;
        while (input.ReadLine() is { } line)
        {
            var message = JsonDocument.Parse(line).RootElement;
            var id = message.TryGetProperty("id", out var i) ? i.GetRawText() : null;
            string Reply(string result) => $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""";
            switch (message.TryGetProperty("method", out var method) ? method.GetString() : null)
            {
                case "line": // what exactly was sent
                    Say(Reply(JsonSerializer.Serialize(line)));
                    break;
                case "echo":
                    Say(Reply(message.GetProperty("params").GetRawText()));
                    break;
                case "env":
                    Say(Reply(JsonSerializer.Serialize(Environment.GetEnvironmentVariable(message.GetProperty("params").GetString()!))));
                    break;
                case "where":
                    Say(Reply(JsonSerializer.Serialize(Environment.CurrentDirectory)));
                    break;
                case "fail":
                    Say("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32000,\"message\":\"boom\"}}");
                    break;
                case "hold": // answered after the next call
                    held = Reply("\"held\"");
                    break;
                case "release":
                    Say(Reply("\"released\""));
                    Say(held!);
                    break;
                case "ask": // asks something with the number of the call it is about to answer
                    Say($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
                    var answer = input.ReadLine()!;
                    Say(Reply(answer));
                    break;
                case "chatter":
                    Say("Listening on stdio...");
                    Say("");
                    Say("[1]");
                    Say("{\"jsonrpc\":\"2.0\",\"method\":\"log\",\"params\":\"a notification\"}");
                    Say("{\"jsonrpc\":\"2.0\",\"id\":99,\"result\":1}");
                    Say("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":\"wrong\"}");
                    Say("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{}}");
                    Say(Reply("\"right\""));
                    break;
                case "nothing":
                    Say($$"""{"jsonrpc":"2.0","id":{{id}} }""");
                    break;
            }
        }
    }
}
