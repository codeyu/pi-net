# 第 30 篇：动手拆分之前，先写计划

> 对应 pigo 提交：`5c285b2` Add PRD for splitting internal/agent into sub-packages
> 对应 pi-net 提交：本篇
> 预计学习时间：45 分钟

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 5c285b2
```

pigo 只加了一个文件：`tasks/prd-agent-package-split.md`，174 行，没有代码。它计划把越来越大的 `internal/agent` 拆成 4 个包。接下来的 6 个提交（第 31～36 篇）就是照着它做的。

| pigo | pi-net |
|------|--------|
| `tasks/prd-agent-package-split.md` | [`tasks/prd-agent-project-split.md`](../tasks/prd-agent-project-split.md) |

本篇也没有代码改动。但不能把 pigo 的计划翻译一遍了事：它的核心是对 **Go 代码**的依赖分析，pi-net 需要自己的。

## 2. 为什么要拆

`PiNet.Agent` 现在有 45 个文件、9232 行。问题不在大，而在**没有东西阻止你写错**。

比如"工具不应该依赖循环"这条规则，现在只存在于大家的脑子里。在 `ReadTool.cs` 里写一句 `AgentLoop.Start(...)`，编译照样通过。时间一长，什么都依赖什么，想单独改一块就改不动了。

拆开之后，工具项目没有引用循环项目，这句代码根本编译不过。

## 3. C# 里，边界是项目，不是命名空间

| | Go package | C# 命名空间 | C# 项目（程序集） |
|-|-----------|------------|-----------------|
| 组织名字 | 是 | 是 | — |
| 限制可见性 | 小写开头的只在包内可见 | **不限制** | `internal` 只在程序集内可见 |
| 禁止循环依赖 | 是 | **不禁止** | 是 |

所以把文件分到 `PiNet.Agent.Tools`、`PiNet.Agent.Runtime` 几个命名空间里，看起来整齐，其实什么都没拦住。Go 的 package 对应的是 C# 的**项目**。

## 4. 目标结构

```text
PiNet.Cli ──► Runtime ──► Provider  ──► AgentCore
                 │                          ▲
                 └──────► AgentTool ────────┘
