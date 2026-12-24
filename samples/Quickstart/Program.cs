// A small shop assistant: the model decides when to call the two functions, and the
// program asks before it lets an order through.
//
//   dotnet run --project samples/Quickstart -- [MODEL] [QUESTION]
//
// The key comes from the environment: OPENROUTER_API_KEY for the default model.

using System.ComponentModel;
using PiNet;

var stock = new Dictionary<string, int> { ["apple"] = 12, ["pear"] = 0, ["melon"] = 3 };

var agent = new Agent(new()
{
    Model = args.ElementAtOrDefault(0) ?? "openrouter/free",
    Instructions = "You are the assistant of a fruit shop. Answer in one or two short sentences.",
    Tools = BuiltInTools.None, // a shop has no business with files
    Functions =
    [
        AgentFunction.Create("get_stock", "How many pieces of a fruit are in stock",
            ([Description("singular, in English, such as apple")] string fruit) => stock.GetValueOrDefault(fruit)),
        AgentFunction.Create("order", "Orders fruit for the customer",
            (string fruit, int count) =>
            {
                if (count < 1 || stock.GetValueOrDefault(fruit) < count)
                {
                    throw new InvalidOperationException("not enough in stock"); // the model is told
                }
                stock[fruit] -= count;
                return new { fruit, count, left = stock[fruit] };
            }),
    ],
    Approve = (call, _) =>
    {
        if (call.Name != "order")
        {
            return ValueTask.FromResult(true);
        }
        Console.Write($"\n{call.Name} {call.Arguments} - all right? [y/N] ");
        return ValueTask.FromResult(Console.ReadLine() is "y" or "Y");
    },
});

try
{
    await foreach (var update in agent.StreamAsync(args.ElementAtOrDefault(1) ?? "Do you have melons and pears? If there are melons, order 2."))
    {
        switch (update)
        {
            case TextUpdate text:
                Console.Write(text.Text);
                break;
            case ToolCompleted tool:
                Console.WriteLine($"[{tool.Name}: {tool.Result}]");
                break;
            case AgentCompleted done:
                Console.WriteLine($"\n({done.Reply.InputTokens} tokens in, {done.Reply.OutputTokens} out)");
                break;
        }
    }
}
catch (AgentException e)
{
    Console.Error.WriteLine(e.Message);
    Environment.ExitCode = 1;
}
