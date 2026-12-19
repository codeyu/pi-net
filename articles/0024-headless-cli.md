# 第 24 篇：headless 运行模式与 pinet 命令

> 对应 pigo 提交：`59957c5` Add headless/stdio run mode and pigo CLI entry (#39) (#68)
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 59957c5
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/headless.go` | `src/PiNet.Agent/Headless.cs` | 非交互运行：print 和 stream-json 两种输出 |
| `cmd/pigo/main.go` | `src/PiNet.Cli/Program.cs` + `Cli.cs` | 命令行入口 `pinet` |
| `internal/agent/headless_test.go` | `tests/PiNet.Agent.Tests/HeadlessTests.cs` | 4 个移植 + 8 个新增 |
| （无） | `tests/PiNet.Agent.Tests/CliTests.cs` | CLI 测试（pigo 没有） |
| `docs/issue#0039.html` | `docs/issue-0039.html` | 实现笔记 |

**到这一篇为止，pi-net 第一次可以作为一个程序运行起来了：**

```powershell
pinet -p "读取 README 并总结"
```

前面 23 篇写的所有东西（工具、循环、transport、解码器、provider、凭据）都在这一条命令里串了起来。

## 2. 两种输出模式

| 模式 | 用法 | 输出 |
|------|------|------|
| Print | `pinet -p "..."` | 只输出最终的助手文字 |
| StreamJson | `pinet -p "..." --output-format stream-json` | 每个事件一行 JSON |

**Print** 适合在脚本里用：

```powershell
$summary = pinet -p "summarize CHANGELOG.md"
```

**StreamJson** 适合被另一个程序调用，比如编辑器插件、CI 流水线，一边运行一边读进度：

```text
{"type":"agent_start"}
{"type":"turn_start"}
{"type":"message_update","text":"I'll read"}
{"type":"tool_execution_start","toolCallId":"call_1","toolName":"read"}
{"type":"tool_execution_end","toolCallId":"call_1","toolName":"read","isError":false}
{"type":"turn_end","stopReason":"end_turn","text":"..."}
{"type":"agent_end","messageCount":3}
```

这种"每行一个 JSON 对象"的格式叫 **JSON Lines**（或 NDJSON）。好处是：消费者读一行解析一行，不用等整个输出结束；某一行坏了也不影响其他行。

## 3. 库不退出进程

一个重要的设计原则：

```csharp
// 库（PiNet.Agent）：只报告结果
public static async Task RunAsync(AgentContext agentContext, HeadlessConfig config, CancellationToken ct)
{
    ...
    if (lastAssistant?.StopReason == StopReasons.Error)
        throw new RunFailedException(...);
}

// CLI（PiNet.Cli）：决定退出码
try
{
    await Headless.RunAsync(agentContext, config, ct);
    return ExitOk;          // 0
}
catch (Exception e)
{
    await stderr.WriteLineAsync("pinet: " + e.Message);
    return ExitFailure;     // 1
}
```

如果库里直接调用 `Environment.Exit(1)`：

- **测试没法写**：测试进程会被直接结束
- **没法复用**：别的程序调用这个库时，可能只是想显示一条错误，而不是整个退出

所以库只负责报告结果（Go 返回 error，C# 抛异常），**"结果如何映射成退出码"只在最外面那一层薄壳里决定**。

退出码的约定：

| 退出码 | 含义 |
|-------|------|
| 0 | 成功 |
| 1 | 运行失败（模型报错、缺 key、被中止……） |
| 2 | 用法错误（没给 prompt、不认识的参数） |

shell 脚本可以根据退出码判断：`pinet -p "..." && echo ok`。

## 4. 白名单，而不是整体序列化

stream-json 的每一行，不是把事件对象整个序列化，而是**挑选**几个字段：

```csharp
case ToolExecutionStartEvent e:
    envelope["toolCallId"] = e.ToolCallId;
    envelope["toolName"] = e.ToolName;
    break;
```

`ToolExecutionStartEvent` 里其实还有 `Args`（工具参数），但它**不在白名单里**。为什么？

工具参数可能包含任何东西：文件内容、命令行、甚至用户粘贴进来的 key。stream-json 的输出会被写进日志、传给其他程序。**输出什么由白名单决定，而不是由"对象里恰好有什么"决定。** 以后有人给事件加了一个敏感字段，也不会自动泄漏出去。

测试 `StreamJsonEnvelopesCarryTheWhitelistedFields` 在工具参数里放了 `sk-should-not-leak`，确认它不会出现在输出里。实验 4 改成整体序列化事件，3 个测试失败。

白名单的另一个好处是**输出格式稳定**：内部的事件类型怎么改，只要白名单不变，消费者看到的格式就不变。

## 5. 输出写失败时，继续读完

```csharp
await foreach (var ev in stream.Events(CancellationToken.None))
{
    if (config.Mode == HeadlessMode.StreamJson && writeError is null)
    {
        try
        {
            await WriteEventJsonAsync(output, ev);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            writeError = e;     // 记下来，但不退出循环
        }
    }
    ...
}
if (writeError is not null)
{
    throw writeError;
}
```

什么时候写输出会失败？比如 `pinet ... | head -n 3`：`head` 读完三行就退出了，管道断开，后面再写就会报错（broken pipe）。

为什么写失败了还要把事件读完？因为第 18 篇的循环是一个**生产者**：它把事件放进一个缓冲区为 0 的流里，**必须有人读，它才能继续**。消费者一旦提前退出，生产者就会永远卡在 emit 上，后台任务泄漏。

所以停止写，但继续读，直到循环自己结束，最后再报告写错误。测试 `BrokenPipeStillDrainsTheRun` 用一个总是抛 `IOException` 的 writer，确认 provider 被调用了 2 次（循环跑完了），抛出的正是那个写错误。实验 1 改成写失败就立即退出，这个测试失败。

## 6. 移植时发现的问题：取消被当成了成功

第一版的 `CancelledRun` 测试失败了：**run 被取消了，`RunAsync` 却正常返回**。

原因：run 在还没收到任何助手消息时就被取消了，第 18 篇的循环带着"已有的消息"正常结束，而已有的消息是空的。没有助手消息，就没有 error 或 aborted 的停止原因，`RunAsync` 认为一切正常，CLI 以 0 退出。

pigo 为什么没有这个问题？它是这样读结果的：

```go
msgs, resErr := stream.Result(ctx)    // ctx 已经被取消了
```

Go 的 `Result(ctx)` 在 ctx 取消后会返回 `context.Canceled`，于是取消被当作失败。pi-net 读结果时传的是 `CancellationToken.None`，把这一层丢掉了。修复：

```csharp
cancellationToken.ThrowIfCancellationRequested();
var messages = await stream.ResultAsync(CancellationToken.None);
```

**"什么也没发生"和"被打断了"必须能区分开。** 脚本看到退出码 0，就会认为任务完成了。

## 7. 可测试的 CLI

pigo 的 `main.go` 没有测试。pi-net 把 CLI 拆成两部分：

```csharp
// Program.cs：只有两行，不测
Console.OutputEncoding = new UTF8Encoding(false);
return await CliApp.RunAsync(args, Console.Out, Console.Error, Directory.GetCurrentDirectory(), new CredentialStore());

// Cli.cs：所有逻辑，都可以测
internal static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string cwd, CredentialStore credentials, ...)
```

所有外部依赖（输出、工作目录、环境变量）都从参数传进来。测试传入 `StringWriter` 和一个**空环境**的 `CredentialStore`：

```csharp
private static CredentialStore NoKeys() => new(getEnvironmentVariable: _ => null);
```

这样就能写出这个测试：**缺 key 时退出码是 1**。它完全离线：provider 在构造请求之前就因为没有 key 而拒绝，不会碰网络，也不会读到你机器上真实的 key。第 12 篇让 `CredentialStore` 的环境变量读取可以注入，在这里派上了用场。

### 参数解析

Go 用标准库的 `flag` 包。C# 没有完全对应的东西（System.CommandLine 是第三方包，规则也不一样），所以按 Go `flag` 的规则手写了一个：

| 规则 | 例子 |
|------|------|
| `-name` 和 `--name` 等价 | `-p hi` = `--p hi` |
| 值用空格或 `=` | `--model x` = `--model=x` |
| 布尔 flag 不带值 | `--no-tools` |
| 遇到第一个非 flag 参数就停止 | `pinet --no-tools summarize -p` 的 prompt 是 `summarize -p` |
| `--` 之后全部是参数 | `pinet -- -p x` 的 prompt 是 `-p x` |

### 一个 C# 命名坑

CLI 的类原本叫 `Cli`，测试里写 `Cli.RunAsync(...)` 编译报错：

```text
error CS0234: 型または名前空間の名前 'RunAsync' が名前空間 'PiNet.Cli' に存在しません
```

测试的命名空间是 `PiNet.Agent.Tests`，编译器查找 `Cli` 时，会先在外层命名空间 `PiNet` 下找到**命名空间** `PiNet.Cli`，而不是那个类。所以把类改名为 `CliApp`。**类名不要和它所在的、或相邻的命名空间同名。**

## 8. 真实终端验证

pigo 的验收要求"在真实终端里运行"。不能用真实的 API key，所以我把 `OPENROUTER_API_KEY` 显式设为空来运行，全程离线：

```text
$ pinet
pinet: no prompt (use -p "..." or positional args)
exit=2

$ pinet --output-format xml -p hi
pinet: unknown --output-format "xml" (want text|stream-json)
exit=2

$ OPENROUTER_API_KEY= pinet --no-tools -p "hi"
pinet: agent run failed: openrouter: missing API key
exit=1

$ OPENROUTER_API_KEY= pinet --no-tools --output-format stream-json "hi"
{"type":"agent_start"}
{"type":"turn_start"}
{"type":"turn_end","stopReason":"error"}
{"type":"agent_end","messageCount":0}
pinet: agent run failed: openrouter: missing API key
exit=1
```

想真正跑一次，可以设置你自己的 key 再运行；或者装一个本地的 Ollama，不需要 key：

```powershell
dotnet run --project src/PiNet.Cli -- --model ollama/llama3 -p "list the files here"
```

注意最后那段 stream-json：错误消息没有 `message_start`/`message_end`，`messageCount` 是 0。这是第 18.1 篇的规则：run 的结果只记录真正进入上下文的消息，而构造请求失败时，错误消息没有进入上下文。headless 会退回去用 `turn_end` 里的消息，所以退出码和错误信息都是对的。

## 9. 测试

```bash
dotnet test
```

555 个测试全部通过（第 23 篇的 524 个 + 本篇 31 个）。

| 测试 | 验证什么 |
|------|---------|
| `PrintMode` / `StreamJson` / `ReportsFailure` / `NilWriter` | 移植自 pigo |
| `AbortedReplyIsAFailure` | provider 报告 aborted 时算失败 |
| `StreamJsonEnvelopesCarryTheWhitelistedFields` | 白名单字段，工具参数不泄漏 |
| `NonAsciiTextStaysReadable` | 中文不被转义成 `\uXXXX` |
| `PrintModeKeepsAnExistingTrailingNewline` / `EmptyAnswerPrintsNothing` | 换行处理 |
| `StreamJsonWritesNoFinalText` | stream-json 模式下每行都是 JSON |
| `CancelledRunIsNeverASuccess` | 取消不算成功 |
| `BrokenPipeStillDrainsTheRun` | 写失败后仍读完 |
| `CliTests`（19 个） | 参数解析、用法错误、缺 key、provider 选择、工具集、系统提示 |

## 10. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 写失败就立即退出 | `BrokenPipeStillDrainsTheRun` 失败 |
| 2 | Print 模式不补换行 | `PrintMode` 失败 |
| 3 | 去掉 aborted 分支 | 一开始没有测试覆盖，补了 `AbortedReplyIsAFailure` |
| 4 | 整体序列化事件 | 3 个测试失败 |
| 5 | 用默认的 JSON 编码器 | `NonAsciiTextStaysReadable` 失败 |
| 6 | 参数解析遇到位置参数不停 | 2 组失败 |
| 7 | 失败时也以 0 退出 | `MissingKeyFailsWithExitOneAndNoNetwork` 失败 |

都做过，代码都已恢复。

**实验 8（动手）：** 运行 `pinet --output-format stream-json "hi" | Select-Object -First 1`，观察 broken pipe 时程序的行为。

## 11. 自测题

**Q1.** 为什么库不直接调用 `Environment.Exit`？

<details><summary>参考答案</summary>

库里退出进程会让测试进程直接结束，也让别的调用者没法自己处理失败。库只报告结果，退出码只在 CLI 这层薄壳里决定。

</details>

**Q2.** stream-json 为什么用白名单挑字段？

<details><summary>参考答案</summary>

防止敏感内容（比如工具参数里的文件内容或 key）随事件对象一起输出；以后事件加了字段也不会自动泄漏；输出格式也不受内部类型变化的影响。

</details>

**Q3.** 输出写失败后，为什么还要继续读事件？

<details><summary>参考答案</summary>

循环是生产者，往一个缓冲区为 0 的流里 emit，必须有人读才能继续。消费者提前退出，生产者会永远卡住，后台任务泄漏。

</details>

**Q4.** pigo 为什么不会把取消当成成功，而 pi-net 的第一版会？

<details><summary>参考答案</summary>

pigo 用已取消的 ctx 调 Result(ctx)，会拿到 context.Canceled；pi-net 读结果时传的是 CancellationToken.None，丢掉了这一层。修复是读结果前先 ThrowIfCancellationRequested。

</details>

**Q5.** 缺 key 的 CLI 测试为什么不会碰网络、也不会读到真实的 key？

<details><summary>参考答案</summary>

测试传入一个读取环境变量总是返回 null 的 CredentialStore；provider 在构造请求之前就因为 key 为空抛出 ProviderConfigException，不会发出任何请求。

</details>

## 12. 掌握标准

- [ ] 能说出 print 和 stream-json 的用途和输出格式
- [ ] 能解释"库报告结果、CLI 决定退出码"的分工
- [ ] 能解释白名单 envelope 和"写失败继续读"的理由
- [ ] 能说出取消被当成成功的原因和修法
- [ ] 能解释怎样让 CLI 变得可测试
- [ ] 完成实验 1、8
- [ ] 自测题至少答对 4 道

## 13. 下一站预告

第 25 篇对应 pigo `b9548ff`：**系统提示组装与 AGENTS.md 注入**。现在 `CliApp.SystemPrompt` 只有一个最小版本（工作目录、操作系统、日期），下一篇会把它换成完整的组装逻辑。
