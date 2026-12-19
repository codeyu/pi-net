# 第 24.1 篇：用真实 Gemini 流量验证与修复

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：1 小时

## 1. 为什么有这一篇

前面 24 篇里，所有测试数据都是**手写**的：照着文档或 pigo 的测试，写出"服务器应该会发这样的 SSE"。第 24 篇做出了 `pinet` 命令，终于可以对着真实服务器跑一次。

用一个 Gemini 免费 key 真实运行之后，发现了三个手写测试数据测不出来的问题，其中一个是第 24 篇自己引入的 bug。

> **安全提醒：** key 放在 `.env` 里（已被 `.gitignore` 忽略），运行时只通过环境变量传给子进程，只出现在请求头里，不进 URL，不进日志，也不进录制文件。录制完用 `grep -F "$KEY"` 确认它没有出现在任何文件里。

## 2. 怎样接上 Gemini

pi-net 还没有原生的 Gemini provider，但 Gemini 提供了一个 **OpenAI 兼容接口**，可以直接用第 22 篇的 OpenRouter provider（它就是一个 OpenAI 兼容 driver）：

```powershell
$env:OPENROUTER_API_KEY = "<你的 Gemini key>"
pinet --model gemini-3.5-flash-lite `
      --base-url https://generativelanguage.googleapis.com/v1beta/openai `
      -p "用一句话说明什么是 SSE"
