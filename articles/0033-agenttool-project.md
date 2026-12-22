# 第 33 篇：抽出工具层 AgentTool

> 对应 pigo 提交：`95556ee` Extract internal/agenttool package (#76) (#82)
> 对应 pi-net 提交：本篇
> 预计学习时间：40 分钟

## 1. 这次提交做了什么

拆分的第三步：把"能对电脑做什么"的代码搬到 `PiNet.AgentTool`。

```bash
git -C C:/github/pigo show --stat -M 95556ee
```

| pigo（Go） | pi-net（C#） |
|-----------|--------------|
| `internal/agenttool/`（11 个文件） | `src/PiNet.AgentTool/`（16 个文件） |
| `executeToolCalls` → `ExecuteToolCalls` | `BatchExecutor` 从 `internal` 改为 `public` |
| `internal/agent/agenttool_shim.go`（87 行别名） | 每个 csproj 一行 `<Using>` |
| `internal/agent/testtools_test.go`（复制 50 行测试辅助代码） | 不需要 |

现在的结构：

```text
                       ┌──► PiNet.Provider  ──┐
PiNet.Cli ──► PiNet.Agent                     ├──► PiNet.AgentCore
                       └──► PiNet.AgentTool ──┘
```

`PiNet.Agent` 只剩 10 个文件，都是循环层的，下一篇就搬完了。

## 2. 哪些算工具层？

| 类别 | 文件 |
|------|------|
| 工具 | `BashTool`、`ReadTool`、`WriteTool`、`EditTool`、`SearchTools` |
| 执行 | `ToolExecutor`、`BatchExecutor`、`Registry` |
| 安全 | `Sandbox`、`SandboxGate`、`ShellCommands`、`WorkspacePaths` |
| 辅助 | `Glob`、`Gitignore`、`LineDiff`、`ProcessJob` |

沙箱和工具放在一起（沿用 pigo）：它判断的就是工具的参数，单独成项目没有别的用户。

### 工具层不认识模型

工具层没有引用 Provider。`read` 工具不知道是哪家的模型在用它，也拿不到 API key。

这不只是整洁的问题。`bash` 工具会执行模型给出的命令，是最危险的一块。它在代码上碰不到 `CredentialStore`，审查时就能少担心一件事。

但要说清楚：这只是**代码**层面的隔离，不是安全边界。`bash` 启动的子进程会继承环境变量，key 就在里面。用假 key 实测，让它执行 `echo $OPENROUTER_API_KEY`，会原样输出。

第 17 篇写好了脱敏（`SandboxGate`），但 `pinet` 命令一直没有接上它，所以目前没有任何保护。本篇只搬家，不改行为，见第 8 节。

## 3. 专属的东西跟着走

拆开之前，这些设置作用于整个 `PiNet.Agent`：

| 设置 | 谁需要 | 现在在哪 |
|------|--------|---------|
| `AllowUnsafeBlocks` | 只有 `ProcessJob.cs` | `PiNet.AgentTool` |
| `JsonSchema.Net` | 只有 `Registry.cs` | `PiNet.AgentTool` |

以前任何文件都能写 `unsafe`，现在只有工具层可以。**权限跟着需要它的代码走**，范围自然就变小了。

## 4. 为什么 pigo 要复制测试代码，这里不用？

pigo 的 `echoTool`、`execTool` 定义在工具层的测试里，循环层的测试也在用。Go 的 `_test.go` 不能被别的包引用，只好复制一份。

pi-net 的测试从一开始就各自定义了小工具（`ToolExecutorTests` 里有自己的 `ExecTool`，`FauxProviderTests` 里也有一个）。当时看是重复，现在搬家时一行都不用动。

**少量重复，有时比共用更省事**，尤其是在测试里。但上一篇的 `SseFixtures` 有几十行解析逻辑，就值得共用。区别在于：抄一份的代价，和两份慢慢变得不一样的风险，哪个大。

## 5. 编译器拦不住越层

第 30 篇说过，编译器只拦循环，不拦越层。现在可以演示了。在 `PiNet.AgentTool` 里用一下 `CredentialStore`：

| 做法 | 结果 |
|------|------|
| 直接写 | `CS0234`，编译不过 |
| 先在 csproj 里加上对 `PiNet.Provider` 的引用，再写 | **编译通过** |

第二种没有形成环，所以编译器不反对。好在它要改 csproj，审查时一眼就能看到，比以前"随手一行代码就越层"强得多。第 36 篇会加一个测试，自动检查这件事。

## 6. 检查

| 检查 | 结果 |
|------|------|
| 测试数量 | 13 + 208 + 273 + 253 = 747，和之前一样 |
| 完整构建 | 0 警告 |
| 源代码改动 | 15 个文件只改了命名空间；`BatchExecutor.cs` 另外两行改为 `public` |
| 工具包 | 包含 `PiNet.AgentTool.dll`，以及 `JsonSchema.Net` 等依赖 |
| 真实运行 | 打包后的程序连 Gemini，依次使用 `read`、`edit`、`write`、`bash`，文件内容正确 |

第三行对沙箱和密钥脱敏尤其重要：安全相关的代码，搬家时应该能证明逻辑没有动过。

## 7. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 在工具层使用 `CredentialStore` | `CS0234` |
| 2 | 同上，但先加上对 Provider 的引用 | 编译通过（这正是问题） |
| 3 | `BatchExecutor` 改回 `internal` | `CS0122`，`AgentLoop.cs` 编译不过 |
| 4 | 去掉 `AllowUnsafeBlocks` | `CS0227`，`ProcessJob.cs` 编译不过 |

都做过，代码都已恢复。

**实验 5（动手）：** 在 `src/PiNet.Agent/AgentLoop.cs` 里写一个 `unsafe` 方法，编译，看看现在的结果。

## 8. 开放问题

**`bash` 能读到 API key，而且没有脱敏。** 模型执行 `env` 时，key 会作为工具结果发给模型，并写进会话文件（第 28 篇）。这不是拆分造成的，拆分前就是这样；pigo 在这个提交里同样只有脱敏的库，没有接到命令行上。见[第 33.1 篇](0033-1-keep-the-key.md)。

## 9. 自测题

**Q1.** 工具层为什么不应该引用 Provider？

<details><summary>参考答案</summary>

工具只需要参数和文件系统，和哪家模型无关。不引用的话，换 provider 不会影响工具，工具代码也碰不到凭证相关的类型。

</details>

**Q2.** 工具层不引用 Provider，是不是就保证 `bash` 拿不到 API key？

<details><summary>参考答案</summary>

不是。这只是编译时的隔离。`bash` 启动的子进程会继承环境变量，执行 `env` 就能看到。运行时的保护要靠专门的处理，比如不把 key 传给子进程，或者对输出脱敏。

</details>

**Q3.** 把 `AllowUnsafeBlocks` 移到工具层有什么好处？

<details><summary>参考答案</summary>

只有一个文件需要它。移过去之后，其他项目里写 `unsafe` 会直接编译不过，允许的范围和实际需要一致。

</details>

**Q4.** 实验 2 能编译通过，说明了什么？

<details><summary>参考答案</summary>

项目引用只保证没有环，不保证符合设计的分层。哪些引用是允许的，需要另外检查。

</details>

## 10. 掌握标准

- [ ] 能说出工具层的四类代码
- [ ] 能区分"代码隔离"和"安全边界"
- [ ] 能说出什么时候该重复，什么时候该共用
- [ ] 完成实验 2、5
- [ ] 自测题至少答对 3 道

## 11. 下一站预告

第 34 篇对应 pigo `ad12e0f`：把剩下的 10 个文件搬到 `PiNet.Runtime`。
