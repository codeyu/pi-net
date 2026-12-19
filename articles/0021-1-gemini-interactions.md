# 第 21.1 篇：Gemini 的新接口 Interactions API

> 类型：.NET 专属（pigo 没有对应提交）
> 依据：Google 的 Interactions OpenAPI 规范（v1beta）
> 预计学习时间：2 小时

## 1. 为什么有这一篇

第 21 篇照 pigo 实现了 Gemini 的 `streamGenerateContent`。查文档时发现，Google 在 2026 年推出了新的 **Interactions API**，推荐新项目使用；旧接口仍然完全支持。所以 pi-net 两个都做，这一篇实现新接口。

| 文件 | 说明 |
|------|------|
| `src/PiNet.Agent/GeminiInteractionsDecoder.cs` | Interactions 流的解码器 |
| `tests/PiNet.Agent.Tests/GeminiInteractionsDecoderTests.cs` | 28 个测试 |

**这一篇有一个和前面所有篇都不同的地方：没有真实的录制数据。** pigo 的测试数据来自真实流量；这次我手上只有 OpenAPI 规范，又不能用真实的 API key 去请求。所以测试数据是按规范的 schema 和示例构造的。规范没写清楚的地方，代码会尽量宽容，文章和笔记里也会写明哪些地方是推测的。

## 2. 新旧接口对比

| | generateContent（第 21 篇） | Interactions（本篇） |
|---|---------------------------|---------------------|
| 请求 | `POST …/models/{model}:streamGenerateContent?alt=sse` | `POST /v1beta/interactions`，body 里 `"stream": true` |
| 流的结构 | 每条是一个回复快照（candidates → parts） | 事件流：`step.start` / `step.delta` / `step.stop` |
| 工具调用 id | **没有**，自己编 `call_0` | **有**，比如 `call_98231` |
| 工具参数 | 完整对象 | 默认完整对象；可选分片字符串 |
| 思考 | `thought: true` 的文字 | 单独的 `thought` 步骤（摘要 + 签名） |
| 停止 | `finishReason`；有工具调用也报 STOP | 交互状态：`requires_action`、`incomplete`…… |
| 用量 | `promptTokenCount` 等 | `total_input_tokens` 等 |
| 错误 | `{status, message}` | `{code, message}`，code 是一个 URI |

新接口的结构**很像 Anthropic**（第 19 篇）：

```text
Anthropic                    Gemini Interactions
message_start           ↔    interaction.created
content_block_start     ↔    step.start
content_block_delta     ↔    step.delta
content_block_stop      ↔    step.stop
message_delta           ↔    interaction.status_update
message_stop            ↔    interaction.completed
error                   ↔    error
```

第 21 篇里最别扭的两处（没有 id 要自己编、有工具调用却报 STOP），在新接口里都没有了。这大概就是 Google 改接口的原因之一。

## 3. 一次带工具调用的流

测试数据 `ToolCallSse`（按规范构造）：

```text
interaction.created   {"interaction":{"id":"int_01","model":"gemini-3.5-flash","status":"in_progress"}}
step.start   index 0  {"type":"thought"}
step.delta   index 0  {"type":"thought_summary","content":{"type":"text","text":"Need the weather. "}}
step.delta   index 0  {"type":"thought_summary","content":{"type":"text","text":"Call the tool."}}
step.delta   index 0  {"type":"thought_signature","signature":"c2lnQUJD"}
step.stop    index 0
step.start   index 1  {"type":"model_output"}
step.delta   index 1  {"type":"text","text":"I'll check "}
step.delta   index 1  {"type":"text","text":"the weather."}
step.stop    index 1
step.start   index 2  {"type":"function_call","id":"call_98231","name":"get_weather","arguments":{"city":"SF"}}
step.stop    index 2  usage: 30 in / 12 out
interaction.completed {"status":"requires_action","usage":{30 in / 15 out}}
[DONE]
```

