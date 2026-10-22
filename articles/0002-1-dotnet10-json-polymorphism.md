# 第 2.1 篇（.NET 专属）：升级到 .NET 10，改用内置 JSON 多态

> 对应 pigo 提交：无。这是 pi-net 自己的提交。
> 前置：[第 2 篇](0002-core-types-and-event-stream.md)
> 预计学习时间：1.5～2 小时

## 1. 为什么会有这一篇

从这一篇开始，pi-net 的提交分成两类：

- **复刻提交**：严格对应 pigo 的某个提交，pigo 做什么就做什么。
- **.NET 专属提交**：修 bug、优化代码、升级 .NET 版本。这些和 pigo 无关，按 pi-net 自己的节奏做，编号挂在最近一篇复刻文章后面。

这一篇属于第二类，做了两件事：

1. 把项目从 .NET 8 升级到 .NET 10（当前的 LTS 版本）；
2. 利用 .NET 9 起才有的 `AllowOutOfOrderMetadataProperties`，把第 2 篇手写的两个 JSON converter 换成框架内置的多态序列化。

```
 global.json                       |  2 +-     SDK 8.0.100 → 10.0.100
 src/PiNet.Agent/PiNet.Agent.csproj |  2 +-     net8.0 → net10.0
 tests/.../PiNet.Agent.Tests.csproj | 16 ++-    net10.0 + 测试包升级
 src/PiNet.Agent/AgentJson.cs      | 新增       共享的序列化配置
 src/PiNet.Agent/Content.cs        | 69 +----   删掉 ContentJsonConverter
 src/PiNet.Agent/Message.cs        | 52 +----   删掉 MessageJsonConverter
 tests/.../TypesTests.cs           | 34 ++--    改用 AgentJson.Options，新增乱序测试
```

## 2. 升级 .NET 版本

### 2.1 选哪个版本

| 版本 | 类型 | 状态（2026-10） | 支持到 |
|------|------|----------------|--------|
| .NET 8 | LTS | 支持中 | 2026-11 |
| .NET 10 | LTS | **当前 LTS** | 2028-11 |
| .NET 11 | STS | RC，预计 2026-11 正式发布 | 2028-11 |

- **LTS**（Long Term Support）支持 3 年；**STS**（Standard Term Support）现在是 2 年。
- .NET 8 下个月就停止支持了，必须升级。
- .NET 11 还没正式发布，学习时遇到问题很难分清是自己写错了还是预览版的问题，所以选 .NET 10。
- .NET 11 的 C# 15 联合类型和我们的 `Content` 层次直接相关，正式发布后可以再写一篇番外。

### 2.2 升级要改的三个地方

**① global.json**：锁定 SDK。

```json
{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }
```

`latestFeature` 的意思是：至少 10.0.100，允许用本机更新的 10.0.x（本机是 10.0.402），但不会跳到 11。这样所有人用同一个大版本的 SDK 编译，结果可复现。

**② TargetFramework**：两个 csproj 都从 `net8.0` 改成 `net10.0`。

**③ NuGet 包**：

```bash
dotnet add tests/PiNet.Agent.Tests package Microsoft.NET.Test.Sdk
```

不写版本号，就会装最新的稳定版。四个测试包升级前后的版本：

| 包 | 之前 | 之后 |
|----|------|------|
| Microsoft.NET.Test.Sdk | 17.8.0 | 18.11.0 |
| xunit | 2.5.3 | 2.9.3 |
| xunit.runner.visualstudio | 2.5.3 | 4.0.1 |
| coverlet.collector | 6.0.0 | 10.1.0 |

> xunit 还有一个 v3（包名是 `xunit.v3`，不是 `xunit`），API 有变化。这次只在 v2 范围内升级，不做迁移。

升级后先**什么代码都不改**，直接跑 `dotnet test`，12 个测试全部通过。先确认"升级本身没问题"，再做第二件事。一次只改一个变量，出了问题才知道是谁导致的。

## 3. 把 converter 换成内置多态

### 3.1 第 2 篇为什么没用内置多态

.NET 7 引入了内置多态序列化，但有个限制：判别字段（`"type"`）必须是 JSON 对象的**第一个**属性。大模型 API 返回的 JSON 不保证这一点，所以第 2 篇手写了 `ContentJsonConverter`。

.NET 9 新增了 `JsonSerializerOptions.AllowOutOfOrderMetadataProperties`，打开后判别字段可以出现在任意位置，这个限制就没了。

### 3.2 改动前后对比

**之前**（第 2 篇）：基类挂自定义 converter，再加 30 多行 `Read` / `Write`。

```csharp
[JsonConverter(typeof(ContentJsonConverter))]
public abstract record Content { ... }

public sealed class ContentJsonConverter : JsonConverter<Content>
{
    public override Content Read(...) { /* 偷看 type，switch 分派 */ }
    public override void Write(...) { ... }
}
```

**之后**：用特性声明"判别字段叫什么、每个值对应哪个子类"，分派交给框架。

