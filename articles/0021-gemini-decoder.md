# 第 21 篇：Gemini 解码器（generateContent）

> 对应 pigo 提交：`5f374f4` Add Gemini provider decoder (#30) (#65)
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 5f374f4
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/gemini.go` | `src/PiNet.Agent/GeminiDecoder.cs` | Gemini `streamGenerateContent` 流的解码器 |
| `internal/agent/gemini_test.go` | `tests/PiNet.Agent.Tests/GeminiDecoderTests.cs` | 7 个移植 + 15 个新增 |
| `docs/issue#0030.html` | `docs/issue-0030.html` | 实现笔记 |

第三个解码器。有了 Anthropic、OpenAI、Gemini，三大家的模型就都能接上了。

### 1.1 一个插曲：Gemini 的接口变了

动手之前查了一下最新的文档，发现 Google 在 2026 年推出了新的 **Interactions API**，官方推荐新项目用它；pigo 实现的 `streamGenerateContent` 现在被称为 legacy（旧版）。但官方文档写明旧接口"仍然完全支持"，也没有停用日期。

所以 pi-net 两个都做：

- **本篇**：照 pigo 一比一实现旧接口
- **第 21.1 篇**：实现新的 Interactions API

这也是一个真实的工程问题：**你复刻的代码所依赖的外部接口，会在你写的时候发生变化。** 遇到这种情况，先查清楚旧接口还能不能用、新接口改了什么，再决定怎么做。

## 2. Gemini 的流

```text
{"responseId":"resp-1","modelVersion":"gemini-2.0-flash","candidates":[{"content":{"parts":[{"thought":true,"text":"Let me think."}]}}]}
{"candidates":[{"content":{"parts":[{"text":"I'll check "}]}}]}
{"candidates":[{"content":{"parts":[{"text":"the weather."}]}}]}
{"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_weather","args":{"city":"SF"}}}]}}]}
{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":21,"candidatesTokenCount":14}}
```

和前两家对比：

| | Anthropic | OpenAI | Gemini |
|---|-----------|--------|--------|
| 工具参数 | 分片的 JSON 字符串 | 分片的 JSON 字符串 | **一次给出完整对象** |
| 工具调用 id | 有 | 有 | **没有** |
| 思考 | `thinking` 块 | 无 | 带 `thought: true` 的文字 |
| 有工具调用时的停止原因 | `tool_use` | `tool_calls` | **还是 `STOP`** |
| 字段命名 | snake_case | snake_case | camelCase |
| 结束标记 | `message_stop` | `[DONE]` | 没有，流结束即完成 |

后面三处加粗的不同，正好对应解码器里三处特殊处理。

## 3. 三处特殊处理

### 3.1 参数是完整的对象

Gemini 的 `functionCall.args` 一次就给出完整的 JSON 对象，不需要拼接。前两篇的 `ToolArgumentsBuffer`（未完成时是字符串、完成后解析）在这里都用不上：

```csharp
private sealed record WireFunctionCall(string? Name, JsonElement Args);
```

`Args` 直接声明成 `JsonElement`，反序列化时就是解析好的对象。

这里有一个和第 19 篇呼应的细节。第 19 篇说过，`JsonDocument.Parse` 得到的 `RootElement` 在 `Dispose` 之后就失效了，必须 `Clone()`。那反序列化到 `JsonElement` 属性时要不要 Clone？**不用**：`JsonSerializer` 遇到 `JsonElement` 类型的属性，会自己生成一个独立的副本。测试 `ArgsSurviveTheParse` 在解码出工具调用之后又解码了 50 段文字，确认参数仍然可读。

参数缺失或是 null 时，和其他解码器一样用 `{}`。

### 3.2 没有 id，就自己编一个

第 18 篇的循环靠 id 把工具结果对应回工具调用。Gemini 不给 id，pigo 就按到达顺序编号：

```csharp
_calls.Add(new ToolCallContent("call_" + _calls.Count, call.Name ?? "", args));
```

`call_0`、`call_1`……稳定、唯一、可预期。pigo 的笔记里提到，Gemini 回传工具结果时按函数名匹配，不看 id，所以编出来的 id 不影响和 Gemini 的往返。

实验 2 把 id 改成常量 `"call"`，测试 `CallsGetDistinctSyntheticIdsInArrivalOrder` 失败。如果两个调用的 id 一样，循环就分不清哪个结果属于哪个调用。

### 3.3 有工具调用时也报 STOP

这是 Gemini 最容易踩的坑：

```json
{"candidates":[{"content":{"parts":[{"functionCall":{...}}]}}]}
{"candidates":[{"finishReason":"STOP"}]}
```

模型明明要调用工具，停止原因却是 `STOP`。如果照字面映射成 `end_turn`，第 18 篇的循环看到"正常结束"，**就不会执行工具**，Agent 的工具能力就废了。

所以只要出现过函数调用，停止原因就是 `tool_use`：

```csharp
internal static string MapFinishReason(string reason, bool hasToolCall) =>
    hasToolCall ? StopReasons.ToolUse
    : reason == "MAX_TOKENS" ? StopReasons.Length
    : StopReasons.EndTurn;
```

流被切断、没有 `finishReason` 时也一样（`Finish` 里同样判断 `_hasToolCall`）。

实验 1 去掉 `hasToolCall ?` 这一层，4 个测试失败，包括走完整条 transport 路径的 `ThroughTransport`。

这条规则也意味着：`MAX_TOKENS` + 函数调用也会映射成 `tool_use`。在 Anthropic 和 OpenAI 那里，被截断的工具调用不能执行（参数可能只有一半）；而 Gemini 的参数是完整对象，即使后面被截断，已经给出的调用也是完整的，所以执行它没有问题。

## 4. 输出顺序

```csharp
if (_thinking.Length > 0) content.Add(new ThinkingContent(_thinking.ToString()));
if (_text.Length > 0)     content.Add(new TextContent(_text.ToString()));
content.AddRange(_calls);
```

思考 → 文字 → 工具调用，不管它们实际到达的顺序（测试 `ThinkingComesBeforeTextWhateverTheArrivalOrder`）。这和 Anthropic 按 index 排序不同：Gemini 的 part 没有 index。

`ToolCallContent` 是不可变的 record，所以 `_calls` 里直接存最终的对象，每次快照 `AddRange` 进新列表即可，不会被后面的事件改掉。

## 5. 字段命名

Gemini 的字段是 camelCase（`responseId`、`usageMetadata`、`finishReason`），正好是 .NET 内置的 `JsonSerializerOptions.Web` 的约定（camelCase + 大小写不敏感），不用像前两篇那样自建 `SnakeCaseLower` 选项：

```csharp
response = JsonSerializer.Deserialize<WireResponse>(payload, JsonSerializerOptions.Web);
```

错误对象是 `{"code":429,"status":"RESOURCE_EXHAUSTED","message":"quota"}`，`status` 作为第 20 篇 `ProviderStreamException` 的 `ErrorType`：

```text
gemini RESOURCE_EXHAUSTED: quota
```

## 6. pigo 的一处遗漏

查文档时还发现：**Gemini 3 及以后的模型，在函数调用时必须把 `thoughtSignature` 原样传回去，否则请求会返回 400 错误。** 这个签名附在响应的 functionCall part 上：

```json
{"functionCall":{"name":"get_weather","args":{...}},"thoughtSignature":"<base64>"}
```

pigo 的解码器没有这个字段，签名被丢掉了。用 Gemini 3 的模型做多轮工具调用，第二轮请求就会失败。

pi-net 本篇照搬 pigo，没有修。原因是现在还没有构造 Gemini 请求的代码，这个问题暂时还观察不到。修起来很简单：第 2 篇的 `ToolCallContent` 已经有 `ThoughtSignature` 属性，解码时把它保留下来即可。会在实现 Gemini 请求构造之前修掉。

## 7. 测试

```bash
dotnet test
```

446 个测试全部通过（第 20 篇的 424 个 + 本篇 22 个）。

| 新增的测试 | 验证什么 |
|-----------|---------|
| `ArgumentsAreAnObjectRightAway` | 第一个快照里参数就是对象 |
| `CallsGetDistinctSyntheticIdsInArrivalOrder` | 合成 id 唯一且按顺序 |
| `MissingArgsBecomeAnEmptyObject` | 缺失的参数是 `{}` |
| `CutShortCallStillMeansToolUse` | 没有 finishReason 时也是 tool_use |
| `ArgsSurviveTheParse` | 反序列化得到的 JsonElement 不依赖原缓冲 |
| `FinishReasonMapping`（6 组） | 停止原因映射，包括有工具调用的情况 |
| `ThinkingComesBeforeTextWhateverTheArrivalOrder` | 输出顺序 |
| `UsageOnlyPayloadEmitsNothing` | 只有用量时不产生事件 |
| `ErrorWithoutDetails` | 没有详情的错误 |
| `DoneIsEmittedOnce` | done 只发一次 |

## 8. 动手实验

**实验 1：STOP 照字面映射。** 删掉 `MapFinishReason` 里的 `hasToolCall ? StopReasons.ToolUse :`。

**实验 2：常量 id。** 把 `"call_" + _calls.Count` 改成 `"call"`。

**实验 3：不兜底。** 把 `args` 的判断改成直接用 `call.Args`。

**实验 4：切断时忽略工具调用。** 把 `Finish` 里的 `_hasToolCall ? StopReasons.ToolUse : StopReasons.EndTurn` 改成 `StopReasons.EndTurn`。

**实验 5（思考）：** 把实验 1 的代码接到第 18 篇的循环里，模型要调用工具时会发生什么？用户看到的是什么？

实验 1～4 我都做过，每个都让对应的测试失败，代码都已恢复。

## 9. 自测题

**Q1.** Gemini 的工具参数和 Anthropic、OpenAI 有什么不同？对解码器有什么影响？

<details><summary>参考答案</summary>

Gemini 一次给出完整的 args 对象，不分片；不需要拼接，也不需要"未完成时是字符串"的处理，直接反序列化为 JsonElement。

</details>

**Q2.** 为什么要给 Gemini 的工具调用编 id？编的 id 需要满足什么条件？

<details><summary>参考答案</summary>

Agent 循环靠 id 把工具结果对应回工具调用，而 Gemini 不给 id。编出的 id 要在一次回复内唯一、稳定；按到达顺序编号 call_0、call_1 满足这两点。

</details>

**Q3.** Gemini 有工具调用时为什么不能把 STOP 映射成 end_turn？

<details><summary>参考答案</summary>

Gemini 有工具调用时也报 STOP。映射成 end_turn 后，Agent 循环会认为模型正常说完了，不执行工具，工具调用功能完全失效。

</details>

**Q4.** 反序列化到 `JsonElement` 属性时，需要像 `JsonDocument.Parse` 那样 Clone 吗？

<details><summary>参考答案</summary>

不需要。JsonSerializer 为 JsonElement 类型的属性生成独立的副本，不依赖反序列化时的缓冲。只有自己 Parse 出 JsonDocument、并在 Dispose 后还要用 RootElement 时才需要 Clone。

</details>

**Q5.** pigo 漏掉的 thoughtSignature 会造成什么问题？为什么现在还没有暴露？

<details><summary>参考答案</summary>

Gemini 3 及以后的模型要求函数调用时原样传回 thoughtSignature，否则下一轮请求返回 400。现在还没有构造 Gemini 请求的代码，不会发出下一轮请求，所以暂时观察不到。

</details>

## 10. 掌握标准

- [ ] 能对比三家流式格式在工具参数、id、停止原因上的不同
- [ ] 能解释合成 id 和 STOP → tool_use 的原因
- [ ] 知道 `JsonSerializerOptions.Web` 和 `JsonElement` 属性的克隆行为
- [ ] 知道 thoughtSignature 的作用和 pigo 的遗漏
- [ ] 完成实验 1、5
- [ ] 自测题至少答对 4 道

## 11. 下一站预告

**第 21.1 篇**：Gemini 的新接口 Interactions API。它的流式格式和本篇完全不同，反而更像 Anthropic：有 `step.start` / `step.delta` / `step.stop`，工具调用带真正的 id，停止状态有专门的 `incomplete`。

之后回到 pigo 主线：第 22 篇对应 `41bf758`，第一批具体的 provider（Bedrock、OpenRouter、Ollama）。
