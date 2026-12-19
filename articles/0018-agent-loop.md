# 第 18 篇：两层的 Agent 循环

> 对应 pigo 提交：`d879f9b` Implement two-layer agent loop runLoop (#23) (#62)
> 对应 pi-net 提交：本篇
> 预计学习时间：3 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat d879f9b
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/loop.go` | `src/PiNet.Agent/AgentLoop.cs` | 两层循环、四个钩子、两个入口 |
| `internal/agent/loop_test.go` | `tests/PiNet.Agent.Tests/AgentLoopTests.cs` | 11 个移植 + 8 个新增 |
| `docs/issue#0023.html` | `docs/issue-0023.html` | 实现笔记 |
| （无） | `LoopConfig.Clone()`、`LoopEventStream` 别名 | C# 适配 |

到现在为止，我们分别写好了：

- 第 6 篇：`EventStream`，生产者推事件、消费者读事件
- 第 7 篇：`StreamAssistantResponseAsync`，跑**一次**模型回复
- 第 4、5 篇：`ExecuteToolCallAsync` / `ExecuteToolCallsAsync`，执行**一批**工具调用
- 第 10～16 篇：具体的工具

但它们还是零件。**这一篇把零件组装成 Agent。** 整个 Agent 的"心脏"就是下面这个循环：

```text
用户："帮我把 README 里的错别字改掉"
  ┌─→ 模型：我要 read README.md               ← turn 1
  │   执行 read，把文件内容交给模型
  ├─→ 模型：我要 edit README.md 第 3 行       ← turn 2
  │   执行 edit，把结果交给模型
  └─→ 模型：改好了，一共 2 处。（没有工具调用）← turn 3，内层循环结束
```

模型每说一次话叫一个 **turn**。只要模型还在要工具，就一直循环；模型不要工具了，这一轮任务就结束了。

## 2. 两层循环

```csharp
while (true)          // 外层：后续消息（follow-up）
{
    while (true)      // 内层：一个 turn 接一个 turn
    {
        流式获取模型回复;
        if (没有工具调用) break;
        执行工具，把结果加入上下文;
    }
    if (有后续消息) { 加入上下文; continue; }
    return;
}
```

**内层**就是上面那个例子：工具调用 → 结果回灌 → 再问模型，直到模型不要工具。

**外层**处理"任务做完之后又来了新消息"。比如用户在 Agent 工作时又打了一句"顺便把 LICENSE 的年份也改了"，UI 先把它排进队列；内层循环结束后，`GetFollowUpMessages` 把它取出来，Agent 接着干，**不用结束这次运行再开一次**。

## 3. 四个钩子

| 钩子 | 什么时候调用 | 用途举例 |
|------|------------|---------|
| `GetSteeringMessages` | 每个**执行过工具**的 turn 结束后 | 用户中途插话："别改那个文件！" |
| `PrepareNextTurn` | 每个 turn 结束后 | 上下文太长时裁剪；切换模型 |
| `ShouldStopAfterTurn` | 每个 turn 结束后 | 达到 turn 上限就停 |
| `GetFollowUpMessages` | 内层循环结束后 | 排队的新任务 |

steering（"转向"）和 follow-up（"后续"）的区别：**steering 插在当前任务中间**，模型下一个 turn 就能看到；**follow-up 等当前任务做完**才处理。

三个 turn 级钩子的顺序固定，pigo 把它们收进一个函数：

```csharp
private static async Task<bool> AfterTurnAsync(...)
{
    if (hadToolExecution && config.GetSteeringMessages is not null
        && await config.GetSteeringMessages(ct) is { Count: > 0 } steering)
        agentContext.Messages.AddRange(steering);
    if (config.PrepareNextTurn is not null && await config.PrepareNextTurn(agentContext, ct) is { } update)
        ApplyTurnUpdate(agentContext, loop, update);
    return config.ShouldStopAfterTurn is not null && await config.ShouldStopAfterTurn(agentContext, ct);
}
```

内层循环里有三处 turn 结束的分支，都调用这一个函数。如果每个分支各写一遍，迟早有一处顺序写错。测试 `HooksRunInOrderAfterEachTurn` 记录每次调用，断言顺序是：

```text
steer, prepare, stop?,   ← turn 1（执行了工具）
prepare, stop?,          ← turn 2（纯文本，不拉 steering）
follow-up                ← 内层结束
```

实验 5 把 `ShouldStopAfterTurn` 挪到 `PrepareNextTurn` 前面，这个测试失败。

`is { Count: > 0 } steering` 是**属性模式**：一句话完成"不是 null、Count 大于 0、赋值给变量"三件事。钩子返回 null 或空列表都当作"没有"。

### 3.1 钩子为什么是异步的

Go 版的钩子是普通函数，C# 版返回 `ValueTask`：

```csharp
public Func<CancellationToken, ValueTask<IReadOnlyList<AgentMessage>>>? GetSteeringMessages { get; init; }
```

和第 17 篇的 `PromptApprover` 一样的理由：钩子可能要等 UI、读文件、调用网络。Go 里阻塞一个 goroutine 几乎没有代价；C# 里同步等待会占住一个线程池线程。pi 原版（TypeScript）的钩子本来就返回 Promise。

## 4. 特殊的停止原因

模型回复有一个 `StopReason`：

| StopReason | 意思 | 循环怎么做 |
|-----------|------|-----------|
| `end_turn` | 正常说完 | 看有没有工具调用 |
| `tool_use` | 要调用工具 | 执行工具 |
| `length` | 达到输出 token 上限，**被截断** | 所有工具调用都返回错误，让模型重发 |
| `error` | 请求失败 | 立即结束 |
| `aborted` | 被取消 | 立即结束 |

**为什么被截断时不执行工具？** 截断可能发生在工具参数的中间。比如 write 工具的 `content` 只写了一半，执行它就会写出一个残缺的文件。所以每个工具调用都返回一条错误：

```text
The previous response was truncated because it hit the output token limit,
so this tool call was not executed. Please send a shorter response and retry.
```

模型看到后会换个方式（比如分几次写）重试。

**为什么出错就结束，而不是重试？** 重试策略（等多久、重试几次、哪些错误值得重试）属于更上层。循环只负责如实报告。

## 5. 两个入口

```csharp
internal static LoopEventStream Start(AgentContext agentContext, RunConfig config, CancellationToken ct = default)
{
    var stream = new LoopEventStream(config.EventBuffer);
    _ = Task.Run(() => RunLoopAsync(agentContext, config, stream, ct), CancellationToken.None);
    return stream;
}
```

`Start` **立即返回**一个事件流，循环在后台任务里跑（Go 是 `go runLoop(...)`）。调用方这样用：

```csharp
var stream = AgentLoop.Start(ctx, config);
await foreach (var ev in stream.Events())
    Render(ev);                      // 一边跑一边显示
var newMessages = await stream.ResultAsync();
```

`LoopEventStream` 是一个类型别名，写在 csproj 里：

```xml
<Using Include="PiNet.Agent.EventStream&lt;PiNet.Agent.AgentEvent, System.Collections.Generic.IReadOnlyList&lt;PiNet.Agent.Message&gt;&gt;" Alias="LoopEventStream" />
```

注意右边不能用 `AgentMessage`：**using 别名的右边不能引用另一个别名**，所以要写全名 `PiNet.Agent.Message`。

`Continue` 从已有的上下文继续（比如程序重启后恢复会话）。如果最后一条是 assistant 消息，就没有东西可以"回应"，直接返回一个带错误的空流：

```csharp
if (agentContext.Messages is [.., AssistantMessage])
```

这是**列表模式**：`..` 匹配任意个元素，最后一个必须是 `AssistantMessage`。空列表不匹配，所以不会越界。

### 5.1 运行结果：只包含这次新增的消息

```csharp
var startIdx = agentContext.Messages.Count;
...
List<AgentMessage> NewMessages() =>
    agentContext.Messages.Count <= startIdx ? [] : agentContext.Messages[startIdx..];
```

`Continue` 时上下文里可能已经有几百条历史，结果只应该包含这次运行产生的。`List<T>` 的范围索引 `[startIdx..]` 返回一个**新列表**（.NET 8 起的 `List.Slice`），和 Go 的 `copy` 一样，之后上下文再变也不影响它。

这个做法有一个问题，第 9 节会讲。

## 6. C# 版本必须多做的两件事

### 6.1 按值传递 vs 按引用共享

`PrepareNextTurn` 可以换模型：

```csharp
if (update.Model is not null)
    loop.Model = update.Model;
```

Go 的 `runLoop(ctx, agentCtx, cfg RunConfig, ...)` 是**按值传递**：`cfg` 是调用方配置的一份副本，改它不影响调用方。

C# 的 `LoopConfig` 是 **class**，传来传去都是同一个对象。如果直接改 `config.Loop.Model`，调用方的配置就被改了，**下一次运行会从被换过的模型开始**，而调用方完全不知道。

所以运行开始时先复制一份：

```csharp
internal LoopConfig Clone() => (LoopConfig)MemberwiseClone();
...
var loop = config.Loop.Clone();
```

`MemberwiseClone` 是 `object` 上的受保护方法，做**浅拷贝**：复制所有字段的值；引用类型的字段（比如 `Stream` 委托）复制的是引用。这里只改 `Model` 和 `ThinkingLevel` 这两个值，浅拷贝就够了。

实验 1 去掉 `Clone()`，`CallerConfigIsNotChanged` 失败。

**这是 Go → C# 移植中最容易漏的一类问题**：Go 代码里看不出"这里有一次复制"，它藏在"参数是结构体、不是指针"这个细节里。

### 6.2 后台任务的异常没人接

Go 里如果钩子 panic，整个进程崩溃，问题很明显。

C# 里 `Task.Run` 中抛出的异常只会让那个 Task 失败。我们用 `_ =` 丢弃了这个 Task，**没有人 await 它，异常就悄悄消失了**。而 `stream.Close()` 永远不会被调用，消费者的 `await foreach` 就永远等下去。

实验 2 去掉兜底，测试 `HookExceptionFaultsTheStream` 一直卡住，直到测试里设置的 10 秒超时才失败。在真实的 Agent 里，就是界面卡死，没有任何错误信息。

```csharp
try
{
    await RunTurnsAsync(agentContext, config, loop, emit, ct);
}
catch (OperationCanceledException) when (ct.IsCancellationRequested)
{
    // 被取消：和 Go 一样，用已有的消息结束
}
catch (Exception e)
{
    stream.SetError(e);   // ResultAsync 会抛出这个异常
    stream.Close();
    return;
}
```

**规则：fire-and-forget 的任务，必须自己处理所有异常。**

### 6.3 用异常代替 Go 的错误检查

Go 版的循环里，每次 `emit` 都要检查：

```go
if err := emit(TurnStartEvent{}); err != nil {
    finish()
    return
}
```

一共十几处。C# 的 `EmitAsync` 在取消时抛 `OperationCanceledException`，所以循环体可以直接写 `await emit(...)`，取消由外层统一捕获。我把循环体拆成 `RunTurnsAsync`，里面的 `return` 就等于 Go 的 `finish(); return`。控制流和 pigo 一一对应，代码短了很多。

## 7. 取消

用户按 Esc 时，令牌被取消：

1. 正在进行的模型请求或工具执行收到取消
2. 下一次 `emit` 抛出 `OperationCanceledException`
3. 外层捕获，尝试发 `agent_end`（令牌已取消，也会失败，被丢弃）
4. `SetResult(已产生的消息)`，关闭流

所以取消后**没有 agent_end 事件，但结果里有已经产生的消息**。这和 Go 一样。测试 `CancellationEndsTheRunWithWhatItHas` 让一个工具无限等待，取消后验证这两点。

## 8. 测试

```bash
dotnet test
```

369 个测试全部通过（第 17.1 篇的 350 个 + 本篇 19 个）。

测试用 `ScriptedStream` 代替真实的模型：按顺序返回预先写好的回复，可以选择记录每次请求的模型和上下文。这样就能精确控制"第一次要工具、第二次说完"。

| 新增的测试 | 验证什么 |
|-----------|---------|
| `CallerConfigIsNotChanged` | 换模型不影响调用方的配置 |
| `PrepareNextTurnSwapsContext` | 换系统提示词和工具集 |
| `SteeringIsNotPulledAfterATextOnlyTurn` | 纯文本 turn 后不拉 steering |
| `HooksRunInOrderAfterEachTurn` | 钩子的调用顺序 |
| `TurnEndCarriesToolResults` | turn_end 事件带上工具结果 |
| `AgentEndCarriesTheRunsMessages` | agent_end 的消息等于运行结果，不含运行前的 |
| `HookExceptionFaultsTheStream` | 钩子出错时流被关闭，错误被报告 |
| `CancellationEndsTheRunWithWhatItHas` | 取消后没有 agent_end，但有结果 |

另外 `SteeringInjected` 比 pigo 的版本更严：pigo 只检查 steering 消息进了上下文，这里还检查它出现在**第二次请求**里，紧跟在工具结果后面。

## 9. pigo 的问题（下一篇 18.1 修复）

我写了临时测试，确认了两个行为。

**问题一：裁剪上下文后，运行结果变成空的。** `PrepareNextTurn` 最常见的用途就是上下文太长时裁剪。临时测试：上下文有 6 条历史，第一个 turn 后裁剪成最后 2 条：

```text
PROBE A count=0 []
```

应该是 3 条（assistant、toolResult、assistant），实际是 **0 条**。原因是结果用下标 `Messages[startIdx..]` 计算：裁剪后列表只剩 3 条，比 `startIdx`（6）还短，就返回了空列表。`agent_end` 事件带的消息也是空的。依赖运行结果保存会话的上层代码，会丢掉这次运行的全部内容。

pi 原版在循环里单独维护一个"新消息"列表，每产生一条就加进去，不依赖下标。18.1 按这个思路修。

**问题二：被截断的纯文本回复会再请求一次。** `length` 分支总是 `continue`，没有工具调用时也一样：

```text
B turns=2 lastRoleOf2ndRequest=assistant
```

第二次请求的最后一条是 assistant 消息。Anthropic 会把它当作"预填充"，从截断处接着写；但有些提供商会拒绝这种请求。我无法离线确认 pi 原版的行为，先按 pigo 移植，记在实现笔记的 Open Questions 里。

## 10. 动手实验

**实验 1：不克隆配置。** 把 `config.Loop.Clone()` 改成 `config.Loop`，看 `CallerConfigIsNotChanged`。

**实验 2：去掉兜底。** 给 `catch (Exception e)` 加上 `when (false)`。注意测试要等多久才失败。

**实验 3：总是拉 steering。** 去掉 `hadToolExecution &&`：`SteeringIsNotPulledAfterATextOnlyTurn` 和 `HooksRunInOrderAfterEachTurn` 失败。

**实验 4：不回灌工具结果。** 删掉 `agentContext.Messages.AddRange(results);`：`InnerLoopFeedsToolResults` 和 `SteeringInjected` 失败。想一想：真实的模型收到一个没有工具结果的工具调用，会怎样？

**实验 5：钩子顺序。** 把 `ShouldStopAfterTurn` 放到 `PrepareNextTurn` 前面。

**实验 6：自己复现第 9 节。** 写一个临时测试：`PrepareNextTurn` 返回 `new TurnUpdate { Messages = ctx.Messages[^2..] }`，打印运行结果的条数。

以上实验我都做过（实验 6 就是第 9 节的临时测试），结果和描述一致，代码都已恢复。

## 11. 自测题

**Q1.** 内层循环和外层循环分别在什么时候结束？

<details><summary>参考答案</summary>

内层：模型回复里没有工具调用（自然结束），或者遇到 error/aborted、全部工具要求终止、ShouldStopAfterTurn 返回 true（后三种直接结束整个运行）。外层：内层结束后 GetFollowUpMessages 没有返回消息。

</details>

**Q2.** steering 和 follow-up 有什么区别？

<details><summary>参考答案</summary>

steering 在执行过工具的 turn 结束后拉取，插在当前任务中间，模型下一个 turn 就看到；follow-up 在内层循环结束（当前任务做完）后拉取，作为新的输入开始下一段内层循环。

</details>

**Q3.** 模型回复被截断（length）时，为什么不执行它的工具调用？

<details><summary>参考答案</summary>

截断可能发生在工具参数中间，参数不完整（比如 write 的内容只有一半），执行会造成错误的结果。所以给每个工具调用返回错误，让模型用更短的回复重试。

</details>

**Q4.** 为什么 C# 版要在运行开始时克隆 LoopConfig，Go 版不需要？

<details><summary>参考答案</summary>

Go 的 runLoop 按值接收 RunConfig 结构体，本身就是一份副本，换模型不影响调用方。C# 的 LoopConfig 是类，按引用共享，直接修改会改掉调用方的配置，下一次运行就会用被换过的模型。

</details>

**Q5.** 如果没有 `catch (Exception e)`，钩子抛异常会发生什么？

<details><summary>参考答案</summary>

异常让 Task.Run 的任务失败，但没人 await 这个任务，异常被吞掉；stream.Close() 永远不会调用，消费者的 await foreach 永远等下去，界面卡死且没有错误信息。fire-and-forget 的任务必须自己处理所有异常。

</details>

**Q6.** 用户取消后，消费者会看到什么？

<details><summary>参考答案</summary>

事件流结束，没有 agent_end 事件（取消后发不出去），ResultAsync 返回已经产生的消息。

</details>

**Q7.** 为什么 `PrepareNextTurn` 裁剪上下文后，运行结果会变成空的？

<details><summary>参考答案</summary>

结果是用运行开始时的下标 startIdx 从上下文里切出来的。裁剪后的列表可能比 startIdx 还短，切出来就是空的；即使不更短，切出来的也不是这次运行产生的消息。应该在运行中单独记录新消息。

</details>

## 12. 掌握标准

- [ ] 能画出两层循环的流程，说出每个钩子的调用时机
- [ ] 能解释 length / error / aborted 三种停止原因的处理
- [ ] 能解释按值传递和按引用共享的区别，以及为什么要 Clone
- [ ] 能解释 fire-and-forget 任务为什么必须自己处理异常
- [ ] 能用属性模式和列表模式写出简洁的判断
- [ ] 完成实验 1、2、6
- [ ] 自测题至少答对 5 道

## 13. 下一站预告

下一步是 **18.1**：运行中单独记录新产生的消息，修复裁剪上下文后运行结果为空的问题。然后回到 pigo 主线：第 19 篇对应 `16af03b`，Anthropic Messages API 的流式解码器。
