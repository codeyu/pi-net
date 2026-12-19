# 第 10.1 篇（.NET 专属）：修复"先有目录再登记 provider 会失败"

> 对应 pigo 提交：无。这是 pi-net 自己的修复提交。
> 前置：[第 10 篇](0010-model-registry.md)
> 预计学习时间：1 小时

## 1. 要修的问题

第 10 篇第 9 节发现：pigo 的实现笔记说"provider 登记会覆盖目录里的同名模型"，但代码实际会报错。

```csharp
var r = ModelRegistry.WithDefaults();          // 默认目录里有 claude-opus-4-8
r.RegisterProvider(anthropicProvider);         // anthropic 也列了 claude-opus-4-8
// InvalidOperationException: model id "claude-opus-4-8" already registered by provider "anthropic"
```

后果：`WithDefaults()` 和 `RegisterProvider` 没法一起用。将来接入真正的 Anthropic 服务商时，这里一定会撞上。

而且这条错误信息本身也是错的：它说"已经被 anthropic 登记"，可是 anthropic 根本还没登记成功，这里的 "anthropic" 只是目录条目里写的 `Provider` 字段。

## 2. 原因：分不清"谁拥有这个 id"

第 10 篇的重复检查是：

```csharp
if (models.TryGetValue(m.Id, out var existing))
    throw new InvalidOperationException($"... already registered by provider \"{existing.Provider}\"");
```

`models` 这张表里混着两种条目：

| 来源 | 性质 |
|------|------|
| `RegisterProvider` 登记的 | **所有权**：这个 id 由这家服务商负责调用 |
| `LoadCatalog` / `WithDefaults` 加载的 | **元数据**：只是一条描述，没有谁能真正调用它 |

检查时不区分来源，就把"有一条描述"误当成了"已经有主人"。

设计 id 全局唯一，本意是防止**两家服务商**争同一个 id，`Resolve` 不知道该找谁。目录条目根本不参与这种竞争，不该被拦。

## 3. 修法：单独记录所有权

新增一张表，只记录"哪个 id 是哪家服务商登记的"：

```csharp
// owners records which provider registered each model id. Only these ids are
// protected from re-registration: catalog entries are metadata, not owners.
private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);   // id → provider name
```

重复检查改为查 `owners`：

```csharp
if (owners.TryGetValue(m.Id, out var owner))
    throw new InvalidOperationException($"model registry: model id \"{m.Id}\" already registered by provider \"{owner}\"");
```

登记成功时写入所有权：

```csharp
models[m.Id] = m.Provider.Length == 0 ? m with { Provider = name } : m;
owners[m.Id] = name;
```

`LoadCatalog` 不写 `owners`，所以目录条目永远不会挡住服务商。服务商登记时会用自己的元数据**覆盖**目录条目，这正是 pigo 笔记里说的"provider 的数据为权威"。

**为什么不直接用 `existing.Provider` 去查 `providers` 表？** 比如"条目里写的服务商已经登记了，才算有主"。这样不可靠：`LoadCatalog` 可以改写一个已登记模型的 `Provider` 字段，条目里写的名字不一定是真正登记它的那家。所有权是一个独立的事实，单独存一张表最清楚。这和第 9 篇的教训一样：不要让一个字段身兼两职。

## 4. 测试先行

改代码之前，先写了两个测试，确认它们在**旧代码上失败**：

```
ProviderOverridesCatalogEntry
  InvalidOperationException : model id "claude-opus-4-8" already registered by provider "anthropic"
ProviderOwnedIdStillRejectedAfterCatalog
  InvalidOperationException : model id "shared" already registered by provider "b"
```

修好以后两个都通过，91 个测试全部通过。

**为什么要先看到它失败？** 如果一个新测试在修复前就已经通过，说明它根本没测到这个 bug（第 5 篇 `MustNotRun` 的教训）。看到"修复前红、修复后绿"，才能确认测试和修复对得上。

两个测试分别守住两个方向：

| 测试 | 守住什么 |
|------|---------|
| `ProviderOverridesCatalogEntry` | **该放行的放行**：目录里已有的 id，服务商可以登记并覆盖元数据；服务商没列出的目录条目保持"只有元数据" |
| `ProviderOwnedIdStillRejectedAfterCatalog` | **该拦的还要拦**：id 被服务商 a 登记后，服务商 b 仍然被拒，错误信息里是真正的所有者 a，而不是目录条目里写的 b |

只写第一个测试是不够的：最省事的"修法"是把重复检查整个删掉，第一个测试照样能通过，但 id 全局唯一的保证就没了。第二个测试防的就是这种"修过头"。

## 5. 动手实验

**实验 1：修过头。** 把重复检查整个删掉（`if (owners.TryGetValue(...)) throw ...` 这几行），运行测试。哪些测试失败？`ProviderOverridesCatalogEntry` 失败了吗？做完改回来。

**实验 2：忘了写所有权。** 删掉 `owners[m.Id] = name;` 这一行，运行测试。哪些测试失败？为什么？做完改回来。

**实验 3（思考）：** 服务商 a 登记了 `x` 之后，再 `LoadCatalog` 一条 `{"provider":"b","id":"x"}`。现在 `Resolve("x")` 会返回哪家服务商？这合理吗？（这个问题本篇没有修，留给你判断：目录该不该能改写已登记模型的 `Provider` 字段？）

## 6. 自测题

**Q1.** 第 10 篇的重复检查错在哪里？

<details><summary>参考答案</summary>

它查的是 `models` 表，而这张表里既有服务商登记的模型，也有目录加载的元数据。检查不区分来源，把目录条目也当成"已有主人"，导致先加载目录、再登记同 id 的服务商时报错。错误信息里的服务商名也是从目录条目的 `Provider` 字段取的，不一定真的登记过。

</details>

**Q2.** 为什么要单独加一张 `owners` 表，而不是根据 `existing.Provider` 是否在 `providers` 里来判断？

<details><summary>参考答案</summary>

`Provider` 字段是元数据，目录可以改写它，它不能可靠地说明"这个 id 是谁登记的"。所有权是一个独立的事实，由 `RegisterProvider` 单独记录，判断才可靠。

</details>

**Q3.** 为什么新测试要先在旧代码上跑一遍、看到它失败？

<details><summary>参考答案</summary>

确认测试真的能抓住这个 bug。如果修复前就通过，说明测试没测到问题，修复是否有效也就无从验证。

</details>

**Q4.** 为什么需要 `ProviderOwnedIdStillRejectedAfterCatalog` 这个测试？只有 `ProviderOverridesCatalogEntry` 不够吗？

<details><summary>参考答案</summary>

只有第一个测试的话，把重复检查整个删掉也能通过，但两家服务商争同一个 id 的情况就不会再报错了。第二个测试确保修复只放开了目录条目，服务商之间的冲突仍然会被拦住，而且错误信息报的是真正的所有者。

</details>

## 7. 掌握标准

- [ ] 能说清"元数据"和"所有权"的区别，以及 bug 为什么出在混用它们
- [ ] 能解释 `owners` 表的作用
- [ ] 理解"修复前红、修复后绿"的意义
- [ ] 完成实验 1、2
- [ ] 自测题全部答对