```csharp
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextContent), ContentTypes.Text)]
[JsonDerivedType(typeof(ThinkingContent), ContentTypes.Thinking)]
[JsonDerivedType(typeof(ToolCallContent), ContentTypes.ToolCall)]
[JsonDerivedType(typeof(ImageContent), ContentTypes.Image)]
public abstract record Content
{
    private protected Content() { }

    [JsonIgnore]
    public abstract string Type { get; }
}

public sealed record TextContent(...) : Content
{
    [JsonIgnore]                                       // ← 之前这里是 [JsonPropertyName("type")]
    public override string Type => ContentTypes.Text;
}
```

现在 `"type"` 是框架根据 `[JsonDerivedType]` 自动写出的**元数据**，不再是普通属性。所以 `Type` 属性在基类和每个 override 上都要 `[JsonIgnore]`，否则会和元数据重名，或者重复输出（第 2 篇 4.4 节的坑又会出现）。`Type` 属性仍然保留，日志和调试时用得上。

`Message` 也做了同样的改动，判别字段是 `"role"`。

### 3.3 新增 AgentJson.Options

[AgentJson.cs](../src/PiNet.Agent/AgentJson.cs)：

```csharp
public static class AgentJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { AllowOutOfOrderMetadataProperties = true };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
```

三个设计点：

1. **为什么要一个共享实例？** `AllowOutOfOrderMetadataProperties` 是 options 上的开关，没有对应的特性可以挂在类型上。忘了传 options，就退回到"type 必须在第一个"的行为。所以要有一个所有人都用的统一入口。
2. **为什么是 static 单例？** `JsonSerializerOptions` 会缓存每个类型的序列化元数据。每次调用都 `new` 一个，缓存就白建了，性能会差很多。官方建议是"创建一次，反复使用"。
3. **为什么 `MakeReadOnly`？** 共享的全局对象如果能被修改，某处代码一句 `AgentJson.Options.WriteIndented = true` 就会影响所有人。设成只读后，任何修改都会抛 `InvalidOperationException`。`populateMissingResolver: true` 是因为只读的 options 必须先确定类型信息解析器，这里用默认的。

## 4. 换了之后要注意的三件事

这次切换不是"白捡"的简化。我先在 scratchpad 里写了个小程序把下面这些行为都验证了一遍，才动真正的代码。

### 4.1 反序列化必须传 AgentJson.Options

```csharp
JsonSerializer.Deserialize<List<Content>>(json, AgentJson.Options);  // ✅ type 在任意位置都行
JsonSerializer.Deserialize<List<Content>>(json);                     // ⚠️ type 不在第一个就失败
```

以后 Provider 解析模型响应、会话文件读写，都要记得传它。新增的测试 `OutOfOrderDiscriminant` 把这两种情况都固定下来了。

### 4.2 缺少判别字段时抛的异常类型变了

| 情况 | 第 2 篇（自定义 converter） | 第 2.1 篇（内置多态） |
|------|---------------------------|---------------------|
| 未知 `type`（如 `"bogus"`） | `JsonException` | `JsonException` |
| 缺少 `type` | `JsonException` | **`NotSupportedException`** |

框架的逻辑是：没有判别字段时，它会试着直接构造 `Content` 本身，而抽象类型不能构造，所以报"不支持"。测试 `ContentMissingTypeRejected` 改成了断言 `NotSupportedException`。以后写 `catch` 时，只 catch `JsonException` 会漏掉这种情况。

### 4.3 以子类型声明时，不会写出 type

```csharp
JsonSerializer.Serialize<Content>(new TextContent("hi"), AgentJson.Options);
// {"type":"text","text":"hi"}

JsonSerializer.Serialize(new TextContent("hi"), AgentJson.Options);
// {"text":"hi"}                  ← type 没了！
```

判别字段只在**声明类型是多态基类**时才写出。第二行的声明类型被推断成 `TextContent`，框架认为不需要多态，就不写 `type`。

第 2 篇的写法没有这个问题，因为当时 `type` 是普通属性，无论声明类型是什么都会输出。目前项目里内容块都放在 `IReadOnlyList<Content>` 里，声明类型总是 `Content`，所以不受影响；但以后单独序列化某个内容块时要小心。

### 4.4 权衡

| | 自定义 converter（第 2 篇） | 内置多态（第 2.1 篇） |
|---|---|---|
| 代码量 | 两个 converter 共约 70 行 | 一组特性 + 一个 `AgentJson` |
| 新增子类型 | 改 switch | 加一行 `[JsonDerivedType]` |
| 属性顺序 | 天然无所谓 | 需要 `AgentJson.Options` |
| 缺少判别字段 | `JsonException`，报错文案可自定义 | `NotSupportedException`，文案固定 |
| 直接序列化子类型 | 有 `type` | 没有 `type` |
| 和 pigo 的对应 | 一一对应 `decodeContent` | 不对应，是 .NET 的惯用写法 |

总体上，代码更少、更标准，新增类型也更不容易出错，代价是要遵守 4.1～4.3 这三条约定。

## 5. 动手实验

