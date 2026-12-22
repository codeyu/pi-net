# 第 35 篇：删除 PiNet.Agent

> 对应 pigo 提交：`db5b978` Migrate external callers off agent.* and delete internal/agent (#78) (#84)
> 对应 pi-net 提交：本篇
> 预计学习时间：35 分钟

## 1. 这次提交做了什么

拆分的第五步：让使用者直接引用各层，删除已经空了的 `PiNet.Agent`。

```bash
git -C C:/github/pigo show --stat -M db5b978
```

| 内容 | 改动 |
|------|------|
| `PiNet.Cli` 的引用 | 从 1 个 `PiNet.Agent` 变成直接引用 4 个项目 |
| `PiNet.Cli` 的 `using` | 去掉项目级全局 `using`，每个文件写明自己用到的层 |
| `src/PiNet.Agent` | 删除 |
| `PiNet.Agent.Tests` | 改名为 `PiNet.Cli.Tests`，它只剩 CLI 和 TUI 的测试 |

程序的行为没有变化。

## 2. 最终结构

```text
                 PiNet.Cli          命令行、TUI
                     ↓
               PiNet.Runtime        循环、提示词、会话
                ↓         ↓
     PiNet.AgentTool   PiNet.Provider
                ↓         ↓
              PiNet.AgentCore       消息、事件、接口
```

`PiNet.Cli` 其实直接引用了下面全部 4 个项目，图里只画了主要方向。

每个项目都有同名的测试项目。

## 3. 为什么去掉全局 using

第 31～34 篇用项目级的全局 `using` 作过渡，这样搬代码时不用改每个文件：

```xml
<Using Include="PiNet.Provider" />
```

代价是**看不出哪个文件依赖哪一层**。现在搬完了，就换成每个文件自己写。

我让编译器帮忙：给每个文件加上全部 4 行，再逐行删除，删掉后还能编译的就是多余的。结果：

| 文件 | AgentCore | AgentTool | Provider | Runtime |
|------|:--:|:--:|:--:|:--:|
| `Cli.cs` | ✓ | ✓ | ✓ | ✓ |
| `Interactive.cs` | ✓ | | ✓ | ✓ |
| `TuiApp.cs` | ✓ | | | ✓ |
| `TuiState.cs` | ✓ | | | ✓ |
| `Program.cs` | | | ✓ | |

这张表本身就有价值：**TUI 不认识 provider，也不认识任何具体工具**。它只接收事件并显示。换模型、加工具都不用改界面。之前这个事实被全局 `using` 藏起来了。

`Cli.cs` 四层都用，也合理：它是组装所有零件的地方。

### Runtime 为什么保留全局 using？

它的工作就是把下面三层连起来，大多数文件都会用到其中几层，逐个写明的收获不大。测试项目也一样。

## 4. 传递引用

`PiNet.Cli` 引用了 Runtime，Runtime 又引用了 Provider。那么 `PiNet.Cli` 还需要自己引用 Provider 吗？

**编译上不需要**。.NET 的项目引用默认会传递：

```text
Cli → Runtime → Provider      Cli 可以直接使用 Provider 的类型
```

但还是写明更好。如果只靠传递，哪天 Runtime 不再引用 Provider，`PiNet.Cli` 就会莫名其妙地编译失败，而问题并不在它自己。

> 直接使用的，就直接声明。

.NET 可以强制这一点（实验 2）：

```xml
<DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences>
```

Go 没有这个问题：每个文件用到哪个包都必须自己 import。

## 5. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 删除的转接层 | 4 个别名文件，共 419 行 | 1 个空项目 |
| 改动 | 7 个文件里的 `agent.X` 改成新包名 | 只改 `using`，代码里的名字不变 |
| 变量改名 | `provider` → `prov`，避免和包名冲突 | 不需要 |
| TUI 状态机 | 只依赖 agentcore | 还依赖 Runtime，因为要识别斜杠命令（第 29 篇） |

**变量为什么要改名？** 在 Go 里，局部变量 `provider` 会遮住同名的包，之后就不能写 `provider.Model` 了。C# 的命名空间是 `PiNet.Provider`，变量习惯用小写开头，不会冲突。

## 6. 测试

760 个测试全部通过，数量不变。

这次还多做了一步：打包后真正执行 `dotnet tool install`，安装到临时目录，再用装好的 `pinet` 和真实的 Gemini 跑一遍。

```text
安装内容：PiNet.AgentCore.dll PiNet.AgentTool.dll PiNet.Provider.dll PiNet.Runtime.dll
任务：    读文件 → 改文件 → 执行 wc -l，结果正确
```

删除项目时要特别检查安装包：少一个程序集，在源码目录里可能看不出来，因为 `bin` 里还留着旧文件。所以这里用的是没有 `bin` 和 `obj` 的干净副本。

## 7. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 去掉 `PiNet.Cli` 对 Provider 的引用 | **编译通过**（传递引用） |
| 2 | 同上，再加 `DisableTransitiveProjectReferences` | 编译失败，找不到 `PiNet.Provider` |
| 3 | `InternalsVisibleTo` 仍写旧的测试项目名 | 测试编译失败，无法访问 `TuiApp` 等类型 |
| 4 | 去掉 `TuiState.cs` 的 `using PiNet.Runtime;` | 编译失败，找不到 `SlashRegistry` |

实验 3 提醒一件事：`InternalsVisibleTo` 里的名字只是一个字符串，改项目名时编辑器不一定会帮你改。

都做过，在临时副本里进行。

## 8. 自测题

**Q1.** 全局 `using` 有什么好处和代价？

<details><summary>参考答案</summary>

好处是搬代码时不用改每个文件。代价是看不出单个文件依赖哪一层。

</details>

**Q2.** 传递引用已经能编译，为什么还要直接声明？

<details><summary>参考答案</summary>

直接声明不受中间项目的变化影响，也让依赖关系一目了然。

</details>

**Q3.** TUI 不引用 Provider，说明设计上有什么好处？

<details><summary>参考答案</summary>

界面只依赖事件，和用哪家模型无关。增加或更换 provider 不需要改界面，测试时也可以用假模型。

</details>

**Q4.** 为什么要在没有 `bin` 和 `obj` 的副本里测试打包？

<details><summary>参考答案</summary>

原目录可能留有旧的程序集，会掩盖缺少文件的问题。干净的副本更接近用户安装时的情况。

</details>

## 9. 掌握标准

- [ ] 能画出最终的项目依赖图
- [ ] 能解释传递引用，以及为什么仍要直接声明
- [ ] 能说出 TUI 依赖哪几层，为什么
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 3 道

## 10. 下一站预告

第 36 篇对应 pigo `6f5e549`，拆分的最后一步：验证分层没有被破坏，也没有丢失测试。pigo 在这一步只写了记录，pi-net 打算用测试把分层规则固定下来。