解码结果：思考（带签名）→ 文字 → 工具调用（真正的 id），停止原因 `tool_use`。

## 4. 不用类型化信封

前三个解码器都定义了一组私有 record 描述线上格式，交给 `JsonSerializer` 一次反序列化。这一篇**不这么做**，而是用 `JsonDocument` 按事件类型一个字段一个字段地读：

```csharp
return Str(ev, "event_type") switch
{
    "interaction.created" => OnCreated(ev),
    "step.start" => OnStepStart(ev),
    "step.delta" => OnStepDelta(ev),
    ...
};
```

原因是规范里有 **25 种** delta、十几种 step（搜索、代码执行、地图、MCP、文件检索……），而且**同一个字段名在不同变体里形状不同**：

```json
{"type":"arguments_delta","arguments":"{\"city\":"}            ← 字符串
{"type":"code_execution_call","arguments":{"code":"print(1)"}} ← 对象
```

如果像前几篇那样定义 `record WireDelta(string? Type, string? Arguments, ...)`，遇到第二种就会抛异常。我写了一个临时测试确认：

```text
JsonException: The JSON value could not be converted to ...
```

**整个流会因为一个我们根本不关心的事件而失败。** 比如模型用了一次 Google 搜索，回复就废了。

所以只解码文字、思考、函数调用三类，其他一律跳过；读字段的辅助函数只接受字符串值：

```csharp
private static string? Str(JsonElement owner, string name) =>
    owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()
        : null;
```

测试 `UnusedVariantsNeverFailTheStream` 塞进了搜索步骤、代码执行 delta（对象形式的 `arguments`、数组形式的 `content`）、注释 delta 和一个不存在的事件类型，确认解码器只取出了文字。

**取舍**：类型化信封代码更短、字段名有编译期检查，适合格式稳定、变体少的接口；变体多、还在快速演进的接口，按需读取更稳。

## 5. 函数调用参数的两种到达方式

默认情况下，`step.start` 里就有完整的 `arguments` 对象（和第 21 篇一样）。但请求里如果设置了 `generation_config.stream_function_call_arguments: true`，参数会以 `arguments_delta` 字符串分片到达（和第 19、20 篇一样）。

两种都要支持：

```csharp
public JsonElement Arguments() =>
    StreamedArguments?.ToElement()   // 有分片：用分片（第 20 篇的 ToolArgumentsBuffer）
    ?? InitialArguments              // 没有分片：用 step.start 里的完整对象
    ?? new ToolArgumentsBuffer().ToElement();   // 都没有：{}
```

**分片优先**。规范说 `FunctionCallStep.arguments` 是必填的对象，那么在分片模式下，`step.start` 里大概会有一个占位的 `{}`。如果让它优先，分片就被忽略了，工具会拿着空参数执行。实验 1 把顺序反过来，2 个测试失败。

`step.stop` 时把分片标记为结束、解析一次。第 19 篇的教训这次直接用上了：测试不只检查最终消息，还检查 **`step.stop` 之后、交互结束之前** 的快照（`StreamedArgumentsAreRawTextUntilTheStepStops`）。实验 2 删掉 stop 的处理，这个测试失败。第 19 篇里同样的实验一开始没被抓到。

`step.start` 里的参数对象要 `Clone()`：它来自 `using` 范围内的 `JsonDocument`，`Decode` 返回后文档就释放了。

## 6. 状态映射

新接口没有 finish reason，用交互的**状态**表示结果：

```csharp
internal static string MapStatus(string? status, bool hasToolCall) => status switch
{
    "requires_action" => StopReasons.ToolUse,
    "incomplete" or "budget_exceeded" => StopReasons.Length,
    "cancelled" => StopReasons.Aborted,
    _ when hasToolCall => StopReasons.ToolUse,
    _ => StopReasons.EndTurn,
};
```

