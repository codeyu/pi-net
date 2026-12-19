# 第 4 篇：流式回填 streamAssistantResponse

> 对应 pigo 提交：`249f88e` Add streamAssistantResponse streaming backfill (#20)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3～4 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 249f88e
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/provider.go` | `src/PiNet.Agent/Provider.cs` | Provider 流的抽象：6 种 delta 事件、`StreamFn` 契约 |
| `internal/agent/stream_response.go` | `src/PiNet.Agent/StreamResponse.cs` | `LoopConfig` + `streamAssistantResponse` |
| `internal/agent/stream_response_test.go` | `tests/PiNet.Agent.Tests/StreamResponseTests.cs` | 5 个测试移植 + 1 个新增 |
| `docs/issue#0020.html` | `docs/issue-0020.html` | 实现笔记 |
| — | 两个 csproj 各加一行别名，src 加 `InternalsVisibleTo` | 见 4.2 和 6.1 |

对应 PRD 的 **US-003**。这一篇写的是 Agent 循环里的**一轮"问模型"**：把对话整理成请求，交给 Provider，一边接收流式回复，一边更新对话、发出事件，最后拿到模型的完整回复。

## 2. 为什么要"流式"

调用大模型 API 时，回复不是一次性返回的，而是一小段一小段推过来的（每段叫一个 **delta**）：

```
start          → 空消息
text  "hel"    → 消息内容是 "hel"
text  "hello"  → 消息内容是 "hello"
done           → 最终消息，带 stopReason
```

如果等全部收完再显示，用户要盯着空白屏幕等好几秒。流式处理可以让界面像打字一样逐字显示。

本篇有两个层次的事件，别搞混：

| 层次 | 类型 | 谁发出 | 谁接收 |
|------|------|--------|--------|
| Provider 层 | `AssistantMessageEvent`（start/text/thinking/toolcall/done/error） | Provider（以后是 OpenAI、Anthropic 等的适配器） | `streamAssistantResponse` |
| 循环层 | `AgentEvent`（message_start/update/end，第 2 篇定义的） | `streamAssistantResponse` | UI、日志等外部消费者 |

`streamAssistantResponse` 就是中间的**翻译者**：把 Provider 的 delta 翻译成循环层事件，同时维护对话上下文。

## 3. 七个步骤

[StreamResponse.cs](../src/PiNet.Agent/StreamResponse.cs) 里的方法严格按 pi 的顺序执行：

```
1. TransformContext   改写消息列表（裁剪过长的上下文、注入内容），可选
2. ConvertToLlm       过滤掉只给 UI 看的消息，可选
3. 组装 LlmContext    系统提示 + 消息 + 工具
4. 解析 API Key       优先 GetApiKey 动态获取，空了就用静态 ApiKey
5. 调用 Stream        让 Provider 建流
6. 消费流             一边回填上下文，一边发事件
7. 兜底               流结束了却没有 done/error，就去取 ResultAsync
```

为什么第 4 步要"动态获取 Key"？有些服务的令牌是短期的（比如一小时过期）。每次请求前重新取一次，长时间运行的 Agent 就不会因为令牌过期而失败。

`TestStreamResponseTransformAndConvertOrder` 专门验证 1、2、5 的顺序。顺序很重要：先裁剪/注入，再过滤，最后才发出去。

## 4. Provider 抽象：Provider.cs

### 4.1 六种 delta 事件

```csharp
public abstract record AssistantMessageEvent
{
    private protected AssistantMessageEvent() { }
    public abstract string EventKind { get; }
}

public sealed record StreamStartEvent(AssistantMessage Partial) : AssistantMessageEvent { ... }
public sealed record StreamTextEvent(AssistantMessage Partial) : AssistantMessageEvent { ... }
// Thinking、ToolCall 同理
public sealed record StreamDoneEvent(AssistantMessage Message) : AssistantMessageEvent { ... }
public sealed record StreamErrorEvent(AssistantMessage Message, Exception? Error = null) : AssistantMessageEvent { ... }
```

又是第 2 篇的老朋友：`abstract record` + `private protected` 构造函数 = 只有本程序集能派生的封闭层次。

注意一个设计细节：非终态事件携带的是**到目前为止的完整消息**（`Partial`），而不是"这次新增的几个字"。比如第二个 text 事件带的是 `"hello"`，不是 `"lo"`。好处是消费者不用自己拼接，拿到就能直接显示；代价是每次传的数据多一点。

### 4.2 Provider 流：别名 + 工厂

Go 版是这样的：

```go
type AssistantMessageEventStream = EventStream[AssistantMessageEvent, AssistantMessage]
func NewAssistantMessageEventStream(buffer int) *AssistantMessageEventStream { ... }
```

C# 也能给封闭泛型起别名，写在 csproj 里，和第 2 篇的 `AgentMessage` 一样：

```xml
<Using Include="PiNet.Agent.EventStream&lt;PiNet.Agent.AssistantMessageEvent, PiNet.Agent.AssistantMessage&gt;"
       Alias="AssistantMessageEventStream" />
```

XML 里 `<` `>` 要写成 `&lt;` `&gt;`。

但别名**不能带构造函数**，所以"创建并配置好回调"的逻辑放在一个静态工厂里：

```csharp
public static AssistantMessageEventStream Create(int buffer = 0) => new(buffer)
{
    IsComplete = e => e is StreamDoneEvent or StreamErrorEvent,
    ExtractResult = e => e switch
    {
        StreamDoneEvent d => d.Message,
        StreamErrorEvent x => x.Message,
        _ => throw new InvalidOperationException(...),
    },
};
```

第 2 篇给 `EventStream` 留的 `IsComplete` / `ExtractResult` 两个回调，在这里第一次派上用场：Provider 只管 `EmitAsync(new StreamDoneEvent(...))`，流会自动把结果记下来，`ResultAsync` 就能拿到。

另一种做法是去掉 `EventStream` 的 `sealed`，派生一个 `AssistantMessageEventStream` 子类。我没选它：为了起个名字去改已有类型的设计，不划算。

### 4.3 StreamFn 契约

```csharp
public delegate Task<AssistantMessageEventStream> StreamFn(
    string model, LlmContext llm, StreamConfig config, CancellationToken cancellationToken);
```

这是 Provider 要实现的"插座"。PRD 的 FR-13 规定了一个重要契约：

> **请求失败不抛异常**。运行时的失败（网络断了、API 返回 500）编码成一个 error 事件 + 一条 `stopReason=error` 的终态消息。只有"连流都建不起来"才抛异常。

为什么？因为 Agent 循环只需要一条路径处理结果：**不管成功失败，最后都是一条 AssistantMessage**，记进对话就行。

## 5. 回填：streamAssistantResponse 的核心

"回填"指的是：流还没结束，就把半成品消息放进 `agentContext.Messages`，之后不断用新的半成品替换它。

```csharp
var addedPartial = false;
void Backfill(AssistantMessage message)
{
    if (!addedPartial)
    {
        agentContext.Messages.Add(message);   // 第一次：追加占位
        addedPartial = true;
    }
    else
    {
        agentContext.Messages[^1] = message;  // 之后：替换最后一条
    }
}
```

以测试用例为例，上下文的变化：

```
开始:          [user]
start  → Add:  [user, assistant("")]
text   → 替换: [user, assistant("hel")]
done   → 替换: [user, assistant("hello", end_turn)]
```

**始终只有一条** assistant 消息在增长。如果每次都 `Add`，最后会变成 `[user, "", "hel", "hello"]`，对话就乱了。我做了这个实验：把替换改成总是 `Add`，`BackfillAndEvents` 失败，`Expected: 2, Actual: 4`。

为什么要回填，而不是等流结束再追加？因为这期间别人可能要读上下文：比如 UI 想显示当前对话，或者用户中途取消时，已经收到的半截回复也应该保留下来。

几个 C# 细节：

- `void Backfill(...)` 是**本地函数**：定义在方法内部，可以直接读写外层的局部变量 `addedPartial`，相当于 Go 的闭包 `backfill := func(...) {...}`。
- `[^1]` 是**索引运算符**，表示倒数第一个元素，等价于 `[Count - 1]`。
- Go 版有 `backfill` 和 `finalizeMessage` 两个函数，但逻辑完全一样（首次追加，否则替换）。C# 版合并成一个，done/error 也调用 `Backfill`。

### 5.1 事件分发

```csharp
await foreach (var ev in stream.Events(cancellationToken))
{
    switch (ev)
    {
        case StreamStartEvent e:
            Backfill(e.Partial);
            await emit(new MessageStartEvent(e.Partial), cancellationToken);
            break;
        case StreamTextEvent e:      // Thinking、ToolCall 相同
            Backfill(e.Partial);
            await emit(new MessageUpdateEvent(e.Partial, e), cancellationToken);
            break;
        case StreamDoneEvent e:      // Error 相同
            Backfill(e.Message);
            await emit(new MessageEndEvent(e.Message), cancellationToken);
            return e.Message;
    }
}
```

对应关系：start → `message_start`，text/thinking/toolcall → `message_update`，done/error → `message_end`。

`MessageUpdateEvent` 的第二个参数把原始 delta 事件 `e` 也传出去。UI 想区分"这是思考过程还是正文"（比如把 thinking 折叠起来），看它的 `EventKind` 就行，循环本身不用为此分流。pigo 的实现笔记把这一点列为 Open Question。

## 6. 和 Go 版的差异

### 6.1 internal + InternalsVisibleTo

Go 的 `streamAssistantResponse` 首字母小写，是**包内私有**的，但同一个包的测试文件可以调用。C# 的对应做法：

```csharp
internal static class StreamResponse { internal static async Task<AssistantMessage> StreamAssistantResponseAsync(...) }
```

```xml
<InternalsVisibleTo Include="PiNet.Agent.Tests" />
```

`internal` 表示只在本程序集内可见；`InternalsVisibleTo` 额外允许测试程序集访问。

### 6.2 error 返回值变成异常

| 场景 | Go | C# |
|------|----|----|
| 建流失败 | `StreamFn` 返回 `error` | `StreamFn` 抛异常 |
| emit 失败（取消） | `emit` 返回 `error`，函数 `return ..., err` | `emit` 抛异常，自然向上传播 |
| 建流失败 → 合成错误消息 | `if err != nil { return newErrorAssistantMessage(...), nil }` | `catch (Exception e) when (...) { return NewErrorAssistantMessage(...); }` |

用异常之后，Go 里每个 `emit` 后面的 `if err != nil { return }` 都不用写了，代码短了很多。

### 6.3 调用方取消不会被吞掉

```csharp
catch (Exception e) when (!cancellationToken.IsCancellationRequested)
{
    return NewErrorAssistantMessage(config, e);
}
```

Go 版里，`StreamFn` 返回的任何 error（包括 ctx 被取消）都会变成一条错误消息。C# 版加了一个过滤条件：**如果调用方已经取消了，就不合成错误消息，让 `OperationCanceledException` 继续往外抛**。

理由：在第 6 步里，如果 `emit` 时被取消，异常本来就会往外抛。第 5 步和第 7 步也这样做，取消的行为才前后一致：用户按了停止，就是停止，不应该在对话里多出一条"出错了"的消息。

### 6.4 坑：LlmContext 要复制列表

```csharp
var llm = new LlmContext(agentContext.SystemPrompt, [.. messages], [.. agentContext.Tools]);
```

`[.. messages]` 是**集合表达式**加**展开运算符**，意思是"新建一个列表，把 `messages` 的元素都放进去"，也就是复制一份。

为什么要复制？没有 `TransformContext` 时，`messages` 就是 `agentContext.Messages` 这个 `List` 本身。如果直接交给 Provider，后面回填时 `Add` 了一条 assistant 消息，**Provider 手里的列表也跟着变了**，因为它们是同一个对象。

Go 为什么没这个问题？Go 的切片是一个小结构体，记录了"指向哪个数组、长度多少"。`llm.Messages` 复制的是这个结构体，长度固定为 1；回填时 `append` 改的是 `agentCtx.Messages` 自己的长度，`llm.Messages` 看不到新元素。C# 的 `List<T>` 是引用类型，复制的只是引用。

我做了实验：去掉复制后，Provider 在一轮结束时看到的消息数是 **2**（发请求时明明只有 1 条）；加上复制后是 **1**。真实的 Provider 一般在建流时就把消息序列化发出去了，所以这个 bug 平时不容易暴露，但如果某个 Provider 是延迟读取的，请求内容就可能夹带模型自己的半截回复。

**教训**：把集合交给别人（尤其是异步执行的代码）时，想清楚是共享还是复制。从 Go 翻译到 C# 时，切片和 `List` 的语义差异是常见的坑。

## 7. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 泛型类型别名 | `type X = EventStream[A, B]` | csproj `<Using Alias="X">`（全局 using 别名） |
| 别名的构造函数 | `NewAssistantMessageEventStream` | 静态工厂 `ProviderStream.Create` |
| 函数类型 | `type StreamFn func(...)` | `delegate Task<...> StreamFn(...)` |
| 可选回调字段 | `TransformContext func(...)`，nil 表示不用 | `Func<...>?`，null 表示不用 |
| 闭包 | `backfill := func(...) {...}` | 本地函数 `void Backfill(...) {...}` |
| 最后一个元素 | `s[len(s)-1]` | `list[^1]` |
| 复制切片 | `append([]T(nil), s...)` | `[.. list]` |
| 包内私有 + 同包测试 | 小写函数名 | `internal` + `InternalsVisibleTo` |
| 类型分支 | `switch e := ev.(type)` | `switch (ev) { case StreamTextEvent e: ... }` |

## 8. 测试

```bash
dotnet test
```

应该看到 29 个测试通过（原有 23 个 + 本篇 6 个）。

| 测试 | 验证什么 |
|------|---------|
| `BackfillAndEvents` | 占位被替换而不是重复追加；事件顺序 start → update → end |
| `ErrorEvent` | 没有 start 直接 error，终态消息也会被追加 |
| `DynamicApiKey` | 优先用动态 Key，返回空时回退到静态 Key |
| `TransformAndConvertOrder` | transform → convert → stream 的顺序 |
| `EarlyBuildFailure` | 建流抛异常 → 一条 `stopReason=error` 的消息，而不是异常 |
| `ClosedWithoutTerminalEvent` | **新增**：只发 start 就关闭，走第 7 步兜底，得到错误消息 |

测试里的 `FakeStream` 是一个**假 Provider**：用 `Task.Run` 起一个生产者任务，按顺序 `EmitAsync` 预设的事件，最后 `Close`。整个 Agent 循环都可以这样不联网地测试，真正的 Provider 要到很后面才出现。

`FakeStream` 用 `params AssistantMessageEvent[] events` 接收可变数量的参数，调用时直接 `FakeStream(e1, e2, e3)`，相当于 Go 的 `events ...AssistantMessageEvent`。

## 9. 动手实验

**实验 1：回填变追加。** 把 `Backfill` 的函数体改成只有 `agentContext.Messages.Add(message); addedPartial = true;`，运行测试。哪个测试失败？Expected 和 Actual 分别是多少？用第 5 节的上下文变化图解释这个数字。做完改回来。

**实验 2：去掉快照。** 把 `[.. messages], [.. agentContext.Tools]` 改成 `messages, agentContext.Tools`，测试会失败吗？为什么现有测试发现不了这个问题？试着写一个测试抓住它（提示：在假 Provider 里把 `llm` 存下来，等方法返回后检查 `llm.Messages.Count`）。做完改回来。

**实验 3：看看 buffer=0 的节奏。** 在 `FakeStream` 的每次 `EmitAsync` 前后各打印一行带时间的日志，在 `RunStream` 的 emit 回调里也打印。观察生产者和消费者是如何交替执行的。把 `ProviderStream.Create()` 改成 `Create(10)` 再看一次，有什么不同？（回忆第 2 篇的 rendezvous。）

**实验 4（思考）：** 如果 Provider 发了 `done` 之后又继续 `EmitAsync` 了一个 text 事件，会发生什么？生产者任务会卡住吗？（提示：`StreamAssistantResponseAsync` 收到 done 就 `return` 了，不再读流。看看第 2 篇 `EmitAsync` 的实现，以及 `FakeStream` 传进去的 `ct`。）

## 10. 自测题

**Q1.** Provider 层的 `AssistantMessageEvent` 和循环层的 `AgentEvent` 有什么区别？`streamAssistantResponse` 在两者之间做什么？

<details><summary>参考答案</summary>

`AssistantMessageEvent` 是 Provider 推过来的原始 delta（start/text/thinking/toolcall/done/error）；`AgentEvent` 是 Agent 对外发布的事件（message_start/update/end 等），给 UI、日志等消费者用。`streamAssistantResponse` 把前者翻译成后者，同时把半成品消息回填到对话上下文。

</details>

**Q2.** 回填为什么是"第一次追加，之后替换最后一条"？如果每次都追加会怎样？

<details><summary>参考答案</summary>

每个非终态事件携带的都是到目前为止的完整消息，所以上下文里只需要一条 assistant 消息，不断用新版本替换它。每次都追加的话，同一条回复的多个半成品版本会全部留在对话里（如 `["", "hel", "hello"]`），下次发给模型的上下文就是错的。

</details>

**Q3.** 为什么 Provider 的运行时失败要编码成"一条 stopReason=error 的消息"，而不是抛异常？

<details><summary>参考答案</summary>

这样不管成功还是失败，`streamAssistantResponse` 的结果都是一条 AssistantMessage，Agent 循环只需要一条处理路径：记进对话、发 message_end。失败信息也保留在对话里，可以展示给用户或用于后续处理。只有"连流都建不起来"这种最早期的失败才抛异常，而且也会被立刻转成错误消息。

</details>

**Q4.** `GetApiKey` 解决了什么实际问题？它返回空字符串时怎么办？

<details><summary>参考答案</summary>

短期令牌会过期，长时间运行的 Agent 如果只在启动时取一次 Key，过期后所有请求都会失败。每次请求前调用 `GetApiKey` 动态获取，就能拿到新令牌。返回 null 或空字符串时，回退到静态的 `ApiKey`。

</details>

**Q5.** 为什么构造 `LlmContext` 时要用 `[.. messages]` 复制列表？Go 版为什么不需要？

<details><summary>参考答案</summary>

C# 的 `List<T>` 是引用类型。不复制的话，Provider 拿到的就是 `agentContext.Messages` 本身，之后回填 `Add` 的 assistant 消息也会出现在 Provider 的列表里。Go 的切片头是值类型，记录了长度，复制给 `llm.Messages` 后长度固定，`agentCtx.Messages` 后续 `append` 不会改变它看到的元素个数。

</details>

**Q6.** C# 版的 `catch` 加了 `when (!cancellationToken.IsCancellationRequested)`，这和 Go 版有什么不同？为什么这样做？

<details><summary>参考答案</summary>

Go 版把建流时的所有 error（包括 ctx 取消）都变成错误消息。C# 版在调用方已经取消时，让异常继续往外抛，不合成错误消息。这样和第 6 步里 `emit` 被取消时的行为一致：用户主动停止就是停止，对话里不会多出一条"出错了"的消息。

</details>

**Q7.**（读代码）`MessageUpdateEvent` 为什么要把原始的 delta 事件 `e` 也带上？

<details><summary>参考答案</summary>

text、thinking、toolcall 三种 delta 都翻译成同一种 `message_update`。消费者如果要区别对待（比如把思考过程折叠起来、单独显示工具调用），可以看原始事件的 `EventKind`。这样循环层不用为每种 delta 定义单独的事件类型。

</details>

**Q8.**（思考）为什么测试里用 `FakeStream` 这样的假 Provider，而不是直接调真的大模型 API？

<details><summary>参考答案</summary>

真 API 需要网络和 Key，速度慢、要花钱，而且回复内容每次不同，结果不可重复。假 Provider 能精确控制事件序列，包括真 API 很难触发的边界情况（只发 start 就关闭、没有 start 直接 error），测试快速、稳定、免费。

</details>

## 11. 掌握标准

- [ ] 能画出一次流式回复中 `agentContext.Messages` 的变化过程
- [ ] 能说出七个步骤的顺序，以及 TransformContext、ConvertToLlm、GetApiKey 各自的作用
- [ ] 能解释"失败编码成消息"的契约和它的好处
- [ ] 能说出 `List<T>` 和 Go 切片在"传给别人后再修改"时的区别
- [ ] 会用本地函数、`[^1]`、集合表达式 `[.. x]`
- [ ] 完成实验 1～3
- [ ] 自测题至少答对 6 道

## 12. 下一站预告

pigo 第 5 个提交 `2044c54`：**三阶段工具执行 prepare / execute / finalize**。模型回复里带了 `toolCall` 之后，Agent 要校验参数、执行工具、把结果包成 `toolResult` 消息，同时发出 `tool_execution_start/update/end` 事件。到那时，第 3 篇的 `ValidationErrorResult` 和本篇的回填就接到一起了。
