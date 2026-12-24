# 第 75 篇：两个进程怎样对话

> [路线图](roadmap.md)第 11 组，第 2 部分（完）
> 对应 pigo 提交：61、78、290、291，以及 #568 的环境变量清理（以最终代码为准）
> 预计学习时间：50 分钟

## 1. 做什么

这一篇有两个新的类，都在 `PiNet.AgentTool` 里：

- `JsonRpcClient`：启动另一个程序，通过标准输入和标准输出与它对话。
- `ChildEnvironment`：启动别人的程序之前，去掉环境变量里的密钥。

**现在的 pinet 还没有使用它们。** 第 16 组的插件会使用。MCP 服务器也用同样的方式对话，所以学会以后，你也能看懂 MCP。

## 2. 为什么子 agent 不用单独的进程

原来的计划是让子 agent 在单独的进程里运行。看了 pigo 的代码以后，我们改变了计划：

- pigo 写了这个模式，但是**只有测试在使用**。没有命令、参数或设置可以打开它。
- 后来 pigo 默认清理子进程的环境变量，API key 也一起去掉了。我们启动过一个没有 key 的 pigo 子进程，回答是 `missing API key`。因为没有人使用，所以没有人发现。

如果 pi-net 要真正做到，第 74 篇的每一项都要跨进程再做一遍：

| | 同一个进程 | 单独的进程 |
|---|-----------|-----------|
| 询问用户 | 转发一个事件 | 子进程发请求，等父进程回答 |
| 进度、统计 | 转发一个事件 | 把每个事件变成 JSON，再变回来 |
| `/rewind` | 同一个文件历史 | 子进程要报告每次修改 |
| `edit` 的锁 | 一个 `SemaphoreSlim` | 操作系统的锁 |
| key | 已经在内存里 | 要安全地传过去 |

得到的好处是：一个子 agent 崩溃，pinet 不会崩溃。但是子 agent 运行的是**我们自己的代码**，工具的异常已经变成了错误结果。

什么时候值得用单独的进程？**运行别人的代码时**，例如插件：它可能崩溃、占用内存、用别的语言写。

> 有代码不等于有功能。问一句“谁在调用它？”，常常比仔细阅读它更有用。

## 3. JSON-RPC 是什么

每一行是一个 JSON。一共只有三种消息：

```
→ {"jsonrpc":"2.0","id":1,"method":"echo","params":"hi"}     请求：有 id，要回答
← {"jsonrpc":"2.0","id":1,"result":"hi"}                     回答：同一个 id
→ {"jsonrpc":"2.0","method":"log","params":"…"}              通知：没有 id，不回答
```

出错时，回答里不是 `result`，而是 `"error":{"code":-32601,"message":"method not found"}`。

为什么需要 `id`？因为可以同时发出很多请求，回答的顺序可以不同。客户端用一个字典记住谁在等：

```csharp
Dictionary<long, TaskCompletionSource<JsonElement>> _waiting
```

收到回答，按 `id` 找到对应的 `TaskCompletionSource`，让那一个调用继续。第 74 篇用过它：“以后会有的值”。

## 4. 三个真实的问题

我们先在 pigo 的副本里做了三个实验。

### 对方也会提问

JSON-RPC 是双向的。例如 MCP 服务器会发 `ping`，看看你还在不在：

```
→ {"id":1,"method":"ask"}
← {"id":1,"method":"ping"}      服务器自己的第 1 个问题
← {"id":1,"result":"the answer"}
```

双方各自从 1 开始编号，所以两个 `1` 没有关系。pigo 只看 `id`，把问题当成了回答：调用返回 `null`，**没有错误**，真正的答案被丢掉。

pi-net 先看有没有 `method`。有 `method` 的一定不是回答。它还会回答对方“没有这个方法”，否则对方会一直等。

### 对方崩溃了

| | 错误信息 |
|---|---------|
| pigo | `reader stopped: EOF` |
| pi-net | `"server.exe" has ended with code 3: config file missing` |

原因在标准错误（stderr）里。pi-net 一直读它，只保留最后 2000 个字符。即使不想显示，也**必须读**：管道满了以后，对方会停在写的地方。

