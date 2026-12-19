# 第 5 篇：三阶段工具执行 prepare → execute → finalize

> 对应 pigo 提交：`2044c54` Add three-phase tool execution prepare/execute/finalize (#21)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3～4 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 2044c54
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/tool_executor.go` | `src/PiNet.Agent/ToolExecutor.cs` | 单个工具调用的三阶段执行 |
| `internal/agent/tool_executor_test.go` | `tests/PiNet.Agent.Tests/ToolExecutorTests.cs` | 9 个测试移植 + 1 个新增 |
| `docs/issue#0021.html` | `docs/issue-0021.html` | 实现笔记 |

对应 PRD 的 **US-004**。上一篇模型回复完了，回复里可能带着 `toolCall`（"我要调用 read，参数是……"）。这一篇处理**一个** toolCall：查工具、校验参数、问一下要不要拦截、执行、允许事后改结果，最后包成一条 `ToolResultMessage` 发回给模型。

一次回复里有多个 toolCall 时是并行还是串行执行，属于 US-005，以后的提交才做。

## 2. 三个阶段

```
          ┌──────────── prepare ────────────┐   ┌─ execute ─┐   ┌──── finalize ────┐
toolCall →│ 已取消? → 查工具 → 改参数 → 校验 → 拦截? │ → │ 执行工具   │ → │ 改结果 → end 事件 │→ ToolResultMessage
          └──┬────────┬───────┬──────┬──────┬──┘   └───────────┘   └──────────────────┘
             └────────┴───────┴──────┴──────┴──── 任何一步失败：跳过 execute，直接进 finalize ──┘
```

| 阶段 | 做什么 | 相关钩子 |
|------|--------|---------|
| prepare | 检查是否已取消、在注册表里查工具、改写参数、Schema 校验、问权限 | `PrepareArguments`、`BeforeToolCall` |
| execute | 发 `tool_execution_start`，执行工具，执行中可以发 `tool_execution_update` | 工具自己的 `onUpdate` |
| finalize | 允许改写结果，发 `tool_execution_end`，组装 `ToolResultMessage` | `AfterToolCall` |

关键设计：**prepare 失败也要走 finalize**。这样无论成功还是失败，都会经过 `AfterToolCall` 钩子、都会发 end 事件、都由同一段代码组装消息，不会每个错误分支各写一遍。

## 3. 最重要的原则：失败也是一条结果

`ExecuteToolCallAsync` 的返回值：

```csharp
internal static async Task<(ToolResultMessage Message, bool Terminate)> ExecuteToolCallAsync(...)
```

它不会因为工具出错而抛异常。下面几种失败都变成一条 `IsError = true` 的消息：

| 失败 | 结果文本 |
|------|---------|
| 调用前已取消 | `tool "x" aborted before execution` |
| 工具不存在 | `unknown tool "x"` |
| PrepareArguments 抛异常 | `prepareArguments for "x" failed: ...` |
| Schema 校验失败 | 第 3 篇的 `ValidationErrorResult` |
| 被 BeforeToolCall 拦截 | `tool "x" blocked by beforeToolCall`（或钩子给的文案） |
| 工具抛异常 | `tool "x" failed: ...` |

为什么？一是第 3 篇讲过的"错误写给模型看"，模型看到 `unknown tool "raed"` 会意识到拼错了。二是一个**硬性约束**：大模型 API 要求回复里的每个 tool_use 后面都要跟一个对应的 tool_result，缺一个，下一次请求就会被 API 拒绝。所以不管发生什么，每个 toolCall 都必须产出一条结果消息。

第 3 篇的 `ValidationErrorResult` 在这里第一次被真正调用，两篇接上了。

## 4. 代码走读

### 4.1 用元组表示"短路"

```csharp
var (tool, args, shortCircuit) = await PrepareToolCallAsync(config, call, cancellationToken);
if (shortCircuit is not null)
{
    return await FinalizeToolCallAsync(config, call, shortCircuit, isError: true, emit, cancellationToken);
}
```

`PrepareToolCallAsync` 返回一个**命名元组** `(IAgentTool? Tool, JsonElement Args, AgentToolResult? ShortCircuit)`：

- 成功：`(tool, args, null)`
- 短路：`(null, default, 错误结果)`

`var (a, b, c) = ...` 是**解构**，一次把三个值取出来，相当于 Go 的多返回值 `tool, args, prep, isError := prepareToolCall(...)`。Go 版还多返回一个 `isError`，但短路时它永远是 true，C# 版就省掉了。

`isError: true` 是**命名参数**：调用时写上参数名，比单独一个 `true` 好读得多。

### 4.2 BeforeToolCall：权限检查的入口

```csharp
var decision = await config.BeforeToolCall(call with { Arguments = args }, cancellationToken);
if (decision is { Block: true })
{
    var blocked = ErrorResult($"tool \"{call.Name}\" blocked by beforeToolCall");
    if (decision.Content is not null) blocked = blocked with { Content = decision.Content };
    if (decision.Details.HasValue)    blocked = blocked with { Details = decision.Details.Value };
    return (null, default, blocked);
}
```

这是以后做权限系统和沙箱的地方（PRD FR-26）。比如模型想 `rm -rf /`，钩子返回 `Block = true`，工具根本不会执行。

几个要点：

- 钩子在**校验之后**运行，拿到的是已经改写、校验过的参数（`call with { Arguments = args }`）。权限判断基于合法的参数才有意义。
- 返回 `null` 表示放行。
- 可以自带 `Content`，向模型解释为什么被拒绝（"该路径在工作区之外"），模型才知道该换什么做法。新增的测试 `BlockWithCustomContent` 验证的就是这一点。
- `decision is { Block: true }` 是**属性模式**：同时检查"不为 null"和"Block 为 true"。

### 4.3 execute：Go 的 error 和 panic 在 C# 里是同一件事

```csharp
try
{
    return (await tool.ExecuteAsync(call.Id, args, OnUpdate, cancellationToken), false);
}
catch (Exception e)
{
    return (ErrorResult($"tool \"{call.Name}\" failed: {e.Message}"), true);
}
```

Go 有两种失败：返回 `error`（预期内的失败），和 `panic`（程序 bug，要用 `defer` + `recover` 兜底）。C# 只有异常，一个 `catch` 就都接住了。

不过 C# 的异步方法也有两种"失败方式"，测试分别覆盖了：

| 测试 | 工具怎么失败 | 对应 Go |
|------|-------------|---------|
| `ToolError` | 返回一个失败的 Task：`Task.FromException(...)` | 返回 error |
| `PanicRecovered` | `ExecuteAsync` 还没返回 Task 就直接 `throw` | panic |

第二种在**非 async 方法**里很常见：方法开头检查参数，直接 `throw`，这时候 Task 根本还没创建。`try { await tool.ExecuteAsync(...) }` 把整个调用都包在 try 里，两种情况都能接住。如果写成先 `var task = tool.ExecuteAsync(...)`（在 try 外面），再 `try { await task; }`，第二种就漏掉了。

### 4.4 finalize：字段级覆盖，不做深合并

```csharp
if (overrides.Content is not null)      result = result with { Content = overrides.Content };
if (overrides.Details.HasValue)         result = result with { Details = overrides.Details.Value };
if (overrides.Terminate is not null)    result = result with { Terminate = overrides.Terminate };
if (overrides.IsError is { } overriddenIsError) isError = overriddenIsError;
```

`AfterToolCall` 可以改写结果，比如截断过长的输出、去掉敏感信息。规则是**字段级替换**：钩子设置了哪个字段就整个替换哪个，没设置的保持原样。它**不做深合并**，比如钩子给了 `Content`，就整个换掉，不会和原来的内容拼起来。

这就是第 2 篇定义"三态"字段的原因，现在终于用上了：

| 字段 | 类型 | "没设置" 怎么表示 |
|------|------|------------------|
| `Content` | `IReadOnlyList<Content>?` | `null` |
| `Terminate`、`IsError` | `bool?` | `null`（和 `false` 区分开） |
| `Details` | `Optional<object?>` | `HasValue == false`（因为 `null` 本身就是合法的 Details 值） |

`is { } overriddenIsError` 的意思是"不为 null 时，把值取出来放进新变量"。`bool?` 取出来就是 `bool`。

`record` 的 `with` 表达式在这里用得很多：`result with { Content = ... }` 复制一份 `result`，只改指定的属性，原对象不变。

### 4.5 onUpdate：同步回调里等待异步 emit

```csharp
void OnUpdate(AgentToolResult partial)
{
    var pending = emit(new ToolExecutionUpdateEvent(call.Id, call.Name, partial), cancellationToken);
    if (!pending.IsCompletedSuccessfully)
    {
        pending.AsTask().GetAwaiter().GetResult();
    }
}
```

长时间运行的工具（比如跑一个很慢的命令）可以调用 `onUpdate` 汇报进度，UI 就能实时显示输出。

这里有一个从 Go 翻译过来的别扭之处：第 2 篇照搬 Go，把 `ToolUpdateCallback` 定义成了**同步**委托（`void`），但 `emit` 是**异步**的（`ValueTask`）。同步方法里没法 `await`，只能：

- 如果 emit 已经同步完成（大多数情况），直接跳过；
- 否则用 `GetAwaiter().GetResult()` **阻塞等待**。

在 Go 里这不是问题：goroutine 阻塞很便宜。在 C# 里阻塞会占住一个线程池线程；在有同步上下文的环境（比如 WinForms 的 UI 线程）里，还可能**死锁**。控制台程序没有同步上下文，所以目前是安全的。

为什么不干脆不等（`_ = emit(...)`）？那样 update 事件可能比 end 事件还晚到，UI 会先显示"完成"再显示一段进度，顺序乱了。

更好的做法是把 `ToolUpdateCallback` 改成异步的，但那要改第 2 篇定下的接口。按我们的规则，这属于 .NET 自己节奏的优化，以后单独做一个 N.1 提交。

### 4.6 钩子为什么是异步的

Go 版的三个钩子都是同步函数。C# 版改成了返回 `ValueTask<T>`：

```csharp
public delegate ValueTask<BeforeToolCallDecision?> BeforeToolCallFunc(AgentToolCall call, CancellationToken cancellationToken);
```

原因还是 4.5 的那个问题：`BeforeToolCall` 以后要弹窗问用户"允许执行这个命令吗？"，可能要等好几秒。Go 里同步阻塞没关系，C# 里应该 `await`。

用 `ValueTask` 而不是 `Task`：大多数钩子不需要等待，可以直接 `ValueTask.FromResult(...)` 同步返回，不会额外分配一个 Task 对象。

## 5. 踩坑：被吞掉的测试断言

这是本篇最值得记住的一课。

Go 的测试里，"工具不应该被执行"是这样写的：

```go
run: func(...) (AgentToolResult, error) {
    t.Fatal("execute must not run on validation failure")
    ...
}
```

如果工具被调用了，`t.Fatal` 会立刻让测试失败。

我第一版的 C# 直译是：

```csharp
private static RunFunc MustNotRun(string why) => (id, args, onUpdate, ct) =>
    throw new Xunit.Sdk.XunitException(why);
```

看起来一样，**但它是错的**。想一想：工具抛了异常，会发生什么？

4.3 节说了：执行器会 `catch (Exception)`，把异常变成一条 `IsError = true` 的结果。而测试断言的正好是 `Assert.True(msg.IsError)`，所以**测试照样通过**。

我做了实验：把 Schema 校验整段删掉，39 个测试**全部通过**。校验根本没执行，工具被调用了，抛出的"不该执行"异常被吞成了错误结果，断言反而满足了。

正确的写法是记录调用次数：

```csharp
private sealed class RunCounter
{
    public int Calls;
    public RunFunc Run => (id, args, onUpdate, ct) => { Calls++; return Task.FromResult(Text("ran")); };
}

// 测试里
Assert.True(msg.IsError);
Assert.Equal(0, counter.Calls);
```

改完后再做同样的破坏：`ValidationFailure` 失败了。

**教训**：

1. 被测代码会捕获所有异常时，不能靠"抛异常"来报告断言失败，异常会被当成被测代码的正常输入吞掉。
2. 翻译测试时不能只看字面。`t.Fatal` 在 Go 里不是普通的错误返回，执行器的 `recover` 拦不住它；C# 里没有对应的机制。
3. **检验测试本身**：故意把被测代码弄坏，看测试会不会失败。抓不住 bug 的测试比没有测试更危险，因为它给人虚假的安全感。这种做法叫**变异测试**（mutation testing），我们每篇的"动手实验"其实一直在手动做这件事。

## 6. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 多返回值 | `(ToolResultMessage, bool)` | 命名元组 `(ToolResultMessage Message, bool Terminate)` |
| 接收多返回值 | `msg, term := f()` | 解构 `var (msg, term) = await f()` |
| 预期内的失败 | 返回 `error` | 异常 / 失败的 Task |
| 程序 bug | `panic` + `defer recover()` | 异常（同一个 `catch`） |
| 可选的指针字段 | `*ContentList`、`*any` | `IReadOnlyList<Content>?`、`Optional<object?>` |
| 复制并修改结构体 | `r := result; r.Content = ...` | `result with { Content = ... }` |
| 测试中止 | `t.Fatal`（执行器拦不住） | 无等价物，改用计数器断言 |
| 阻塞式回调 | 直接调用（goroutine 阻塞很便宜） | `GetAwaiter().GetResult()`（有死锁风险） |

## 7. 测试

```bash
dotnet test
```

应该看到 39 个测试通过（原有 29 个 + 本篇 10 个）。

| 测试 | 验证什么 |
|------|---------|
| `Normal` | 正常执行，事件顺序 start → end，不终止 |
| `UnknownTool` | 工具不存在 → 错误结果 |
| `ValidationFailure` | 校验失败 → 错误结果，工具**没有**执行 |
| `Block` | 被拦截 → 错误结果，工具没有执行 |
| `ToolError` | 返回失败的 Task → 错误结果 |
| `PanicRecovered` | 同步抛异常 → 错误结果 |
| `AfterToolCallOverride` | Content、IsError、Terminate 都能被覆盖 |
| `UpdateCallback` | 工具调用一次 onUpdate → 一个 update 事件 |
| `AbortedContext` | 已取消 → 错误结果，工具没有执行 |
| `BlockWithCustomContent` | **新增**：拦截时用钩子给的文案和 Details |

## 8. 动手实验

**实验 1：亲手复现被吞掉的断言。** 把 `RunCounter` 换回抛异常的写法（`throw new Xunit.Sdk.XunitException("must not run")`），然后删掉 `PrepareToolCallAsync` 里的 Schema 校验，运行测试。全部通过了吗？再换回 `RunCounter`，同样的破坏下哪个测试失败？做完全部改回来。

**实验 2：同步抛出 vs 失败的 Task。** 把 `RunToolAsync` 改成：

```csharp
var task = tool.ExecuteAsync(call.Id, args, OnUpdate, cancellationToken);
try { return (await task, false); }
catch (Exception e) { ... }
```

运行测试，哪个测试的行为变了？是失败，还是直接抛出了未处理的异常？为什么 `ToolError` 不受影响？做完改回来。

**实验 3：不等待 update。** 把 `OnUpdate` 里的等待改成 `_ = emit(...)`。写一个测试：emit 回调里先 `await Task.Delay(50)` 再记录事件，看 update 和 end 的记录顺序。做完改回来。

**实验 4（思考）：** `BeforeToolCall` 钩子本身抛了异常会怎样？`ExecuteToolCallAsync` 还能保证"每个 toolCall 都有一条结果"吗？这算不算一个隐患？（提示：看实现笔记的 Open Questions。）

## 9. 自测题

**Q1.** 为什么 prepare 阶段失败了，也要走 finalize，而不是直接返回？

<details><summary>参考答案</summary>

这样所有路径（成功和各种失败）都会经过 `AfterToolCall` 钩子、都会发出 `tool_execution_end` 事件、都由同一段代码组装 `ToolResultMessage`。UI 不会漏掉 end 事件，钩子也能统一处理失败结果，不用每个错误分支各自组装消息。

</details>

**Q2.** 为什么每个 toolCall 都**必须**产出一条结果消息？

<details><summary>参考答案</summary>

一是让模型看到错误、自我修正；二是大模型 API 的硬性要求：每个 tool_use 后面必须有对应的 tool_result，缺了，下一次请求会被拒绝，整个对话就进行不下去了。

</details>

**Q3.** `BeforeToolCall` 为什么在 Schema 校验**之后**运行？它的 `Content` 字段有什么用？

<details><summary>参考答案</summary>

权限判断要基于合法、已经改写好的参数才有意义，参数本身都不合法的话直接报校验错误就行。`Content` 让钩子向模型解释拒绝的原因（比如"路径在工作区之外"），模型才知道该换什么做法，而不是只看到一句笼统的 "blocked"。

</details>

**Q4.** Go 的 error 和 panic 在 C# 版里分别对应什么？为什么一个 `catch` 能同时接住？

<details><summary>参考答案</summary>

error 对应"返回一个失败的 Task"，panic 对应"ExecuteAsync 在返回 Task 之前同步抛出异常"。因为 `try` 包住了整个 `await tool.ExecuteAsync(...)` 表达式，包括方法调用本身和等待 Task，两种异常都在 try 范围内。

</details>

**Q5.** `AfterToolCallResult.Details` 为什么用 `Optional<object?>` 而不是 `object?`？

<details><summary>参考答案</summary>

`null` 本身就是 Details 的一个合法值（"把 Details 清空"）。如果用 `object?`，就分不清钩子是"没设置 Details（保持原样）"还是"把 Details 设成 null"。`Optional` 用 `HasValue` 单独表示"有没有设置"。

</details>

**Q6.** 第 5 节里，为什么在工具里抛异常没法实现"工具不该被执行"的断言？

<details><summary>参考答案</summary>

执行器会捕获工具抛出的所有异常，把它变成 `IsError = true` 的结果。测试断言的恰好是 `IsError` 为 true，所以工具即使被错误地执行了，测试也会通过。要用不依赖异常的方式检测，比如计数器。

</details>

**Q7.**（读代码）`OnUpdate` 里为什么先判断 `IsCompletedSuccessfully`，而不是直接 `GetAwaiter().GetResult()`？

<details><summary>参考答案</summary>

大多数情况下 emit 是同步完成的，`ValueTask` 已经有结果，不需要转成 Task 再阻塞等待，跳过可以省掉 `AsTask()` 的分配和阻塞调用的开销。只有真的还没完成时才阻塞等待。

</details>

**Q8.**（思考）"故意把代码弄坏，看测试会不会失败"有什么意义？

<details><summary>参考答案</summary>

它检验的是测试本身：如果代码坏了测试还通过，说明测试抓不住这类 bug，给人虚假的安全感。本篇的"被吞掉的断言"就是这样发现的。这种思路叫变异测试。

</details>

## 10. 掌握标准

- [ ] 能画出三阶段流程，说出每个阶段做什么、有哪些钩子
- [ ] 能列出至少 5 种失败情况，并解释为什么它们都变成结果而不是异常
- [ ] 能解释字段级覆盖和"三态"字段的关系
- [ ] 能说出同步抛出和失败 Task 的区别，以及为什么 `await` 要放在 `try` 里面
- [ ] 能解释第 5 节被吞掉的断言，并说出正确的写法
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 6 道

## 11. 下一站预告

pigo 第 6 个提交 `56177ab`：**统一的 Provider 接口与双失败模型**。第 4 篇的 `StreamFn` 只是一个函数类型，下一篇会把它升级成正式的 Provider 接口，并把"失败"分成两类处理。离第一次真正调用大模型又近了一步。
