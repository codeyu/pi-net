# 第 9 篇：思考等级的三阶段归一化

> 对应 pigo 提交：`7203bb1` Add thinking three-stage normalization (#27)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时（本篇较短，可以顺便复习第 6～8 篇）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 7203bb1
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/thinking.go` | `src/PiNet.Agent/Thinking.cs` | 级别解析、降级、两家 Provider 的翻译 |
| `internal/agent/thinking_test.go` | `tests/PiNet.Agent.Tests/ThinkingTests.cs` | 4 个测试移植 + 2 个新增 |
| `docs/issue#0027.html` | `docs/issue-0027.html` | 实现笔记 |
| — | `Hooks.cs` 的 `ThinkingLevel` 注释 | 写明"成员顺序有含义"，见第 4 节 |

## 2. 问题：每家的"思考模式"参数都不一样

很多新模型支持**思考模式**（也叫推理、extended thinking）：回答之前先在内部"想一想"。想得越多，回答通常越好，但也越慢、越贵。所以 API 允许调用方控制"想多少"。

麻烦在于每家的控制方式都不一样：

| 服务商 | 怎么控制 |
|--------|---------|
| Anthropic | 一个 token 预算：最多用多少 token 来思考 |
| Google | 一个等级字符串，比如 `"HIGH"` |
| 有些模型 | 只支持其中几档，或者根本不支持 |

pi 的做法是**三阶段归一化**：

```
阶段 1：统一等级            ThinkingLevel.High（用户 / 循环只认这 6 档）
           │
阶段 2：按模型查表           model.ThinkingLevels[High] → "high-effort"（这个模型支持吗？叫什么？）
           │
阶段 3：按服务商翻译         Anthropic: { thinkingEnabled: true, budgetTokens: 16384 }
                            Google:    { thinkingLevel: "HIGH" }
```

用户和循环永远只用 6 个统一等级：Off、Minimal、Low、Medium、High、XHigh。"这个模型支不支持、支持的话叫什么"由第 6 篇 `Model.ThinkingLevels` 映射表决定，"服务商的请求里怎么写"由各自的翻译函数决定。

第 2 篇定义的 `ThinkingLevel` 和 `ThinkingLevelMap`，第 6 篇放进 `Model` 里的映射表，到这一篇终于真正用上了。

## 3. 三态：TryResolve

第 2 篇说过，`ThinkingLevelMap` 是 `Dictionary<ThinkingLevel, string?>`，有**三种状态**：

| 状态 | 例子 | 含义 |
|------|------|------|
| 有键、有值 | `[High] = "high-effort"` | 支持，请求里写 `"high-effort"` |
| 有键、值为 null | `[Low] = null` | 支持这一档，但这一档等于"关闭" |
| 没有这个键 | （没有 `XHigh`） | 这个模型不支持这一档 |

再加上整个 map 为 null，表示"这个模型根本不支持思考"。

`TryResolve` 把这些状态翻译成调用方好用的形式：

```csharp
public static bool TryResolve(ThinkingLevelMap? map, ThinkingLevel level, out string wire)
{
    wire = "";
    if (map is null || !map.TryGetValue(level, out var value))
    {
        return false;              // 不支持
    }
    wire = value ?? "";            // null → ""：支持但禁用
    return true;
}
```

| 返回 | wire | 含义 |
|------|------|------|
| `true` | `"high-effort"` | 支持，有值 |
| `true` | `""` | 支持，但禁用 |
| `false` | — | 不支持 |

**返回值区分"支持 / 不支持"，wire 是否为空区分"有值 / 禁用"**，两个维度刚好表达三态，调用方也不用碰 null。

Go 版返回 `(string, bool)`，C# 版改成第 3 篇学过的 **Try 模式**：`bool TryXxx(..., out T result)`。

## 4. 降级：TryClamp，以及一个隐含约定

用户选了 XHigh，但模型最高只支持到 High，怎么办？**降级**到模型支持的、不高于请求的最高一档：

```
请求 XHigh，模型支持 {Low, Medium, High}  →  High
请求 Medium，模型支持 {Low, Medium, High} →  Medium（本来就支持）
请求 Low，模型只支持 {XHigh}               →  找不到（不能往上升）
```

注意只往下降，不往上升：用户要"少想一点"，不能擅自让模型"多想"，那样会更慢、更贵。

C# 版的实现：

```csharp
var candidates = map.Keys.Where(l => l <= level).ToList();
if (candidates.Count == 0) return false;
clamped = candidates.Max();
```

`l <= level` 直接比较两个 enum，`Max()` 直接求最大。为什么能这样？

**C# 的 enum 底层就是整数。** `ThinkingLevel` 按声明顺序，`Off = 0`、`Minimal = 1`……`XHigh = 5`，比较大小就是比较整数。

Go 版的 `ThinkingLevel` 是**字符串类型**（`"off"`、`"xhigh"`），字符串没法表达"高低"（按字母序 `"high" < "low"`，完全不对），所以 Go 需要额外一张表：

```go
var thinkingOrder = map[ThinkingLevel]int{ ThinkingOff: 0, ThinkingMinimal: 1, ... ThinkingXHigh: 5 }
```

C# 省掉了这张表，但也引入了一个**隐含约定**：**enum 成员的声明顺序有含义。** 如果哪天有人觉得"XHigh 是新加的，放最前面显眼一点"，降级逻辑就全错了。

我做了实验：把 `XHigh` 挪到最前面（于是 `XHigh = 0`，变成"最低"），三个测试失败：

```
TranslateAnthropicThinking:  Expected: AnthropicThinking { Enabled = True, BudgetTokens = 16384 }
                             Actual:   AnthropicThinking { Enabled = False, BudgetTokens = 0 }
TranslateGoogleThinking:     Expected: "HIGH"   Actual: null
ClampReasoning:              Expected: True
```

测试能抓住它，这很好。但更好的做法是**把约定写下来**，所以我在 `ThinkingLevel` 的注释里加了一句：

```csharp
/// Members are declared from lowest to highest effort and the order is load-
/// bearing: Thinking.TryClamp compares levels with &lt;=. Do not reorder.
```

**教训**：代码依赖某个"看起来无关紧要"的东西时（声明顺序、字段顺序、文件名……），要么去掉这个依赖，要么用注释和测试把它钉住。

## 5. 两家服务商的翻译

### 5.1 Anthropic：token 预算

```csharp
public static AnthropicThinking TranslateAnthropic(ThinkingLevelMap? map, ThinkingLevel level)
{
    if (level == ThinkingLevel.Off || !TryClamp(map, level, out var resolved))
        return new AnthropicThinking(Enabled: false);
    return DefaultBudgets.TryGetValue(resolved, out var budget)
        ? new AnthropicThinking(Enabled: true, BudgetTokens: budget)
        : new AnthropicThinking(Enabled: false);     // Off / Minimal 没有预算
}
```

流程：Off 直接关闭 → 降级到支持的一档 → 查默认预算表。

```csharp
internal static readonly FrozenDictionary<ThinkingLevel, int> DefaultBudgets = new Dictionary<ThinkingLevel, int>
{
    [ThinkingLevel.Low] = 4096,
    [ThinkingLevel.Medium] = 8192,
    [ThinkingLevel.High] = 16384,
    [ThinkingLevel.XHigh] = 32768,
}.ToFrozenDictionary();
```

每升一档预算翻倍。Minimal 不在表里，所以 Minimal 也会被关闭。

**`FrozenDictionary`** 是 .NET 8 新增的集合：创建后**不能修改**，创建时会花点时间分析所有键，选出最快的查找方式。适合这种"程序启动时建好、之后只查不改"的表。用它还有一个好处：类型本身就说明了"这张表不会变"，不会有人不小心往里加东西。

注意：Anthropic 这条路径**只用 map 判断支持哪些档**，不读 map 里存的值，预算永远来自 `DefaultBudgets`。

### 5.2 Google：等级字符串

```csharp
public static GoogleThinking TranslateGoogle(ThinkingLevelMap? map, ThinkingLevel level)
{
    if (level == ThinkingLevel.Off) return new GoogleThinking();
    if (TryResolve(map, level, out var wire))                       // 1. 模型直接支持：用它的值
        return new GoogleThinking(wire.Length == 0 ? null : wire);
    if (!TryClamp(map, level, out var resolved))                    // 2. 不支持：降级
        return new GoogleThinking();
    if (TryResolve(map, resolved, out var clampedWire) && clampedWire.Length > 0)
        return new GoogleThinking(clampedWire);                     // 3. 降级后那一档有值：用它
    return new GoogleThinking(resolved.ToWire());                   // 4. 降级后那一档值为 null：用等级名
}
```

和 Anthropic 不同，Google 路径**优先用 map 里的值**（比如 `"HIGH"`）。四步依次尝试，越往后越"兜底"。

新增测试 `GoogleFallsBackToLevelNameAndWireJson` 专门覆盖了第 4 步：map 是 `{ [Medium] = null }`，请求 High → 降级到 Medium → Medium 的值是 null → 用等级名 `"medium"`。pigo 有这条分支但没有测试。

### 5.3 等级名：为什么不用 ToString()

第 4 步要把 `ThinkingLevel.Medium` 变成 `"medium"`。最省事的写法是 `level.ToString().ToLowerInvariant()`，结果也确实是 `"medium"`、`"xhigh"`。

但我用了一个显式的 switch：

```csharp
public static string ToWire(this ThinkingLevel level) => level switch
{
    ThinkingLevel.Off => "off",
    ...
    ThinkingLevel.XHigh => "xhigh",
    _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
};
```

原因：`ToString()` 把**线格式**（发给 API 的字符串）和 **C# 成员名**绑在了一起。哪天有人把 `XHigh` 重命名成 `ExtraHigh`，代码照样编译，发给 API 的字符串却悄悄变成了 `"extrahigh"`。显式映射把两者解耦，改成员名不会影响线格式。这和第 2 篇"JSON 字段名用 `JsonPropertyName` 显式指定"是同一个道理。

`LevelWireNames` 测试用 6 组数据把这张映射表钉住。

## 6. 线格式的 JSON

```csharp
public sealed record AnthropicThinking(
    [property: JsonPropertyName("thinkingEnabled")] bool Enabled,
    [property: JsonPropertyName("budgetTokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int BudgetTokens = 0);

public sealed record GoogleThinking(
    [property: JsonPropertyName("thinkingLevel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ThinkingLevel = null);
```

Go 的 `GoogleThinking.ThinkingLevel` 是 `string`，用空字符串表示"没有"，配合 `omitempty`。C# 版为什么改成 `string?` 和 null？

因为第 6 篇学的 `WhenWritingDefault` 判断的是**类型的默认值**，`string` 的默认值是 **null**，不是 `""`。如果用 `""` 表示"没有"，它会被序列化成 `{"thinkingLevel":""}`。用 null 就能正确省略：`{}`。

Go 的 `omitempty` 对字符串判断的是空串，C# 的 `WhenWritingDefault` 判断的是 null。**看起来一样的东西，细节不一样**，所以新增测试把 JSON 输出钉住了：

```csharp
Assert.Equal("""{"thinkingEnabled":false}""", JsonSerializer.Serialize(new AnthropicThinking(false)));
Assert.Equal("{}", JsonSerializer.Serialize(new GoogleThinking()));
```

> 注意：`thinkingEnabled` / `budgetTokens` 是 pigo 自己定义的**中间结构**，不是 Anthropic API 请求体里的原样字段。以后写具体的 Anthropic Provider 时，还要再转换成真实 API 的格式。

## 7. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 有序的枚举 | `type ThinkingLevel string` + `thinkingOrder` 映射表 | `enum`（底层是整数，按声明顺序） |
| 比较等级 | `thinkingOrder[a] <= thinkingOrder[b]` | `a <= b` |
| 三态返回 | `(string, bool)` | `bool TryResolve(..., out string wire)` |
| 只读查找表 | `var defaultBudgets = map[...]int{...}`（仍可修改） | `FrozenDictionary`（类型上不可变） |
| 枚举 → 字符串 | `string(level)`（本来就是字符串） | 显式 switch `ToWire()` |
| 字符串字段省略 | `omitempty`（空串） | `WhenWritingNull`（null） |

## 8. 测试

```bash
dotnet test
```

应该看到 79 个测试通过（原有 68 个 + 本篇 6 个测试方法，其中 `LevelWireNames` 有 6 组数据）。

| 测试 | 验证什么 |
|------|---------|
| `ResolveThinkingThreeState` | 有值、null 值、无键、null map 四种情况 |
| `ClampReasoning` | XHigh → High；已支持的不变；null map；只能往下降 |
| `TranslateAnthropicThinking` | Off、降级后的预算、不支持的模型、Minimal 被关闭 |
| `TranslateGoogleThinking` | Off、直接命中、降级命中、不支持的模型 |
| `GoogleFallsBackToLevelNameAndWireJson` | **新增**：退回等级名；JSON 输出 |
| `LevelWireNames` | **新增**：6 个等级的字符串名 |

## 9. 动手实验

**实验 1：调换 enum 顺序。** 按第 4 节的做法，把 `XHigh` 挪到 `ThinkingLevel` 的最前面，运行测试，看失败信息。再试试把 `Minimal` 和 `Low` 对调，又有哪些测试失败？有没有可能某种调换顺序的方式**一个测试都不失败**、但行为已经错了？做完改回来。

**实验 2：ToString 的陷阱。** 把 `ToWire()` 改成 `level.ToString().ToLowerInvariant()`，测试会失败吗？然后把 enum 成员 `XHigh` 重命名为 `ExtraHigh`（用 IDE 的重命名功能），再跑一次测试。哪个测试抓住了问题？做完全部改回来。

**实验 3：Go 的方式。** 如果 C# 的 `ThinkingLevel` 也像 Go 一样用字符串常量（`public const string High = "high";`），`TryClamp` 要怎么写？试着写出来，体会一下 enum 带来的便利和代价。

**实验 4（思考）：** 用户选了 Minimal，模型支持 `{Minimal, Low, High}`。Anthropic 翻译的结果是什么？Google 翻译的结果又是什么（假设 map 里 Minimal 的值是 `"MIN"`）？两者为什么不一样？

## 10. 自测题

**Q1.** 什么是"三阶段归一化"？每个阶段解决什么问题？

<details><summary>参考答案</summary>

阶段 1 是统一的 6 档 `ThinkingLevel`，用户和循环只认这个；阶段 2 通过模型的 `ThinkingLevelMap` 判断这个模型支不支持这一档、支持的话叫什么；阶段 3 由各服务商的翻译函数把结果转换成请求里的具体参数（Anthropic 是 token 预算，Google 是等级字符串）。这样循环不需要知道任何服务商的细节。

</details>

**Q2.** `ThinkingLevelMap` 的三种状态分别是什么？`TryResolve` 怎么表达它们？

<details><summary>参考答案</summary>

有键有值表示支持且有对应的值；有键但值为 null 表示支持但这一档等于关闭；没有这个键表示不支持（整个 map 为 null 表示完全不支持思考）。`TryResolve` 返回 true 且 wire 非空表示第一种，返回 true 且 wire 为 "" 表示第二种，返回 false 表示不支持。

</details>

**Q3.** 降级为什么只往下降，不往上升？

<details><summary>参考答案</summary>

思考等级越高，回答越慢、越贵。用户选了某一档，说明能接受的上限就是这一档。模型不支持时降到更低一档是安全的；擅自升到更高一档，会让用户付出没有同意过的时间和费用。

</details>

**Q4.** 为什么 C# 版不需要 Go 的 `thinkingOrder` 表？这带来了什么风险？怎么防范？

<details><summary>参考答案</summary>

C# 的 enum 底层是整数，按声明顺序从 0 开始，可以直接用 `<=` 比较、用 `Max()` 求最高；Go 的 `ThinkingLevel` 是字符串，字符串的字母序不代表高低，所以需要映射表。风险是声明顺序变成了隐含约定，有人调换顺序，降级逻辑就会出错。防范办法：在 enum 注释里写明顺序有含义，并用测试覆盖降级逻辑（实验中调换顺序后有三个测试失败）。

</details>

**Q5.** 为什么 `ToWire()` 用显式 switch，而不是 `ToString().ToLowerInvariant()`？

<details><summary>参考答案</summary>

`ToString()` 把发给 API 的字符串和 C# 的成员名绑在了一起。重命名成员（比如 `XHigh` 改成 `ExtraHigh`）照样能编译，但发出去的字符串会悄悄变成 `"extrahigh"`。显式映射把线格式和代码里的名字解耦。

</details>

**Q6.** Go 的 `GoogleThinking` 用空字符串表示"没有"，C# 版为什么改用 null？

<details><summary>参考答案</summary>

C# 的 `WhenWritingDefault` 判断的是类型的默认值，`string` 的默认值是 null，不是 ""。用 "" 表示"没有"的话，它会被序列化成 `"thinkingLevel":""`；用 null 配合 `WhenWritingNull` 才能正确省略。Go 的 `omitempty` 对字符串判断的是空串，两者行为不同。

</details>

## 11. 掌握标准

- [ ] 能画出三阶段归一化的流程，说出每个阶段的职责
- [ ] 能说出 `ThinkingLevelMap` 的三态，以及 `TryResolve` 的返回规则
- [ ] 能解释降级规则（只往下、找最高的一档）
- [ ] 能说出 enum 顺序这个隐含约定的风险和防范方法
- [ ] 知道 `FrozenDictionary` 适合什么场景
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 5 道

## 12. 下一站预告

pigo 第 10 个提交 `3aad93e`：**模型注册表与 Provider 目录**。现在有了 `IProvider` 和 `Model`，下一步是把它们管理起来：程序里注册了哪些服务商、每家有哪些模型、用户输入 `claude-opus-4-8` 时该找哪一家。离第一个可运行的 CLI（pigo 第 24 个提交）又近了一步。