**实验 1：关掉乱序开关。** 把 [AgentJson.cs](../src/PiNet.Agent/AgentJson.cs) 里的 `new JsonSerializerOptions { AllowOutOfOrderMetadataProperties = true }` 改成 `new JsonSerializerOptions()`，运行 `dotnet test`。应该只有 `OutOfOrderDiscriminant` 失败，异常是 `NotSupportedException`。想一想：为什么其他测试不受影响？做完改回来。

**实验 2：type 消失。** 写一个小测试或控制台程序，分别用 `Serialize<Content>(x, AgentJson.Options)` 和 `Serialize(x, AgentJson.Options)` 序列化同一个 `TextContent`，对比输出。再试试把它放进 `List<Content>` 和 `List<TextContent>` 里序列化，各有没有 `type`？

**实验 3：熟悉的坑。** 删掉 `TextContent` 的 override 上的 `[JsonIgnore]`，运行测试。`WireFormat` 会失败，实际输出里多了 `"Type":"text"`。这就是第 2 篇 4.4 节那个坑，换了实现方式它依然存在，`WireFormat` 测试照样能抓住。做完改回来。

**实验 4：只读 options。** 在测试里写 `AgentJson.Options.WriteIndented = true;`，看会抛什么异常。

## 6. 自测题

**Q1.** 升级 .NET 时，为什么要先只改版本、跑一遍测试，再去改 converter？

<details><summary>参考答案</summary>

一次只改一个变量。如果两件事一起做，测试失败时分不清是升级导致的还是重构导致的。先升级、确认测试全绿，就证明升级本身没问题，之后的任何失败都可以归因到重构。

</details>

**Q2.** `global.json` 里的 `"rollForward": "latestFeature"` 允许本机用哪些 SDK？10.0.402 可以吗？11.0.100 呢？

<details><summary>参考答案</summary>

允许 10.0.100 及以上的 10.0.x 版本（feature band 和补丁版本可以更新），不允许换主版本或次版本。10.0.402 可以，11.0.100 不行。

</details>

**Q3.** `AllowOutOfOrderMetadataProperties` 为什么只能通过一个共享的 `JsonSerializerOptions` 来保证，而不能像 `[JsonPolymorphic]` 那样写在类型上？这带来了什么约定？

<details><summary>参考答案</summary>

它是 `JsonSerializerOptions` 上的设置，没有对应的特性可以挂在类型上。所以项目里所有读取 agent 数据的地方都必须传 `AgentJson.Options`，否则会退回到"判别字段必须在第一个"的默认行为。

</details>

**Q4.** 为什么 `AgentJson.Options` 要做成 static 单例，还要 `MakeReadOnly`？

<details><summary>参考答案</summary>

单例：`JsonSerializerOptions` 会缓存类型元数据，复用同一个实例才能利用缓存，每次 new 一个会显著变慢。只读：它是全局共享的，如果允许修改，一处改动会影响所有使用者；只读后任何修改都会抛 `InvalidOperationException`。

</details>

**Q5.** 下面两行输出有什么不同？为什么？

```csharp
JsonSerializer.Serialize<Content>(new TextContent("hi"), AgentJson.Options);
JsonSerializer.Serialize(new TextContent("hi"), AgentJson.Options);
```

<details><summary>参考答案</summary>

第一行输出 `{"type":"text","text":"hi"}`，第二行输出 `{"text":"hi"}`。内置多态只在声明类型是多态基类时才写判别字段；第二行的泛型参数被推断为 `TextContent`，框架不走多态逻辑，于是不写 `type`。

</details>

**Q6.** 换成内置多态后，为什么 override 的 `Type` 属性也要加 `[JsonIgnore]`？

<details><summary>参考答案</summary>

现在 `"type"` 由框架作为元数据写出。override 的 `Type` 属性如果不忽略，会被当作普通属性，以默认名 `"Type"` 再输出一遍（System.Text.Json 把基类声明和 override 当作两个属性，基类上的 `[JsonIgnore]` 管不到 override）。如果给它起名 `"type"`，又会和元数据重名而报错。

</details>

**Q7.**（思考）一个 Provider 解析代码写成 `catch (JsonException) { /* 返回 error 事件 */ }`。如果模型返回的某个内容块缺了 `type` 字段，会发生什么？应该怎么改？

<details><summary>参考答案</summary>

缺少判别字段抛的是 `NotSupportedException`，不是 `JsonException`，会漏过这个 catch，异常逃出 Provider，违反"请求失败要以流内 error 事件表达，而不是抛异常"的契约（PRD FR-13）。应该同时 catch `NotSupportedException`，或者在边界处 catch 更宽的异常类型再转换成 error 事件。

</details>

## 7. 掌握标准

- [ ] 能说出 LTS 和 STS 的区别，以及选 .NET 10 的理由
- [ ] 能独立完成一次 TargetFramework + global.json + NuGet 包的升级
- [ ] 能写出 `[JsonPolymorphic]` + `[JsonDerivedType]` 的用法
- [ ] 能说出切换后的三条约定（传 options、异常类型、以基类声明）
- [ ] 完成实验 1～3
- [ ] 能比较自定义 converter 和内置多态的优缺点

## 8. 下一站

回到复刻主线：第 3 篇，pigo `b099e4e` **工具注册表 + JSON Schema 校验**。
