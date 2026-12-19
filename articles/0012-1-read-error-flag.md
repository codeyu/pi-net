# 第 12.1 篇（.NET 专属）：read 失败时标记为错误

> 对应 pigo 提交：无。这是 pi-net 自己的修复提交。
> 前置：[第 12 篇](0012-read-tool.md)、[第 5 篇](0005-three-phase-tool-execution.md)
> 预计学习时间：1 小时

## 1. 要修的问题

第 12 篇第 5.1 节发现：read 工具读失败（文件不存在、是目录、路径越界）时，返回的是一段**普通文字**，没有错误标志。通过执行器跑一遍：

```
IsError=False  text=read: file "no-such-file-xyz.txt" does not exist
```

模型能看到这句话，但发给 API 的 `tool_result` 里 `is_error` 是 false。从 API 的角度看，这次工具调用"成功了"，只是返回的内容恰好是一句报错。

pigo 的笔记本意是返回"错误结果"，代码没做到。pigo 到最新提交也没改。

## 2. 两条路：结果里带标志，还是抛异常

要让 `IsError` 变成 true，有两种做法：

| 做法 | 改哪里 | 问题 |
|------|--------|------|
| A. 给 `AgentToolResult` 加一个 `IsError` 字段，工具自己设置 | 第 2 篇的类型、第 5 篇的执行器、所有工具 | 改动面大，也偏离了 pigo 的类型定义 |
| B. 工具**抛异常**，执行器捕获后标记为错误 | 只改 read 工具 | 无 |

第 5 篇的执行器**已经**有 B 这条路：

```csharp
try
{
    return (await tool.ExecuteAsync(call.Id, args, OnUpdate, cancellationToken), false);
}
catch (Exception e)
{
    return (ErrorResult($"tool \"{call.Name}\" failed: {e.Message}"), true);   // ← IsError = true
}
```

Go 里对应的是工具返回 `error`。pigo 的 read 工具恰恰没走这条路，而是自己构造了一个普通结果返回，所以标志丢了。

选 B：只改 read 工具，执行器、类型都不用动。这也是 C# 里最自然的写法：**失败就抛异常**，统一由上层处理。

## 3. 怎么改

每个失败分支从 `return ErrorResult(...)` 改成 `throw`，按失败原因选异常类型：

| 失败 | 异常类型 |
|------|---------|
| 参数无效、缺少 path | `ArgumentException` |
| 路径越界 | `UnauthorizedAccessException` |
| 文件不存在 | `FileNotFoundException` |
| 是目录、打不开 | `IOException` |

执行器只看 `e.Message`，不关心类型，那为什么还要分？因为**直接调用工具的代码**（比如测试，或者以后别的组件）可以按类型处理，比如只捕获 `FileNotFoundException`。异常类型本身就是文档的一部分，所以都写进了 `<exception>` 注释。

### 3.1 去掉重复的 "read:"

执行器会在消息前加上 `tool "read" failed: `。如果异常消息里还保留 `read: `，模型看到的就是：

```
tool "read" failed: read: file "nope.txt" does not exist
```

所以异常消息里去掉了这个前缀：

```
tool "read" failed: file "nope.txt" does not exist
```

测试里有一条断言 `Assert.DoesNotContain("read: ", text)` 专门守住这一点。

## 4. 测试先行

和第 10.1 篇一样，**先改测试，确认它在旧代码上失败**，再改代码。

### 4.1 测试改为经过执行器

第 12 篇的测试直接调用 `tool.ExecuteAsync`，只看返回的文字。可是 `IsError` 是执行器设置的，直接调用工具根本看不到它。这正是第 12 篇的测试没发现问题的原因。

所以测试的辅助方法改为**像 Agent 循环一样，经过 `ToolExecutor` 调用**：

```csharp
private static async Task<(string Text, bool IsError)> RunReadFull(ReadTool tool, object args)
{
    var registry = new ToolRegistry();
    registry.Register(tool);
    var call = new AgentToolCall("call-1", "read", JsonSerializer.SerializeToElement(args));
    var (message, _) = await ToolExecutor.ExecuteToolCallAsync(
        new ToolExecutorConfig { Registry = registry }, call, null, CancellationToken.None);
    return (..., message.IsError);
}
```

