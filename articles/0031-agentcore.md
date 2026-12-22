# 第 31 篇：抽出最底层 AgentCore

> 对应 pigo 提交：`5541593` Extract agentcore leaf package from internal/agent (#74) (#80)
> 对应 pi-net 提交：本篇
> 预计学习时间：1 小时

## 1. 这次提交做了什么

[第 30 篇](0030-split-plan.md)计划的第一步：把"大家都用、自己不依赖别人"的类型搬到独立的项目里。

```bash
git -C C:/github/pigo show --stat -M 5541593
```

| pigo（Go） | pi-net（C#） |
|-----------|--------------|
| `internal/agentcore/`（6 个文件搬过来） | `src/PiNet.AgentCore/`（7 个文件搬过来） |
| `internal/agentcore/helpers.go`（新） | 不需要，分别放进 `Content.cs` 和 `Event.cs` |
| `internal/agent/agentcore_shim.go`（147 行别名） | csproj 里的一行 `<Using>` |
| 测试随代码一起搬 | `tests/PiNet.AgentCore.Tests/` |

搬走的文件：`AgentJson`、`Content`、`Event`、`EventStream`、`Hooks`、`Message`、`Tool`。

程序的行为没有任何变化。

## 2. 搬了什么，改了什么

7 个文件里有 5 个只改了一行：命名空间。另外两个各多了一样东西：

| 从哪里 | 搬到哪里 | 变化 |
|--------|---------|------|
| `StreamResponse.cs` 的 `EmitFunc` | `Event.cs` | `internal` → `public` |
| `Providers.cs` 的 `ContentToText` | `Content.cs` | `internal` → `public`，改成扩展方法 |

```csharp
Providers.ContentToText(message.Content)   // 以前
message.Content.ContentToText()            // 现在
```

第 29 篇的子 agent 要取一段文字，却得去找 `Providers`，本来就很别扭。搬到底层之后，这个依赖就没了。

## 3. 过渡期：旧代码怎么找到搬走的类型

`PiNet.Agent` 里还有 38 个文件在用 `Message`、`Content` 这些类型。一次全改，这个提交会变得很大，出了问题也不好找。

**pigo 的办法**：写一个 147 行的文件，把每个名字都重新声明一遍。

```go
type TextContent = agentcore.TextContent
const StopReasonEndTurn = agentcore.StopReasonEndTurn
var NewTextContent = agentcore.NewTextContent
// 类型、常量、函数，一个一个来
```

Go 引用别的包必须带包名（`agentcore.TextContent`），所以搬家以后每个使用的地方都会失效，只能靠别名接住。

**pi-net 的办法**：在 csproj 里加一行。

```xml
<Using Include="PiNet.AgentCore" />
```

它等于在项目的每个文件里都写了 `using PiNet.AgentCore;`。C# 打开命名空间之后，里面的名字可以直接用，所以旧代码一个字都不用改。

这一行同样是临时的，等 `PiNet.Agent` 拆完就跟着删掉。

### 能不能干脆不改命名空间？

可以，类型搬到新项目，命名空间仍叫 `PiNet.Agent`，连这一行都省了。但以后看到 `PiNet.Agent.Message`，会去找一个已经不存在的项目。命名空间和项目名一致，是 .NET 的惯例。

## 4. 测试项目也要拆

新项目 `PiNet.AgentCore.Tests` 只引用 `PiNet.AgentCore`。这本身就是一个检查：这 13 个测试不靠任何上层代码就能跑。

现在有两个测试项目，后面还会有更多，它们都需要 xunit 等四个包和一样的设置。所以把公共部分放进 `tests/Directory.Build.props`：MSBuild 会自动把它应用到这个目录下的所有项目。升级 xunit 时只改一处。

## 5. 怎么确认没有改坏

重构最怕的是"看起来没变"。检查了四件事：

| 检查 | 结果 |
|------|------|
| 测试数量 | 13 + 731 = 744，和之前一样，没有丢 |
| 不使用缓存的完整构建 | 0 警告 |
| 工具包 | 包含 `PiNet.AgentCore.dll`，解开后能运行 |
| git 识别为重命名 | 是，`git log --follow` 和 `git blame` 仍能看到以前的历史 |

第一项容易忽略。测试全绿只说明**跑了的**都通过。如果搬家时漏掉一个测试文件，也是全绿。

第三项是因为 `pinet` 要作为全局工具发布。多了一个程序集，打包时漏掉的话，在自己电脑上开发完全正常，用户装上才会崩溃。

已保存的会话文件不受影响：JSON 里的 `"type"` 和 `"role"` 是代码里写明的字符串，不是 C# 的类型名（第 2 篇），这几行没有改动。

## 6. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 让 `PiNet.AgentCore` 引用 `PiNet.Agent` | `MSB4006`，循环依赖 |
| 2 | 在 AgentCore 里使用 `PiNet.Agent.ToolRegistry` | `CS0234`，找不到 |
| 3 | 把 `EmitFunc` 改回 `internal` | `CS0122`，`PiNet.Agent` 里 6 处报错 |

都做过，代码都已恢复。

实验 2 就是拆分的意义。上一篇的实验 1 里，同样的越层引用能编译通过；现在，最底层想用上层的东西，编译器直接拒绝。

**实验 4（动手）：** 对 `src/PiNet.AgentCore/Message.cs` 运行 `git log --follow --oneline`，再去掉 `--follow` 运行一次，比较两次的结果。

## 7. 自测题

**Q1.** 为什么 pigo 要写 147 行别名，pi-net 只要一行？

<details><summary>参考答案</summary>

Go 使用别的包里的名字必须带包名，搬走之后每处引用都失效，只能逐个声明别名。C# 用 `using` 打开整个命名空间，名字可以直接用，全局 `using` 一行就覆盖了整个项目。

</details>

**Q2.** `EmitFunc` 为什么必须变成 public？

<details><summary>参考答案</summary>

`internal` 只在同一个程序集里可见。它搬到了另一个程序集，使用它的代码还在原来的程序集里。

</details>

**Q3.** 测试全部通过，为什么还要数测试的数量？

<details><summary>参考答案</summary>

漏搬的测试不会失败，只是不再运行。只看"全绿"发现不了。

</details>

**Q4.** 为什么这次只搬最底层，不一次搬完？

<details><summary>参考答案</summary>

每一步都保持能编译、能测试，出了问题就在刚搬的这一层里。改动小，也更容易检查。

</details>

**Q5.** `Directory.Build.props` 解决了什么问题？

<details><summary>参考答案</summary>

多个项目重复同样的设置和包版本，容易改漏而不一致。放在上级目录，MSBuild 自动应用到下面所有项目，只需维护一份。

</details>

## 8. 掌握标准

- [ ] 能说出 AgentCore 里有什么，为什么是这些
- [ ] 能解释全局 `using` 在过渡期的作用
- [ ] 能说出重构后除了"测试全绿"还该检查什么
- [ ] 完成实验 2、4
- [ ] 自测题至少答对 4 道

## 9. 下一站预告

第 32 篇对应 pigo `4798241`：抽出 `PiNet.Provider`。
