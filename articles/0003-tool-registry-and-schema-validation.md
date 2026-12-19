# 第 3 篇：工具注册表与 JSON Schema 校验

> 对应 pigo 提交：`b099e4e` feat: 工具注册表 + JSON Schema 校验 (#19)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3～4 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat b099e4e
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `go.mod` 加 `require` | `PiNet.Agent.csproj` 加 `<PackageReference>` | 第一次引入第三方库 |
| `go.sum` | 无对应文件 | 见第 3 节 |
| `internal/agent/registry.go` | `src/PiNet.Agent/Registry.cs` | 注册表 + 校验 |
| `internal/agent/registry_test.go` | `tests/PiNet.Agent.Tests/RegistryTests.cs` | 9 个测试移植 + 1 个新增 |
| `docs/issue#0019.html` | `docs/issue-0019.html` | 实现笔记 |

这是 PRD 里的 **US-014**，可以打开 [tasks/prd-pi-net-agent.md](../tasks/prd-pi-net-agent.md) 搜索 "US-014" 看验收标准。

## 2. 为什么 Agent 需要这个

回忆一下 Agent 循环：模型回复里带一个 `ToolCallContent`，说"我要调用 `read`，参数是 `{"path": "a.txt"}`"。

问题是：**模型会犯错**。它可能漏掉必填参数、把数字写成字符串，或者编一个不存在的字段。如果直接拿这种参数去执行工具，轻则工具内部报一个看不懂的异常，重则做出意料之外的操作。

所以在执行之前要加一道检查：

```
模型给出参数 → 按工具声明的 JSON Schema 校验 ─┬─ 合法 → 执行工具
                                              └─ 不合法 → 把字段级错误作为 toolResult 发回模型
```

注意不合法时的处理方式：**不抛异常、不中断循环**，而是把错误包装成一条普通的工具结果发回给模型。模型看到"`/age`：应该是 integer，你给的是 string"，下一轮通常就会改正。这是 Agent 开发里一个非常重要的思想：

> **错误信息是写给模型看的，目的是让它自我修正。**

这个提交只做了检查本身（注册表 + 校验 + 构造错误结果）。"校验失败时把结果发回模型"这一步属于工具执行流程，在第 5 篇才接上。

## 3. 第一次引入第三方库

| Go | .NET |
|----|------|
| `go.mod` 里的 `require github.com/santhosh-tekuri/jsonschema/v6 v6.0.2` | csproj 里的 `<PackageReference Include="JsonSchema.Net" Version="9.7.3" />` |
| `go get` | `dotnet add package` |
| `go.sum`：记录每个依赖的哈希，防止被篡改 | 默认没有；需要时可开启 `packages.lock.json` |
| 依赖从 Git 仓库或代理下载 | 依赖从 nuget.org 下载，缓存在 `%USERPROFILE%\.nuget\packages` |

添加依赖的命令：

```bash
dotnet add src/PiNet.Agent package JsonSchema.Net --version 9.7.3
```

### 为什么选 JsonSchema.Net

.NET 上常见的 JSON Schema 库有两个：

| 库 | 基于 | 结论 |
|----|------|------|
| **JsonSchema.Net**（json-everything） | `System.Text.Json` | ✅ 选它。直接吃 `JsonElement`，和 `ToolCallContent.Arguments` 类型一致 |
| NJsonSchema | Newtonsoft.Json | 会给项目引入第二套 JSON 库 |

### 不凭记忆写代码

我装上的是 9.7.3，比我熟悉的版本新，API 有变化。所以写正式代码前，我先在一个临时项目里用**反射**把它的公开 API 列了出来，再写小程序逐个验证行为：坏 Schema 会不会报错、错误能不能定位到字段、同一个 URI 能不能注册两次。第 8 节的坑就是这一步发现的。

用新库或新版本时，"先写个原型验证，再动正式代码"是很值得养成的习惯。

## 4. JSON Schema 五分钟入门

测试里用的 Schema：

```json
{
  "type": "object",
  "properties": {
    "name": {"type": "string"},
    "age":  {"type": "integer"}
  },
  "required": ["name"],
  "additionalProperties": false
}
```

| 关键字 | 含义 |
|--------|------|
| `type: object` | 参数必须是 JSON 对象 |
| `properties` | 每个字段各自的规则：`name` 是字符串，`age` 是整数 |
| `required` | `name` 必须提供 |
| `additionalProperties: false` | 不允许出现 `properties` 之外的字段 |

这份 Schema 有两个用途：

1. **发给模型**：后面的 Provider 会把每个工具的名字、描述、Schema 一起发给大模型，模型据此知道怎么调用工具。
2. **校验模型的输出**：就是这一篇做的事。

同一份 Schema 既是"说明书"，也是"验收标准"。

**JSON Pointer**：错误位置用 JSON Pointer 表示。`""` 表示根（整个参数对象），`/age` 表示 `age` 字段，`/items/0` 表示 `items` 数组的第一个元素。

## 5. ToolRegistry 走读

[Registry.cs](../src/PiNet.Agent/Registry.cs) 的结构：

```csharp
public sealed class ToolRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IAgentTool> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonSchema> _compiled = new(StringComparer.Ordinal);

    public void Register(IAgentTool tool) { ... }
    public bool TryGet(string name, [NotNullWhen(true)] out IAgentTool? tool) { ... }
    public IReadOnlyList<IAgentTool> List() { ... }
    public IReadOnlyList<FieldError> Validate(string name, JsonElement args) { ... }
    public static AgentToolResult ValidationErrorResult(string toolName, IReadOnlyList<FieldError> errors) { ... }
}
```

两个字典：`_tools` 存工具本身，`_compiled` 存**编译好的** Schema。没有 Schema 的工具只出现在 `_tools` 里。

### 5.1 Register：注册时就编译 Schema

```csharp
if (tool.Schema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
{
    try
    {
        _compiled[name] = CompileSchema(name, tool.Schema);
    }
    catch (Exception e) when (e is JsonSchemaException or ArgumentException)
    {
        throw new ArgumentException($"registry: tool \"{name}\" schema: {e.Message}", nameof(tool), e);
    }
}
```

为什么不等到第一次调用时再编译？两个原因：

- **早失败**：Schema 写错了（比如 `{"type": 123}`），程序启动注册工具时就报错，而不是等到某次对话中模型调用这个工具才炸。配置错误越早暴露越好。
- **性能**：每次校验都重新编译 Schema 是浪费。编译一次，之后每次调用直接用。

这里还用到了 C# 的两个语法：

- `is not (A or B)`：模式匹配，等价于 `!= A && != B`。
- `catch (...) when (...)`：**异常过滤器**，只捕获满足条件的异常，其他异常照常往外抛。包装时把原异常作为 `innerException` 传进去，调用栈信息不会丢。

### 5.2 TryGet：C# 风格的"返回两个值"

Go 的 `Get` 返回 `(tool, ok)` 两个值。C# 的惯用写法是 `TryXxx` 模式：

```csharp
public bool TryGet(string name, [NotNullWhen(true)] out IAgentTool? tool)
```

`[NotNullWhen(true)]` 告诉编译器：返回 `true` 时 `tool` 一定不为 null。所以调用方可以这样写，不会收到可空警告：

```csharp
if (registry.TryGet("person", out var tool))
{
    Console.WriteLine(tool.Name);   // 不需要 tool!.Name
}
```

`Dictionary.TryGetValue`、`int.TryParse` 都是这个模式。

### 5.3 List：为什么要排序

```csharp
return _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
```

`Dictionary` 的遍历顺序不保证固定。工具列表以后会发给大模型，如果顺序每次不同：

- 发给模型的请求内容就不稳定，相同输入可能得到不同的结果，测试也难写；
- 大模型 API 的**提示词缓存**要求请求前缀完全一致，顺序一变，缓存就失效了。

`StringComparer.Ordinal` 按字符编码逐个比较，结果不受操作系统语言设置影响。

### 5.4 并发：Lock 与 RWMutex

Go 用 `sync.RWMutex`：读用 `RLock`（可以多个同时读），写用 `Lock`（独占）。

C# 版用 .NET 9 新增的 `System.Threading.Lock` 加 `lock` 语句，读写都用同一把互斥锁：

```csharp
private readonly Lock _gate = new();

lock (_gate)
{
    return _tools.TryGetValue(name, out tool);
}
```

为什么不用 C# 的读写锁 `ReaderWriterLockSlim`？因为锁里只做一次字典查找，持锁时间极短，读写锁自己的开销反而更大。注意 `Validate` 里真正耗时的 Schema 校验是在**锁外**做的：先在锁里取出编译好的 Schema，出锁之后再校验。

> `lock` 以前只能锁一个普通 `object`。.NET 9 起锁 `Lock` 类型的实例时，编译器会生成更高效的代码。新代码推荐这么写。

## 6. Validate：把校验结果变成字段级错误

```csharp
public IReadOnlyList<FieldError> Validate(string name, JsonElement args)
{
    ...
    if (!known) return [new FieldError("", $"unknown tool \"{name}\"")];
    if (schema is null) return [];

    var results = schema.Evaluate(NonEmpty(args), ValidationOptions);
    return results.IsValid ? [] : Flatten(results);
}
```

三种情况：

| 情况 | 返回 |
|------|------|
| 工具不存在 | 一个根位置的错误 |
| 工具没有 Schema | 空列表（不校验） |
| 有 Schema | 合法返回空列表，不合法返回字段级错误 |

### 6.1 只保留"叶子"错误

JsonSchema.Net 默认的输出会同时包含**汇总错误**和**具体错误**：

```
(root): Some properties did not match the required schema: ["age"]     ← 汇总
/age:   Value is "string" but should be "integer"                      ← 具体
```

汇总错误对模型没什么用，只是在说"下面有字段错了"。Go 版的做法是遍历错误树，只取叶子节点。C# 版通过一个选项达到同样的效果：

```csharp
private static readonly EvaluationOptions ValidationOptions = new()
{
    OutputFormat = OutputFormat.List,       // 扁平列表，不是树
    IncludeApplicatorErrors = false,        // 去掉汇总错误
    Culture = CultureInfo.InvariantCulture, // 错误文案固定为英文
};
```

最后一行对应 Go 版的 `message.NewPrinter(language.English)`。我实测过，不加这一行时，在中文、日语、德语、西班牙语环境下输出也都是英文（这个版本的库只带了英文文案），所以它目前不改变行为。保留它的理由：和 Go 版一样显式表达"错误文案用英文"的意图，也防止库以后加入多语言文案后，同一个 Agent 在不同语言的系统上给模型发不同的错误信息。

### 6.2 空参数按 `{}` 处理

```csharp
private static JsonElement NonEmpty(JsonElement args) =>
    args.ValueKind == JsonValueKind.Undefined ? EmptyObject : args;
```

模型调用"无参工具"时，可能不传参数。`default(JsonElement)` 的 `ValueKind` 是 `Undefined`，直接校验结果不确定。统一当成 `{}`：只有可选字段的 Schema 能通过，有必填字段的会正确报"缺少必填字段"。

### 6.3 和 Go 版的一处差异

Go 的 `Validate` 收到的是原始字节（`json.RawMessage`），可能根本不是合法 JSON，所以 Go 版有一个"arguments are not valid JSON"的分支。C# 版收到的是 `JsonElement`，到这里时 JSON 已经解析过了，不可能非法，所以没有这个分支。模型返回的参数字符串解析失败怎么办，要等到写 Provider 时处理。

## 7. ValidationErrorResult：写给模型看的错误

```csharp
public static AgentToolResult ValidationErrorResult(string toolName, IReadOnlyList<FieldError> errors)
```

实际生成的内容（参数是 `{"age":"old","zzz":1}`）：

```
Invalid arguments for tool "person":
  - (root): Required properties ["name"] are not present
  - /age: Value is "string" but should be "integer"
  - /zzz: All values fail against the false schema
```

设计要点：

- **`Content`（文本）给模型看**：每个错误一行，有位置、有原因。
- **`Details`（结构化的 `FieldError` 列表）给程序看**：以后 UI 想高亮出错字段，或者统计哪类错误最多，就用它。
- **`Terminate` 保持 null**：参数错了不是致命错误，Agent 应该继续，让模型改正后重试。

注意第三行：`additionalProperties: false` 时，多余字段的报错文案是 "All values fail against the false schema"，没有直接说"不允许字段 zzz"。这是库生成的文案，对模型不够直白。等 Agent 循环接上后，可以观察模型能不能据此改正，不行的话再改写。已经记在实现笔记的 Open Questions 里。

## 8. 踩坑：全局 SchemaRegistry

Go 版给每个工具单独创建一个编译器，资源地址是 `mem:///{工具名}.json`。实现笔记里给的理由是"避免不同工具的 Schema 互相冲突"，听起来只是"更干净"。

在 C# 里，这一点是**必需的**。JsonSchema.Net 默认把编译好的 Schema 登记到一个**进程级**的全局注册表（`SchemaRegistry.Global`），而全局注册表不允许同一个地址登记两次：

```
JsonSchemaException: Overwriting registered schemas is not permitted.
```

想象一下：两个 `ToolRegistry` 实例都注册了名为 `read` 的工具，第二个就会失败。测试里这种情况到处都是，每个测试都会新建注册表、注册同名工具。

所以 `CompileSchema` 给每个工具单独 new 一个 `SchemaRegistry`：

```csharp
var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
return JsonSchema.Build(raw, options, new Uri($"mem:///{Uri.EscapeDataString(name)}.json"));
```

我做了实验：改回默认的 `new BuildOptions()` 后，23 个测试里有 7 个失败。为了防止以后有人"简化"掉这一行，加了一个 Go 版没有的测试 `SeparateRegistriesDoNotClash`。

**教训**：库里的"全局状态"（静态单例、全局注册表、全局配置）是测试和多实例场景下的常见隐患。用新库时，留意它有没有全局状态。

## 9. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 出错 | 返回 `error` | 抛异常（`ArgumentException`、`InvalidOperationException`） |
| 查找 | `Get(name) (AgentTool, bool)` | `TryGet(name, out tool)` + `[NotNullWhen(true)]` |
| 合法时 | 返回 `nil` | 返回空列表 `[]` |
| 包级函数 | `func ValidationErrorResult(...)` | `ToolRegistry` 上的 `static` 方法 |
| 读写锁 | `sync.RWMutex` | `System.Threading.Lock`（互斥锁） |
| 编译 Schema | `jsonschema.NewCompiler().Compile(url)` | `JsonSchema.Build(element, options, uri)` |
| 隔离 | 每个工具一个 compiler | 每个工具一个 `SchemaRegistry` |
| 只取叶子错误 | 递归遍历 `Causes` | `IncludeApplicatorErrors = false` |
| 错误文案语言 | `message.NewPrinter(language.English)` | `Culture = CultureInfo.InvariantCulture` |

## 10. 测试

```bash
dotnet test
```

应该看到 23 个测试通过（原有 13 个 + 本篇 10 个）。本篇的测试：

| 测试 | 验证什么 |
|------|---------|
| `RegisterAndGet` | 注册、查找、列表 |
| `DuplicateRejected` | 重名注册抛异常 |
| `ValidArgs` | 合法参数没有错误 |
| `MissingRequiredField` | 缺必填字段报错 |
| `TypeError` | 类型错误能定位到 `/age` |
| `UnknownTool` | 未知工具返回一个根位置错误 |
| `NoSchemaSkipsValidation` | 没有 Schema 的工具不校验 |
| `ValidationErrorResultShape` | 错误结果有文本、有结构化 Details、不终止 |
| `BadSchemaRejectedAtRegister` | 坏 Schema 在注册时就报错 |
| `SeparateRegistriesDoNotClash` | **新增**：两个注册表注册同名工具互不影响 |

测试里的 `StubTool` 用了 C# 12 的**主构造函数**（primary constructor）：`class StubTool(string name, string schema) : IAgentTool`，参数在整个类里都能直接用，省掉了字段声明和构造函数。

## 11. 动手实验

**实验 1：全局注册表的坑。** 把 [Registry.cs](../src/PiNet.Agent/Registry.cs) 里 `CompileSchema` 的 `new BuildOptions { SchemaRegistry = new SchemaRegistry() }` 改成 `new BuildOptions()`，运行 `dotnet test`。数一数失败了几个（我这里是 7 个）？`NoSchemaSkipsValidation` 和 `BadSchemaRejectedAtRegister` 为什么不受影响？另外，用到 `person` 的测试里总有一个能通过，为什么？是哪一个，每次都一样吗？做完改回来。

**实验 2：看看汇总错误。** 把 `IncludeApplicatorErrors = false` 改成 `true`，写个小程序用 `{"name":"ada","age":"old"}` 调用 `Validate`，打印所有 `FieldError`。和改之前对比，多了什么？测试会失败吗？为什么？做完改回来。

**实验 3：写一个真正的 Schema。** 为一个假想的 `read` 工具写 Schema：`path` 必填且是字符串，`offset` 和 `limit` 可选且是大于等于 0 的整数（提示：`"minimum": 0`），不允许其他字段。注册进 `ToolRegistry`，分别用合法参数、`offset` 为 -1、缺少 `path` 三种情况验证。

**实验 4（思考）：** 第 7 节那个 "All values fail against the false schema" 的文案，如果要改成 "property 'zzz' is not allowed"，你会在哪里改？会不会影响其他场景？

## 12. 自测题

**Q1.** 参数校验失败时，为什么返回一个 `AgentToolResult`，而不是抛异常？

<details><summary>参考答案</summary>

校验失败是模型的输入错误，不是程序故障。把错误包装成工具结果发回给模型，模型能看到哪个字段错了、错在哪里，下一轮自己改正，Agent 循环继续运行。抛异常会中断循环，模型也得不到修正的机会。

</details>

**Q2.** 为什么在 `Register` 时编译 Schema，而不是在 `Validate` 时？

<details><summary>参考答案</summary>

一是早失败：Schema 写错了在注册（程序启动）时就暴露，而不是等到运行中某次调用才出错；二是性能：编译一次、反复使用，每次校验没有编译开销。

</details>

**Q3.** `List()` 为什么要按名字排序？为什么用 `StringComparer.Ordinal`？

<details><summary>参考答案</summary>

`Dictionary` 的遍历顺序不固定。工具列表会发给大模型，顺序固定才能让请求内容稳定、结果可复现，也能命中提示词缓存（缓存要求前缀完全一致）。`Ordinal` 按字符编码比较，不受操作系统区域设置影响，在任何机器上结果都一样。

</details>

**Q4.** `[NotNullWhen(true)]` 解决了什么问题？

<details><summary>参考答案</summary>

`out IAgentTool? tool` 声明为可空，调用方使用时会收到可空警告。这个特性告诉编译器"方法返回 true 时 tool 一定不为 null"，于是在 `if (TryGet(..., out var tool))` 的分支里可以直接使用 `tool`，不需要 `!`。

</details>

**Q5.** 为什么每个工具要用独立的 `SchemaRegistry`？去掉会怎样？

<details><summary>参考答案</summary>

JsonSchema.Net 默认把 Schema 登记到进程级的全局注册表，同一个 URI 不能登记两次。去掉后，只要有两个 `ToolRegistry` 注册同名工具（测试里非常常见，多实例场景也会遇到），第二次注册就会抛 "Overwriting registered schemas is not permitted"。独立注册表还能避免不同工具的 `$id` / `$ref` 互相解析到对方。

</details>

**Q6.** `Validate` 为什么先在锁里取出 Schema，出锁后再校验？

<details><summary>参考答案</summary>

锁要保护的只是两个字典的读写。Schema 校验相对耗时，而且编译好的 Schema 是只读的，可以安全地并发使用。放在锁外执行，持锁时间最短，多个线程可以同时校验。

</details>

**Q7.**（读代码）`catch (Exception e) when (e is JsonSchemaException or ArgumentException)` 和写两个 `catch` 块相比有什么好处？为什么包装成新异常时要把 `e` 传进去？

<details><summary>参考答案</summary>

异常过滤器把两种异常的处理合并成一处，不满足条件的异常不会被捕获，会照常往外抛，调用栈也不会被打断。把 `e` 作为 `innerException` 传入，是为了保留原始的异常类型、消息和调用栈，排查问题时能看到根本原因。

</details>

**Q8.**（思考）同一份 JSON Schema 在 Agent 里有哪两个用途？

<details><summary>参考答案</summary>

一是作为"说明书"发给大模型，告诉它这个工具接受什么参数；二是作为"验收标准"，在执行前校验模型给出的参数。

</details>

## 13. 掌握标准

- [ ] 能说出"校验失败返回工具结果而不抛异常"的原因
- [ ] 能读懂并写出包含 `type`、`properties`、`required`、`additionalProperties` 的 JSON Schema
- [ ] 能解释注册时预编译、按名字排序、锁外校验这三个设计
- [ ] 能说出全局 `SchemaRegistry` 的坑和解决办法
- [ ] 会用 `TryXxx` + `[NotNullWhen(true)]` 模式
- [ ] 完成实验 1～3
- [ ] 自测题至少答对 6 道

## 14. 下一站预告

pigo 第 4 个提交 `249f88e`：**streamAssistantResponse 流式回填**。大模型的回复是一个字一个字流式返回的，Agent 要一边接收，一边把"半成品"消息更新到对话上下文里，同时发出 `message_start` / `message_update` / `message_end` 事件。第 2 篇定义的 `EventStream` 和那 10 种事件，会在下一篇第一次真正用起来。
