# 第 2 篇：核心类型基座与 EventStream

> 对应 pigo 提交：`484a774` feat: EventStream 事件流机制 (#18)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：4～6 小时，建议分两天：第一天学类型（第 3～6 节），第二天学 EventStream 和测试（第 7～9 节）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 484a774
```

这个提交其实是两个 issue 合在一起（提交信息里写了 `#17` 和 `#18`），14 个文件、1851 行：

| 类别 | pigo（Go） | pi-net（C#） |
|------|-----------|--------------|
| 工程文件 | `go.mod` | `PiNet.sln`、`src/PiNet.Agent/PiNet.Agent.csproj`、`tests/PiNet.Agent.Tests/*.csproj`、`global.json` |
| 内容块 | `internal/agent/content.go` | `src/PiNet.Agent/Content.cs` |
| 消息 | `internal/agent/message.go` | `src/PiNet.Agent/Message.cs` |
| 事件 | `internal/agent/event.go` | `src/PiNet.Agent/Event.cs` |
| 工具 | `internal/agent/tool.go` | `src/PiNet.Agent/Tool.cs` |
| 钩子相关类型 | `internal/agent/hooks.go` | `src/PiNet.Agent/Hooks.cs` |
| 事件流 | `internal/agent/event_stream.go` | `src/PiNet.Agent/EventStream.cs` |
| 测试 | `event_stream_test.go`、`types_test.go` | `EventStreamTests.cs`、`TypesTests.cs` |
| 需求文档 | `tasks/prd-pigo-agent.md` | `tasks/prd-pi-net-agent.md`（改写为 .NET 技术选型） |
| 调研 | `tasks/research-pi-agent-loop-go-mapping.md` | `tasks/research-pi-agent-loop-csharp-mapping.md`（改写为 C# 映射） |
| 调研 | `tasks/research-zero-transport-tui-sandbox.md` | 同名（原文收录，文末加 .NET 映射） |
| 实现笔记 | `docs/issue#0018.html` | `docs/issue-0018.html`（C# 实现的决策） |
| 忽略文件 | `.gitignore` 加 `.loop-state.json` | 同 |

**建议阅读顺序**：先读 PRD 的 Introduction 和"阶段一"（US-001～006），知道整个项目要做什么；再读调研文档的 §1、§2；最后读代码。

## 2. 先建立全局观：Agent 的数据长什么样

一个编码 Agent 的核心是一个循环：

```
用户消息 → 发给大模型 → 模型回复（可能带"我要调用工具 X"）→ 执行工具 → 把结果发回模型 → ……
```

这个提交还没有循环，只定义循环里流动的**数据**和**传递数据的管道**：

- **Content（内容块）**：消息里的最小单位。文本、思考过程、工具调用、图片四种。
- **Message（消息）**：三种角色。`user` 是用户说的话，`assistant` 是模型的回复，`toolResult` 是工具执行结果。
- **AgentEvent（事件）**：循环运行时对外广播的 10 种事件，UI 靠它们实时显示进度。
- **AgentTool（工具）**：模型能调用的工具接口。
- **EventStream（事件流）**：生产者（Agent 循环）往里推事件，消费者（UI）一边读一边显示，最后还能拿到一个"最终结果"。

一次对话序列化成 JSON 是这样的：

```json
[
  {"role":"user","content":[{"type":"text","text":"列出当前目录"}],"timestamp":1},
  {"role":"assistant","content":[
     {"type":"text","text":"好的"},
     {"type":"toolCall","id":"c1","name":"ls","arguments":{}}
   ],"stopReason":"tool_use","timestamp":2},
  {"role":"toolResult","toolCallId":"c1","toolName":"ls","content":[{"type":"text","text":"file.go"}],"isError":false,"timestamp":3}
]
```

注意两个**判别字段**：消息靠 `role` 区分类型，内容块靠 `type` 区分类型。这种设计叫**可辨识联合**（discriminated union），是本篇的第一个重点。

## 3. 工程结构：go.mod → sln + csproj + global.json

```
PiNet.sln
global.json
src/PiNet.Agent/PiNet.Agent.csproj          ← 对应 Go 的 internal/agent 包
tests/PiNet.Agent.Tests/PiNet.Agent.Tests.csproj
```

| Go | .NET | 说明 |
|----|------|------|
| `module github.com/smallnest/pigo` | `PiNet.sln` + 各 `.csproj` | Go 一个 module 管全部包；.NET 每个程序集一个 csproj，sln 把它们组织在一起 |
| `go 1.27rc1` | `global.json` 里的 `"version": "8.0.100"` + `rollForward: latestFeature` | 锁定 SDK 版本：允许 8.0.x 的更新版本，不会跳到 9.0 |
| 测试和代码在同一个包（`_test.go`） | 测试是独立项目，通过 `ProjectReference` 引用 | 所以 C# 被测的类型要是 `public` |
| `internal/` 目录 | 没有直接对应；`internal` 关键字是程序集级可见性 | 本项目的类型以后会被多个程序集使用，先用 `public` |

自己创建一遍的命令（你不用再跑，仓库里已经有了）：

```bash
dotnet new sln -n PiNet
dotnet new classlib -n PiNet.Agent -o src/PiNet.Agent -f net8.0
dotnet new xunit -n PiNet.Agent.Tests -o tests/PiNet.Agent.Tests -f net8.0
dotnet sln add src/PiNet.Agent tests/PiNet.Agent.Tests
dotnet add tests/PiNet.Agent.Tests reference src/PiNet.Agent
```

## 4. Content：封闭的类型层次 + 自定义 JSON

### 4.1 Go 怎么做

Go 没有继承，也没有联合类型。pigo 用"带未导出方法的接口"模拟封闭的联合：

```go
type Content interface {
    isContent()   // 小写 = 包外不可见，包外的类型就无法实现这个接口
}
type TextContent struct {
    Type string `json:"type"`
    Text string `json:"text"`
}
func (TextContent) isContent() {}
```

### 4.2 C# 怎么做

[Content.cs](../src/PiNet.Agent/Content.cs)：

```csharp
[JsonConverter(typeof(ContentJsonConverter))]
public abstract record Content
{
    private protected Content() { }     // ① 封闭：只有本程序集能派生

    [JsonIgnore]                         // ③ 见 4.4
    public abstract string Type { get; }
}

public sealed record TextContent([property: JsonPropertyName("text")] string Text) : Content
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public override string Type => ContentTypes.Text;   // ② 判别值是计算属性

    [JsonPropertyName("textSignature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextSignature { get; init; }
}
```

逐条对照：

1. **封闭**：`private protected` 的意思是"本程序集内的派生类才能访问"。别的程序集写 `record MyContent : Content` 会编译失败，效果等同 Go 的 `isContent()`。
2. **判别值**：Go 的 `Type` 是普通字段，靠 `NewTextContent()` 构造函数负责填对；忘了用构造函数就会出错。C# 的 `Type` 是只读计算属性，**不可能填错**。
3. **record**：自动生成值相等比较、`ToString()`、`with` 表达式。`record` 是 C# 9 引入的，非常适合这种"纯数据"类型。主构造函数里的参数（如 `Text`）是必填字段，可选字段用 `{ get; init; }`。
4. **`[property: JsonPropertyName("text")]`**：主构造函数参数上的特性默认加在参数上，`property:` 前缀让它加到生成的属性上。这相当于 Go 的 struct tag `` `json:"text"` ``。
5. **`omitempty` → `JsonIgnore(Condition = WhenWritingNull)`**：值为 null 时不输出。

`ToolCallContent.Arguments` 用 `JsonElement`，对应 Go 的 `json.RawMessage`：保留原始 JSON，留给后面的 JSON Schema 校验去处理。

### 4.3 按 "type" 分派的反序列化

把 `[{"type":"text",...}]` 反序列化成 `List<Content>` 时，System.Text.Json 不知道该 new 哪个子类（Content 是抽象的）。pigo 写了 `decodeContent`，C# 写了对应的 `ContentJsonConverter`：

```csharp
public override Content Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
{
    using var doc = JsonDocument.ParseValue(ref reader);   // 先把整个对象读出来（Go 的 json.RawMessage）
    var root = doc.RootElement;
    ...
    var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
        ? t.GetString() : null;                             // 偷看 type（Go 的 probe struct）

    return type switch                                      // 分派（Go 的 switch probe.Type）
    {
        ContentTypes.Text => root.Deserialize<TextContent>(options)!,
        ...
        null or "" => throw new JsonException("content: missing type discriminant"),
        _ => throw new JsonException($"content: unknown type \"{type}\""),
    };
}
```

有一点比 Go 方便：converter 用 `[JsonConverter]` 挂在 `Content` 基类上之后，**任何** `List<Content>`、`IReadOnlyList<Content>` 字段都会自动用它。Go 的 `UnmarshalJSON` 只能挂在具体类型上，所以 pigo 需要专门定义 `type ContentList []Content`。C# 不需要这个类型。

> **为什么不用 .NET 自带的 `[JsonPolymorphic]`？** .NET 8 的内置多态要求 `"type"` 必须是 JSON 对象的**第一个**属性。我们自己序列化时能保证，但大模型 API 返回的 JSON 不一定。自定义 converter 对属性顺序没有要求，报错信息也更清楚。
>
> **更新：** 在 [第 2.1 篇](0002-1-dotnet10-json-polymorphism.md) 里，项目升级到 .NET 10，改用了内置多态，自定义 converter 已删除。本节保留，作为对照学习材料。

### 4.4 踩坑：type 被写了两遍

第一版代码把 `[JsonPropertyName("type")]` 只写在 override 上，基类的 `abstract string Type` 什么都没标。测试全部通过，但打印出来的 JSON 是：

```json
{"type":"text","text":"ok","Type":"text"}
```

原因：System.Text.Json 把基类声明和派生类 override 当作两个属性，按 **JSON 名字**去重。一个叫 `type`，一个叫 `Type`（默认用 C# 属性名），名字不同，就都输出了。往返测试没发现问题，因为反序列化时多出来的 `"Type"` 被直接忽略了。

修复办法是在基类上加 `[JsonIgnore]`。另外加了一个 pigo 没有的测试 `WireFormat`，直接断言 JSON 字符串：

```csharp
Assert.Equal(
    """{"role":"assistant","content":[{"type":"text","text":"ok"}],"timestamp":2}""",
    JsonSerializer.Serialize(msg));
```

**教训**：往返测试只能证明"能读回来"，证明不了"写出去的格式对"。和外部系统（大模型 API、会话文件）交换的数据，要断言线格式本身。

## 5. Message 与 AgentMessage

[Message.cs](../src/PiNet.Agent/Message.cs) 的结构和 Content 完全一样，只是判别字段换成了 `role`：

| 角色 | 类型 | 内容块限制 |
|------|------|-----------|
| `user` | `UserMessage` | 只能是 text / image |
| `assistant` | `AssistantMessage` | text / thinking / toolCall |
| `toolResult` | `ToolResultMessage` | 只能是 text / image |

"内容块限制"没有用类型系统表达，而是运行时约束。原因是 C# record 不支持多继承：`TextContent` 既要能放进 user 消息，也要能放进 assistant 消息，拆成两个基类会很别扭。pigo 也是这么取舍的。

`AssistantMessage.ToolCalls()` 用 LINQ 一行实现，对应 Go 的 for + 类型断言：

```csharp
public IReadOnlyList<ToolCallContent> ToolCalls() => Content.OfType<ToolCallContent>().ToList();
```

**AgentMessage 别名**：Go 写 `type AgentMessage = Message`（类型别名）。C# 的 `using` 别名默认只在一个文件内有效，所以写在 csproj 里，变成整个项目的全局别名：

```xml
<Using Include="PiNet.Agent.Message" Alias="AgentMessage" />
```

这个别名只在声明它的项目里生效，测试项目也要单独声明一次。

## 6. 事件、工具、钩子类型

### 6.1 十种事件

[Event.cs](../src/PiNet.Agent/Event.cs) 定义了 10 个 `sealed record`，按生命周期分三组：

```
agent_start
  turn_start
    message_start → message_update × N → message_end          （模型流式输出）
    tool_execution_start → tool_execution_update × N → tool_execution_end   （工具执行）
  turn_end
  （下一个 turn ……）
agent_end
```

现在只是类型定义，下一个循环相关的提交才会真正发出这些事件。

### 6.2 工具接口

[Tool.cs](../src/PiNet.Agent/Tool.cs) 的 `IAgentTool`：

```csharp
Task<AgentToolResult> ExecuteAsync(string id, JsonElement args,
                                   ToolUpdateCallback? onUpdate, CancellationToken cancellationToken);
```

| Go | C# |
|----|----|
| `Execute(ctx context.Context, ...) (AgentToolResult, error)` | `Task<AgentToolResult> ExecuteAsync(..., CancellationToken)`，出错抛异常 |
| `ctx` 放第一个参数 | `CancellationToken` 放最后一个参数（.NET 约定） |
| `type ToolUpdateFunc func(partial AgentToolResult)` | `delegate void ToolUpdateCallback(AgentToolResult partial)` |
| `Schema() json.RawMessage` | `JsonElement Schema { get; }` |
| `const ToolExecutionParallel ToolExecutionMode = "parallel"` | `enum ToolExecutionMode { Parallel, Sequential }` |

### 6.3 三态字段：C# 比 Go 省事的地方

pi（TypeScript）里很多字段有三种状态：**没给**（`undefined`）、**给了零值**（`false` / 空数组）、**给了具体值**。比如 `afterToolCall` 钩子返回 `{ terminate: false }` 和返回 `{}` 意思不一样：前者是"明确不终止"，后者是"不改"。

Go 的 `bool` 只能表示两种状态，所以 pigo 到处用指针：`Terminate *bool`，nil 表示"没给"。

C# 有可空值类型 `bool?`，天然三态，[Hooks.cs](../src/PiNet.Agent/Hooks.cs) 里直接用：

```csharp
public sealed record AfterToolCallResult
{
    public IReadOnlyList<Content>? Content { get; init; }   // null = 没给
    public Optional<object?> Details { get; init; }         // ← 特例
    public bool? Terminate { get; init; }
    public bool? IsError { get; init; }
}
```

**特例 `Details`**：它的类型是 `object?`，本身就可以是 null。这时 null 到底是"没给"还是"给了 null"？分不清。所以写了一个小结构 `Optional<T>`：

```csharp
public readonly record struct Optional<T>(T Value)
{
    public bool HasValue { get; } = true;
}
```

`default(Optional<object?>)` 不会执行字段初始化器，所以 `HasValue` 是 `false`，表示"没给"；`new Optional<object?>(null)` 的 `HasValue` 是 `true`，表示"给了 null"。

`ThinkingLevel?` 同理：`null` 表示保持不变，`ThinkingLevel.Off` 表示关闭。

`ThinkingLevelMap` 继承 `Dictionary<ThinkingLevel, string?>`，"键不存在"（模型不支持这个等级）和"值为 null"（支持但关闭）是两种情况，Dictionary 本身就能区分，不需要 Go 那样的 `*string`。

## 7. EventStream：本篇的核心

### 7.1 它要解决什么问题

TypeScript 版 pi 用 async generator：循环里 `yield` 事件，UI 用 `for await` 读，最后还能拿到返回值。C# 和 Go 都没有完全一样的东西，要自己拼。需求有四条：

1. 生产者推事件，消费者按顺序读；
2. 消费者慢的时候，生产者要等（**背压**）；
3. 最终结果**单独**拿，不走事件通道（消费者中途不读了也能拿到）；
4. 可以取消，取消后生产者不能永远卡住。

### 7.2 零件对照

| 需求 | Go（pigo） | C#（pi-net） |
|------|-----------|--------------|
| 事件管道 | `chan T` | `Channel<T>`（`System.Threading.Channels`） |
| 消费者遍历 | `for ev := range s.Events()` | `await foreach (var ev in s.Events())` |
| 结束遍历 | `close(ch)` | `Writer.Complete()` |
| 结果只能设一次 | `sync.Once` | `TaskCompletionSource<R>.TrySetResult` |
| 结果就绪信号 | `close(resultCh)` | TCS 的 `Task` 完成 |
| 等待结果 | `select { case <-resultCh: case <-ctx.Done(): }` | `_result.Task.WaitAsync(ct)` |
| 取消 | `context.Context` | `CancellationToken` |
| 错误 | 返回 `error` | 抛异常 |

可以看到，`TaskCompletionSource` 一个类型就顶替了 Go 的 `sync.Once`、`resultCh` 和 `result` 字段三样东西。

### 7.3 代码走读

[EventStream.cs](../src/PiNet.Agent/EventStream.cs) 的关键方法：

```csharp
public async ValueTask EmitAsync(T @event, CancellationToken cancellationToken = default)
{
    if (IsComplete is not null && IsComplete(@event) && ExtractResult is not null)
    {
        SetResult(ExtractResult(@event));          // 命中终止事件，自动捕获结果
    }
    await _channel.Writer.WriteAsync(@event, cancellationToken);
    if (_rendezvous)
    {
        await _channel.Writer.WaitToWriteAsync(cancellationToken);   // 见 7.4
    }
}

public void Close()
{
    _result.TrySetException(new EventStreamIncompleteException());  // 兜底：忘了设结果也不会死等
    _channel.Writer.Complete();
}
```

`Close` 里的兜底很重要：如果生产者忘了调 `SetResult` 就关闭，没有这一行，`await s.ResultAsync()` 会永远等下去。因为 `TrySet*` 只有第一次生效，正常设过结果时这一行什么也不做。

`TaskCompletionSource` 创建时传了 `TaskCreationOptions.RunContinuationsAsynchronously`。不传的话，`TrySetResult` 会在**调用它的线程上**同步执行所有 `await` 之后的代码，生产者可能被消费者的逻辑拖住，甚至死锁。这是 .NET 异步编程的经典坑，记住"自己创建 TCS 时都加上这个选项"。

### 7.4 一个 Go 有、.NET 没有的东西：无缓冲 channel

Go 的 `make(chan T)`（容量 0）是"交接"语义：发送方一直阻塞，直到接收方把东西拿走。pigo 默认用它，正好对应 pi 里一个一个 `await emit(...)` 的节奏。

.NET 的 `Channel.CreateBounded` 容量**最少是 1**。容量 1 时，第一个事件写进去马上就返回了，不会等消费者。

解决办法：容量设成 1，写完再等"槽位重新空出来"：

```
生产者: WriteAsync(ev)        → 事件进入唯一的槽位，槽满
生产者: WaitToWriteAsync()    → 等待……
消费者: 读走 ev                → 槽空
生产者: WaitToWriteAsync 返回  → EmitAsync 结束
```

这样就和 Go 的无缓冲 channel 一样了。有一点小偏差：如果在"等待……"这一步被取消，事件已经在槽里了，消费者之后还是能读到；Go 版会直接丢弃这个事件。目前只有一个生产者，可以接受，已记录在 [docs/issue-0018.html](../docs/issue-0018.html) 的 Deviations 里。

## 8. 测试：Go test → xUnit

运行：

```bash
dotnet test
```

应该看到 12 个测试通过。对照关系：

| Go | xUnit |
|----|-------|
| `func TestXxx(t *testing.T)` | `[Fact] public void Xxx()` / `public async Task Xxx()` |
| `t.Fatalf(...)` | `Assert.Equal` / `Assert.True` 等，失败即停止 |
| `if _, ok := x.(T); !ok` | `Assert.IsType<T>(x)`（还会返回转换后的对象） |
| `go func() { ... }()` | `Task.Run(async () => { ... })` |
| `time.Sleep(20 * time.Millisecond)` | `await Task.Delay(20)` |
| `select { case <-ch: case <-time.After(1s): }` | `await Task.WhenAny(task, Task.Delay(1s))` |
| `err != ErrStreamIncomplete` | `Assert.ThrowsAsync<EventStreamIncompleteException>` |
| `err != sentinel`（判断是不是同一个对象） | `Assert.Same(sentinel, err)` |

最值得细看的是 `Cancellation` 测试：

```csharp
var emit = Task.Run(async () => await s.EmitAsync(new TurnStartEvent(), cts.Token));
await Task.Delay(20);
Assert.False(emit.IsCompleted, "Emit should block while nobody is reading");   // ← Go 版没有这一句
cts.Cancel();
```

C# 版多了一个断言：取消之前 Emit 必须还在阻塞。没有这一句的话，就算 7.4 的交接模拟写错了（Emit 立即返回），测试也会通过。

## 9. 动手实验

**实验 1：观察交接语义。** 打开 [EventStream.cs](../src/PiNet.Agent/EventStream.cs)，把 `if (_rendezvous)` 整个块注释掉，运行 `dotnet test`。哪个测试失败了？失败信息是什么？为什么？做完改回来。

**实验 2：复现 4.4 的坑。** 删掉 `Content` 基类上的 `[JsonIgnore]`，运行测试，看 `WireFormat` 的失败输出里实际的 JSON 是什么。做完改回来。

**实验 3：提前停读也能拿到结果。** 在测试项目里自己写一个测试：生产者发 5 个事件，buffer 设为 10，然后 `SetResult` 和 `Close`；消费者只读第 1 个就 `break`，然后 `await s.ResultAsync()`。验证能拿到结果。想一想：如果 buffer 是 0，生产者会怎样？

**实验 4（选做）：写一个工具。** 写一个类实现 `IAgentTool`，比如 `EchoTool`：把参数里的 `text` 原样返回成一个 `TextContent`。不需要接入任何东西，能编译、能在测试里调用 `ExecuteAsync` 就行。

## 10. 自测题

**Q1.** `private protected` 构造函数在这里起什么作用？对应 Go 的什么写法？

<details><summary>参考答案</summary>

让 `Content` / `Message` / `AgentEvent` 只能被本程序集里的类型继承，形成封闭的类型层次，消费方可以放心地对所有子类做 switch。对应 Go 在接口里放一个未导出的方法（`isContent()`），包外的类型无法实现它。

</details>

**Q2.** 为什么 C# 不需要 Go 的 `ContentList` 类型？

<details><summary>参考答案</summary>

Go 的 `encoding/json` 只能在具体类型上定义 `UnmarshalJSON`，接口的切片 `[]Content` 无法自定义解码，所以要定义 `ContentList` 并在它上面实现。C# 的 `[JsonConverter]` 可以挂在抽象基类上，序列化器遇到任何 `Content` 元素都会用它，`List<Content>` 自动生效。

</details>

**Q3.** `EventStream` 为什么不把最终结果当作最后一个事件放进 channel？

<details><summary>参考答案</summary>

一是消费者可能不读完事件（中途 break），那样就永远拿不到结果；二是事件类型 `T` 和结果类型 `R` 不同，放不进同一个 channel。所以结果用单独的 `TaskCompletionSource` 兑现。

</details>

**Q4.** 先调用 `SetError(e)`，再调用 `SetResult(x)`，最后 `Close()`。`await ResultAsync()` 的结果是什么？为什么？

<details><summary>参考答案</summary>

抛出异常 `e`（同一个实例）。三个方法底层都是 `TaskCompletionSource` 的 `TrySet*`，只有第一次调用生效，后面两次都是空操作。

</details>

**Q5.** .NET 的 `Channel.CreateBounded` 最小容量是 1，pi-net 是怎么模拟 Go 的无缓冲 channel 的？和 Go 有什么差别？

<details><summary>参考答案</summary>

用容量 1 的 channel，`WriteAsync` 之后再 `await WaitToWriteAsync()`，等槽位空出来（说明消费者已经读走）才返回。差别：如果在等待阶段被取消，事件已经在缓冲区里，消费者之后仍会读到；Go 在取消时不会发送这个事件。

</details>

**Q6.** 为什么 `AfterToolCallResult.Terminate` 用 `bool?` 就够了，`Details` 却要用 `Optional<object?>`？

<details><summary>参考答案</summary>

`bool` 本身不能为 null，所以 `bool?` 的 null 只能表示"没给"，三种状态（没给 / false / true）都能表达。`Details` 是 `object?`，null 本身就是一个合法的"给了的值"，`object?` 的 null 无法区分"没给"和"给了 null"，需要 `Optional` 额外加一个 `HasValue` 标记。

</details>

**Q7.**（读代码）不传 `TaskCreationOptions.RunContinuationsAsynchronously` 会有什么风险？

<details><summary>参考答案</summary>

`TrySetResult` 会在调用它的线程上同步执行所有在等这个 Task 的 `await` 后续代码。生产者调用 `SetResult` 时，可能被迫先跑完消费者的逻辑才能继续，造成意外的阻塞，严重时死锁。加上这个选项后，后续代码会被调度到线程池异步执行。

</details>

**Q8.**（思考）往返测试全部通过，为什么还会出现 `"type"` 和 `"Type"` 同时输出的 bug？以后写序列化代码，应该怎么防？

<details><summary>参考答案</summary>

往返测试只验证"写出去再读回来，对象一样"。多出来的 `"Type"` 在读回时被忽略，对象没变，所以测试通过。要防这种问题，需要对线格式本身做断言（直接比较 JSON 字符串，或者解析后检查属性集合），尤其是要和外部系统交换的数据。

</details>

## 11. 掌握标准

- [ ] 能画出 Content / Message / AgentEvent 三个类型层次，并说出每个的判别字段
- [ ] 能不看代码，写出 `ContentJsonConverter.Read` 的大致逻辑（第 2.1 篇后它已被删除，但这个"偷看判别字段再分派"的思路仍要掌握）
- [ ] 能解释 `TaskCompletionSource` 如何替代 Go 的 `sync.Once` + `resultCh`
- [ ] 能解释 `EmitAsync` 里 `WaitToWriteAsync` 那一行存在的原因
- [ ] 完成实验 1～3
- [ ] 自测题至少答对 6 道

## 12. 下一站预告

pigo 第 3 个提交 `b099e4e`：**工具注册表 + JSON Schema 校验**。模型调用工具时传来的参数（就是 `ToolCallContent.Arguments` 那个 `JsonElement`）要先按工具声明的 JSON Schema 校验，不合法就直接返回错误给模型，不执行工具。我们会第一次引入第三方 NuGet 包（JSON Schema 校验库）。