### 对方不读输入

管道的容量很小。对方不读，写的一方就会停住。实验里我们发送 1 MB，并设置 0.5 秒后取消：pigo 等了 20 秒，直到对方结束。

直接的办法是取消写入。但是写到一半时取消，管道里就留下半条消息，后面的消息都读不懂了。

pi-net 的办法是：调用者不写，只把消息放进队列，由一个专门的任务来写。

```
调用者 A ─┐
调用者 B ─┼→ Channel → 写的任务 → 标准输入
调用者 C ─┘
```

取消时，调用者只是不再等待。消息总是完整的，多个调用者的内容也不会混在一起，所以不需要写的锁。

## 5. 怎样结束对方

顺序是：

1. 关闭它的标准输入。这是约定的信号，表示“没有更多内容了”，正常的程序会自己结束。
2. 等 2 秒。
3. 还没有结束，就强制结束，包括它启动的其他程序。

在 Windows 上，第 3 步在程序已经结束时也有用：它自己走了，它启动的程序可能还在。

pinet 自己崩溃时，Windows 会结束这些程序（第 67 篇的 `ProcessJob`）。

## 6. 不给别人的程序看密钥

子进程默认会得到你所有的环境变量。插件不需要你的 AWS 密钥。

`ChildEnvironment` 去掉看起来像密钥的变量：

- 名字包含 `TOKEN`、`SECRET`、`PASSWORD`、`CREDENTIAL` 等；
- 名字以 `_KEY`、`_AUTH`、`_PASS`、`_PAT` 等结尾；
- 值是带密码的地址，例如 `postgres://app:密码@db`；
- `PINET_` 开头的变量。

pigo 只看名字，而且没有 `OPENAI_KEY`、`GITHUB_PAT`、`DB_PASS` 和 `DATABASE_URL`。

猜错了怎么办？这里宁可多去掉。程序需要的变量，可以按名字单独给它。少去掉一个，密钥就泄漏了；多去掉一个，程序会报错，你能看到。

那么 `bash` 工具为什么不这样做？因为 `git push`、`gh` 和 `aws` 需要这些变量，那是你自己的命令，而且执行前会问你。`bash` 只去掉模型的 key。

## 7. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 对方的提问 | 当成回答 | 回答“没有这个方法” |
| 对方崩溃 | `EOF` | 退出码和错误输出 |
| 对方不读输入 | 取消也没有用 | 马上返回 |
| 结束时 | 只结束这一个程序 | 包括它启动的程序 |
| 一行太长（16 MB） | `token too long` | 说明原因 |
| 带密码的地址 | 保留 | 去掉 |
| 子 agent 的单独进程 | 有，但是没有人能打开 | 没有 |

## 8. 没有做的

- **子 agent 的进程隔离**（78）：见第 2 节。
- **可以展开的子 agent 面板**（290）：第 74 篇的一行进度已经说明了它在做什么；报告就是结果，可以用 Ctrl+O 展开。
- **输入历史**（291 的另一半）：第 57 篇已经有了。
- **处理对方的通知**：现在丢掉。第 16 组知道插件要通知什么时再做。
- **启动 `npx` 这样的 `.cmd` 文件**：在 Windows 上，它们不是真正的程序，参数的转义有安全问题。插件需要时再仔细做。

## 9. 怎样测试另一个进程

测试需要一个真正的程序，它要会回答、崩溃、不读输入、不肯结束。

办法是：**测试项目自己就是这个程序**。它有自己的 `Main`：

```csharp
public static int Main(string[] args) => args[0] switch { "serve" => …, "crash" => …, "deaf" => … }
```

`dotnet test` 不使用这个 `Main`，而测试里会启动 `PiNet.AgentTool.Tests.exe serve`。Go 里常用 `TestMain` 做同样的事。

这个程序用手写的字符串组成 JSON，不使用 `JsonRpcClient` 的代码。如果两边用同一段代码，同一个错误会互相抵消，测试就看不到。

