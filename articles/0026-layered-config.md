# 第 26 篇：分层配置系统

> 对应 pigo 提交：`2e50015` Add layered configuration system (#42) (#70)
> 对应 pi-net 提交：本篇
> 预计学习时间：1 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 2e50015
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/config.go` | `src/PiNet.Agent/Configuration.cs` | 配置层的加载、合并、校验 |
| `internal/agent/config_test.go` | `tests/PiNet.Agent.Tests/ConfigurationTests.cs` | 6 个移植 + 26 个新增 |
| `docs/issue#0042.html` | `docs/issue-0042.html` | 实现笔记 |

这一篇**只有库**。和 pigo 一样，还没有接入 `pinet` 命令，配置文件放在哪里也留到之后决定。

## 2. 为什么要分层

现在模型只能从命令行传：`pinet --model x -p "..."`。每次都要写很麻烦，所以需要配置文件。但配置不止一个来源：

| 层 | 例子 | 谁来设 |
|----|------|-------|
| 默认值 | `openai/gpt-4o` | 程序自带 |
| 全局配置 | `~/.config/pinet/config.json` | 你：我平时都用这个模型 |
| 项目配置 | `./.pinet.json` | 项目：这个仓库用推理更强的模型 |
| 环境变量 / 命令行 | `PINET_MODEL=...` | 这一次运行临时改 |

**越具体、越临时的，优先级越高**：

```text
default < global < project < env/CLI
```

git 的配置（system < global < local）、.NET 的 `appsettings.json` < `appsettings.Development.json` < 环境变量，用的都是这个模式。

## 3. 关键问题：怎么表示"这一层没设"

假设全局配置写了 `thinkingLevel: low`，项目配置只写了 `model`。合并后 thinkingLevel 应该是 `low`：项目层没设，就透传下层。

那么项目层怎么表示"我没设 thinkingLevel"？如果用普通的 `string`，没设和设成 `""` 就分不开了。

Go 用**指针**：`*string` 为 `nil` 表示没设。C# 用**可空引用类型**：

```csharp
public sealed class ConfigLayer
{
    public string? Model { get; set; }          // null = 这一层没设
    public string? Provider { get; set; }
    public Dictionary<string, string>? Credentials { get; set; }
    public string? ToolExecutionMode { get; set; }
    public string? ThinkingLevel { get; set; }
}
```

合并时用 `??`，一行就是"有就覆盖，没有就保留"：

```csharp
foreach (var layer in layers)
{
    if (layer is null) continue;          // 缺失的层（文件不存在）直接跳过
    model = layer.Model ?? model;
    provider = layer.Provider ?? provider;
    ...
}
```

注意 `""` **不是** null，是一个显式的值，会覆盖下层。测试 `EmptyStringIsAnExplicitValue` 守住这一点。实验 2 把 `""` 也当作没设，这个测试失败。

> **对比：** 第 9 篇的 `Optional<T>` 解决的是同一个问题，"没提供"和"提供了 null"。这里不需要区分"设成 null"，所以 `string?` 就够了。

## 4. 凭据按 provider 合并

其他字段都是整体替换，凭据不一样：

```csharp
foreach (var (name, key) in layer.Credentials ?? [])
{
    credentials[name] = key;
}
```

全局配置放了 openrouter 和 ollama 两个 key，项目配置只改 openrouter 的：

```text
global:  { openrouter: "or-low", ollama: "ol-key" }
project: { openrouter: "or-high" }
结果:    { openrouter: "or-high", ollama: "ol-key" }   ← ollama 保留
```

如果整体替换，项目配置就得把所有 key 都重复写一遍。实验 1 改成整体替换，2 个测试失败。

### 环境变量层不读 key

`EnvLayer` 读 `PINET_MODEL`、`PINET_PROVIDER`、`PINET_TOOL_EXECUTION_MODE`、`PINET_THINKING_LEVEL`，但**不读** `OPENROUTER_API_KEY`。

key 仍然由第 12 篇的 `CredentialStore` 在需要时才去读。不把 key 放进一个可能被打印、被序列化的配置对象里，就从源头上少了一个泄漏的地方。

同样的考虑：`Config` 和 `ConfigLayer` 都是 **class 而不是 record**。record 会自动生成一个打印所有属性的 `ToString()`，一行 `logger.Log(config)` 就会把 key 写进日志。测试 `SecretsNeverReachToString` 确认这一点。

## 5. 先合并，再校验

```csharp
// 合并完才校验
if (model.Length == 0)
    throw new ConfigException("config: model must not be empty");
var toolMode = mode switch
{
    "parallel" => ToolExecutionMode.Parallel,
    "sequential" => ToolExecutionMode.Sequential,
    _ => throw new ConfigException($"config: invalid toolExecutionMode \"{mode}\" (want parallel|sequential)"),
};
```

为什么不在每一层读进来时就校验？因为低层的坏值可能会被高层覆盖：

```csharp
Configuration.Resolve(defaults,
    new ConfigLayer { ThinkingLevel = "ultra" },    // 坏值
    new ConfigLayer { ThinkingLevel = "xhigh" });   // 被覆盖了 → 没问题
```

**只有最终生效的值才需要合法。** 所以层里的这些字段保持字符串，最后再转换成枚举。

### 一个 C# 陷阱：Enum.TryParse

把字符串转成 `ThinkingLevel`，第一反应是 `Enum.TryParse`。但它太宽松了：

| 输入 | `Enum.TryParse(ignoreCase: true)` | 应该 |
|------|-----------------------------------|------|
| `"high"` | ✅ High | ✅ |
| `"High"` | ✅ High | ❌ 配置文件里应该写小写 |
| `"4"` | ✅ High（按数值） | ❌ |
| `"999"` | ✅ `(ThinkingLevel)999` | ❌ 根本不是一个合法的级别 |

最后一行最危险：`Enum.TryParse` 会接受**任何整数**，即使没有对应的成员。所以 pi-net 用第 11 篇的 `ToWire()` 反查，只接受六个精确的名称。实验 4 换回 `Enum.TryParse`，4 个测试失败。

## 6. 加载文件：缺失不是错误

```csharp
public static ConfigLayer? LoadLayer(string path)
```

| 情况 | 结果 |
|------|------|
| 文件不存在 | 返回 `null`（这一层不存在） |
| 存在但读不了 | `IOException("read config ...")` |
| JSON 格式错误 | `FormatException("parse config ...")` |
| 内容是 `null` | 空层 |

和上一篇的 AGENTS.md 是同一个原则：大多数人没有全局配置文件，这是常态；但文件存在却坏了，就要明确报错。`LoadLayer` 返回的 null 可以直接传给 `Resolve`，它会跳过：

```csharp
var config = Configuration.Resolve(
    Configuration.DefaultLayer(),
    Configuration.LoadLayer(globalPath),     // 可能是 null
    Configuration.LoadLayer(projectPath),    // 可能是 null
    Configuration.EnvLayer());
```

### Go 的 JSON 和 C# 的 JSON 不一样

Go 的 `encoding/json` 匹配字段名时**不区分大小写**：`{"Model": "x"}` 也能读到 `model`。System.Text.Json 默认区分大小写，`"Model"` 会被当成未知字段悄悄忽略，配置就像没生效一样，很难排查。所以设置了：

```csharp
new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
```

两边都忽略未知字段（比如拼错的 `"modle"`），这是 pigo 的行为，照搬。

## 7. 测试

```bash
dotnet test
```

611 个测试全部通过（第 25 篇的 579 个 + 本篇 32 个）。

| 测试 | 验证什么 |
|------|---------|
| `ResolvePrecedence` / `ResolveCredentialMerge` / `ResolveInvalidValues` / `LoadLayerMissingAndMalformed` / `EnvLayer` / `ResolveDefaultsAlone` | 移植自 pigo |
| `NullLayersAreSkipped` / `EmptyStringIsAnExplicitValue` / `AnOverriddenBadValueIsNotAnError` | 合并语义 |
| `OnlyExactLevelNamesAreAccepted` / `EveryLevelNameResolves` / `ErrorMessagesNameTheField` | 校验 |
| `ResolvedCredentialsAreACopy` / `SecretsNeverReachToString` / `EnvLayerTreatsEmptyAsUnsetAndIgnoresKeys` | 凭据安全 |
| `LoadLayerReadsEveryFieldLikeGo` / `LoadLayerOfNullIsAnEmptyLayer` / `LoadLayerRejectsBadJson` / `LoadLayerOfADirectoryIsAReadError` | 加载文件 |
| `GlobalAndProjectFilesEndToEnd` | 真实文件走完整条链 |

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 凭据整体替换 | 2 个测试失败 |
| 2 | `""` 当作没设 | `EmptyStringIsAnExplicitValue` 失败 |
| 3 | 先出现的层优先 | 4 个测试失败 |
| 4 | 用 `Enum.TryParse` | 4 个测试失败 |
| 5 | 缺文件报错 | 2 个测试失败 |
| 6 | JSON 区分大小写 | `LoadLayerReadsEveryFieldLikeGo` 失败 |
| 7 | 不复制凭据字典 | `ResolvedCredentialsAreACopy` 失败 |
| 8 | 环境层读取 key | `EnvLayerTreatsEmptyAsUnsetAndIgnoresKeys` 失败 |

都做过，代码都已恢复。

**实验 9（动手）：** 把 `ConfigLayer` 改成 `record`，在测试里 `Console.WriteLine(layer)`，看输出里有没有 key。然后改回来。

## 9. 自测题

**Q1.** 配置的四层优先级是什么？为什么是这个顺序？

<details><summary>参考答案</summary>

default < global < project < env/CLI。越具体、越临时的设置越应该优先：项目覆盖个人习惯，这一次运行覆盖项目设置。

</details>

**Q2.** 为什么 ConfigLayer 的字段要可空？`""` 和 null 有什么区别？

<details><summary>参考答案</summary>

null 表示这一层没设，合并时透传下层；`""` 是显式设置的值，会覆盖下层。不可空的话，两者就分不开了。

</details>

**Q3.** 为什么合并完才校验，而不是读每一层时就校验？

<details><summary>参考答案</summary>

低层的坏值可能被高层覆盖，只有最终生效的值才需要合法。

</details>

**Q4.** `Enum.TryParse` 有什么问题？

<details><summary>参考答案</summary>

它接受大小写变体和数字字符串，甚至接受没有对应成员的整数（比如 "999"），得到一个非法的枚举值。

</details>

**Q5.** 为什么环境变量层不读 API key，Config 为什么不用 record？

<details><summary>参考答案</summary>

不把 key 放进可能被打印或序列化的对象，减少泄漏的地方；key 由 CredentialStore 按需读取。record 自动生成的 ToString 会打印所有属性，包括凭据。

</details>

## 10. 掌握标准

- [ ] 能说出四层优先级和字段级合并规则
- [ ] 能解释可空字段如何区分"没设"和"设成空"
- [ ] 能解释凭据为什么按 provider 合并、为什么不进环境层
- [ ] 能说出 `Enum.TryParse` 的陷阱
- [ ] 完成实验 1、9
- [ ] 自测题至少答对 4 道

## 11. 下一站预告

第 27 篇对应 pigo `a2f2573`：**交互式 TUI**（bubbletea v2）。这是 pigo 的第一版全屏界面，后来被行式 REPL 取代（第 53 篇），再后来又回归（第 229 篇起）。.NET 这边要先决定用什么库。
