# 第 10 篇：模型注册表与 Provider 目录

> 对应 pigo 提交：`3aad93e` Add model registry and provider directory (#31)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 3aad93e
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/model_registry.go` | `src/PiNet.Agent/ModelRegistry.cs` | 注册表、默认目录、从 JSON 加载 |
| `internal/agent/model_registry_test.go` | `tests/PiNet.Agent.Tests/ModelRegistryTests.cs` | 7 个测试移植 + 3 个新增 |
| `docs/issue#0031.html` | `docs/issue-0031.html` | 实现笔记 |

## 2. 问题：用户输入一个模型名，该找谁？

第 6 篇有了 `IProvider`（一家服务商）和 `Model`（一个模型的信息）。但用户实际只会说一句：

```
pi --model claude-opus-4-8
```

程序需要回答两个问题：

1. **这个模型是什么样的？** 上下文窗口多大、支不支持工具、支不支持思考。
2. **该找哪家服务商去调用它？**

**模型注册表**（`ModelRegistry`）就是回答这两个问题的地方。它维护两张表：

```
models:     模型 id    → Model（元数据）        "claude-opus-4-8" → { Provider = "anthropic", ContextWindow = 200000, ... }
providers:  服务商名字 → IProvider（能干活的对象） "anthropic"       → AnthropicProvider 实例
```

`Resolve(id)` 先在第一张表里找到模型，再用模型的 `Provider` 字段到第二张表里找到服务商，把两者一起返回。

## 3. 两种来源：代码与数据文件

模型信息可以从两个地方来：

| 来源 | 方法 | 登记服务商吗 | 能 Resolve 吗 |
|------|------|------------|-------------|
| 服务商代码 | `RegisterProvider(provider)` | 登记 | 能 |
| JSON 数据文件 | `LoadCatalog(json)` | 不登记 | 不能（报"未登记的 provider"） |
| 内置默认目录 | `ModelRegistry.WithDefaults()` | 不登记 | 不能 |

为什么要分开？**服务商必然是代码**：它要发 HTTP 请求、解码 SSE，这些没法写在 JSON 里。但模型的**元数据**（窗口大小、能力标记）只是数据，写在 JSON 里更方便：新模型发布时改一下数据文件就行，不用重新编译。

这样 UI 可以先显示"有这些模型、各自支持什么"，即使服务商的代码还没接好。真正要调用时，`Resolve` 会明确告诉你缺了什么：

```csharp
r.LoadCatalog("""[{"provider":"openai","id":"gpt-5","contextWindow":400000}]""");
r.TryGetModel("gpt-5", out var m);   // true，能查到元数据
r.Resolve("gpt-5");                  // KeyNotFoundException: model "gpt-5" references unregistered provider "openai"
```

## 4. 登记规则：id 全局唯一

```csharp
public void RegisterProvider(IProvider provider)
```

规则：

1. 服务商名字不能为空，不能重复登记
2. 每个模型的 id 不能为空
3. **模型 id 全局唯一**：如果 `"shared"` 已经被服务商 a 登记了，服务商 b 再登记 `"shared"` 就报错
4. 模型的 `Provider` 字段为空时，自动补成所属服务商的名字

第 3 条保证 `Resolve(id)` 没有歧义：一个 id 只能对应一家服务商。

### 4.1 先校验，再写入

```csharp
lock (gate)
{
    if (providers.ContainsKey(name)) throw ...;
    foreach (var m in provider.Models)       // 第一遍：只检查
    {
        if (string.IsNullOrEmpty(m.Id)) throw ...;
        if (models.TryGetValue(m.Id, out var existing)) throw ...;
    }
    providers[name] = provider;              // 全部通过了，才开始写
    foreach (var m in provider.Models)       // 第二遍：写入
        models[m.Id] = m.Provider.Length == 0 ? m with { Provider = name } : m;
}
```

为什么要遍历两遍？假设服务商 b 有两个模型 `fresh` 和 `taken`，其中 `taken` 已经被别人占了。如果边检查边写入，`fresh` 已经写进去了才发现 `taken` 冲突，抛出异常。结果注册表里多了一个 `fresh`，它指向的服务商 b 却没有登记成功，是个"孤儿"。

**操作要么全部成功，要么什么都不改**，这叫**原子性**。数据库事务也是这个思路。

pigo 的 `RegisterProvider` 是先校验再写入的，但 `LoadCatalog` 不是：第 3 条 id 为空时，前 2 条已经合并进去了。C# 版两个方法都改成了先校验再写入，并新增测试 `FailedOperationsLeaveRegistryUnchanged`。

我做了实验：把 `providers[name] = provider;` 挪到校验循环之前，这个测试失败：

```
FailedOperationsLeaveRegistryUnchanged
  Assert.False() Failure
  Expected: False
  Actual:   True        ← 服务商 b 虽然登记失败了，却留在了注册表里
```

### 4.2 `m with { Provider = name }`

Go 的 `Model` 是值类型（struct），`for _, m := range` 拿到的是副本，直接改 `m.Provider = name` 不会影响原数据。

C# 的 `Model` 是 record，属性是 `init`，**根本不能改**。所以用第 2 篇学过的 `with` 表达式：复制一份，只换 `Provider` 字段。服务商自己手里的 `Model` 对象不受影响。

## 5. 错误怎么报：异常与 Try 模式

Go 的函数统一返回 `error` 或 `(T, bool)`。C# 要分情况：

| 情况 | Go | C# |
|------|----|----|
| 查一个可能不存在的模型 | `Model(id) (Model, bool)` | `bool TryGetModel(id, out Model? model)` |
| 查一个可能不存在的服务商 | `Provider(name) (Provider, bool)` | `bool TryGetProvider(name, out IProvider? provider)` |
| 解析（必须成功） | `Resolve(id) (Model, Provider, error)` | `(Model Model, IProvider Provider) Resolve(id)`，失败抛 `KeyNotFoundException` |
| 参数为空 | `error` | `ArgumentNullException` / `ArgumentException` |
| 重复登记 | `error` | `InvalidOperationException` |
| JSON 格式错误 | `error` | `FormatException`（内层是 `JsonException`） |

**判断标准**：查不到是不是**正常情况**？

- "这个 id 在不在注册表里" 是正常的疑问，用 Try 模式，调用方 `if` 一下就行。
- 用户指定了一个模型，`Resolve` 却找不到，说明配置错了，用异常。
- 重复登记同一个服务商，说明**程序员写错了**，也用异常。

`Resolve` 返回**命名元组**，调用方可以直接解构：

```csharp
var (model, provider) = registry.Resolve("claude-opus-4-8");
```

`FormatException` 把原始的 `JsonException` 作为 `InnerException` 保留下来，相当于 Go 的 `fmt.Errorf("...: %w", err)`：外层加上下文（"model registry: parse catalog"），内层保留原因，排查时两样都看得到。

## 6. 线程安全：`Lock`

Go 版用 `sync.RWMutex`（读写锁）：多个读可以同时进行，写的时候独占。

C# 版用 .NET 9 新增的 `System.Threading.Lock`，读写都加同一把锁：

```csharp
private readonly Lock gate = new();

public bool TryGetModel(string id, [NotNullWhen(true)] out Model? model)
{
    lock (gate) { return models.TryGetValue(id, out model); }
}
```

为什么不用读写锁（C# 里是 `ReaderWriterLockSlim`）？读写锁自己也有开销，只在**读远多于写、而且每次读要花不少时间**时才划算。这里每次加锁只做一次字典查找，普通锁更快也更简单，`ReaderWriterLockSlim` 还要记得 `Dispose`。

`Dictionary<K,V>` 不是线程安全的：一个线程在写、另一个线程同时在读，可能读到错误的数据甚至抛异常（第 7 篇的 `List<T>` 同理）。所以**读也要加锁**。

`Models()` 返回的是锁内复制出来的新列表（`[.. ...]`），调用方拿去随便遍历，不会和后续的登记操作冲突。第 4 篇"快照"的老朋友。

## 7. 排序：Ordinal

`Models()` 按 id 排序，保证每次输出顺序一样。注意比较方式：

```csharp
models.Values.OrderBy(m => m.Id, StringComparer.Ordinal)
```

Go 的字符串比较是**按字节**比的。C# 的 `OrderBy(m => m.Id)` 如果不指定比较器，默认按**当前系统的语言文化**比较，结果可能因为系统语言不同而不同。

我做了实验：去掉 `StringComparer.Ordinal`，新增的测试 `ModelsSortOrdinal` 失败：

```
Expected: ["B", "a", "c"]     ← Ordinal：大写字母的编码比小写小，所以 B 在前（和 Go 一样）
Actual:   ["a", "B", "c"]     ← 文化比较：按字母表排，忽略大小写的先后
```

**经验**：程序内部用的字符串（id、键名、文件扩展名）一律用 `Ordinal`。只有给人看的排序（比如通讯录）才用文化比较。字典也一样，构造时传 `StringComparer.Ordinal`，意图更明确。

## 8. 默认目录：只读列表

```csharp
public static IReadOnlyList<Model> DefaultCatalog { get; } =
[
    new() { Provider = "anthropic", Id = "claude-opus-4-8", ... },
    ...
];
```

Go 的 `var DefaultCatalog = []Model{...}` 是包级变量，任何代码都能往里加、删、改。

C# 版有两层保护：

- **集合表达式 `[...]` 赋给 `IReadOnlyList<T>`**：编译器生成一个只读的实现，不能 `Add`。
- **元素是 `init` 属性的 record**：拿到某个 `Model` 也改不了它的字段。

## 9. 一个发现：pigo 的笔记和代码对不上

读 pigo 的实现笔记时，"Open Questions" 里写的是：

> RegisterProvider 会覆盖同 id 的 catalog 元数据（provider 的 Models 为权威）

但看代码，重复检查是这样的：

```go
if existing, dup := r.models[m.ID]; dup {
    return fmt.Errorf("model id %q already registered by provider %q", ...)
}
```

`r.models` 里**既有服务商登记的模型，也有目录加载的模型**，检查时不区分来源。所以先加载目录、再登记同名模型的服务商，会直接报错，而不是覆盖。

我写了个临时测试验证（C# 版照原样移植了这个行为）：

```csharp
var r = ModelRegistry.WithDefaults();
r.RegisterProvider(new P("anthropic", new Model { Provider = "anthropic", Id = "claude-opus-4-8" }));
// InvalidOperationException: model id "claude-opus-4-8" already registered by provider "anthropic"
```

也就是说 **`WithDefaults()` 和 `RegisterProvider` 目前没法一起用**。pigo 的测试没发现这个问题，因为没有一个测试同时用到两者。

按复刻规则，这一篇照原样移植，没有修。pigo 到最新提交也没改这段（生产代码里目前没有调用 `RegisterProvider`，所以还没暴露出来）。这个问题在 [第 10.1 篇](0010-1-catalog-override-fix.md) 里修复。

**教训**：文档说的不一定是代码做的。**测试才是行为的真正记录**，而测试只能证明它覆盖到的那些组合。

## 10. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 读写锁 | `sync.RWMutex` | `System.Threading.Lock`（这里不需要读写分离） |
| 可能不存在的查询 | `(T, bool)` | `bool TryGetXxx(..., [NotNullWhen(true)] out T? value)` |
| 多返回值 | `(Model, Provider, error)` | 命名元组 `(Model Model, IProvider Provider)` + 异常 |
| 错误包装 | `fmt.Errorf("...: %w", err)` | `new FormatException("...", inner)` |
| 修改副本的字段 | struct 值拷贝后直接赋值 | `m with { Provider = name }` |
| 字符串排序 | `<`（按字节） | `StringComparer.Ordinal` |
| 包级默认列表 | `var X = []Model{...}`（可修改） | `static IReadOnlyList<Model> X { get; } = [...]` |
| JSON 缺字段 | 得到零值 | `required` 属性缺失抛 `JsonException` |

最后一行是一个小差异：`Model.Provider` 在第 6 篇被声明为 `required`，所以数据文件里的条目如果缺了 `"provider"` 字段，C# 会直接报错；Go 会接受，得到空字符串，等到 `Resolve` 时才报错。两边都会报错，只是 C# 报得更早。

## 11. 测试

```bash
dotnet test
```

应该看到 89 个测试通过（原有 79 个 + 本篇 10 个）。

| 测试 | 验证什么 |
|------|---------|
| `ModelRegistryResolve` | 登记后能解析出模型和服务商 |
| `ModelRegistryUnknownId` | 未知 id：`Resolve` 抛异常，`TryGetModel` 返回 false |
| `ModelRegistryDuplicateId` | 两家服务商登记同一个 id → 报错 |
| `ModelRegistryDuplicateProvider` | 同名服务商登记两次 → 报错 |
| `ModelRegistryLoadCatalog` | 目录能查到元数据，但不能 `Resolve` |
| `ModelRegistryLoadCatalogBadJson` | 坏 JSON → `FormatException` |
| `ModelRegistryDefaults` | 默认目录内容、数量、排序 |
| `RegisterFillsEmptyProviderField` | **新增**：`Provider` 为空时补成所属服务商 |
| `FailedOperationsLeaveRegistryUnchanged` | **新增**：失败时不留半截状态 |
| `ModelsSortOrdinal` | **新增**：按字节排序 |

## 12. 动手实验

**实验 1：原子性。** 按 4.1 节的做法，把 `providers[name] = provider;` 挪到校验循环之前，看哪个测试失败。再试试把 `LoadCatalog` 改成边校验边写入（在 `foreach` 里遇到空 id 就抛异常）。做完改回来。

**实验 2：排序。** 按第 7 节的做法，去掉 `StringComparer.Ordinal`，看 `ModelsSortOrdinal` 的失败信息。想一想：`ModelRegistryDefaults` 测试为什么没失败？（提示：看看默认目录里的 id 有没有大写字母。）

**实验 3：复现 pigo 的问题。** 按第 9 节的代码，写一个临时测试，确认 `WithDefaults()` 之后登记 anthropic 服务商会失败。然后想一想：如果要修，"重复"应该怎么定义？做完把临时测试删掉。

**实验 4（思考）：** 同一个服务商的 `Models` 里列了两次同一个 id，`RegisterProvider` 会怎么样？是报错还是后一个覆盖前一个？这种情况应该报错吗？

## 13. 自测题

**Q1.** `ModelRegistry` 维护哪两张表？`Resolve` 是怎么用它们的？

<details><summary>参考答案</summary>

一张是模型 id → `Model` 元数据，一张是服务商名字 → `IProvider`。`Resolve(id)` 先用 id 在第一张表里找到 `Model`，再用 `Model.Provider` 字段到第二张表里找服务商，两者一起返回。任何一步找不到都抛 `KeyNotFoundException`。

</details>

**Q2.** 为什么 `LoadCatalog` 只补元数据、不登记服务商？只在目录里的模型调用 `Resolve` 会怎样？

<details><summary>参考答案</summary>

服务商要发 HTTP、解码响应，必须是代码，数据文件里写不出来；数据文件只能提供能力元数据。分开以后，UI 可以先展示模型信息，新模型也只需要改数据文件。只在目录里的模型 `TryGetModel` 能查到，但 `Resolve` 会抛异常，提示它引用的服务商没有登记。

</details>

**Q3.** `RegisterProvider` 为什么要先把所有模型校验一遍，再开始写入？不这样做会出什么问题？

<details><summary>参考答案</summary>

为了原子性：要么全部成功，要么什么都不改。如果边校验边写入，前面的模型已经写进去了，后面的模型才发现冲突、抛出异常，注册表里就会留下属于一个"登记失败的服务商"的模型（或者服务商本身），处于不一致的状态。

</details>

**Q4.** `TryGetModel` 和 `Resolve` 一个返回 bool、一个抛异常，为什么这样区分？

<details><summary>参考答案</summary>

看"找不到"是不是正常情况。查某个 id 在不在注册表里，找不到很正常，调用方用 if 处理就行，用 Try 模式。`Resolve` 是"我要用这个模型去调用"，找不到说明配置错了，属于异常情况，抛异常并带上清楚的错误信息。

</details>

**Q5.** 为什么排序要用 `StringComparer.Ordinal`？不指定会怎样？

<details><summary>参考答案</summary>

不指定时 `OrderBy` 按当前系统的语言文化比较，结果会随系统语言变化，也和 Go 的按字节比较不一致（实验中 `["B","a","c"]` 变成了 `["a","B","c"]`）。id 这类程序内部用的字符串应该用 `Ordinal`，结果稳定且和 Go 一致。

</details>

**Q6.** pigo 的笔记说"provider 登记会覆盖目录元数据"，代码实际是什么行为？为什么测试没发现？

<details><summary>参考答案</summary>

代码的重复检查查的是整个 id 索引，不区分条目是服务商登记的还是目录加载的。所以先加载目录、再登记同 id 的服务商会抛出"已被登记"的错误，而不是覆盖。测试没发现，是因为没有一个测试同时用到 `WithDefaults()`（或 `LoadCatalog`）和 `RegisterProvider`。

</details>

## 14. 掌握标准

- [ ] 能说出注册表的两张表和 `Resolve` 的查找过程
- [ ] 能解释"代码登记服务商、数据文件补元数据"的分工
- [ ] 能解释原子性，以及"先校验再写入"怎么实现它
- [ ] 能判断什么时候用 Try 模式、什么时候抛异常
- [ ] 知道程序内部字符串为什么用 `Ordinal`
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 5 道

## 15. 下一站预告

pigo 第 11 个提交 `5dec471`：**OAuth 与 API Key 解析**。注册表知道了"该找哪家"，下一步是"拿什么身份去找"：API Key 从哪里来（命令行参数、环境变量、配置文件），优先级怎么定。再下一篇（`f26301a`）开始写第一个内置工具 `read`。
