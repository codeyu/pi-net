# 第 34 篇：抽出运行时 Runtime

> 对应 pigo 提交：`ad12e0f` Extract internal/runtime package (#77) (#83)
> 对应 pi-net 提交：本篇
> 预计学习时间：40 分钟

## 1. 这次提交做了什么

拆分的第四步：把剩下的 10 个文件搬到 `PiNet.Runtime`。`PiNet.Agent` 里不再有代码。

```bash
git -C C:/github/pigo show --stat -M ad12e0f
```

| 内容 | 文件 |
|------|------|
| 循环 | `AgentLoop`、`StreamResponse`、`ContextRepair` |
| 准备 | `Configuration`、`SystemPrompt`、`Skills`、`SlashCommand` |
| 使用方式 | `Headless`、`SubAgent` |
| 保存 | `Session` |

每个文件的内容只改了一行：命名空间。

## 2. 现在的结构

```text
PiNet.Cli
   ↓
PiNet.Agent      ← 空的，只负责转接，下一篇删除
   ↓
PiNet.Runtime    循环、提示词、会话……
   ↓        ↓
AgentTool  Provider     互不认识
   ↓        ↓
  PiNet.AgentCore       消息、事件、工具接口
```

Runtime 是**唯一同时认识工具和 provider 的库**。这正是 agent 循环的工作：把模型的回复变成工具调用，再把工具结果交回模型。

从 `AgentLoop.cs` 的角度看，可以把整个 agent 概括成一句话：

> 问 Provider → 得到工具调用 → 交给 AgentTool 执行 → 结果加进消息 → 再问 Provider

下面两层各自只懂其中一半。

## 3. 为什么留一个空项目

`PiNet.Agent` 现在只有一个 `.csproj`，里面一行引用。为什么不直接删掉？

因为 `PiNet.Cli` 还引用着它，测试项目也还叫 `PiNet.Agent.Tests`。这一篇只搬代码，下一篇再改使用者。每一步都能编译、能测试，出了问题就知道是哪一步造成的。

pigo 也是同样的做法。它的验收条件原本写着"删除 `internal/agent`"，实现时推迟到了下一个 issue，并记录了原因。

代价很小：发布包里暂时多一个空的 `PiNet.Agent.dll`。

## 4. 测试辅助代码放哪里

这是本篇唯一需要动脑的地方。

`FauxProvider`（按剧本回答的假模型）原来嵌套在 `FauxProviderTests` 里。现在两个测试项目都要用它：

- `PiNet.Runtime.Tests`：测试循环；
- `PiNet.Agent.Tests`：测试 TUI，下一篇改名为 `PiNet.Cli.Tests`。

| 做法 | 问题 |
|------|------|
| 测试项目互相引用 | 测试项目之间产生依赖，还会带上无关的测试 |
| 复制一份 | 约 150 行，两份会慢慢变得不一样 |
| 放进正式代码 | 假模型会随产品一起发布 |
| **独立文件，链接到另一个项目** | 只有一份源码，各自编译 |

选最后一种，和第 32 篇的 `SseFixtures.cs` 一样：

```xml
<Compile Include="..\PiNet.Runtime.Tests\Faux.cs" Link="Faux.cs" />
```

第 33 篇说过，几行的小工具重复一下没关系。这里有 150 行，而且包含取消、并发等逻辑，就值得共用。

## 5. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 改名字的方式 | 写了一个 AST 改写工具，处理约 157 个名字 | 只改命名空间那一行，其余由全局 `using` 解决 |
| 旧包 | 剩 4 个别名文件（shim） | 一个空项目，靠传递引用 |
| 会话 | 单独的 `internal/session` 包 | 在 Runtime 里 |

**为什么 pigo 需要 AST？** Go 使用别的包里的东西必须写包名：`Message` 要改成 `agentcore.Message`。用文本替换会误伤同名的字段，比如 `Config{Model: x}` 里的 `Model:`。AST 能分清"类型的名字"和"字段的名字"。

C# 用 `using` 引入命名空间，代码里的名字不用变，就没有这个问题。代价是看到 `Message` 时，不能直接看出它来自哪一层。

**会话为什么不单独成一个项目？** pigo 一直把它放在单独的包里。pi-net 只有一个文件，而且只被 CLI 使用，单独建项目的好处不大。以后变大了再拆。

## 6. 测试

760 个测试全部通过，数量和搬之前一样。

| 项目 | 测试数 |
|------|------|
| `PiNet.AgentCore.Tests` | 13 |
| `PiNet.Provider.Tests` | 210 |
| `PiNet.AgentTool.Tests` | 281 |
| `PiNet.Runtime.Tests` | 174 |
| `PiNet.Agent.Tests`（CLI 和 TUI） | 82 |

搬代码时，**数量不变**本身就是一项检查。少了，说明有测试没被搬过去，而"全部通过"不会告诉你这一点。

另外打包后用真实的 Gemini 跑了一次读文件、改文件、执行命令，结果正确。

## 7. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 让 AgentTool 引用 Runtime | `MSB4006`：循环依赖 |
| 2 | 去掉 Runtime 的 `InternalsVisibleTo` | 测试编译失败，`AgentLoop` 无法访问 |
| 3 | 去掉 `Faux.cs` 的链接 | TUI 测试找不到 `FauxProvider` |
| 4 | 去掉 `PiNet.Agent` 对 Runtime 的引用 | `PiNet.Cli` 编译失败 |

实验 2 说明了一件事：`AgentLoop` 是 `internal` 的。CLI 不直接用它，而是通过 `Headless` 等公开的入口。

实验 4 说明空项目现在还有用：`PiNet.Cli` 需要的所有类型都经过它传递。

都做过，在临时副本里进行，没有改动项目。

## 8. 自测题

**Q1.** 为什么只有 Runtime 同时引用 Provider 和 AgentTool？

<details><summary>参考答案</summary>

agent 循环的工作就是连接两者：把模型要求的工具调用交给工具执行，再把结果交回模型。其他层只需要懂其中一边。

</details>

**Q2.** 为什么不在这一篇直接删除 `PiNet.Agent`？

<details><summary>参考答案</summary>

`PiNet.Cli` 和测试还依赖它。先搬代码，再改使用者，每一步都能单独编译和验证。

</details>

**Q3.** 为什么第 33 篇允许重复，这一篇却要共用？

<details><summary>参考答案</summary>

看大小和复杂度。几行的小工具重复没有风险；`FauxProvider` 约 150 行，有并发和取消逻辑，两份容易变得不一致。

</details>

**Q4.** pigo 为什么要用 AST 改名字，而不是查找替换？

<details><summary>参考答案</summary>

字段名可能和类型名相同，例如 `Model:`。文本替换分不清，AST 可以。

</details>

**Q5.** 搬完代码后测试全部通过，为什么还要核对数量？

<details><summary>参考答案</summary>

漏搬的测试不会运行，也就不会失败。只有数量变少能反映出来。

</details>

## 9. 掌握标准

- [ ] 能画出现在的项目依赖图
- [ ] 能用一句话说出 Runtime 的工作
- [ ] 能说出共用测试代码的四种做法和取舍
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 4 道

## 10. 下一站预告

第 35 篇对应 pigo `db5b978`：让 `PiNet.Cli` 直接引用需要的项目，删除 `PiNet.Agent`。