| 测试 | 检查什么 |
|------|---------|
| `ManyCallsAtOnceEachGetTheirOwnReply` | 顺序相反的回答；200 个同时的请求 |
| `AQuestionOfTheProgramIsNotTakenForItsReply` | 第 4 节 |
| `WhatIsNoReplyIsPassedOver` | 不是 JSON 的行、通知、别人的编号 |
| `AProgramThatEndsSaysWhyToEveryCall` | 退出码、错误输出的结尾，以后的调用 |
| `ACancelledCallReturnsAtOnceAndDisturbsNoOther` | 迟到的回答 |
| `AProgramThatDoesNotReadHoldsNobodyUp` | 第 4 节 |
| `DisposeEndsTheProgramAndWhatItHasStarted` | 不肯结束的程序和它的子进程 |
| `TheProgramInheritsNoSecretsButGetsWhatItIsGiven` | 在真正的子进程里查看环境变量 |

一共 1841 个测试，全部通过。

**破坏实验**：改坏 38 处，第一次只发现 28 处。这一次测试比代码更需要修改：

- **5 处是测试不够**，都补上了。例如去掉“等对方自己结束”，测试仍然通过：程序确实结束了，但它是被强制结束的。现在的测试程序在结束前会写一个文件，文件里没有内容就说明没有给它时间。
- **3 处是代码多余**，删除了。例如 `FlushAsync`：这个流没有缓冲，写入就是发送。
- **2 处没有办法发现**。一处只防止一个没有人看的异常；另一处在 Windows 上由 `ProcessJob` 完成同样的事，这行代码是为 Linux 和 macOS 写的。

**真实验证**：用 `JsonRpcClient` 启动 Go 写的 pigo，同时发出三个请求。三个回答都对应正确：“没有这个方法”、“缺少参数”，以及 `missing API key`。最后一个说明环境变量确实清理了：启动时设置过一个假的 key。

## 10. 动手实验

**实验 1**：在 `Receive` 里，把检查 `method` 的部分移到最后，运行 `AQuestionOfTheProgramIsNotTakenForItsReply`。结果是什么？

**实验 2**：不使用队列，在 `CallAsync` 里直接写入标准输入。哪个测试会失败？

**实验 3**：在 PowerShell 里直接和 pigo 说话：

```powershell
'{"jsonrpc":"2.0","id":7,"method":"ping"}' | pigo --subagent-rpc
```

## 11. 自测题

**Q1.** 请求里的 `id` 有什么用？

<details><summary>参考答案</summary>

可以同时发出多个请求，回答的顺序可以不同。`id` 说明这是哪个请求的回答。没有 `id` 的消息是通知，不需要回答。

</details>

**Q2.** 收到 `{"id":1,"method":"ping"}`，而你的 1 号请求正在等待回答。应该怎么做？

<details><summary>参考答案</summary>

这是对方的提问，不是回答，因为它有 `method`。双方各自编号，所以号码相同没有意义。应该回答对方（至少回答“没有这个方法”），自己的 1 号请求继续等。

</details>

**Q3.** 为什么不能简单地取消一次写入？

<details><summary>参考答案</summary>

写入可能已经完成了一半。管道里留下半条消息，后面的内容会接在它后面，对方就都读不懂了。所以由一个任务负责完整地写，调用者只取消自己的等待。

</details>

**Q4.** 不想显示对方的 stderr，可以不读吗？

<details><summary>参考答案</summary>

不可以。如果重定向了却不读，管道满了以后，对方会停在写 stderr 的地方，看起来像是死了。

</details>

**Q5.** 为什么 `bash` 可以看到 `GITHUB_TOKEN`，插件不可以？

<details><summary>参考答案</summary>

`bash` 执行的是用户自己的命令，`git`、`gh` 需要这个变量，而且执行前会询问。插件是别人的代码，它需要什么应该明确地给它。

</details>

## 12. 掌握标准

- [ ] 能写出一个请求、一个回答和一个通知
- [ ] 能解释为什么用队列而不是直接写
- [ ] 能说出结束一个子进程的三步
- [ ] 能判断什么时候值得使用单独的进程
- [ ] 完成实验 1、2

## 13. 下一站预告

第 11 组完成。第 12 组是 **Hooks**：在工具执行之前和之后，运行你自己的脚本。