```

第一次尝试用的是 `gemini-2.5-flash`，服务器返回 404：这个模型对新用户已经不可用，建议换成 `gemini-3.5-flash-lite`。**模型名会过时**，这也是为什么真实测试有价值。

## 3. 问题一：失败被报告成成功（第 24 篇的 bug）

让模型读一个文件：

```text
{"type":"tool_execution_end","toolCallId":"call_39...","toolName":"read","isError":false}
{"type":"turn_end","stopReason":"end_turn","toolCalls":["read"]}
{"type":"turn_start"}
{"type":"turn_end","stopReason":"error"}
{"type":"agent_end","messageCount":2}
exit=0          ← 第二轮明明出错了
```

第二轮出错，退出码却是 0。原因要回到两篇之前：

- **第 18.1 篇**：run 的结果只记录真正进入上下文的消息。第二轮请求失败了，错误回复没有进入上下文，所以**不在结果里**。
- **第 24 篇**：照 pigo，优先用结果里最后一条助手消息判断成败。

两条规则合在一起：结果里最后一条助手消息是**第一轮**那条正常的消息，于是整个 run 被判为成功。

pigo 没有这个问题，因为 pigo 的结果里包含错误消息。pi-net 在第 18.1 篇改了结果的含义，第 24 篇却照搬了 pigo 依赖旧含义的那行代码。**改了一个约定，就要检查所有依赖它的地方。**

修复：以**最后一个 turn_end** 的消息为准，它永远是 run 的最后一次回复；没有任何 turn_end 时才用结果。

```csharp
lastAssistant ??= messages.OfType<AssistantMessage>().LastOrDefault();
```

测试 `FailureAfterAGoodTurnIsStillAFailure` 用一个"第一次调用正常、第二次抛 400"的 provider 复现了这个场景。

## 4. 问题二：thought_signature 在 OpenAI 兼容接口里

第二轮的错误信息是：

```text
Function call is missing a thought_signature in functionCall parts.
```

第 21.2 篇已经在原生接口里保留了 `thoughtSignature`。但 OpenAI 兼容接口把它放在一个 Google 自己的扩展字段里：

```json
"tool_calls": [{
  "extra_content": { "google": { "thought_signature": "EqQBCqEB..." } },
  "function": { "name": "get_weather", "arguments": "{\"city\":\"Paris\"}" },
  ...
}]
```

第 20 篇的 OpenAI 解码器不认识 `extra_content`，签名被丢掉了；下一轮请求不带签名，Gemini 3 就拒绝。

修复分两边：

- **解码器**：读 `extra_content.google.thought_signature`，存进 `ToolCallContent.ThoughtSignature`（第 21.2 篇加的字段，正好复用）；
- **编码器**：有签名时原样写回 `extra_content`；**没有签名时不写这个字段**。

第二点很重要：OpenRouter driver 还要接真正的 OpenAI 和其他网关。只有 Gemini 会产生签名，所以其他服务器永远看不到这个陌生字段。测试 `NoSignatureMeansNoExtraContent` 守住这一点。

## 5. 问题三：调用了工具，finish_reason 却是 stop

```json
{"choices":[{"delta":{...},"finish_reason":"stop"}]}
```

OpenAI 调用工具时返回 `"tool_calls"`，Gemini 的兼容接口返回 `"stop"`。第 21 篇的原生解码器早就处理过同样的事（"有 functionCall 就是 tool_use"），这里照做：

```csharp
"stop" when hasToolCalls => StopReasons.ToolUse,
```

为了能在最后判断"有没有工具调用"，解码器改成保存原始的 `finish_reason`，在生成消息时再映射。

## 6. 顺带发现：原生接口有真 id 了

原生 streamGenerateContent 的录制里：

```json
{"functionCall": {"name": "get_weather", "args": {"city": "Paris"}, "id": "call_7981679231055554654"}}
```

pigo（以及第 21 篇）认为 Gemini 不给 id，总是自己生成 `call_0`。现在有真 id 就用真 id。

## 7. 录制真实流做测试数据

5 段录制保存在 `tests/PiNet.Agent.Tests/Fixtures/gemini-live/`：

| 文件 | 接口 | 内容 |
|------|------|------|
| `openai-tool.sse` | OpenAI 兼容 | 工具调用 |
| `native-tool.sse` / `native-text.sse` | streamGenerateContent | 工具调用 / 纯文本 |
| `inter-tool.sse` / `inter-text.sse` | Interactions | 工具调用 / 纯文本 |

两个小细节：

- **测试项目**里加 `<None Include="Fixtures\**\*.sse" CopyToOutputDirectory="PreserveNewest" />`，测试从 `AppContext.BaseDirectory` 读文件。
- **`.gitattributes`** 里写 `*.sse -text`。这台机器 `core.autocrlf=true`，git 会把 LF 换成 CRLF，录制就不再是服务器发来的原样字节了。

这些录制也回答了第 21.1 篇当初没把握的几个问题：

| 21.1 的猜测 | 真实流量 |
|------------|---------|
| 事件可能有 `{"data": ...}` 外层 | 没有，是裸的 |
| `step.start` 可能带完整参数 | 只有占位的 `{}`，参数在 `arguments_delta` 里 → "分片优先"是对的 |
| 有工具调用时的状态 | `requires_action` |

还确认了第 21.2 篇的修复是必要的：原生纯文本的签名在**最后一个 text 为空的 part** 上。

## 8. 修复后的真实运行

```text
{"type":"tool_execution_end","toolCallId":"call_84...","toolName":"read","isError":false}
{"type":"turn_end","stopReason":"tool_use","toolCalls":["read"]}
{"type":"turn_start"}
{"type":"message_update","text":"The secret word is lantern."}
{"type":"turn_end","stopReason":"end_turn","text":"The secret word is lantern."}
{"type":"agent_end","messageCount":3}
exit=0
```

第二个任务是"写一首两行的诗到 poem.txt，再读回来数行数"：两次工具调用、三轮请求，文件真实写到了磁盘上。

## 9. 测试与实验

564 个测试全部通过（新增 9 个）。修复前，正好有 5 个新测试失败。

| 实验 | 改坏什么 | 被谁抓到 |
|------|---------|---------|
| 1 | headless 恢复成优先用结果 | `FailureAfterAGoodTurnIsStillAFailure` |
| 2 | 解码器丢掉签名 | `OpenAICompatToolCallKeepsTheThoughtSignature` |
| 3 | 编码器总是写 `extra_content` | `NoSignatureMeansNoExtraContent` |
| 4 | `stop` 不看工具调用 | `OpenAICompatStopWithToolCallsIsToolUse` |
| 5 | 总是生成 `call_N` | `NativeToolCallUsesTheRealId` |

**实验 6（动手）：** 用你自己的 key 运行第 2 节的命令，再把 `--model` 换成一个不存在的名字，看错误信息和退出码。

## 10. 自测题

**Q1.** 为什么第 24 篇照搬 pigo 的那行代码在 pi-net 里是错的？

<details><summary>参考答案</summary>

pigo 的 run 结果包含错误回复；pi-net 在第 18.1 篇改成只记录进入上下文的消息，错误回复不在结果里。"取结果里最后一条助手消息"就会拿到上一轮成功的消息。

</details>

**Q2.** 编码器为什么只在有签名时才写 `extra_content`？

<details><summary>参考答案</summary>

同一个 driver 也接真正的 OpenAI 和其他网关，它们不认识这个字段。只有 Gemini 会产生签名，没有签名就不写，其他服务器的请求保持不变。

</details>

**Q3.** 录制文件为什么要在 `.gitattributes` 里设 `-text`？

<details><summary>参考答案</summary>

`core.autocrlf=true` 会在检出时把 LF 换成 CRLF，录制就不再是服务器发来的原样字节；`-text` 让 git 按二进制对待，不做换行转换。

</details>

**Q4.** 手写的测试数据和真实录制，各自有什么局限？

<details><summary>参考答案</summary>

手写数据只能测出"你以为服务器会发什么"，测不出文档没写或已经变化的行为（比如 extra_content、finish_reason 是 stop、真 id）。真实录制是某一天某个模型的快照，模型名和字段之后还会变，也覆盖不到出错、截断等少见情况，所以两者要一起用。

</details>

## 11. 掌握标准

- [ ] 能解释"失败被报告成成功"的成因（18.1 + 24 两条规则叠加）
- [ ] 能说出 OpenAI 兼容接口里签名的位置，以及编码器为什么条件写回
- [ ] 能说明怎样把真实录制加为测试数据，以及 `-text` 的作用
- [ ] 完成实验 6
- [ ] 自测题至少答对 3 道
