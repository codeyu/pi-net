# 第 36 篇：用测试守住分层

> 对应 pigo 提交：`6f5e549` Verify layering DAG and no import cycle (#79) (#85)
> 对应 pi-net 提交：本篇
> 预计学习时间：40 分钟

## 1. 这次提交做了什么

拆分的最后一步：确认拆完之后没有问题。

```bash
git -C C:/github/pigo show --stat 6f5e549
```

pigo 在这一步没有改代码，只写了一份验证记录：没有循环依赖、分层正确、测试一个没丢。

pi-net 做同样的验证，另外加了 3 个测试，让规则**以后也一直成立**。

## 2. 拆分的结果

| 项目 | 文件 | 行数 | 可以引用 |
|------|------|------|------|
| `PiNet.AgentCore` | 7 | 654 | 无 |
| `PiNet.Provider` | 12 | 3045 | AgentCore |
| `PiNet.AgentTool` | 16 | 3659 | AgentCore |
| `PiNet.Runtime` | 10 | 1930 | 以上三个 |
| `PiNet.Cli` | 5 | 1087 | 以上全部 |

## 3. 测试有没有丢

最简单的办法是比较数量。但数量相同也可能是丢了一个又加了一个，所以要比较**名字**。

做法和 pigo 一样：取拆分前的最后一个提交（第 30 篇，`490210e`），列出全部测试，和现在的对比：

```powershell
dotnet test --list-tests
```

```text
拆分前：744 个
现在：  760 个（加本篇的新测试之前）
```

有 4 个名字在现在的列表里找不到，逐个查：

| 拆分前 | 去向 |
|------|------|
| `CutShort…RejectedNotRun`（3 个，每种 provider 一个） | 第 32 篇拆成两半：Provider 测"原文保留"，Runtime 测"被拒绝执行" |
| `AuthTests.StoreAssignsToLoopConfig` | 移到 `StreamResponseTests`，因为它用到了循环的类型 |

账对得上：

```text
744 + 3（3 个拆成 6 个）+ 13（第 33.1 篇新增）= 760
```

pigo 的对比结果是 211 对 211，名字完全相同。pi-net 的边界是程序集，跨层的测试必须拆开，所以有这几处变化。

**只看"760 比 744 多"，就不会发现有 4 个名字不见了。** 这次它们都有正当的去处，但不查就不知道。

## 4. 编译器管什么，不管什么

pigo 把"编译成功"当作没有循环依赖的证明。这没错，.NET 也一样，循环引用会报 `MSB4006`。

但分层还有另一条规则：**工具层和 provider 层互不认识**。如果有人给 AgentTool 加上对 Provider 的引用：

```text
Runtime → AgentTool → Provider → AgentCore      没有环，编译通过
```

| 规则 | 编译器 | 测试 |
|------|:--:|:--:|
| 没有循环依赖 | ✓ | |
| 不越层引用 | ✗ | ✓ |
| `internal` 只对自己的测试开放 | ✗ | ✓ |
| 每个测试项目都会被运行 | ✗ | ✓ |

## 5. 把规则写成测试

规则就是一张表：

```csharp
private static readonly Dictionary<string, string[]> Allowed = new()
{
    ["PiNet.AgentCore"] = [],
    ["PiNet.Provider"] = ["PiNet.AgentCore"],
    ["PiNet.AgentTool"] = ["PiNet.AgentCore"],
    ["PiNet.Runtime"] = ["PiNet.AgentCore", "PiNet.AgentTool", "PiNet.Provider"],
    ["PiNet.Cli"] = ["PiNet.AgentCore", "PiNet.AgentTool", "PiNet.Provider", "PiNet.Runtime"],
};
```

测试读取每个 `.csproj` 里的 `ProjectReference`，和表对比。错误信息直接说明问题：

```text
PiNet.AgentTool must not reference PiNet.Provider
```

以后真的需要改分层，就改这张表。改动会出现在代码评审里，变成一个有意的决定，而不是顺手加的一行引用。

### 为什么读项目文件，不检查编译出来的程序集？

也可以用反射查看程序集引用了谁。但编译器会**去掉没有实际用到的引用**：有人加了引用、暂时没用，反射看不出来。读项目文件能在第一时间发现。

### 怎么找到项目文件？

测试运行时在 `bin` 目录里，不能假设当前目录。用编译时记录的源文件路径：

```csharp
private static string FindRoot([CallerFilePath] string thisFile = "") => ...
```

## 6. 一个安静的漏洞

`dotnet test` 只运行 `PiNet.sln` 里列出的项目。如果某个测试项目不在里面，会怎样？

实验 3 把 `PiNet.Runtime.Tests` 从解决方案里去掉，再运行全部测试：

```text
AgentCore   13 通过
Provider   210 通过
AgentTool  281 通过
Cli         84 通过，1 失败   ← 唯一的提醒，来自新加的测试
```

174 个循环的测试**没有运行，也没有任何警告**。没有这个新测试的话，结果就是全绿。

所以第三个测试检查：每个 `src` 项目都有对应的测试项目，而且都在解决方案里。

## 7. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 分层 | 用 `go list -deps` 检查一次，写进记录 | 测试，每次都检查 |
| 测试对比 | 函数名完全一致 | 4 处变化，逐个说明 |
| 漏跑测试 | `go test ./...` 自动找到所有包，没有这个问题 | 解决方案需要手动维护，所以加了测试 |

## 8. 测试

763 个测试全部通过（新增 3 个）。

| 测试 | 验证什么 |
|------|---------|
| `ProjectsReferenceOnlyTheLayersBelowThem` | 只引用表里允许的项目；新项目必须先登记 |
| `InternalsAreVisibleOnlyToAProjectsOwnTests` | 正式项目之间不开放 `internal` |
| `EveryProjectHasTestsAndIsInTheSolution` | 每个项目有测试，并且会被运行 |

这些测试有局限：它们只看 `ProjectReference` 和 `InternalsVisibleTo`。绕道直接引用 DLL 文件，或者在 `.cs` 里写 `[assembly: InternalsVisibleTo]`，都检查不到。目的是防止不小心，不是防止故意。

## 9. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | AgentTool 引用 Provider | **编译通过**，`ProjectsReference…` 失败 |
| 2 | AgentCore 把 `internal` 开放给 Provider | `InternalsAreVisible…` 失败 |
| 3 | 把 `PiNet.Runtime.Tests` 移出解决方案 | 少跑 174 个测试，`EveryProjectHasTests…` 失败 |
| 4 | 新建一个 `PiNet.Extra` 项目 | 两个测试失败，要求登记并添加测试 |

都做过，在临时副本里进行。

## 10. 自测题

**Q1.** 编译成功能证明什么？不能证明什么？

<details><summary>参考答案</summary>

能证明没有循环依赖。不能证明符合分层：越层但没有形成环的引用，照样能编译。

</details>

**Q2.** 比较测试时，为什么要看名字，不能只看数量？

<details><summary>参考答案</summary>

丢掉一个又新增一个，数量不变。只有比较名字才能发现。

</details>

**Q3.** 为什么读 `.csproj`，不用反射检查程序集？

<details><summary>参考答案</summary>

编译器会去掉没有用到的引用，反射看不到刚加上、还没使用的那些。

</details>

**Q4.** 测试全绿，为什么仍可能有测试没有运行？

<details><summary>参考答案</summary>

`dotnet test` 只运行解决方案里列出的项目。漏掉的项目不会运行，也不会报错。

</details>

**Q5.** 写成测试，比写在文档里好在哪？

<details><summary>参考答案</summary>

文档会过时，也没有人每次都核对。测试每次都会检查，违反时立刻指出是哪个项目。

</details>

## 11. 掌握标准

- [ ] 能说出编译器管不到的三条规则
- [ ] 能解释为什么要对比测试名字
- [ ] 能给分层表加一个新项目，并说明理由
- [ ] 完成实验 1、3
- [ ] 自测题至少答对 4 道

## 12. 下一站预告

拆分到此结束。第 37 篇对应 pigo `4d90a5b`：把默认模型从 `openai/gpt-4o` 换成 `openrouter/free`。改动只有两行，但值得想一想默认值该怎么选。
