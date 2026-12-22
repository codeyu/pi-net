# 第 28.1 篇：打断之后，对话还能继续

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：40 分钟

## 1. 问题

第 28 篇让所有 prompt 共用一个上下文。这带来一个以前没有的要求：**上下文任何时候都必须是合法的**，因为它会跟着后面每一次请求，还会存进文件。

run 正常结束时没有问题。被打断或出错时，会留下三种残缺：

| 留下的消息 | 什么时候发生 | 发出去的问题 |
|-----------|-------------|-------------|
| 工具调用没有结果 | 模型还在输出工具调用时按 Ctrl+C，或者连接断开 | OpenAI、Anthropic 的协议要求每个调用后面都有结果 |
| 参数只有半截，如 `{"pa` | 同上 | `arguments` 不是合法的 JSON |
| 空的 assistant 消息 | 流中途出错，错误消息替换了半截内容 | Anthropic 的请求里会出现空文本块 |

最麻烦的是它**不会自己好**：残缺的消息一直留在历史里，之后每个 prompt 都带着它。重启再 `--continue` 也没用，因为文件里也有。

> 验证范围：第一种用真实的 Gemini 试过，它能接受。OpenAI 和 Anthropic 没有 key，没有实测，依据是它们的协议要求。

pigo 的写法相同（`stream_response.go` 的 `backfill`），有同样的情况。

## 2. 在哪里修

有三个地方可以动手：

| 位置 | 问题 |
|------|------|
| 打断的那一刻，把残缺的删掉 | 打断的路径很多（取消、断线、超时、抛异常），漏一条就不行；已经存坏的会话也修不了 |
| 保存或加载会话时 | 同一次运行里的下一个 prompt 不经过文件 |
| **发请求之前** | 每个请求都经过这里，不管残缺是怎么来的 |

选第三个。所有请求都经过 `StreamAssistantResponseAsync`，那里本来就要给消息列表做一份副本：

```csharp
var llm = new LlmContext(agentContext.SystemPrompt, ContextRepair.ForRequest(messages), [.. agentContext.Tools]);
```

**只改副本，不改历史。** 会话文件里保留真实发生过的事，界面重放时也还能看到那次没完成的调用。

## 3. 怎么修：看回复有没有说完

没有结果的调用，有两种处理：删掉，或者补一条结果。选哪种，要看工具**有没有可能已经执行**：

| 回复 | 怎么判断 | 工具可能执行过吗 | 处理 |
|------|---------|----------------|------|
| 没说完 | 没有 `StopReason`，或是 `error` / `aborted` | 不可能，循环要等回复结束才执行工具 | 删掉调用，保留已经说出的文字 |
| 说完了 | 有 `StopReason`，如 `tool_use` | **可能** | 补一条错误结果 |

第二种补的内容是：

```text
The run was interrupted before this tool call returned a result.
It may or may not have taken effect; check before repeating it.
```

如果直接删掉，模型不知道自己调用过，可能把"追加一行"再做一遍。告诉它"不确定，先检查"更安全。

最后，如果一条回复既没有文字，也没有工具调用，就整条不发。

### ID 只在本轮里匹配

工具结果靠 ID 找到对应的调用。判断"有没有结果"时，只看**紧跟在这条回复后面**的那几条结果，不在整个历史里找。有些网关每一轮都从同一个 ID 开始编号，在整个历史里找，会把别的轮次的结果当成这一轮的。

## 4. 测试

697 个测试全部通过（第 28 篇的 688 个 + 本篇 9 个）。

| 测试 | 验证什么 |
|------|---------|
| `AHealthyConversationIsUnchanged` | 正常对话原样发送 |
| `ToolCallsOfACutOffReplyAreRemoved` | 没说完：删调用，留文字 |
| `MissingResultsOfACompleteReplyAreFilledIn` | 说完了：补结果 |
| `RepliesWithNothingToSendAreLeftOut` | 空回复不发 |
| `AReusedIdInALaterTurnDoesNotCountAsAnAnswer` | ID 重复 |
| `ADroppedConnectionDoesNotPoisonTheNextRun` | 连接在工具调用中途断开 |
| `AfterInterruptingAToolCallTheConversationGoesOn` | 整个流程：真的按 Ctrl+C，继续聊，再从文件恢复 |

## 5. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不修复 | 2 个失败 |
| 2 | 没结果的调用一律删掉 | 2 个失败 |
| 3 | 一律补结果 | 5 个失败 |
| 4 | 空回复照样发 | 6 个失败 |
| 5 | 在整个历史里找 ID | `AReusedIdInALaterTurnDoesNotCountAsAnAnswer` 失败 |
| 6 | 直接改存着的历史 | 2 个失败 |
| 7 | 没有 `StopReason` 时当作说完了 | 3 个失败 |

都做过，代码都已恢复。

**实验 8（动手）：** 在 `pinet` 里让它写一个很长的文件，刚看到开始输出就按 Ctrl+C，再问一句别的。然后打开 `~/.pinet/sessions/` 里的文件，找到那条没有结果的 `toolCall`。

## 6. 自测题

**Q1.** 为什么第 27 篇没有这个问题？

<details><summary>参考答案</summary>

那时每个 prompt 都用新的上下文，残缺的消息跟着旧上下文一起丢掉了。

</details>

**Q2.** 为什么在发请求前修，而不是在打断时修？

<details><summary>参考答案</summary>

打断的路径很多，容易漏；而所有请求都经过同一个地方。另外，已经存坏的会话也能修好。

</details>

**Q3.** 为什么不把修复后的列表写回历史？

<details><summary>参考答案</summary>

历史应该是真实发生过的事。写回去会丢掉"那次调用被打断了"这个信息，重放和排查问题时都看不到。

</details>

**Q4.** 回复已经说完、但没有结果的调用，为什么不能删？

<details><summary>参考答案</summary>

工具可能已经执行过，比如文件已经写了。删掉后模型不知道，可能重复执行有副作用的操作。

</details>

## 7. 掌握标准

- [ ] 能说出三种残缺各自怎么产生
- [ ] 能解释"删掉"和"补结果"的区别
- [ ] 能说出为什么只改副本
- [ ] 自测题至少答对 3 道