**教训：测试要测"用户实际看到的东西"。** 模型看到的不是 `ExecuteAsync` 的返回值，而是执行器加工过的 `ToolResultMessage`。

### 4.2 一个例外：缺少 path

`ReadToolMissingPathArg` 没有改成经过执行器。因为执行器调用工具之前，第 3 篇的注册表会先按 Schema 校验参数，`"required": ["path"]` 会直接拦下这次调用，工具根本不会运行，测不到工具自己的检查。所以这个测试仍然直接调用工具，断言它抛出 `ArgumentException`。

工具里的这个检查还要不要留？要留。Schema 校验是注册表做的，工具不应该假设调用方一定经过了注册表（比如测试就没有）。**每一层都检查自己的输入**，叫**纵深防御**。

### 4.3 红 → 绿

新测试 `FailuresAreFlaggedAsErrors`：成功读取时 `IsError` 为 false；不存在、是目录、越界三种失败时 `IsError` 为 true，文字以 `tool "read" failed: ` 开头，且不重复 "read:"。

在旧代码上：

```
失敗 FailuresAreFlaggedAsErrors        ← Assert.True(isError) 失败
失敗 ReadToolMissingPathArg            ← Assert.Throws() Failure: No exception was thrown
```

改完代码后，119 个测试全部通过。原来的 `ReadToolMissingFile`、`ReadToolPathTraversal` 等测试只检查文字里是否包含关键词，换成经过执行器后依然通过。

## 5. 动手实验

**实验 1：回到旧行为。** 把"文件不存在"那个分支改回 `return new AgentToolResult([new TextContent("...")]);`，运行测试，看 `FailuresAreFlaggedAsErrors` 的失败信息。做完改回来。

**实验 2：重复的前缀。** 把某个异常消息改回以 `read: ` 开头，哪条断言失败？

**实验 3（思考）：** 执行器用 `catch (Exception e)` 捕获**所有**异常。如果 read 工具在读文件时用户按了 Ctrl+C，抛出的 `OperationCanceledException` 也会被当成一次失败的工具调用，返回给模型。这样合理吗？对照第 4 篇和第 11 篇处理取消的方式想一想。

## 6. 自测题

**Q1.** 第 12 篇的 read 工具读失败时，为什么 `IsError` 是 false？

<details><summary>参考答案</summary>

执行器只在工具抛异常时才把 `IsError` 设为 true。read 工具读失败时没有抛异常，而是返回了一个只有文字的普通结果，执行器把它当成成功的结果处理。

</details>

**Q2.** 为什么选择"抛异常"，而不是给 `AgentToolResult` 加一个 `IsError` 字段？

<details><summary>参考答案</summary>

执行器已经有"捕获异常 → 标记为错误"这条路，抛异常只需要改 read 工具一处；加字段要改类型定义、执行器和所有工具，改动面大，也偏离了 pigo 的类型。抛异常也是 C# 表达失败最自然的方式。

</details>

**Q3.** 第 12 篇的测试为什么没有发现这个问题？12.1 怎么改的？

<details><summary>参考答案</summary>

测试直接调用 `tool.ExecuteAsync`，只检查返回的文字。`IsError` 是执行器设置的，直接调用工具看不到。12.1 把测试改成像 Agent 循环一样经过 `ToolExecutor` 调用，检查的是模型实际收到的 `ToolResultMessage`，包括 `IsError`。

</details>

**Q4.** Schema 已经要求必须有 path，工具里为什么还要检查？

<details><summary>参考答案</summary>

Schema 校验是注册表做的，工具不能假设每个调用方都经过了注册表（比如直接调用的测试或其他组件）。每一层都检查自己的输入，即纵深防御。

</details>

## 7. 掌握标准

- [ ] 能解释工具"返回错误文字"和"抛异常"在 `IsError` 上的区别
- [ ] 理解测试为什么要经过执行器，测模型实际看到的东西
- [ ] 能解释纵深防御
- [ ] 完成实验 1、2
- [ ] 自测题全部答对
