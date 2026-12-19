# 第 20 篇：OpenAI 兼容解码器

> 对应 pigo 提交：`0d7bf81` Add OpenAI-compatible provider decoder (#29) (#64)
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 0d7bf81
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/openai.go` | `src/PiNet.Agent/OpenAIDecoder.cs` | OpenAI Chat Completions 流的解码器 |
| （无） | `src/PiNet.Agent/ToolArgumentsBuffer.cs` | 从第 19 篇抽出的工具参数逻辑 + 通用的流内错误 |
| `internal/agent/openai_test.go` | `tests/PiNet.Agent.Tests/OpenAIDecoderTests.cs` | 7 个移植 + 17 个新增 |
| `anthropic_test.go` 的 `feedSSE` 跳过 `[DONE]` | `tests/PiNet.Agent.Tests/SseFixtures.cs` | 两个解码器共用的测试辅助 |
| `docs/issue#0029.html` | `docs/issue-0029.html` | 实现笔记 |

OpenAI 的 Chat Completions 流式格式不只 OpenAI 用：OpenRouter、Groq、DeepSeek、本地的 Ollama / vLLM / LM Studio 等大多数服务都"兼容 OpenAI 接口"。**写一个解码器，就能接上一大批模型。**

## 2. 换个 URL 就是另一家服务

不同的兼容服务，区别主要在地址（和 API key）：

```text
https://api.openai.com/v1/chat/completions
https://openrouter.ai/api/v1/chat/completions
http://localhost:11434/v1/chat/completions      ← 本地 Ollama
```

地址是 **transport** 的事：第 9 篇的 `TransportConfig.NewRequest` 负责构造 HTTP 请求。解码器只看收到的数据，完全不知道 URL。所以同一个 `OpenAIDecoder` 可以用于所有兼容服务。

这就是第 19 篇说的分层的好处：

```text
                    ┌─ NewRequest: api.openai.com     ─┐
transport（网络） ──┼─ NewRequest: openrouter.ai      ─┼──→ OpenAIDecoder
                    └─ NewRequest: localhost:11434    ─┘
transport（网络） ────── NewRequest: api.anthropic.com ────→ AnthropicDecoder
```

## 3. 和 Anthropic 对比

同样一个"先说一句话、再调用工具"的回复：

**OpenAI**（每个 `data:` 是一个 chunk）：

```text
{"id":"chatcmpl-1","model":"gpt-4o","choices":[{"delta":{"role":"assistant"}}]}
{"choices":[{"delta":{"content":"Let me "}}]}
{"choices":[{"delta":{"content":"check."}}]}
{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"get_weather","arguments":"{\"city\":"}}]}}]}
{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":" \"SF\"}"}}]}}]}
{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}
{"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":8}}
[DONE]
```

| | Anthropic | OpenAI |
|---|-----------|--------|
| 事件类型 | 有 `type` 字段，8 种 | 没有类型，全是 chunk，看里面有什么 |
| 内容块 | 每个块有 index，有开始和结束 | 文字只有一段；工具调用有 index，**没有结束信号** |
| 思考 | `thinking` 块 | 标准格式里没有（o 系列模型另说） |
| 停止原因 | `message_delta.stop_reason` | `choices[].finish_reason` |
| 用量 | 开头给输入，最后给输出 | 最后一个 chunk 一起给（需要请求时开启） |
| 结束 | `message_stop` 事件 | `data: [DONE]`，transport 层就丢掉了 |
| 流内错误 | `error` 事件 | 有些网关在 chunk 里放一个 `error` 对象 |

两个解码器输出的都是同样的 6 种统一事件，后面的第 7 篇、第 18 篇完全不需要知道模型是哪家的。

## 4. 解码器

### 4.1 结构

```csharp
private readonly StringBuilder _text = new();
private readonly SortedDictionary<int, ToolCall> _toolCalls = [];
```

文字只有一段，一个 `StringBuilder` 就够了。工具调用按 `index` 归集，和第 19 篇一样用 `SortedDictionary`，保证按 index 排序。

为什么工具调用需要 index？模型可以**并行**调用多个工具，它们的分片可能交错到达：

```text
tool_calls[index=1] id=call_b {"path":
tool_calls[index=0] id=call_a {"path":
tool_calls[index=1]           "b.txt"}
tool_calls[index=0]           "a.txt"}
```

只有 index 能告诉我们每一片属于哪个调用。测试 `ParallelToolCallsInterleave` 用的就是这个顺序。实验 2 换成 `Dictionary`（按插入顺序），`call_b` 排到了前面，测试失败。

`id` 和 `name` 通常只在第一片出现，后面的片只有 `arguments`。所以只在非空时更新：

```csharp
if (delta.Id is { Length: > 0 } id)
    call.Id = id;
```

### 4.2 null：Go 和 C# 的差别

真实的 OpenAI chunk 会**显式地**发 null：

```json
{"choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":null},"logprobs":null,"finish_reason":null}],"usage":null}
```

Go 的 `json.Unmarshal` 把 null 变成零值（字符串变 `""`，切片变 `nil`），代码里 `range nil` 也不会出错。C# 里这些字段必须声明成可空，遍历前要兜底：

```csharp
private sealed record WireChunk(string? Id, string? Model, List<WireChoice>? Choices, WireUsage? Usage, WireError? Error);
...
foreach (var choice in chunk.Choices ?? [])
    foreach (var delta in choice.Delta?.ToolCalls ?? [])
```

有的网关在最后的用量 chunk 里**干脆没有** `choices` 字段（pigo 文件开头的注释里写的就是这种形状）。实验 4 把 `chunk.Choices ?? []` 改成 `chunk.Choices!`，测试 `UsageChunkWithoutChoices` 抛 `NullReferenceException` 失败。

注意 `!`（null 宽恕运算符）只是告诉编译器"别警告我"，**运行时什么都不检查**。它让警告消失，但不让 null 消失。

### 4.3 id 不能被后面的空值覆盖

用量 chunk 常常没有 `id` 和 `model`。如果写成 `_responseId = chunk.Id`，最后一个 chunk 就会把已经记下的 id 覆盖成 null。所以只在非空时更新。实验 3 去掉这个判断，`LaterChunksWithoutIdKeepTheId` 失败。

### 4.4 只有流结束才算完成

Anthropic 每个块有 `content_block_stop`，OpenAI **没有**"这个工具调用的参数传完了"的信号。`[DONE]` 在 transport 层就被丢掉了，解码器根本看不到。所以解码器能确定"所有参数都完整了"的时刻只有一个：`Finish`，也就是流结束的时候。

```csharp
public IReadOnlyList<AssistantMessageEvent> Finish()
{
    if (_done) return [];
    _done = true;
    foreach (var call in _toolCalls.Values)
        call.Arguments.Closed = true;   // 流结束：所有参数都完整了
    ...
}
```

这意味着流式输出的过程中，OpenAI 工具调用的参数**一直是原文字符串**，即使 JSON 已经完整。测试 `ArgumentsStayRawTextUntilTheStreamEnds` 守住这一点。实验 1 去掉这一行，最终消息的参数也成了字符串，3 个测试失败。

那 `finish_reason` 呢？它出现时，工具调用确实都传完了。但它之后通常只剩一个用量 chunk，而用量 chunk 不产生任何事件，所以在这里标记结束从外面**观察不到任何区别**。不能被观察到的行为就不写。

## 5. 重构：两个解码器共用的部分

写 OpenAI 解码器时，第 19 篇里处理工具参数的那段逻辑（空、未结束、结束且合法、结束但不合法，四种情况）原样又需要一份。pigo 两边各写各的，因为 Go 版只有几行（拼字符串、转 `RawMessage`）。C# 版的逻辑更复杂，复制一份，迟早两边不一致。

所以把它抽成一个类：

```csharp
internal sealed class ToolArgumentsBuffer
{
    public bool Closed { get; set; }
    public void Append(string? fragment) { ... }
    public JsonElement ToElement() { ... }
}
```

第 19 篇的 `Block` 改成持有一个缓冲：

```csharp
public ToolArgumentsBuffer ToolArguments { get; } = new();

public bool Closed
{
    get => ToolArguments.Closed;
    set => ToolArguments.Closed = value;
}
```

**重构的安全网是测试**：改完后先跑 Anthropic 的 25 个测试，全部通过，才开始写 OpenAI 的代码。

同样，第 19 篇的 `AnthropicStreamException` 推广成了 `ProviderStreamException`，多一个 `Provider` 属性，两个解码器共用，消息格式和 pigo 一样：

```text
anthropic overloaded_error: Overloaded
openai rate_limit_exceeded: slow down
openai stream error                    ← 没有详情时
```

测试辅助也一样：pigo 的两个测试文件在同一个 Go 包里，可以直接共享 `feedSSE`。C# 的测试类之间不能调用对方的 private 方法，所以 `FeedSse`、`Lines`、`TransportFor`、`SchemaTool` 移到了一个 internal 静态类 `SseFixtures` 里。pigo 这次在 `feedSSE` 里加的"跳过 `[DONE]`"也放在这里。

## 6. 停止原因

```csharp
internal static string MapFinishReason(string reason) => reason switch
{
    "length" => StopReasons.Length,
    "tool_calls" or "function_call" => StopReasons.ToolUse,
    _ => StopReasons.EndTurn,   // stop、content_filter，以及未来的新值
};
```

`function_call` 是 OpenAI 旧版的工具调用方式，有些兼容服务还在用。`content_filter`（内容被过滤）当作正常结束，这和 pigo 一致。不过这个选择值得想一想，见自测题 Q6。

## 7. 测试

```bash
dotnet test
```

424 个测试全部通过（第 19 篇的 400 个 + 本篇 24 个）。

| 新增的测试 | 验证什么 |
|-----------|---------|
| `RealChunksCarryNulls` | 真实 chunk 里的各种 null |
| `UsageChunkWithoutChoices` | 没有 choices 字段的用量 chunk |
| `ParallelToolCallsInterleave` | 并行工具调用的分片交错到达 |
| `ArgumentsStayRawTextUntilTheStreamEnds` | 参数在流结束前一直是原文 |
| `CutShortToolInputIsRejectedNotRun` | 切断的参数过不了校验 |
| `ToolWithoutArgumentsGetsAnEmptyObject` | 没有参数时是 `{}` |
| `FinishReasonMapping`（6 组） | 停止原因映射 |
| `UsageOnlyChunkEmitsNothing` | 用量 chunk 不产生事件 |
| `LaterChunksWithoutIdKeepTheId` | id 不被覆盖 |
| `InlineErrorWithoutDetails` | 没有详情的错误 |
| `DoneIsEmittedOnce` | done 只发一次 |
| `InlineErrorBecomesATerminalErrorThroughTransport` | 流内错误经过 transport 的完整路径 |

## 8. 动手实验

**实验 1：Finish 不标记结束。** 删掉 `call.Arguments.Closed = true;`。

**实验 2：插入顺序。** `SortedDictionary` 换成 `Dictionary`。

**实验 3：id 被覆盖。** 把 id 的更新改成 `_responseId = chunk.Id;`。

**实验 4：假设 choices 一定存在。** 把 `chunk.Choices ?? []` 改成 `chunk.Choices!`。

**实验 5：忽略流内错误。** 给 `if (chunk.Error is { } error)` 加上 `&& false`。想一想：如果没有这个检查，用户会看到什么？

**实验 6：接一个真实的服务（可选）。** 如果你本地装了 Ollama，可以用 `curl` 看看它的流式输出，和测试里的录制数据对比：

```powershell
curl.exe -N http://localhost:11434/v1/chat/completions -H "Content-Type: application/json" -d '{\"model\":\"llama3.2\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}'
```

实验 1～5 我都做过，每个都让对应的测试失败（实验 1 是 3 个，实验 5 也是 3 个），代码都已恢复。

## 9. 自测题

**Q1.** 为什么同一个 `OpenAIDecoder` 能用于 OpenAI、OpenRouter、本地 Ollama？

<details><summary>参考答案</summary>

它们用同样的流式格式，区别主要在 URL 和 key。URL 是 transport 的 NewRequest 决定的，解码器只解析收到的数据，不知道 URL。

</details>

**Q2.** OpenAI 的工具调用分片为什么需要 index？

<details><summary>参考答案</summary>

模型可以并行调用多个工具，分片可能交错到达；id 和 name 通常只在第一片出现，后面的片只有 arguments。只有 index 能把每一片归到正确的调用上。

</details>

**Q3.** 为什么 OpenAI 的工具参数要等到 Finish 才解析，而 Anthropic 在 content_block_stop 就解析？

<details><summary>参考答案</summary>

Anthropic 每个块有结束事件；OpenAI 没有"某个调用的参数传完了"的信号，[DONE] 又在 transport 层被丢掉，解码器能确定参数完整的时刻只有流结束（Finish）。finish_reason 之后不再产生快照，在那里标记观察不到区别。

</details>

**Q4.** Go 版不需要处理 null，C# 版为什么需要？`!` 运算符能解决吗？

<details><summary>参考答案</summary>

Go 的 Unmarshal 把 null 变成零值，range nil 也不出错；C# 反序列化后 null 就是 null，直接遍历会抛 NullReferenceException，所以字段声明为可空、遍历时用 ?? []。! 只是压掉编译器警告，运行时不做任何检查，解决不了。

</details>

**Q5.** 为什么把工具参数逻辑抽成 `ToolArgumentsBuffer`，而 pigo 没有抽？重构时靠什么保证没改坏？

<details><summary>参考答案</summary>

Go 版只是拼字符串转 RawMessage，几行重复无所谓；C# 版有四种情况，复制两份容易不一致。重构后先跑 Anthropic 的 25 个测试，全部通过再继续。

</details>

**Q6.** `content_filter` 映射成 `end_turn`，你觉得合理吗？

<details><summary>参考答案</summary>

开放题。这样做的好处是不会把新出现的停止原因当作错误；坏处是回复被过滤截断时，Agent 会当作模型正常说完了，用户和模型都不知道内容被截掉了。也可以考虑映射成 error 或单独的停止原因，让上层提示用户。pi-net 目前和 pigo 保持一致。

</details>

## 10. 掌握标准

- [ ] 能说出 OpenAI 和 Anthropic 流式格式的至少 5 处不同
- [ ] 能解释 transport / 解码器分层为什么让"兼容服务"天然成立
- [ ] 能解释并行工具调用的 index 归集
- [ ] 能处理 JSON 里的 null，知道 `!` 和 `?? []` 的区别
- [ ] 能说出这次重构抽出了哪些东西，为什么
- [ ] 完成实验 2、4、5
- [ ] 自测题至少答对 5 道

## 11. 下一站预告

第 21 篇对应 pigo `5f374f4`：**Gemini 解码器**。Google 的格式又不一样：工具调用不是分片到达的，而是一次给出完整的参数对象。三个解码器放在一起，统一事件这一层的价值会更明显。
