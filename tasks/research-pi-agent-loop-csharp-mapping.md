# 研究摘要：pi agent-loop / types → C# 映射

> 改编自 [pigo](https://github.com/smallnest/pigo) 的 `tasks/research-pi-agent-loop-go-mapping.md`（MIT, © smallnest）。
> 原文精读 pi 源码：`packages/agent/src/agent-loop.ts`、`packages/agent/src/types.ts`、
> `packages/ai/src/types.ts`、`packages/ai/src/utils/event-stream.ts`，给出 TS→Go 映射。
> 本文保留对 pi 控制流的分析，把"Go 建议"改写成"C# 建议"，并在 Go 与 C# 做法不同的地方注明差异。
> 目的：为 pi-net 的 US-001..006 提供 TS→C# 映射建议、控制流复刻要点与易错点。

---

## 1. 数据类型层（对应 US-001）

### 1.1 消息与内容块（discriminated union → abstract record + 模式匹配）

pi 的 content 块是 tagged union（`type` 字段判别）：

| pi (TS) | 字段 | C# 建议 |
|---|---|---|
| `TextContent` | `type:"text"`, `text`, `textSignature?` | `sealed record TextContent` |
| `ThinkingContent` | `type:"thinking"`, `thinking`, `thinkingSignature?`, `redacted?` | `sealed record ThinkingContent` |
| `ToolCall` | `type:"toolCall"`, `id`, `name`, `arguments`, `thoughtSignature?` | `sealed record ToolCallContent` |
| `ImageContent` | `type:"image"`, `data`, `mimeType` | `sealed record ImageContent` |

**映射方向**：定义抽象基类 `abstract record Content`，构造函数设为 `private protected`（只有本程序集能派生，等价于 Go 用未导出方法 `isContent()` 封闭接口）；每种块是 `sealed record`。消费端用 `switch (c) { case TextContent t: ... }` 或 switch 表达式分派。**不要**用 `Dictionary<string, object>` + 字符串判别（丢类型安全，正是要摆脱的）。

**JSON 序列化易错点**：

- `System.Text.Json` 默认不会按 `type` 字段反序列化到抽象类型。两种方案：
  - **内置多态**：`[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]` + `[JsonDerivedType(typeof(TextContent), "text")]`。缺点：.NET 8 要求判别字段必须是 JSON 对象的**第一个**属性（.NET 9 才加 `AllowOutOfOrderMetadataProperties`），而 provider 返回的 JSON 不保证顺序；缺失/未知判别值时的报错也不够清晰。
  - **自定义 `JsonConverter<Content>`**（.NET 8 时期的推荐，与 pigo 的 `decodeContent` 一一对应）：`JsonDocument.ParseValue` 读出整个对象 → 取 `type` → `Deserialize<具体类型>`。判别字段在任意位置都能识别。
- **更新（pi-net 第 2.1 篇，升级到 .NET 10 后）**：改用内置多态 + 共享的 `AgentJson.Options`（`AllowOutOfOrderMetadataProperties = true`），删掉了自定义 converter。注意三点：反序列化必须传这份 options；缺少判别字段时抛 `NotSupportedException`；以子类型为声明类型直接序列化时不会写出判别字段。
- 把 converter（或多态特性）挂在基类上后，`List<Content>` 自动按元素分派。**C# 不需要 Go 的 `ContentList` 容器类型**（Go 只能在容器类型上自定义 `UnmarshalJSON`）。
- 判别值 `type` 建议做成派生类的**计算属性**（`public override string Type => "text";`），构造时不可能写错，比 Go"字段 + 构造函数负责赋值"更安全。
- ⚠️ 基类声明 `abstract string Type` 又在派生类 override 时，STJ 会把两者当成**两个属性**都序列化（一个叫 `Type`，一个叫 `type`）。解决：基类上标 `[JsonIgnore]`，`[JsonPropertyName("type")]` 标在每个 override 上。往返测试发现不了这个问题，必须断言序列化出的 JSON 字符串。

三种消息角色（`Message = UserMessage | AssistantMessage | ToolResultMessage`）：

- `UserMessage`: `role:"user"`, `content`（string 或 `[]TextContent|ImageContent`）, `timestamp`
- `AssistantMessage`: `role:"assistant"`, `content:[]（Text|Thinking|ToolCall）`, `api`, `provider`, `model`, `usage`, `stopReason`, `errorMessage?`, `timestamp`（+ `responseModel/responseId/diagnostics` 可选）
- `ToolResultMessage`: `role:"toolResult"`, `toolCallId`, `toolName`, `content:[]（Text|Image）`, `details?`, `isError`, `timestamp`

> **注意 content 的类型收窄**：assistant 的 content 可含 thinking/toolCall，user/toolResult 的 content 只能是 text/image。C# 可以再拆出一个中间基类（如 `UserContent`），但 record 不支持多继承，会让 TextContent 的位置很尴尬。建议与 pigo 一致：单一 `Content` 基类 + 运行时约束。

**`AgentMessage` 的可扩展性**：pi 用 TS declaration merging 让 app 注入自定义消息类型（`CustomAgentMessages`）。C# 没有等价物 → `AgentMessage` 直接就是 `Message`。Go 用类型别名 `type AgentMessage = Message`；C# 用 csproj 里的全局 using 别名 `<Using Include="PiNet.Agent.Message" Alias="AgentMessage" />`（注意：别名只在声明它的项目内生效，引用方项目要各自声明）。`convertToLlm` 负责把非 LLM 消息过滤/转换掉。**不要**试图复刻 declaration merging。

### 1.2 AgentToolResult / terminate 语义

```
AgentToolResult<T> { content []（Text|Image）; details T; terminate?: bool }
```

C#：`Details` 用 `object?`（pi 内部大量 `AgentToolResult<any>`，首版用 `object?` 更省事，泛型 `AgentToolResult<T>` 可后加）。`Terminate` 用 `bool?` 区分"未设置"与显式 false。`terminate` 是**批级**提示（见 §3.4）。

### 1.3 AgentEvent（→ US-001 事件类型全集）

10 种事件，pi-net 必须全覆盖（PRD FR-24）：

`agent_start` / `agent_end{messages}` / `turn_start` / `turn_end{message, toolResults}` /
`message_start{message}` / `message_update{message, assistantMessageEvent}` / `message_end{message}` /
`tool_execution_start{toolCallId, toolName, args}` / `tool_execution_update{...partialResult}` /
`tool_execution_end{toolCallId, toolName, result, isError}`

C#：`abstract record AgentEvent` + 10 个 `sealed record`，与 content 保持一致风格。每个事件提供 `EventType` 属性返回判别字符串，便于日志与 stream-json 输出。

---

## 2. 事件流机制（对应 US-002：async generator → Channel）

### 2.1 EventStream 的本质

pi 的 `EventStream<T,R>`（`event-stream.ts`）是一个"边推事件、边异步迭代、并在某个终止事件上解析出最终结果 R"的结构：

- `push(event)`：若 `isComplete(event)` 为真则记录 `extractResult(event)` 作为最终结果；派发给等待的消费者或入队。
- `end(result?)`：关闭流，唤醒所有等待者。
- `[Symbol.asyncIterator]`：消费端 `for await`。
- `result(): Promise<R>`：拿最终结果。

两个实例化：
- **agent 层**：`isComplete = (e)=> e.type==="agent_end"`，`extractResult = (e)=> e.messages`（即 `EventStream<AgentEvent, AgentMessage[]>`）。
- **provider 层**：`AssistantMessageEventStream`，`isComplete = done|error`，`extractResult` 取 `message`（done）或 `error`（error）。

### 2.2 C# 映射

**核心决策**：一个类包一个 `Channel<T>` + 一个 `TaskCompletionSource<R>`。

```csharp
public sealed class EventStream<T, R>
{
    private readonly Channel<T> _channel;
    private readonly TaskCompletionSource<R> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    // ...
}
```

建议实现要点：
- **迭代**：`Events()` 返回 `IAsyncEnumerable<T>`（`_channel.Reader.ReadAllAsync()`），消费端 `await foreach`。这和 TS 的 `for await` 几乎一模一样，比 Go 的 `range ch` 更接近原版。
- **最终结果**：`ResultAsync(ct)` 返回 `Task<R>`。`TaskCompletionSource` 的 `TrySetResult` / `TrySetException` 天然"只有第一次生效"，**一个类型同时替代 Go 的 `sync.Once` + closed channel + result 字段**。**不要**把 result 也塞进事件 channel（消费者可能不读完）。
- **push/end 的等价物**：生产者往 `Writer` 写，写完 `Writer.Complete()`；在 Complete 前把满足 `isComplete` 的事件对应的 result 存好。pi 的 `isComplete/extractResult` 回调保留为 `Func<T,bool>?` / `Func<T,R>?` 属性，也允许 loop 里显式 `SetResult`。
- **取消**（PRD FR-22 / US-002 验收）：`WriteAsync(ev, cancellationToken)`，取消时抛 `OperationCanceledException`，消费者停读时生产者不会永久挂起。abort 时 loop 走 aborted 终态（见 §3.5）。

**易错点**：
- TS 的 async generator 是**拉模型**（消费者驱动 `next()`），channel 是**推模型**。消费者慢时生产者阻塞在写入上——这是想要的背压。pi 里是 `await emit(...)`（顺序 await），C# 的 `await EmitAsync(...)` 语义一致。✅
- ⚠️ **Go 的无缓冲 channel 在 .NET 没有直接对应**：`Channel.CreateBounded` 的容量至少为 1。要复刻"buffer=0 时 emit 阻塞到消费者取走为止"，可以用容量 1 + 写入后 `await WaitToWriteAsync()`（槽位空出来 = 消费者已取走）。偏差：取消发生在等待阶段时，事件已在缓冲区里，不像 Go 那样被丢弃。
- pi 的 `emit` 可能返回 Promise（listener 是 async 的），`agent_end` 的 listener settle 才算 run 结束（见 `AgentState.isStreaming` 注释）。C# 首版同样简化为"channel 完成即结束"，把 listener 副作用留给消费方自己同步。**记录为简化点**。

---

## 3. Agent Loop 控制流（对应 US-003/004/005/006）

### 3.1 入口（US-006 验收：两个入口）

- `agentLoop(prompts, context, config, signal?, streamFn?)`：新 prompt 启动。把 prompts 加进 context，发 `agent_start`→`turn_start`→(每个 prompt 的 message_start/message_end)，再进 `runLoop`。
- `agentLoopContinue(context, config, ...)`：从现有 context 续跑。**校验**：`messages` 非空，且最后一条 role ≠ `assistant`（否则 provider 会拒）。发 `agent_start`→`turn_start` 后进 `runLoop`。

两者都返回 `EventStream<AgentEvent, AgentMessage[]>`；内部 `runAgentLoop*` 跑完把 `newMessages` 作为 `end()` 结果。

**C#**：`EventStream<AgentEvent, IReadOnlyList<AgentMessage>> AgentLoop(...)`；内部 `Task.Run` 跑 `RunLoopAsync`，完成后 `SetResult` 并 `Close`。`newMessages` 累积的是"本次调用新产生的消息"（prompt 版含初始 prompt，续跑版不含既有 context 消息）——**这个区分要保留**，`shouldStopAfterTurn`/结果都依赖它。

### 3.2 双层循环骨架（US-006 核心）

```
pending = getSteeringMessages() || []          // 启动前先捞（用户可能在等待时输入了）
外层 for {
    hasMoreToolCalls = true
    内层 for hasMoreToolCalls || len(pending)>0 {
        非首轮 → emit turn_start
        注入 pending（每条 emit message_start/message_end，push 进 context & newMessages），清空 pending
        msg = streamAssistantResponse(...)     // §3.3
        newMessages.push(msg)
        if msg.stopReason ∈ {error, aborted} { emit turn_end{msg,[]}; emit agent_end; return }
        toolCalls = msg.content 里的 toolCall
        toolResults = []
        hasMoreToolCalls = false
        if len(toolCalls)>0 {
            batch = (msg.stopReason=="length")
                      ? failToolCallsFromTruncatedMessage(toolCalls)   // §3.6
                      : executeToolCalls(...)                          // §3.4
            toolResults = batch.messages
            hasMoreToolCalls = !batch.terminate
            for r in toolResults { push 进 context & newMessages }
        }
        emit turn_end{msg, toolResults}
        snap = prepareNextTurn({msg,toolResults,context,newMessages})  // 可换 context/model/thinking
        应用 snap（见 §3.7）
        if shouldStopAfterTurn({...}) { emit agent_end; return }
        pending = getSteeringMessages() || []   // 每轮工具执行后重新捞 steering
    }
    // agent 本会停在这，检查 follow-up
    followUp = getFollowUpMessages() || []
    if len(followUp)>0 { pending = followUp; continue }  // 回内层
    break
}
emit agent_end{newMessages}
```

**复刻要点**：
- **首轮不发 turn_start**（入口已发过一次）——`firstTurn` 标志，C# 里同样一个 bool。
- **steering vs follow-up 的差异**：steering 在每轮工具执行后注入（agent 还在干活时插话）；follow-up 在 agent 本要停下时才注入（排队等 agent 干完）。两者都进 `pending` 走同一注入路径，但捞取时机不同。
- 内层退出条件 `hasMoreToolCalls || pending>0`：没有更多工具调用**且**没有待注入消息时退内层。

### 3.3 streamAssistantResponse（US-003）

顺序（**严格保持**）：
1. `transformContext(messages, signal)`（可选）— AgentMessage[]→AgentMessage[]，用于上下文裁剪/注入。契约：**不得抛错**，失败返回安全回退。
2. `convertToLlm(messages)` — AgentMessage[]→Message[]，过滤 UI-only 消息。同样**不得抛错**。
3. 组 `llmContext{systemPrompt, messages, tools}`。
4. **解析 API key**：`resolvedApiKey = (getApiKey ? await getApiKey(provider) : undefined) || config.apiKey`。这是处理短时 token 过期的关键（US-003/US-012、FR-15）。
5. 调 `streamFn(model, llmContext, {...config, apiKey, signal})`（默认 `streamSimple`）。
6. 遍历返回的事件流：
   - `start`：拿 `partial`，**push 进 context.messages**（占位），发 `message_start`。
   - `text_*/thinking_*/toolcall_*`：用 `event.partial` **替换** context 里最后一条，发 `message_update{assistantMessageEvent, message}`。
   - `done`/`error`：取 `response.result()` 作为 finalMessage，替换/追加进 context，发 `message_end`，返回。
7. 流自然结束（未见 done/error）也兜底取 `result()`。

**C# 映射**：
- `streamFn` = 委托类型或接口方法，返回 `AssistantMessageEventStream`（即 `EventStream<AssistantMessageEvent, AssistantMessage>`）。
- **partial 回填**：pi 靠"push 占位 + 替换最后一条"。C# 里 `context.Messages[^1] = partial`（`List<T>` 支持 `^1` 索引）。注意并发：loop 是单个异步流程消费 provider 流，只此处改，无需锁；但 TUI 若在另一线程读 messages，需外层同步（记录为 §5 并发注意）。
- `addedPartial` bool 处理"provider 没发 start 就直接 done"的边界。**保留**。

**契约（US-003 / FR-13）**：streamFn **不通过抛异常表达请求失败**，而是在流内发 error 事件 + 终态 assistant 消息（`stopReason=error/aborted` + `errorMessage`）。这在 C# 里更需要刻意遵守，因为 .NET 习惯用异常表示失败：provider 实现要在内部 `catch`，把 `HttpRequestException` 等转成流内 error 事件。只有"无法建流"这种极早期失败可以直接抛。这是整个 provider 层的地基（US-007 会再确认）。

### 3.4 工具三段式 prepare→execute→finalize（US-004）

**prepare**（`prepareToolCall`）：
1. 查注册表 `tools.find(name)`；找不到 → immediate error result（"Tool X not found"）。
2. `prepareArguments(args)`（可选 shim，raw→schema-shaped）。
3. `validateToolArguments`（JSON Schema 校验，US-014）。抛错 → catch 成 immediate error result。
4. `beforeToolCall({assistantMessage, toolCall, args, context}, signal)`（可选钩子）：
   - `signal.aborted` → immediate error "Operation aborted"。
   - 返回 `{block:true}` → immediate error result（`reason` 或默认文案）。
5. 都过 → 返回 `prepared{toolCall, tool, args}`。
6. 整个 try 块的任何异常 → immediate error result。

**execute**（`executePreparedToolCall`）：
- 调 `tool.execute(id, args, signal, onUpdate)`。
- `onUpdate(partialResult)` → 发 `tool_execution_update`。pi 用 `acceptingUpdates` 标志 + 收集 update 的 Promise，execute 返回后 `await Promise.all(updateEvents)` 确保 update 事件在 end 前都发完，且 execute 结束后忽略迟到的 update。
- 抛错 → error tool result。

**C# 映射（execute 的 onUpdate）**：`ToolUpdateCallback` 是同步委托，而 `EmitAsync` 是异步的。可选做法：(A) 与 pi 一样把每次 update 产生的 `ValueTask` 收集起来，execute 返回后 `await` 全部；(B) update 先写进一个本地 `Channel`，由 loop 串行转发。两者都要防"execute 已返回后 tool 仍调 onUpdate"——用一个 `volatile bool` / `Interlocked` 标志。**记录为待定设计点**（Go 版因 `ch<-` 是同步阻塞可以简化，C# 不能照搬）。

**finalize**（`finalizeExecutedToolCall`）：
- `afterToolCall({assistantMessage, toolCall, args, result, isError, context}, signal)`（可选钩子）返回覆盖：
  - `content ?? result.content`、`details ?? result.details`、`terminate ?? result.terminate`、`isError ?? isError`。
  - **字段级替换，无深合并**（FR-5）。C# **有** `??` 运算符，`IReadOnlyList<Content>?`、`bool?` 直接就能区分"未提供"——这一点比 Go 省事（Go 必须用指针字段）。**唯一例外是 `details`**：它的类型是 `object?`，`null` 既可能是"没提供"也可能是"提供了 null"，需要 `Optional<object?>` 这样的包装区分。
  - afterToolCall 抛错 → 整个结果变 error result。

immediate 结果**跳过 execute/finalize**（不触发 afterToolCall）——注意 immediate 分支不走 finalize。

### 3.5 并行与串行（US-005）

**模式选择**（`executeToolCalls`）：`config.toolExecution==="sequential"` **或** 任一 toolCall 对应的 tool `executionMode==="sequential"` → 走串行；否则并行。默认 parallel。

**sequential**：逐个 prepare→execute→finalize，每个立即发 `tool_execution_end` + 造 tool-result 消息 + 发 message_start/end。**每步后检查 `cancellationToken.IsCancellationRequested`，中断则 break**。

**parallel**（保序是重点，US-005 验收）：
1. **顺序** prepare 所有 toolCall（先发 `tool_execution_start`）。immediate 结果直接入列表；prepared 的包成一个 `Func<Task<Outcome>>` 入列表（保持在列表里的**位置**=assistant 源顺序）。
2. `Promise.all(...)` → 并发执行，结果数组**按原 index 保序**。
3. 按序造 tool-result 消息 + 发 message 事件。

**C# 映射（保序并发）**：

```csharp
var tasks = entries.Select(e => e.IsImmediate
    ? Task.FromResult(e.Outcome)
    : Task.Run(async () =>
      {
          var executed = await ExecutePreparedAsync(e.Prepared, ct); // 内部发 tool_execution_update
          return await FinalizeAsync(executed, ct);
      }));
var results = await Task.WhenAll(tasks); // 结果顺序 == 输入顺序
// 再按 i 顺序造 tool-result 消息 & 发 message 事件
```

- **保序**：`Task.WhenAll` 返回的数组顺序就是输入顺序，与 `Promise.all` 完全一致，不需要 Go 那样手动按 index 回填。✅
- **顺序性微妙点**：pi 的 parallel 里 `tool_execution_end` 在**完成顺序**发（thunk 内部），而 tool-result **message** 事件在**源顺序**发。多个 Task 并发 `EmitAsync` 会竞争 channel 写入顺序。首版建议与 pigo 一致：**tool_execution_end 也收集后按源序发**，牺牲一点实时性换取 emit 无并发竞争。**记录为可接受偏差**。
- prepare 阶段每步后检查取消 → break（与 pi 一致）。

### 3.6 截断保护 failToolCallsFromTruncatedMessage（US-006 / FR-10）

当 `stopReason==="length"`（输出被 token 上限截断），该消息的**所有** toolCall 一律判失败：逐个发 `tool_execution_start` → 造固定文案的 error result（"...hit the output token limit...re-issue with complete arguments"）→ 发 `tool_execution_end` + tool-result 消息。返回 `{messages, terminate:false}`。

**为什么**：流式 tool-call 参数用"尽力 JSON 抢救解析器"收尾，截断的消息可能产出**能 parse、能校验、但静默不完整**的参数，执行不安全。直译即可，无并发。

### 3.7 prepareNextTurn 应用 & shouldStopAfterTurn（US-006 / FR-6,7）

`prepareNextTurn` 返回 `{context?, model?, thinkingLevel?}`：
- `context ?? currentContext`
- `model ?? config.model`
- `reasoning`：`thinkingLevel===undefined` → 保持；`==="off"` → undefined；否则 → thinkingLevel。

**C# 映射**：`AgentLoopTurnUpdate.ThinkingLevel` 用 `ThinkingLevel?`（可空枚举）：`null` = 保持、`ThinkingLevel.Off` = 关闭、其他 = 设置。可空值类型天然三态，比 Go 的 `*ThinkingLevel` 直观。

`shouldStopAfterTurn` 返回 true → 发 `agent_end` 退出（在捞 steering/follow-up 之前）。

---

## 4. 钩子契约总表（US-006，全部"不得抛错"）

| 钩子 | 时机 | 作用 | 契约 |
|---|---|---|---|
| `transformContext` | 每次 LLM 调用前，convertToLlm 之前 | AgentMessage[]→AgentMessage[]，裁剪/注入 | 不抛，失败回退原值 |
| `convertToLlm` | 每次 LLM 调用前 | AgentMessage[]→Message[]，过滤 UI-only | 不抛，返回安全回退 |
| `getApiKey` | 每次 LLM 调用，解析 key | 短时 token 刷新 | 不抛，无 key 返 undefined |
| `beforeToolCall` | prepare 校验后、execute 前 | 返回 block 阻止执行 | 收 signal，自行响应 abort |
| `afterToolCall` | execute 后、发 end 事件前 | 字段级覆盖结果（无深合并） | 收 signal |
| `prepareNextTurn` | turn_end 后、决定是否再请求前 | 换 context/model/thinking | 不抛 |
| `shouldStopAfterTurn` | turn_end 后 | true 则 agent_end 退出 | 不抛 |
| `getSteeringMessages` | 每轮工具执行后 | 运行中插话 | 不抛，无则 [] |
| `getFollowUpMessages` | agent 本要停时 | 排队等干完再继续 | 不抛，无则 [] |

> pi 是 6 个"核心钩子"（beforeToolCall/afterToolCall/prepareNextTurn/shouldStopAfterTurn/getSteeringMessages/getFollowUpMessages），另有 transformContext/convertToLlm/getApiKey 三个上下文/请求处理回调。pi-net 都要有。

**C# 映射**：全部作为 `AgentLoopConfig` 上的**可空委托属性**（`Func<..., Task<...>>?`），`null` = 未提供，调用前 `if (config.BeforeToolCall is not null)`。"不得抛错"契约：钩子是用户代码，C# 无法在编译期禁止抛异常，loop 必须在调用处 `try/catch`，转成安全回退或 error tool result，绝不让异常逃出 loop。

---

## 5. C# 化的横切注意点

1. **三态区分**：TS 靠 `undefined` + `??`。C# 有 `??` 和可空类型，大部分场景（`bool?`、`ThinkingLevel?`、`IReadOnlyList<Content>?`）可直接表达；只有本身就可能为 null 的 `object?`（如 `details`）需要 `Optional<T>` 包装。这是 C# 比 Go 省事的地方。
2. **context.messages 的就地修改**：streamAssistantResponse 里"push 占位 + 替换最后一条"是就地改 `List<T>`。单个异步流程内安全（`await` 前后可能换线程，但不会并发）；若 TUI 并发读，需外层加锁或传快照。
3. **emit 并发**：parallel 工具执行若在多个 Task 里 emit，写入顺序不确定——首版建议所有 emit 都在 loop 主流程串行发（工具结果收集后按序 emit）。
4. **取消贯穿**：`CancellationToken` 从入口传到 streamFn、`IAgentTool.ExecuteAsync`、各钩子。取消时：streamFn 走 aborted 终态消息；prepare 各检查点产 "Operation aborted" error result；sequential 每步后 break。注意 C# 里取消会以 `OperationCanceledException` 形式冒出来，loop 要识别它并转成 aborted 终态，而不是当作普通错误。
5. **timestamp**：pi 用 `Date.now()`（ms）。C# 用 `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()`，保持 ms 以便会话文件跨读。
6. **可直译 vs 需重设计**：
   - **可近乎直译**（控制流骨架）：runLoop 双层循环、prepare/execute/finalize 分支、failToolCallsFromTruncatedMessage、prepareNextTurn 应用逻辑。
   - **需重新设计**（语言差异）：EventStream（generator→Channel + TaskCompletionSource，注意无缓冲语义）、content/event union（→abstract record + 自定义 JsonConverter）、钩子异常隔离（Go 返回 error，C# 要 try/catch）、onUpdate 同步回调与异步 emit 的衔接、declaration merging（→放弃，统一基类）。
   - **比 Go 更接近 TS**：`await foreach` ≈ `for await`；`Task.WhenAll` ≈ `Promise.all`（保序）；`??` 与可空类型 ≈ `undefined` + `??`。

---

## 6. 对下游任务的影响

- **US-001 核心类型**：§1 已给出全部 record 字段与基类设计方向，对应 `src/PiNet.Agent` 的 `Content.cs` / `Message.cs` / `Event.cs` / `Tool.cs` / `Hooks.cs`。
- **"Provider 通用 transport"** 仍需 zero 调研（见 `research-zero-transport-tui-sandbox.md`）输入 SSE/重连细节。
- **thinking 归一**与 §3.7 的 thinkingLevel 三态相关：pi 的 ThinkingLevel = off|minimal|low|medium|high|xhigh，agent 层已有归一枚举，provider 层如何映射待后续提交确定。
- **US-002 EventStream** 的 C# 设计方向（§2.2）已足够实现，对应 `EventStream.cs`。
