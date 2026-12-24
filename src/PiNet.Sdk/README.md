# PiNet

在你自己的 .NET 程序里使用 AI agent：它回答问题，调用你的 C# 函数；你允许时，还能在一个文件夹里读写文件和运行命令。

支持 OpenRouter、Anthropic、OpenAI、Google Gemini、NVIDIA、Ollama 和兼容的服务。需要 .NET 10。

> 预览版：方法和设置还可能变化。

## 开始

```powershell
dotnet add package PiNet --prerelease
```

```csharp
using PiNet;

var agent = new Agent(new() { Model = "anthropic:claude-opus-5-6" });
Console.WriteLine(await agent.AskAsync("这个文件夹里的项目是做什么的？"));
Console.WriteLine(await agent.AskAsync("它有测试吗？")); // 记得上一个问题
```

key 从平常的环境变量读取，例如 `ANTHROPIC_API_KEY`；也可以用 `ApiKey` 传入。不写 `Model` 时使用 OpenRouter 的免费模型。

## 你的函数

```csharp
var agent = new Agent(new()
{
    Tools = BuiltInTools.None,
    Functions =
    [
        AgentFunction.Create("get_stock", "某种水果的库存数量",
            ([Description("水果的英文名")] string fruit) => stock.GetValueOrDefault(fruit)),
    ],
});
```

- 参数的 JSON Schema 从函数本身生成。有默认值的参数可以省略，`CancellationToken` 会自动传入。
- 可以是异步函数。返回值作为文字或 JSON 交给模型；抛出异常时，模型得到异常的消息，所以消息里不要写秘密。
- 参数是模型写的，不可信。请像检查网页表单一样检查它们。

## 内置工具

| `Tools` | 能做什么 |
|---|---|
| `BuiltInTools.ReadOnly`（默认） | 只能读取和搜索 `WorkingDirectory` 里的文件 |
| `BuiltInTools.None` | 什么都没有，只有你的函数 |
| `BuiltInTools.All` | 还能写文件、运行任何命令、访问网络 |

读到的内容会发送给模型的服务。能写或能运行命令时，请设置 `Approve`：

```csharp
Approve = async (call, ct) => await AskTheUserAsync($"{call.Name} {call.Arguments}", ct),
```

`Approve` 在每次调用之前执行，一次只问一个；返回 `false` 或抛出异常时，调用不执行。没有设置时，全部允许。文件夹的限制对 `bash` 无效：命令能做你的程序能做的一切。

## 显示过程

```csharp
await foreach (var update in agent.StreamAsync("…"))
{
    if (update is TextUpdate text) Console.Write(text.Text);
    if (update is ToolStarted tool) Console.WriteLine($"[{tool.Name}]");
}
```

最后一个总是 `AgentCompleted`，里面有回答和 token 数量。提前离开循环，agent 就停止。

## 要知道的

- 一个 `Agent` 是一段对话，一次只能回答一个问题。需要同时进行时，建立多个。
- 不能完成时抛出 `AgentException`，对话还在，可以接着问。`Clear()` 忘记全部对话。
- 一个问题最多请求模型 `MaxTurns` 次（默认 50）。
- 对话只在内存里。不读取 pinet 的 `config.toml`、技能和长期记忆；`AGENTS.md` 要用 `ReadAgentsFile` 打开。
