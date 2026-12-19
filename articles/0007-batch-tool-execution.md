# 第 7 篇：批量工具执行，并行与串行

> 对应 pigo 提交：`a7d5b8c` Add batch tool execution: parallel & sequential (#22)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat a7d5b8c
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/batch_executor.go` | `src/PiNet.Agent/BatchExecutor.cs` | 批量执行一次回复里的所有工具调用 |
| `internal/agent/batch_executor_test.go` | `tests/PiNet.Agent.Tests/BatchExecutorTests.cs` | 7 个测试移植 |
| `docs/issue#0022.html` | `docs/issue-0022.html` | 实现笔记 |
| — | `ToolExecutor.ErrorToolResult` 从 `private` 改成 `internal` | 批量层要复用它 |

对应 PRD 的 **US-005**。第 5 篇处理**一个**工具调用，这一篇处理**一批**：模型一次回复里可能同时调用好几个工具，比如"读 a.txt、读 b.txt、读 c.txt"。

## 2. 规则

| 规则 | 内容 |
|------|------|
| 并行 | 默认所有调用**同时执行**。读三个文件，没必要一个一个等 |
| 串行 | 只要**有一个**工具声明了 `ExecutionMode.Sequential`，或者全局开了 `ForceSequential`，**整批**按顺序一个一个执行 |
| 保序 | 不管谁先执行完，返回的结果都**按调用的原始顺序**排列 |
| 终止 | 只有**每一个**结果都要求 `Terminate`，整批才终止 |
| 取消 | 串行模式下中途取消，剩下没执行的调用都补一条"aborted"错误结果 |

为什么"一个串行，整批串行"？声明串行的工具通常是有副作用的，比如编辑文件、执行 shell 命令。"先改 a.txt 再读 a.txt"如果并行执行，读到的可能是改之前的内容。宁可慢一点，也不能出错。

为什么要保序？第 5 篇说过，API 要求每个 tool_use 都有对应的 tool_result。结果按原始顺序排列，最直观，也最不容易出错。

为什么终止要"全部同意"？`Terminate` 是工具说"这一轮做完了，不用再问模型了"。只要还有一个工具的结果需要模型看，就应该继续。

## 3. 代码走读

整个文件很短，核心是一个 if/else：

```csharp
if (config.ForceSequential || BatchRequiresSequential(config.Executor.Registry, calls))
{
    // 串行
}
else
{
    // 并行
}
return (outcomes.Select(o => o.Message).ToList(), outcomes.All(o => o.Terminate));
```

### 3.1 串行：一个一个来，取消时补齐

```csharp
for (var i = 0; i < calls.Count; i++)
{
    if (cancellationToken.IsCancellationRequested)
    {
        for (var j = i; j < calls.Count; j++)
        {
            outcomes[j] = (ToolExecutor.ErrorToolResult(calls[j], "tool call aborted"), false);
        }
        break;
    }
    outcomes[i] = await ToolExecutor.ExecuteToolCallAsync(config.Executor, calls[i], emit, cancellationToken);
}
```

每执行一个之前先检查是否已取消。一旦取消，剩下的全部补错误结果，**保证每个调用都有结果**，还是那条硬性约束。

`SequentialAbort` 测试的做法很巧妙：第一个工具执行时自己调用 `cts.Cancel()`，于是第二个工具执行前就发现已取消，得到一条错误结果。

### 3.2 并行：Task.WhenAll 自带保序

Go 版要自己保序：

```go
results := make([]ToolResultMessage, len(calls))
for i, call := range calls {
    wg.Add(1)
    go func(i int, call AgentToolCall) {
        defer wg.Done()
        results[i], terminates[i] = executeToolCall(...)   // 写到自己的下标
    }(i, call)
}
wg.Wait()
```

C# 版一行：

```csharp
outcomes = await Task.WhenAll(calls.Select(call => Task.Run(
    () => ToolExecutor.ExecuteToolCallAsync(config.Executor, call, emit, cancellationToken),
    CancellationToken.None)));
```

`Task.WhenAll` 等所有 Task 完成，返回一个数组，**数组顺序就是传进去的 Task 的顺序**，和谁先完成无关。所以保序是它自带的，不需要手动按下标回填。

| Go | C# |
|----|----|
| `sync.WaitGroup` + `wg.Add` / `wg.Done` / `wg.Wait` | `Task.WhenAll` |
| 预分配切片 + 按下标写入 | `WhenAll` 的返回数组 |
| `go func(i, call) {...}(i, call)` | `Task.Run(() => ...)` |

我做了实验：故意改成按**完成先后**收集结果（每个任务完成时塞进一个 `ConcurrentQueue`），`ParallelPreservesOrder` 失败，结果顺序变成了 `["t2", "t1", "t0"]`，正好和睡眠时间从短到长的顺序一致。

### 3.3 最重要的一课：为什么要 Task.Run

你可能会想：`ExecuteToolCallAsync` 本身就是异步的，直接这样写不就行了？

```csharp
outcomes = await Task.WhenAll(calls.Select(call =>
    ToolExecutor.ExecuteToolCallAsync(config.Executor, call, emit, cancellationToken)));
```

**不行。** 关键在于一个常被误解的事实：

> **调用一个 async 方法时，它在遇到第一个"真正需要等待"的 `await` 之前，都是在调用方的线程上同步执行的。**

`async` 不等于"在另一个线程上跑"。它只表示"这个方法里可以 `await`"。

假设一个工具是这样写的（很多同步 API 包装出来的工具就是这样）：

```csharp
public Task<AgentToolResult> ExecuteAsync(...)
{
    Thread.Sleep(30);                  // 或者同步读文件、同步等进程退出……
    return Task.FromResult(...);
}
```

`calls.Select(...)` 依次调用每个 `ExecuteToolCallAsync`。第一个调用会一路同步执行到工具里，阻塞 30 毫秒，返回的时候已经完成了，然后才轮到第二个。**三个工具实际上是一个接一个跑的。**

`Task.Run` 把每个调用扔到线程池上开始执行，调用方立刻拿到 Task，接着发起下一个。这才是 Go `go func()` 的真正对应物。

实验结果：

| 去掉 `Task.Run` 后 | 结果 |
|-------------------|------|
| `ParallelRunsConcurrently` | **失败**：Expected 3, Actual 1（同一时刻只有 1 个在跑），耗时 4 秒 |
| `ParallelPreservesOrder` | **通过** |

注意第二行：顺序测试照样通过。串行执行当然也是保序的，所以**顺序测试抓不住"并行丢失"**，必须有一个专门测并发度的测试。这又呼应了第 5 篇的教训：每个测试只能抓住它关心的那一类 bug。

在 Go 里没有这个坑：goroutine 一启动就是独立执行的，`go` 关键字不会同步跑到第一个阻塞点。

### 3.4 并发度测试是怎么写的

```csharp
using var started = new CountdownEvent(3);
using var block = new ManualResetEventSlim();

BatchTool Mk(string name) => new(name, _ =>
{
    lock (gate) { running++; maxConcurrent = Math.Max(maxConcurrent, running); }
    started.Signal();                        // 报告"我开始了"
    block.Wait(TimeSpan.FromSeconds(2));     // 等所有人都开始
    lock (gate) { running--; }
    return Text(name);
});

var release = Task.Run(() =>
{
    started.Wait(TimeSpan.FromSeconds(5));   // 等 3 个都报告开始
    block.Set();                             // 放行
});
```

思路：每个工具开始后先**卡住**，等三个都开始了再一起放行。如果真是并行的，某一时刻会有 3 个同时在跑，`maxConcurrent` 就是 3。

| Go | C# |
|----|----|
| `sync.WaitGroup`（`started.Add(3)` / `Done` / `Wait`） | `CountdownEvent(3)`（`Signal` / `Wait`） |
| `chan struct{}` + `close(block)` 广播 | `ManualResetEventSlim` + `Set()` |
| `sync.Mutex` | `lock` |

两个 `Wait` 都带了**超时**。去掉 `Task.Run` 时第一个工具会一直卡在 `block.Wait`，没有超时的话测试会永远挂住。有了超时，出 bug 时测试会**失败**而不是**卡死**。写并发测试时这一点很重要。

### 3.5 BatchConfig：组合代替内嵌

Go 版：

```go
type BatchConfig struct {
    ToolExecutorConfig        // 内嵌：字段直接提升，cfg.Registry 能直接访问
    ForceSequential bool
}
```

C# 没有结构体内嵌。可选的做法：

| 做法 | 问题 |
|------|------|
| 继承 `ToolExecutorConfig` | 要去掉 `sealed`；而且"批量配置**是一种**单调用配置"在语义上说不通 |
| **组合**：持有一个 `ToolExecutorConfig` | 多写一层 `config.Executor.Registry`，但关系清楚 |

选了组合：

```csharp
public sealed class BatchConfig
{
    public required ToolExecutorConfig Executor { get; init; }
    public bool ForceSequential { get; set; }
}
```

"优先使用组合而不是继承"是面向对象设计的经典原则。Go 的内嵌本质上也是组合，只是语法上把字段提升了。

## 4. 并发安全提醒

并行模式下，多个工具在**不同线程**上同时执行，它们的 start / update / end 事件也会同时调用 `emit`。所以 `emit` 必须是**线程安全**的。Go 版也一样。

测试里的共享数据都加了锁，比如 `lock (order) { order.Add(name); }`。`List<T>` 不是线程安全的，多个线程同时 `Add` 可能丢数据甚至抛异常。串行测试其实不加锁也行，但并行和串行用同一套写法更安全。

## 5. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 启动并发任务 | `go func(){...}()` | `Task.Run(() => ...)` |
| 等待全部完成 | `sync.WaitGroup` | `Task.WhenAll` |
| 保序 | 预分配切片 + 按下标写 | `WhenAll` 返回数组自带顺序 |
| 计数等待 | `WaitGroup` | `CountdownEvent` |
| 广播放行 | `close(chan)` | `ManualResetEventSlim.Set()` |
| 结构体内嵌 | `struct { Embedded; ... }` | 组合：持有一个属性 |
| "全部为真" | 循环 + break | `All(o => o.Terminate)` |
| "任一为真" | 循环 + return | `Any(...)` |

## 6. 测试

```bash
dotnet test
```

应该看到 51 个测试通过（原有 44 个 + 本篇 7 个）。

| 测试 | 验证什么 |
|------|---------|
| `ParallelPreservesOrder` | 完成顺序和调用顺序相反，结果仍按调用顺序 |
| `ParallelRunsConcurrently` | 三个阻塞型工具确实同时在跑 |
| `SequentialWhenAnyToolSequential` | 一个工具串行 → 整批串行，按原顺序执行 |
| `ForceSequential` | 全局开关让全并行的工具也串行 |
| `TerminateOnlyWhenAll` | 一个不终止就不终止；全部终止才终止 |
| `SequentialAbort` | 中途取消，剩下的补错误结果 |
| `Empty` | 空批返回空列表 |

## 7. 动手实验

**实验 1：去掉 Task.Run。** 按 3.3 节把 `Task.Run` 去掉，运行测试。哪个测试失败？为什么耗时变成了 4 秒左右？（提示：数一数有几个工具在 `block.Wait` 上等满了 2 秒超时。）为什么 `ParallelPreservesOrder` 没有失败？做完改回来。

**实验 2：换成真正的异步工具。** 把测试里 `ParallelPreservesOrder` 的工具改成异步的：`async ct => { await Task.Delay(delayMs); return Text(name); }`（需要相应修改 `BatchTool`）。这时候去掉 `Task.Run`，这个测试还能体现并行吗？用 `Stopwatch` 测一下整批的耗时，有 `Task.Run` 和没有 `Task.Run` 分别是多少？

**实验 3：按完成顺序收集。** 按 3.2 节说的，改成用 `ConcurrentQueue` 按完成顺序收集结果，看 `ParallelPreservesOrder` 的失败信息。做完改回来。

**实验 4（思考）：** 如果一个批次里有 `read`（并行）和 `edit`（串行）两个工具，整批串行。有人提议"更聪明"的做法：只让 `edit` 串行，`read` 照样并行。这样做可能会出什么问题？

## 8. 自测题

**Q1.** 什么情况下整批串行？为什么"一个串行就整批串行"，而不是只让那一个串行？

<details><summary>参考答案</summary>

只要有一个工具声明了 `ExecutionMode.Sequential`，或者全局开了 `ForceSequential`，整批就串行。声明串行的工具一般有副作用（改文件、执行命令），同一批里的其他调用可能依赖它的效果或者被它影响，比如先改后读。只让它自己串行的话，其他调用仍会和它同时进行，结果不可预测。

</details>

**Q2.** Go 版用"预分配切片 + 按下标写入"保序，C# 版为什么不需要？

<details><summary>参考答案</summary>

`Task.WhenAll` 返回的数组顺序和传入的 Task 顺序一致，与完成先后无关。`calls.Select(...)` 按调用顺序生成 Task，所以结果天然按调用顺序排列。

</details>

**Q3.** 为什么并行模式要用 `Task.Run` 包一层？去掉会怎样？

<details><summary>参考答案</summary>

async 方法在遇到第一个真正需要等待的 await 之前，是在调用方线程上同步执行的。如果工具在返回 Task 之前就阻塞了线程（同步 IO、`Thread.Sleep` 等），不用 `Task.Run` 的话，每个调用都会同步跑完才轮到下一个，实际上变成了串行。`Task.Run` 让每个调用从线程池线程开始执行，调用方立刻返回、发起下一个，才是真正的并行。实验中去掉它，并发度从 3 降到 1。

</details>

**Q4.** 去掉 `Task.Run` 后，为什么 `ParallelPreservesOrder` 还能通过？这说明了什么？

<details><summary>参考答案</summary>

串行执行时结果也是按调用顺序产生的，顺序自然正确。这说明顺序测试只能检验"顺序对不对"，检验不了"是不是真的并行"。每个测试只能抓住它关心的那类 bug，要验证并行必须有专门测并发度的测试。

</details>

**Q5.** 整批 `Terminate` 为什么要求"全部为 true"？

<details><summary>参考答案</summary>

`Terminate` 表示工具认为这一轮可以结束、不用再问模型了。只要还有一个结果需要模型看（不终止），就应该把结果发回模型继续下一轮，否则那个结果就被忽略了。

</details>

**Q6.** 为什么并发测试里的 `Wait` 都要带超时？

<details><summary>参考答案</summary>

如果被测代码有 bug（比如并行变成了串行），某个工具会一直等一个永远不会到来的信号，没有超时的话测试会永远挂住，CI 也会卡死。带了超时，出 bug 时测试会在有限时间内失败并给出信息。

</details>

**Q7.**（读代码）`BatchConfig` 为什么用组合（持有 `Executor` 属性），而不是继承 `ToolExecutorConfig`？

<details><summary>参考答案</summary>

C# 没有 Go 那样的结构体内嵌。继承需要去掉 `ToolExecutorConfig` 的 `sealed`，而且"批量配置是一种单调用配置"的 is-a 关系不成立。组合表达的是"批量配置包含一份单调用配置"，关系更准确，代价只是访问时多写一层 `config.Executor`。

</details>

## 9. 掌握标准

- [ ] 能说出并行、串行、保序、终止、取消五条规则和各自的理由
- [ ] 能解释 `Task.WhenAll` 为什么自带保序
- [ ] 能用自己的话解释"async 方法在第一个 await 之前同步执行"，以及它为什么让 `Task.Run` 成为必需
- [ ] 能写出带超时的并发度测试（`CountdownEvent` + `ManualResetEventSlim`）
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 5 道

## 10. 下一站预告

pigo 第 8 个提交 `ddb5cc9`：**共享传输层，SSE + 重试 + 双看门狗**。到这里，循环里需要的零件差不多齐了，接下来开始真正和大模型 API 打交道：用 SSE（Server-Sent Events）接收流式回复，失败时自动重试，再加两个"看门狗"定时器，防止连接卡住不动。会用到 .NET 的 `HttpClient` 和流式读取。
