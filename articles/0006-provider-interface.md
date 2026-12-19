# 第 6 篇：统一的 Provider 接口与双失败模型

> 对应 pigo 提交：`56177ab` Add unified Provider interface with dual failure model (#25)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5～2 小时（本篇较短，适合顺便复习第 4 篇）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 56177ab
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/provider_interface.go` | `src/PiNet.Agent/ProviderInterface.cs` | `Model`、`CompletionRequest`、`IProvider`、适配函数 |
| `internal/agent/provider_interface_test.go` | `tests/PiNet.Agent.Tests/ProviderInterfaceTests.cs` | 4 个测试移植 + 1 个新增 |
| `docs/issue#0025.html` | `docs/issue-0025.html` | 实现笔记 |

对应 PRD 的 **US-007**。注意 issue 编号是 #25，不是按顺序的 #22，pigo 并不是按 issue 编号的顺序实现的。

## 2. 为什么需要 Provider 接口

第 4 篇的 `StreamFn` 只是一个**函数类型**：给我模型名、上下文、配置，还你一个流。用来驱动循环足够了，但它描述不了一个"大模型服务商"的全部：

- 它叫什么？（anthropic、openai……）
- 它有哪些模型？每个模型的上下文窗口多大、支不支持思考、能不能调工具？

pi 要支持很多家服务商，切换模型时 UI 要列出可选的模型，循环要知道某个模型能不能开思考模式。所以需要一个正式的接口，把"服务商"作为一个整体来描述：

```csharp
public interface IProvider
{
    string Name { get; }
    IReadOnlyList<Model> Models { get; }
    Task<AssistantMessageEventStream> StreamCompletionAsync(CompletionRequest request, CancellationToken cancellationToken);
}
```

以后 Anthropic、OpenAI 各写一个实现了 `IProvider` 的类，循环里的代码一行都不用改。这就是**面向接口编程**：调用方只依赖接口，不依赖具体实现。

## 3. 双失败模型

这是本篇标题里的另一半，也是第 4 篇 FR-13 契约的正式化：

| 失败时机 | 例子 | 怎么表达 |
|---------|------|---------|
| **建流之前** | 配置错误、模型名不存在、没有 API Key | `StreamCompletionAsync` **抛异常** |
| **建流之后** | 网络中断、服务端返回 500、限流 | 流里发一个 `StreamErrorEvent`（带 `stopReason=error` 的消息），然后关闭流 |

为什么要分两种？关键在于**流已经开始了没有**：

- 建流之前失败，还没有任何事件发出去，调用方直接拿到异常，简单明了。
- 建流之后失败，消费者可能已经收到了一半的回复（`start`、几个 `text`），已经回填进了对话。这时候不能突然抛异常把这些都丢掉，而是发一个终态的 error 事件，让流**正常结束**。第 4 篇的 `StreamAssistantResponseAsync` 收到它就会回填终态消息、发 `message_end`，处理流程和成功时完全一样。

两个测试正好对应两种失败：

```csharp
// 建流前失败：抛异常
await Assert.ThrowsAsync<InvalidOperationException>(() => p.StreamCompletionAsync(Request("ghost"), default));

// 建流后失败：不抛异常，结果是一条错误消息
var stream = await p.StreamCompletionAsync(Request("m"), default);
var final = await stream.ResultAsync();
Assert.Equal("upstream 500", final.ErrorMessage);
```

回忆第 4 篇：即使是"建流之前"的异常，`StreamAssistantResponseAsync` 也会捕获并转成一条错误消息。所以对 Agent 循环来说，最终看到的永远是一条 AssistantMessage。双失败模型是 **Provider 和循环之间**的约定，循环再把它统一成一种。

## 4. 代码走读

### 4.1 Model：required 与 init

```csharp
public sealed record Model
{
    [JsonPropertyName("provider")]
    public required string Provider { get; init; }

    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("contextWindow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ContextWindow { get; init; }
    // ... DisplayName、MaxOutputTokens、SupportsThinking、SupportsTools

    [JsonIgnore]
    public ThinkingLevelMap? ThinkingLevels { get; init; }
}
```

- `required`：创建对象时**必须**给这个属性赋值，漏写会编译报错。

  ```csharp
  var m = new Model { Id = "x" };   // 编译错误：必须设置 Provider
  ```

  Go 的结构体没有这个概念，漏写的字段就是零值 `""`，编译器不会提醒。

- `init`：只能在创建对象时赋值，之后不能修改。和 `record` 配合，得到一个不可变的数据对象。

一个模型的 `Provider` 和 `Id` 是它的身份，必须有；能力字段不知道时可以不写，默认是 0 或 false。

### 4.2 Go 的 tag 在 C# 里是特性

| Go | C# | 含义 |
|----|----|------|
| `` `json:"contextWindow,omitempty"` `` | `[JsonPropertyName("contextWindow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]` | 值为 0 时不输出 |
| `` `json:"-"` `` | `[JsonIgnore]` | 永远不输出 |

`WhenWritingDefault` 对应 `omitempty`：值等于类型默认值（`int` 的 0、`bool` 的 false、引用类型的 null）时跳过。第 2 篇用过的 `WhenWritingNull` 只跳过 null，对 `int` 不起作用。

### 4.3 新增测试：把 JSON 格式钉死

pigo 没有测 `Model` 的 JSON 输出，C# 版加了一个：

```csharp
Assert.Equal(
    """{"provider":"anthropic","id":"claude-opus-4-8","supportsThinking":true}""",
    JsonSerializer.Serialize(m, AgentJson.Options));
```

为什么 Go 不需要而 C# 需要？Go 的 tag 写在字段旁边，很显眼。C# 的特性一长串，漏掉一个、写错一个都能编译通过，只有序列化出来才看得到。

我做了两个实验：

| 破坏 | 输出多了什么 |
|------|-------------|
| 去掉 `ThinkingLevels` 的 `[JsonIgnore]` | `"ThinkingLevels":{...}`。连属性名都是大写开头，因为它也没有 `JsonPropertyName` |
| 去掉 `contextWindow` 的 `WhenWritingDefault` | `"contextWindow":0` |

两次都只有这个新测试失败。没有它，这类错误要等 UI 显示出奇怪的数据时才会被发现。这和第 2 篇 `WireFormat` 测试是同一个道理：**往返测试测不出格式问题，要直接断言输出的字符串**。

为什么 `ThinkingLevels` 不进 JSON？它是 `Dictionary<ThinkingLevel, string?>`，有三种状态：键不存在、值为 null、有值。这种三态在 JSON 里表达不清，而且它是 Provider 代码运行时用的映射表，UI 不需要。

### 4.4 C# 14 扩展成员：AsStreamFn

Go 版有一个包级函数，把 `Provider` 转成循环需要的 `StreamFn`：

```go
func StreamFnFromProvider(p Provider) StreamFn { ... }
```

C# 版写成了**扩展成员**：

```csharp
public static class ProviderExtensions
{
    extension(IProvider provider)
    {
        public StreamFn AsStreamFn() => (model, llm, config, cancellationToken) =>
            provider.StreamCompletionAsync(new CompletionRequest(model, llm, config), cancellationToken);
    }
}
```

调用时就像 `IProvider` 自带这个方法一样：

```csharp
var config = new LoopConfig { Model = "claude-opus-4-8", Stream = provider.AsStreamFn() };
```

`extension(IProvider provider) { ... }` 是 **C# 14（.NET 10）新增的扩展块**语法。以前的写法是：

```csharp
public static StreamFn AsStreamFn(this IProvider provider) => ...;
```

两者效果一样。新语法的好处是同一个块里还能声明**扩展属性**，比如 `public bool HasModels => provider.Models.Count > 0;`，这是旧语法做不到的。我们升级到 .NET 10，这类新特性就能直接用上。

适配本身非常简单：把三个散开的参数打包成 `CompletionRequest`，原样转发。因为 `StreamFn` 和 `IProvider` 的失败模型完全相同，不需要任何转换。

### 4.5 为什么有 CompletionRequest

`StreamFn` 的参数是散开的：`(model, llm, config, ct)`。`IProvider` 把它们打包成一个 `CompletionRequest`。这样以后要加新参数时（比如请求级的超时），只需要给 `CompletionRequest` 加一个属性，接口签名不变，所有已有的 Provider 实现也不用改。

公共接口的参数越少越稳定。这是设计公开 API 时常用的技巧，叫**参数对象**（parameter object）。

## 5. 一个命名小问题

`Model` 这个名字现在有两种意思：

| 名字 | 类型 | 含义 |
|------|------|------|
| `Model`（类型） | `record` | 模型元数据 |
| `AssistantMessage.Model`、`LoopConfig.Model`、`CompletionRequest.Model` | `string` | 模型 id |

C# 编译器能分清（属性名和类型名相同时，它按上下文判断，这叫 "Color Color" 规则），但人读代码时容易混淆。按 1:1 复刻的规则先保持和 pigo 同名，已经记在实现笔记的 Open Questions 里。

## 6. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 接口 | `type Provider interface { Name() string; ... }` | `interface IProvider { string Name { get; } ... }` |
| 接口命名 | `Provider` | `IProvider`（`I` 前缀是 .NET 惯例） |
| 必填字段 | 无（零值） | `required` |
| `omitempty` | tag | `JsonIgnore(Condition = WhenWritingDefault)` |
| `json:"-"` | tag | `[JsonIgnore]` |
| 包级辅助函数 | `StreamFnFromProvider(p)` | 扩展成员 `p.AsStreamFn()` |
| 早期失败 | 返回 `error` | 抛异常 |

## 7. 测试

```bash
dotnet test
```

应该看到 44 个测试通过（原有 39 个 + 本篇 5 个）。

| 测试 | 验证什么 |
|------|---------|
| `EarlyBuildFailureThrows` | 建流前失败 → 抛异常 |
| `RuntimeFailureRidesStream` | 建流后失败 → 不抛异常，结果是错误消息 |
| `AsStreamFnDelegates` | 适配后的 StreamFn 原样转发 |
| `ModelMetadata` | Model 的身份和能力字段 |
| `ModelJsonOmitsDefaultsAndThinkingLevels` | **新增**：JSON 跳过默认值，不包含 ThinkingLevels |

## 8. 动手实验

**实验 1：JSON 特性。** 去掉 `ThinkingLevels` 上的 `[JsonIgnore]`，运行测试，看失败信息里多出来的内容。再改回来，换成去掉 `ContextWindow` 的 `JsonIgnore(...)`，又多了什么？为什么偏偏 `ContextWindow` 会输出 0，而 `DisplayName` 不会输出 null？（提示：测试里 `DisplayName` 也没赋值，看看它的特性。）做完改回来。

**实验 2：required。** 在测试里写 `new Model { Id = "x" }`，看编译器报什么错。

**实验 3：端到端。** 写一个测试，把本篇的 `FakeProvider` 通过 `AsStreamFn()` 接到第 4 篇的 `LoopConfig.Stream` 上，再调用 `StreamResponse.StreamAssistantResponseAsync`，检查 `agentContext.Messages` 里有没有回填的消息。这是"Provider → 循环"第一次完整连通。

**实验 4：旧式扩展方法。** 把 `extension(IProvider provider) { ... }` 改写成旧式的 `this IProvider provider` 扩展方法，测试还能通过吗？

## 9. 自测题

**Q1.** 什么是"双失败模型"？两种失败分别怎么表达？

<details><summary>参考答案</summary>

按"流开始之前还是之后"把失败分成两类。建流之前的失败（配置错误、模型不存在）由 `StreamCompletionAsync` 直接抛异常；建流之后的运行时失败（网络中断、服务端 500）在流里发一个带 `stopReason=error` 消息的 `StreamErrorEvent`，然后正常关闭流，不抛异常。

</details>

**Q2.** 为什么建流之后的失败不能直接抛异常？

<details><summary>参考答案</summary>

流开始后，消费者可能已经收到了部分回复并回填进了对话。抛异常会打断正常的处理流程，让已经收到的内容处于不一致的状态。发一个终态 error 事件，消费者就能按和成功时一样的流程收尾：回填终态消息、发 message_end。

</details>

**Q3.** 有了 `StreamFn`，为什么还要 `IProvider`？

<details><summary>参考答案</summary>

`StreamFn` 只描述"怎么发请求"，`IProvider` 还描述服务商的身份（`Name`）和它提供的模型及能力（`Models`）。UI 切换模型、循环判断模型能不能开思考模式，都需要这些信息。而且以后每家服务商实现一个 `IProvider`，循环代码不用改。

</details>

**Q4.** `required` 解决了什么问题？Go 里怎么办？

<details><summary>参考答案</summary>

`required` 让编译器强制调用方在创建对象时给属性赋值，漏写会直接编译报错。Go 的结构体没有必填字段的概念，漏写的字段就是零值，编译器不会提醒，只能靠运行时检查或代码审查。

</details>

**Q5.** 为什么 C# 版要多加一个 JSON 格式测试？

<details><summary>参考答案</summary>

C# 用特性控制序列化，特性漏写或写错都能编译通过，只有看序列化结果才能发现。往返测试也测不出来，因为序列化和反序列化用的是同一套规则。直接断言输出字符串才能把格式固定下来。实验证明去掉任何一个相关特性，只有这个测试会失败。

</details>

**Q6.** `CompletionRequest` 把三个参数打包成一个对象，有什么好处？

<details><summary>参考答案</summary>

以后增加请求参数时，只需要给 `CompletionRequest` 加属性，`IProvider.StreamCompletionAsync` 的签名不变，已有的 Provider 实现都不用改。这叫参数对象模式，能让公共接口更稳定。

</details>

## 10. 掌握标准

- [ ] 能说出双失败模型的两种失败、各自怎么表达、为什么这样分
- [ ] 能解释 `IProvider` 比 `StreamFn` 多了什么
- [ ] 会用 `required`、`init`、`JsonIgnore(Condition = WhenWritingDefault)`
- [ ] 会写 C# 14 扩展块，知道它和旧式扩展方法的关系
- [ ] 完成实验 1、3
- [ ] 自测题至少答对 5 道

## 11. 下一站预告

pigo 第 7 个提交 `a7d5b8c`：**批量工具执行，并行与串行**。模型一次回复里可能调用好几个工具。读文件这类互不影响的可以并行执行，改文件这类有先后依赖的要串行执行，而且结果必须按原来的顺序发回给模型。第 5 篇的单个工具执行会被组装成批量执行，第 2 篇定义的 `ToolExecutionMode` 也终于要派上用场了。
