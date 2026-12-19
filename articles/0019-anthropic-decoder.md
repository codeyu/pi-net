# 第 19 篇：Anthropic 流式解码器

> 对应 pigo 提交：`16af03b` Add Anthropic Messages API streaming decoder (#63)
> 对应 pi-net 提交：本篇
> 预计学习时间：2.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 16af03b
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/anthropic.go` | `src/PiNet.Agent/AnthropicDecoder.cs` | 把 Anthropic 的 SSE 事件翻译成统一的流事件 |
| `internal/agent/anthropic_test.go` | `tests/PiNet.Agent.Tests/AnthropicDecoderTests.cs` | 7 个移植 + 18 个新增 |
| `docs/issue#0028.html` | `docs/issue-0028.html` | 实现笔记 |

到第 18 篇为止，Agent 循环已经能跑了，但模型一直是测试里**写好剧本的假模型**。从这一篇开始接真实的模型服务。

第 9 篇的 transport 已经能发 HTTP 请求、按 SSE 格式切出一条条 `data:`，然后交给一个 `IDecoder`：

```csharp
public interface IDecoder
{
    IReadOnlyList<AssistantMessageEvent> Decode(string payload);
    IReadOnlyList<AssistantMessageEvent> Finish();
}
```

当时只有测试用的假解码器。这一篇写第一个真的：**Anthropic Messages API 的解码器**。

```text
HTTP 响应（SSE）  →  transport 切成 data 行  →  AnthropicDecoder  →  统一的 6 种流事件  →  第 7 篇 / 第 18 篇
```

解码器只关心"Anthropic 说了什么"，不关心网络；transport 只关心网络，不关心是哪家模型。下一篇的 OpenAI 解码器也插在同一个位置。

## 2. Anthropic 的事件序列

一次带工具调用的回复，服务器推送的事件大致是这样（测试里的 `ToolUseSse` 就是这样一段录制数据）：

```text
message_start         {"message":{"id":"msg_01ABC","model":"claude-opus-4-8","usage":{"input_tokens":42,...}}}
content_block_start   index 0, thinking
content_block_delta   index 0, thinking_delta "Let me think. "
content_block_delta   index 0, thinking_delta "Use the tool."
content_block_delta   index 0, signature_delta "sigABC"
content_block_stop    index 0
content_block_start   index 1, text
content_block_delta   index 1, text_delta "I'll check "
content_block_delta   index 1, text_delta "the weather."
content_block_stop    index 1
content_block_start   index 2, tool_use  id=toolu_01 name=get_weather
content_block_delta   index 2, input_json_delta "{\"city\":"
content_block_delta   index 2, input_json_delta " \"SF\"}"
content_block_stop    index 2
message_delta         stop_reason=tool_use, usage.output_tokens=57
message_stop
```

要点：

- 一条回复由多个**内容块**组成（思考、文字、工具调用），每个块有一个 `index`
- 每个块的内容是**一段一段**到达的（delta），要拼起来
- 工具参数是 JSON，但也是**分段**到达的：`{"city":` 和 ` "SF"}` 单独看都不是合法 JSON
- 停止原因和输出 token 数在**最后**才知道（`message_delta`）

解码器是**有状态的**：它要记住每个块拼到哪了，每收到一个 delta，就输出一份"到目前为止的完整消息"（partial）。UI 拿着这个快照就能实时显示。

## 3. 解码器的结构

### 3.1 按 index 归集

```csharp
private readonly SortedDictionary<int, Block> _blocks = [];
```

每个块是一个 `Block`，里面有文字、思考、签名、工具 ID / 名字 / 参数 JSON 的累积缓冲。

Go 版用 `map[int]*anthropicBlock` 加一个 `order` 切片记录首次出现的顺序，输出时再 `sort.Ints` 排序，最终就是**按 index 排序**。C# 的 `SortedDictionary` 一步到位：遍历它就是按键排序的。

实验 1 换成普通的 `Dictionary`（遍历顺序是插入顺序），测试 `BlocksAreOrderedByIndexNotArrival`（先收到 index 1，再收到 index 0）失败。

### 3.2 每个事件输出一份快照

```csharp
private AssistantMessage Partial()
{
    var content = new List<Content>(_blocks.Count);
    foreach (var block in _blocks.Values)
        content.Add(block.Kind switch
        {
            "thinking" or "redacted_thinking" => new ThinkingContent(block.Thinking.ToString()) { ... },
            "tool_use" => new ToolCallContent(block.ToolId, block.ToolName, block.Arguments()),
            _ => new TextContent(block.Text.ToString()),
        });
    return new AssistantMessage(content) { ... };
}
```

每次都**新建**一个列表和新的内容对象。`StringBuilder.ToString()` 每次返回一个新字符串，所以早先发出的快照不会随着后面的 delta 改变。测试 `SnapshotsDoNotChangeLater` 守住这一点：如果快照之间共享可变状态，UI 显示的历史快照就会被悄悄改写。

### 3.3 解析信封：私有 record + 蛇形命名

Anthropic 的字段名是 `snake_case`（`content_block`、`partial_json`、`stop_reason`）。C# 用私有 record 描述线上格式：

```csharp
private sealed record WireEvent(
    string? Type, int Index, WireMessage? Message, WireContentBlock? ContentBlock,
    WireDelta? Delta, WireUsage? Usage, WireError? Error);

private static readonly JsonSerializerOptions WireOptions = new()
{
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
};
```

`JsonNamingPolicy.SnakeCaseLower`（.NET 8 起）自动把 `ContentBlock` 对应到 `content_block`，不用每个属性都写 `[JsonPropertyName]`。

所有字段都可空：不同类型的事件只带其中一部分字段，没有的就是 null。这和 Go 版用指针字段（`*struct{...}`）是同一个意思。

这些类型是 `private` 的：它们只是线上格式的描述，不应该泄漏到解码器外面。外面只看到统一的 `AssistantMessage`。

## 4. 工具参数：C# 版最大的不同

### 4.1 问题

Go 的工具参数类型是 `json.RawMessage`，本质就是 `[]byte`，**什么都能装**，包括不完整的 JSON：

```go
args := json.RawMessage(strings.TrimSpace(b.toolJSON.String()))   // 可能是 {"city":
```

C# 的 `ToolCallContent.Arguments` 是 `JsonElement`，它是**已经解析好**的 JSON，只能装合法的 JSON。`{"city":` 根本造不出来。

### 4.2 做法

```csharp
public JsonElement Arguments()
{
    var raw = _toolJson.ToString().Trim();
    if (raw.Length == 0)
        return EmptyObject;                              // 没有参数：{}（同 Go）
    if (!Closed)
        return JsonSerializer.SerializeToElement(raw);   // 还在流式输出：原文作为 JSON 字符串
    if (_parsedArguments is { } cached)
        return cached;
    try
    {
        using var doc = JsonDocument.Parse(raw);
        _parsedArguments = doc.RootElement.Clone();      // 块结束：解析一次，缓存
    }
    catch (JsonException)
    {
        _parsedArguments = JsonSerializer.SerializeToElement(raw);   // 解析失败：仍是字符串
    }
    return _parsedArguments.Value;
}
```

分四种情况：

| 情况 | 参数 | 理由 |
|------|------|------|
| 没有参数 | `{}` | 和 Go 一样 |
| 块还没结束 | `"{\"city\":"`（JSON 字符串） | UI 仍然能显示"正在输入的参数"；不用每个片段都尝试解析 |
| 块结束，JSON 合法 | `{"city":"SF"}`（对象） | 正常情况 |
| 块结束，JSON 不合法 | 字符串 | 见 4.3 |

`SerializeToElement(raw)` 把一个 C# 字符串变成一个 JSON 字符串值，比如 `{"city":` 变成 `"{\"city\":"`。这样它就是合法的 JSON 了，只是类型是字符串而不是对象。

`doc.RootElement.Clone()`：`JsonDocument` 持有一块租来的内存，`using` 结束时归还；`RootElement` 指向那块内存，归还后就失效了。`Clone()` 复制出一个独立的元素。**忘了 Clone 是 System.Text.Json 的经典 bug**，通常表现为过一会儿读到垃圾数据或 `ObjectDisposedException`。

### 4.3 为什么解析失败不用 `{}`

什么时候块结束了 JSON 还不合法？流被中途切断：比如网络断了，`Finish` 把所有块当作结束处理，而 write 工具的参数只到了一半：

```json
{"path":"a.txt","content":"hal
```

如果解析失败时用 `{}` 兜底，Agent 循环会拿着**空参数**去执行工具。对 `ls` 来说，空参数是"列出根目录"，它会真的执行。**把"不知道参数是什么"变成"参数为空"，和第 17.1 篇的空集合陷阱是同一类错误。**

保持字符串的话，工具的 schema 要求参数是 object，第 4 篇的校验会拒绝它，工具不执行，模型收到一个"参数无效"的错误。这和 Go 版的结果一致：Go 里不合法的 `RawMessage` 也过不了校验。

测试 `CutShortToolInputIsRejectedNotRun` 用一个真实的 schema 验证校验会失败。实验 2 把兜底改成 `{}`，这个测试失败。

### 4.4 什么时候算"块结束"

pigo 收到 `content_block_stop` 时什么都不做（参数一直是原文，不需要解析）。C# 版要在这里标记块结束：

```csharp
case "content_block_stop":
    if (_blocks.TryGetValue(ev.Index, out var closed))
        closed.Closed = true;
    return [];
```

`FinishDone` 也会把所有还没结束的块标记为结束。

**我第一次做实验时，这里漏了测试。** 实验 3 删掉 stop 的处理，实验 5 去掉"未结束就返回字符串"那一段（改成每次都尝试解析），**两个实验都没让任何测试失败**。

原因：现有测试只检查最终消息，而 `FinishDone` 会兜底把所有块标记为结束，最终结果总是对的。漏掉的是**中间**的快照：

- 工具块结束后、`message_stop` 之前（比如后面还有一个文字块在输出），快照里的参数应该已经是对象了
- 块没结束时，即使 JSON 碰巧已经完整（`{"a":1}` 后面可能还有 `,"b":2}`），也不应该提前当作最终参数

于是补了测试 `ArgumentsBecomeAnObjectWhenTheBlockCloses`，两个实验都失败了。**实验没让测试失败，说明测试有漏洞**，这正是做破坏性实验的意义。

## 5. 停止原因和用量

```csharp
internal static string MapStopReason(string reason) => reason switch
{
    "max_tokens" => StopReasons.Length,
    "tool_use" => StopReasons.ToolUse,
    _ => StopReasons.EndTurn,   // end_turn、stop_sequence，以及未来的新值
};
```

`max_tokens` 映射成 `length`，第 18 篇的循环看到它就不执行工具。不认识的值当作正常结束，而不是错误：服务商以后加了新的停止原因，Agent 不会因此报错。

用量：`message_start` 带输入 token 数，`message_delta` 带输出 token 数。pigo 假设 `message_delta` 里的是**累积值**，所以直接覆盖。实验 4 改成累加，`ToolUseStream` 失败（`message_start` 里的 1 加上 57，得到 58）。

如果最后也没收到 `message_delta`（流被切断），停止原因默认是 `end_turn`：

```csharp
if (message.StopReason is null)
    message = message with { StopReason = StopReasons.EndTurn };
```

`with` 表达式复制一个 record 并修改指定属性，原对象不变。

## 6. 错误

两种错误：

| 情况 | 解码器 | transport |
|------|--------|-----------|
| 不是合法的 JSON | 抛 `JsonException`："anthropic: parse event: ..." | 变成终态 `StreamErrorEvent` |
| Anthropic 发来 `error` 事件（比如服务过载） | 抛 `AnthropicStreamException` | 同上 |

```csharp
public sealed class AnthropicStreamException(string errorType, string message) : Exception(message)
{
    public string ErrorType { get; } = errorType;
}
```

Go 版只返回一个错误字符串。C# 用一个异常类型，带上 `ErrorType`（比如 `overloaded_error`）。以后要区分"可以重试的错误"（过载）和"不能重试的错误"（认证失败）时，直接看 `ErrorType`，不用去解析消息文本。

解码器只管抛，transport 负责把异常变成流里的错误事件（第 9 篇的"双重失败模型"）。集成测试 `ErrorEventBecomesATerminalErrorThroughTransport` 走完整条路径：一段先有文字、后有 error 事件的 SSE，经过 transport，最后一个事件是 `StreamErrorEvent`，停止原因是 `error`。

## 7. 测试

```bash
dotnet test
```

400 个测试全部通过（第 18.1 篇的 375 个 + 本篇 25 个）。

测试的录制数据用 C# 11 的**原始字符串字面量**（`"""..."""`），里面的引号和反斜杠都不用转义，和 pigo 的 Go 反引号字符串一样直观。拼 JSON 的辅助函数用了**插值原始字符串**：

```csharp
$$$"""{"type":"content_block_delta","index":{{{index}}},"delta":{"type":"text_delta","text":{{{JsonSerializer.Serialize(text)}}}}}"""
```

开头有几个 `$`，插值就用几个 `{`。JSON 里有连续的 `}}`，所以要用三个 `$`；用两个的话编译器会报错，说连续的 `}}` 不能当作内容。我第一次写的就是两个。

| 新增的测试 | 验证什么 |
|-----------|---------|
| `PartialToolArgumentsAreTheRawText` | 块未结束时参数是原文字符串，结束后是对象 |
| `ArgumentsBecomeAnObjectWhenTheBlockCloses` | 中途完整的 JSON 也不提前解析；stop 后的快照是对象 |
| `ToolWithoutInputGetsAnEmptyObject` | 没有参数时是 `{}` |
| `CutShortToolInputIsRejectedNotRun` | 切断的参数过不了校验 |
| `SnapshotsDoNotChangeLater` | 早先的快照不被改写 |
| `BlocksAreOrderedByIndexNotArrival` | 按 index 排序 |
| `DeltaForUnseenIndexIsKept` | 没见过的 index 也不丢数据 |
| `StopReasonMapping`（5 组） | 停止原因映射 |
| `PingAndUnknownEventsAreIgnored` | 向前兼容 |
| `ErrorEventWithoutDetails` | 没有详情的错误事件 |
| `UsageIsAbsentWhenNothingWasReported` | 没有用量时 Usage 为 null |
| `ZeroUsageInMessageDeltaKeepsEarlierValues` | 0 不覆盖已有的值 |
| `DoneIsEmittedOnce` | done 只发一次 |
| `ErrorEventBecomesATerminalErrorThroughTransport` | 错误经过 transport 的完整路径 |

## 8. 动手实验

**实验 1：到达顺序。** 把 `SortedDictionary` 换成 `Dictionary`。

**实验 2：`{}` 兜底。** 把解析失败时的 `SerializeToElement(raw)` 换成 `EmptyObject`。

**实验 3：stop 不标记结束。** 删掉 `closed.Closed = true;`。先在**删掉** `ArgumentsBecomeAnObjectWhenTheBlockCloses` 的情况下跑一次，体会"测试全绿但代码是错的"。

**实验 4：用量累加。** 把 `_outputTokens = usage.OutputTokens` 改成 `+=`。

**实验 5：每次都解析。** 删掉 `if (!Closed) { return ...; }` 这一段。

**实验 6：忘记 Clone。** 把 `doc.RootElement.Clone()` 改成 `doc.RootElement`，跑 `ToolUseStream`，看看是什么错误。

实验 1～5 我都做过，结果和描述一致（实验 3、5 是补测试之前和之后各做了一次），代码都已恢复。实验 6 留给你。

## 9. 自测题

**Q1.** 为什么解码器必须是有状态的？

<details><summary>参考答案</summary>

内容是分段到达的：文字、思考、工具参数都要跨多个事件拼接；停止原因和输出用量在最后才知道。解码器要记住每个块拼到哪了，每次输出到目前为止的完整快照。

</details>

**Q2.** Go 版的工具参数可以是不完整的 JSON，C# 版为什么不行？C# 版怎么处理？

<details><summary>参考答案</summary>

Go 的 json.RawMessage 就是字节切片，什么都能装；C# 的 JsonElement 是解析好的 JSON，只能装合法 JSON。C# 版在块未结束时把原文作为 JSON 字符串暴露，块结束时解析一次并缓存，解析失败仍保持字符串。

</details>

**Q3.** 流被切断、工具参数只有一半时，为什么不用 `{}` 兜底？

<details><summary>参考答案</summary>

`{}` 是合法的参数，工具会真的拿空参数执行（比如 ls 列出根目录），把"不知道参数是什么"变成了"参数为空"。保持字符串的话，object schema 校验会拒绝它，工具不执行，模型收到错误，和 Go 的结果一致。

</details>

**Q4.** 实验 3 和实验 5 一开始为什么没让任何测试失败？

<details><summary>参考答案</summary>

测试只检查最终消息，而 FinishDone 会把所有块标记为结束，最终结果总是对的。漏掉的是中间快照：stop 之后、message_stop 之前的参数，以及块未结束时 JSON 碰巧完整的情况。补了 ArgumentsBecomeAnObjectWhenTheBlockCloses 之后两个实验都会失败。

</details>

**Q5.** 为什么 `JsonDocument.Parse` 之后要 `RootElement.Clone()`？

<details><summary>参考答案</summary>

JsonDocument 使用租来的内存，Dispose 时归还，RootElement 指向那块内存，归还后失效。Clone 复制出一个不依赖 JsonDocument 的独立元素，才能在 using 结束后继续使用。

</details>

**Q6.** 不认识的 stop_reason 为什么映射成 end_turn 而不是 error？

<details><summary>参考答案</summary>

服务商可能新增停止原因，它们多半是某种正常结束。当作错误会让 Agent 在服务商升级后无故失败；当作正常结束最多是少了一些特殊处理。

</details>

## 10. 掌握标准

- [ ] 能说出 Anthropic 流式事件的顺序和每种事件的作用
- [ ] 能解释 JsonElement 和 RawMessage 的区别，以及工具参数的四种情况
- [ ] 能解释为什么切断的参数不能用 `{}` 兜底
- [ ] 知道 `JsonDocument` 要 `Clone`、`SnakeCaseLower`、插值原始字符串的 `$` 规则
- [ ] 能说出"实验没让测试失败"意味着什么，以及怎么补
- [ ] 完成实验 2、3、6
- [ ] 自测题至少答对 5 道

## 11. 下一站预告

第 20 篇对应 pigo `0d7bf81`：**OpenAI 兼容接口的解码器**。同样插在 transport 后面，但 OpenAI 的流式格式完全不同：没有内容块的 index，工具调用的参数按 `tool_calls[i]` 分段到达，结束标记是 `data: [DONE]`。对比两个解码器，能更清楚地看到 transport / 解码器分层的好处。