```

| 项目 | 一句话 | 行数 |
|------|--------|-----:|
| AgentCore | 大家都用的词汇：消息、事件、工具接口 | 635 |
| Provider | 怎么和模型说话 | 3044 |
| AgentTool | 能对电脑做什么 | 3617 |
| Runtime | 把上面的串成一个 agent | 1936 |

最底层最小。这是好现象：被所有人依赖的东西越少、越稳定越好。

## 5. 让编译器做依赖分析

光看代码很容易看漏。我先用脚本按名字搜索跨层引用，得到 11 处，其中 9 处是误报，比如 `ThinkingContent.Thinking` 这个属性，恰好和 Provider 层的 `Thinking` 类重名。

换一种办法：在临时目录里**真的拆一次**，看编译器报什么错。

| 试验 | 结果 | 说明 |
|------|------|------|
| 原样拆成 4 个项目 | 工具层 4 个错误，都是 `EmitFunc` | 只有一个类型放错了层 |
| 移走 `EmitFunc`，各项目互相开放 `internal` | 全部通过 | 没有别的跨层依赖 |
| 移走 `EmitFunc`，不开放 `internal` | Runtime 缺 `BatchExecutor` 和 `ContentToText` | 只有这两个内部成员跨层使用 |

三次试验，每次几十秒，得到的是确定的结论，而不是"应该没问题"。

### 为什么不用 InternalsVisibleTo？

第二个试验说明，加几行 `InternalsVisibleTo` 就能全部编译通过，最省事。但它开放的是**整个**程序集的内部细节，而不是那两个成员。墙刚砌好就开了一扇大门。

所以计划里规定：生产项目之间不用它，只给测试项目用。需要跨层的两个成员，明确改成 public。

## 6. 编译器拦不住的事

循环引用会报错（实际试过，文字随系统语言不同，看错误码 `MSB4006`）：

```text
error MSB4006: 目标依赖关系图中存在涉及目标 "_GenerateRestoreProjectPathWalk" 的循环依赖项
```

但**越层**不会。规则说"Provider 只能引用 AgentCore"，如果有人给 Provider 加上对 AgentTool 的引用，并没有形成环，编译照样通过。

所以还需要一个测试来检查引用关系，这是第 36 篇的内容。

## 7. 和 pigo 的计划有什么不同

- **陷阱少一些**：pigo 列了三个，pi-net 只有 `EmitFunc` 完全相同，钩子类型的问题在这里不存在。
- **多了 C# 特有的问题**：`internal` 的可见范围变了；全局 `using` 别名要按层分配。
- **会话放进 Runtime**：pigo 的会话本来就是独立的包。

详细的步骤和验收标准见[计划文档](../tasks/prd-agent-project-split.md)。

| 篇 | pigo 提交 | 做什么 |
|----|-----------|--------|
| 31 | `5541593` | 抽出 AgentCore |
| 32 | `4798241` | 抽出 Provider |
| 33 | `95556ee` | 抽出 AgentTool |
| 34 | `ad12e0f` | 抽出 Runtime |
| 35 | `db5b978` | 迁移调用方，删除 `PiNet.Agent` |
| 36 | `6f5e549` | 验证分层 |

顺序是**自底向上**：先抽没有依赖的，这样每一步都能编译、能测试，出了问题马上知道是哪一步。

## 8. 动手实验

**实验 1：命名空间拦不住。** 在 `ReadTool.cs` 里加一行 `private static readonly Type Oops = typeof(AgentLoop);`，编译。通过了。这就是现在的问题。改回来。

**实验 2：造一个环。** 在临时目录里：

```bash
dotnet new classlib -o A
dotnet new classlib -o B
dotnet add A reference B
dotnet add B reference A
dotnet build A
```

看看报错。

**实验 3：先猜再看。** 不看计划文档，自己把 45 个文件分到 4 层，再对照。分得不一样的，想想为什么。

## 9. 自测题

**Q1.** 为什么分命名空间达不到目的？

<details><summary>参考答案</summary>

命名空间只组织名字。同一个程序集里，不同命名空间可以随意互相引用，`internal` 也互相可见，编译器不会拦。

</details>

**Q2.** 为什么最底层应该最小？

<details><summary>参考答案</summary>

所有层都依赖它，它一改，全部都要重新编译，可能都要跟着改。内容越少，变动的理由越少。

</details>

**Q3.** `EmitFunc` 为什么不能留在 Runtime？

<details><summary>参考答案</summary>

工具执行器要用它，而 Runtime 又依赖工具层。工具层再引用 Runtime 就成了环。放到两者都依赖的 AgentCore 就没有这个问题。

</details>

**Q4.** 编译通过，是不是就说明分层正确？

<details><summary>参考答案</summary>

不是。编译只能证明没有环。不该有的引用只要不成环，编译器不会报错，需要另外用测试检查。

</details>

**Q5.** 为什么从底层开始拆，而不是从顶层？

<details><summary>参考答案</summary>

底层不依赖别人，抽出来之后剩下的代码引用它即可，每一步都能编译。先抽顶层的话，它依赖的东西还在旧项目里，而旧项目里如果还有代码要用它，就成了环。

</details>

## 10. 掌握标准

- [ ] 能说出 Go package 对应 C# 的什么，为什么
- [ ] 能画出四层的依赖图
- [ ] 能解释为什么不用 `InternalsVisibleTo`
- [ ] 能区分"没有环"和"没有越层"
- [ ] 自测题至少答对 4 道

## 11. 下一站预告

第 31 篇对应 pigo `5541593`：抽出 `PiNet.AgentCore`，拆分正式开始。