| 状态 | 意思 | 映射 |
|------|------|------|
| `requires_action` | 等待函数结果 | `tool_use` |
| `incomplete` | 达到输出 token 上限 | `length` |
| `budget_exceeded` | `incomplete` 的旧名字（已废弃） | `length` |
| `cancelled` | 被取消 | `aborted` |
| `failed` | 失败 | 抛出 `errors[0]` |
| `requires_continuation` | 服务器要求带着续传令牌继续 | 抛异常 |
| `completed` | 完成 | `end_turn`（有函数调用时 `tool_use`） |

两处值得说：

**`_ when hasToolCall`**：模型调用了函数时，规范上应该是 `requires_action`。但我没有真实流量能确认，万一服务器报的是 `completed`，或者流被切断、根本没收到最终状态呢？吸取第 21 篇 STOP 的教训：**只要出现过函数调用，就不能是 end_turn**，否则循环不执行工具。`switch` 里的 `_ when 条件` 是**case guard**：通配模式加一个额外条件。实验 6 删掉这一行，2 组测试失败。

**`requires_continuation` 抛异常**：这个状态意味着服务器提前停了，要求客户端带着 `continuation_token` 重新请求才能拿到剩下的内容。pi-net 还不支持续传。如果把已有的内容当作正常结束交出去，用户会拿到一个**悄悄被截断的回答**，自己还不知道。所以直接报错：宁可明确失败，也不要悄悄出错。实验 4 把它当作正常结束，`RequiresContinuationFailsLoudly` 失败。

## 7. 规范没写清楚的地方

**事件外面有没有包一层 `data`？** 规范里流的 schema 是 `InteractionSseStreamEvent`，它有一个必填的 `data` 字段装着事件；但规范的示例给的是裸事件。这个 `data` 很可能就是 SSE 协议本身的 `data:` 行（transport 已经去掉了），也可能真的是 JSON 里的一层。两种都接受：

```csharp
if (!ev.TryGetProperty("event_type", out _) && ev.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
    ev = inner;
```

测试 `WrappedEventsAreAccepted` 守住这一点（实验 3 去掉它，测试失败）。

其他待确认的问题记在实现笔记里：分片模式下 `step.start` 的 arguments 长什么样；函数调用时最终状态是 `completed` 还是 `requires_action`；错误 code 是 URI，`ErrorType` 直接存了 URI。

**有了真实流量，第一件事就是录一段替换掉构造的测试数据**，再看这几处推测对不对。

## 8. 用量

用量会出现在四个地方：`step.delta` 的 `metadata.total_usage`、`step.stop` 的 `usage`、`interaction.status_update` 的 `usage`、`interaction.completed` 里交互的 `usage`。都是累积值，**后来的覆盖先来的**，缺失的字段保留旧值。测试 `UsageArrivesFromSeveralPlaces` 覆盖前后两处。

规范里还有 `total_thought_tokens`（思考用的 token），`Usage` 类型目前只有输入和输出两项，暂不记录。

## 9. 测试

```bash
dotnet test
```

474 个测试全部通过（第 21 篇的 446 个 + 本篇 28 个）。

| 测试 | 验证什么 |
|------|---------|
| `ToolCallStream` / `ThroughTransport` | 完整的流，以及经过 transport 的完整路径 |
| `TextOnlyCompleted` | 纯文字 |
| `StreamedArgumentsAreRawTextUntilTheStepStops` | 分片参数：未结束是字符串，stop 后是对象 |
| `CutShortStreamedArgumentsAreRejectedNotRun` | 切断的分片参数过不了校验 |
| `CallWithoutArgumentsGetsAnEmptyObject` | 没有参数时是 `{}` |
| `StatusMapping`（10 组） | 状态映射 |
| `IncompleteMeansLength` | 达到上限 |
| `FailedInteractionBecomesAnError` | 失败的交互报错 |
| `ErrorEvent` / `ErrorEventBecomesATerminalErrorThroughTransport` | 错误事件 |
| `RequiresContinuationFailsLoudly` | 不支持的续传明确报错 |
| `MalformedPayload` | 不是合法 JSON |
| `UnusedVariantsNeverFailTheStream` | 不关心的变体不影响解码 |
| `WrappedEventsAreAccepted` | 包了 data 的事件 |
| `UsageArrivesFromSeveralPlaces` | 多处用量 |
| `StepsAreOrderedByIndex` | 按 index 排序 |
| `FinishFlushesPartial` / `DoneIsEmittedOnce` | 收尾 |

