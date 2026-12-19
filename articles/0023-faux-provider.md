# 第 23 篇：faux provider 与循环集成测试

> 对应 pigo 提交：`58a0b05` test: faux provider + loop 集成测试（主 seam）(#24) (#67)
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 58a0b05
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/faux_provider_test.go` | `tests/PiNet.Agent.Tests/FauxProviderTests.cs` | faux provider + 5 个移植 + 5 个新增测试 |
| `docs/issue#0024.html` | `docs/issue-0024.html` | 实现笔记 |

**这一篇只有测试，没有产品代码。** 但它可能是到目前为止最重要的测试之一：它第一次把 Agent 循环从头到尾跑了一遍，而且中间什么都不 mock。

## 2. 什么是 seam

seam（接缝）是一个测试术语，指代码里**可以替换掉一部分、而其他部分保持原样**的那个位置。

一个 Agent 从上到下大概是这样：

```text
AgentLoop（第 18 篇）
  └─ StreamResponse（第 15 篇）：钩子、上下文转换、API key
       └─ StreamFn ◀─────────── seam 在这里
            └─ IProvider（第 13、22 篇）
                 └─ transport + 解码器（第 16、19～21 篇）
                      └─ HTTP
```

faux provider 在 `IProvider` 这一层替换：**上面的循环、钩子、工具执行全是真的，下面的网络是假的。** 这样测的就是"循环的编排逻辑"本身：钩子有没有按顺序触发、截断保护有没有生效、并行结果是不是保序、取消能不能传到底。

为什么不直接 mock 循环内部的函数？因为那样测的是"我以为循环会怎么调用这些函数"，而不是循环实际的行为。只替换最外面的边界，测试才不会跟着内部实现一起变。

## 3. 第 18 篇不是已经测过循环了吗？

第 18 篇的 `AgentLoopTests` 用的是一个**粗粒度**的假 stream：每次只发一个 `StreamDoneEvent`。

```csharp
// 第 18 篇
await s.EmitAsync(new StreamDoneEvent(message), ct);
```

真正的 provider 不是这样的。它会先发 start，再发一串 delta，最后发 done：

```csharp
// 第 23 篇
new StreamStartEvent(partial),
new StreamTextEvent(withText),
new StreamDoneEvent(withText with { StopReason = StopReasons.EndTurn }),
```

只有细粒度的事件，才能让第 15 篇的 `StreamResponse` 走完 `message_start` → `message_update` → `message_end` 三段路径。粗粒度的假 stream 永远走不到 `message_update`。

测试 `UpdatesCarryThePartialMessage` 就是这个区别的直接体现：它检查 `message_update` 事件带着 provider 的部分消息和产生它的事件。在第 18 篇的测试方式下，这件事根本观察不到。

## 4. FauxProvider

```csharp
private sealed class FauxProvider(params AssistantMessageEvent[][] turns) : IProvider
{
    public Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        // 按调用顺序取下一轮脚本；用完了就回放一个空的 end_turn
        // 记下这次请求
        // 后台任务逐个 emit 事件，可选延迟
    }
}
```

三个要点：

1. **它是一个真正的 `IProvider`。** 通过 `provider.AsStreamFn()` 接入循环，和第 22 篇的 OpenRouter 走的是同一条路。
2. **它记录每一次请求。** 测试可以检查循环实际发给 provider 的东西：模型、上下文、API key。
3. **可以加延迟。** 让流"慢下来"，测试才有机会在中途取消。

## 5. 五个移植测试

| 测试 | 场景 | 验证什么 |
|------|------|---------|
| `TextToolText` | 文字 → 工具 → 文字，三轮 | 事件顺序、5 条消息、provider 被调用 3 次 |
| `SixHooks` | 一次 run 里触发所有钩子 | 七个回调都触发；动态 key 和换模型真的到了 provider |
| `TruncationProtection` | 工具调用被截断（stop_reason = length） | 工具不执行，补一条失败的工具结果 |
| `ParallelOrderingPreserved` | 三个并行工具，完成顺序和调用顺序相反 | 结果仍按调用顺序 |
| `StreamCancellation` | 流到一半取消 | 消费者不会卡住 |

**`SixHooks` 不只检查"钩子被调用了"**，还检查钩子的效果：

```csharp
Assert.Equal("dyn-key", provider.RequestAt(0).Config.ApiKey);       // GetApiKey 的结果到了 provider
Assert.Equal("swapped-model", provider.RequestAt(1).Model);         // PrepareNextTurn 换了模型
```

一个钩子被调用了、但返回值被丢掉了，"被调用"的断言照样会通过。**断言效果，而不是断言调用。**

**C# 的一处不同：** Go 的 `RunConfig` 是 struct，测试里直接在副本上赋值。pi-net 的 `RunConfig` 是带 `init` 属性的 class，不是 record，不能用 `with` 表达式（编译器报 CS8858）。所以 `NewRunConfig` 把四个 per-turn 钩子作为可选参数传进去。

## 6. 实验发现的测试缺口

这一篇的破坏性实验，改的是**循环的产品代码**，看这些集成测试能不能抓到：

| 实验 | 改坏了什么 | 结果 |
|------|-----------|------|
| 1 | 文本 delta 不发 `message_update` | 2 个测试失败 |
| 2 | 忽略 `GetApiKey` 的结果 | `SixHooks` 失败 |
| 3 | 工具结果按完成顺序排列 | `ParallelOrderingPreserved` 失败 |
| 4 | 传给 provider 的令牌换成 `CancellationToken.None` | **全部通过** |
| 5 | 去掉截断保护 | `TruncationProtection` 失败 |

实验 4 没被抓到。我原本有一个测试 `CancellationReachesTheProvider`，它检查"取消后 run 在 5 秒内结束"。改坏之后它还是通过了，为什么？

因为**循环自己读流时也会响应取消**。provider 拿不到令牌，照样在后台慢慢发事件，但循环已经不听了，run 照样很快结束。测试量的是"循环有没有停"，而不是"provider 有没有停"。

可 provider 不停是个真问题：真正的 provider 里，这意味着 HTTP 连接一直开着、服务器一直在生成、token 一直在计费，而结果已经没人要了。

修法是让测试直接观察 provider：

```csharp
// FauxProvider 里：自己的工作收到取消时记一笔
catch (Exception e)
{
    if (e is OperationCanceledException)
    {
        Cancelled.TrySetResult();
    }
    ...
}

// 测试里：等 provider 自己报告取消
await provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
```

再做实验 4，这个测试在 5 秒超时后失败。

**教训：一个测试要检查的是你关心的那件事本身，而不是一个"通常会跟着发生"的旁证。** "run 很快结束"通常意味着取消传下去了，但并不总是。

## 7. 新增测试

| 测试 | 验证什么 |
|------|---------|
| `UpdatesCarryThePartialMessage` | message_update 带着部分消息和原始事件 |
| `EachRequestCarriesTheGrowingContext` | 第二次请求带着助手消息和工具结果 |
| `CancellationReachesTheProvider` | 取消传到 provider 自己的工作 |
| `ResolvedThroughTheModelRegistry` | ModelRegistry → Resolve → AsStreamFn 整条路 |
| `RealProviderThroughTheLoop` | 真正的 Ollama provider + 循环 |

最后一个值得单独说。pigo 的笔记把"字节 → 事件 → 循环"的全链路测试列为"以后可以考虑"。第 22 篇之后，pi-net 已经可以做到：

```text
循环 → Ollama provider → 编码请求 → transport → 假的 HTTP 回复（SSE） → OpenAI 解码器 → 循环
```

用一个按请求顺序回放 SSE 的 `HttpMessageHandler`，跑一次"工具调用 → 工具结果 → 文字"，再检查第二次请求的请求体里有 `tool_calls` 和 `role: tool`。**这一个测试同时覆盖了第 13、16、18、20、22 篇的代码。** faux provider 仍然是主 seam，这条只做冒烟测试：哪里断了它会告诉你，但要定位具体是哪一层，还得看那一层的单元测试。

## 8. 测试

```bash
dotnet test
```

524 个测试全部通过（第 22.1 篇的 514 个 + 本篇 10 个），连续跑了 3 次。

## 9. 动手实验

见第 6 节的表格，5 个实验我都做过，代码都已恢复。

**实验 6（思考）：** 把 `TextToolText` 里的 `FauxProvider` 换成第 18 篇的 `ScriptedStream`（只发 done），哪些断言会失败？

## 10. 自测题

**Q1.** 什么是 seam？faux provider 的 seam 在哪一层，为什么选这一层？

<details><summary>参考答案</summary>

seam 是可以替换一部分、其余保持原样的位置。faux provider 在 IProvider 这一层：上面的循环、钩子、工具执行全是真的，只替换网络。这样测的是循环的实际行为，不会因为内部实现调整而失效。

</details>

**Q2.** 第 18 篇的测试已经覆盖了循环，为什么还需要 faux provider？

<details><summary>参考答案</summary>

第 18 篇的假 stream 只发 done 事件，走不到 message_update 路径。faux provider 回放 start → delta → done，和真正的 provider 一样，覆盖了完整的流式路径。

</details>

**Q3.** 为什么说"断言效果，而不是断言调用"？举一个本篇的例子。

<details><summary>参考答案</summary>

钩子被调用但返回值被丢弃时，"被调用"的断言仍然通过。SixHooks 检查 provider 收到的 ApiKey 是 dyn-key、第二轮 Model 是 swapped-model，确认钩子的效果真的生效。

</details>

**Q4.** 实验 4 为什么一开始没被抓到？怎么修的？

<details><summary>参考答案</summary>

原来的测试只检查 run 很快结束，但循环自己读流时会响应取消，provider 拿不到令牌也不影响 run 结束。修法是让 FauxProvider 在自己的工作收到取消时完成一个 TaskCompletionSource，测试等它。

</details>

**Q5.** provider 收不到取消，在真实环境里会造成什么后果？

<details><summary>参考答案</summary>

HTTP 连接一直开着，服务器继续生成，token 继续计费，而结果已经没有人要了。

</details>

## 11. 掌握标准

- [ ] 能画出 Agent 的分层，指出 faux provider 的 seam 在哪里
- [ ] 能解释粗粒度和细粒度假 stream 的区别
- [ ] 能说出五个移植测试各自覆盖的循环行为
- [ ] 能解释"断言旁证"的风险，并举出实验 4 的例子
- [ ] 完成实验 4、6
- [ ] 自测题至少答对 4 道

## 12. 下一站预告

第 24 篇对应 pigo `59957c5`：**headless/stdio 运行模式和 CLI 入口**。到这里，pi-net 第一次可以作为一个程序运行起来。