## 10. 动手实验

**实验 1：初始参数优先。** 把 `Arguments()` 里 `StreamedArguments` 和 `InitialArguments` 的顺序对调。

**实验 2：stop 不标记结束。** 删掉 `OnStepStop` 里的 `step.Close()`。

**实验 3：不拆 data。** 把拆包的条件改成 `false && ...`。

**实验 4：续传当正常结束。** 把 `if (_status == "requires_continuation")` 改成 `if (false)`。

**实验 5：失败不报错。** 把 `if (_status == "failed")` 改成 `if (false)`。

**实验 6：去掉 case guard。** 删掉 `_ when hasToolCall => StopReasons.ToolUse,`。

**实验 7：类型化信封。** 写一个临时测试，用 `record D(string? Type, string? Arguments)` 反序列化 `{"type":"code_execution_call","arguments":{"code":"print(1)"}}`。

实验 1～7 我都做过，每个都和描述一致，代码都已恢复。

## 11. 自测题

**Q1.** Interactions API 解决了 generateContent 的哪两个别扭之处？

<details><summary>参考答案</summary>

工具调用有了真正的 id，不用再自己编；有工具调用时状态是 requires_action，不再是和正常结束一样的 STOP。

</details>

**Q2.** 这一篇为什么不用类型化的信封 record？

<details><summary>参考答案</summary>

规范有 25 种 delta 和十几种 step，同名字段在不同变体里形状不同（arguments 有的是字符串有的是对象）。类型化反序列化遇到形状不符就抛 JsonException，整个流会因为一个不关心的事件失败。按事件类型读需要的字段、跳过其他，更稳。

</details>

**Q3.** 参数分片和初始参数同时存在时，为什么分片优先？

<details><summary>参考答案</summary>

分片模式下 step.start 里的 arguments 很可能是占位的 `{}`（规范要求它必填），真正的参数在分片里。初始参数优先会让工具拿空参数执行。

</details>

**Q4.** `requires_continuation` 为什么抛异常，而不是把已有内容当作正常结束？

<details><summary>参考答案</summary>

这个状态表示回答没完，需要带续传令牌继续请求。pi-net 还不支持续传；当作正常结束会交出一个悄悄被截断的回答，用户和模型都不知道。明确报错更安全。

</details>

**Q5.** 没有真实录制数据时，测试的可信度如何？应该怎么弥补？

<details><summary>参考答案</summary>

测试只能证明代码符合我对规范的理解，不能证明规范的理解是对的，也不能发现规范没写的行为。弥补办法：对规范不明确的地方宽容处理（比如两种 data 形状都接受）、在文档里写明推测的地方、有真实流量后第一时间录制并替换测试数据。

</details>

## 12. 掌握标准

- [ ] 能说出 Interactions API 的事件序列，以及它和 Anthropic 的对应关系
- [ ] 能解释类型化信封和按需读取的取舍
- [ ] 能解释参数的两种到达方式和优先顺序
- [ ] 能说出每种交互状态的映射和理由，知道 case guard 的写法
- [ ] 能说出基于规范（而非真实流量）实现的风险和弥补办法
- [ ] 完成实验 1、4、7
- [ ] 自测题至少答对 4 道

## 13. 下一站预告

回到 pigo 主线：第 22 篇对应 `41bf758`，**第一批具体的 provider**（Bedrock、OpenRouter、Ollama）。解码器有了，接下来要把"构造请求 + transport + 解码器"组装成一个个可以直接用的模型服务。
