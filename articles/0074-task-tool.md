# 第 74 篇：把工作交给子 agent

> [路线图](roadmap.md)第 11 组，第 1 部分
> 对应 pigo 提交：285～289，291 的一部分（以最终代码为准）
> 预计学习时间：50 分钟

## 1. 做什么

模型多了一个工具：`task`。它把一部分工作交给另一个 agent。这是用 Gemini 真实运行的画面：

```
→ task Read web/math.js bug
→ task Read api/auth.py bug
  [Read web/math.js bug] read web/math.js
  [Read api/auth.py bug] read api/auth.py
← task [Read web/math.js bug]: The `add` function incorrectly performs subtraction …
← task [Read api/auth.py bug]: The function `login` … is vulnerable to SQL injection …
```

两个子 agent 同时工作，然后主 agent 把两份报告合在一起。（最后两行方括号里的名字，是看到这次结果以后才加的，见第 8 节。）

## 2. 为什么需要子 agent

有两个理由，第二个更重要：

1. **快**。互相没有关系的工作可以同时做。
2. **上下文干净**。为了回答“登录在哪里处理？”，可能要读 20 个文件。自己读，这 20 个文件会一直留在对话里，以后每次请求都要再发一遍。交给子 agent，回来的只有一句话。

代价是：子 agent 不知道前面的对话。所以主 agent 必须在 `prompt` 里写清楚所有内容。

## 3. 子 agent 就是一个工具

第 29 篇已经写了 `SubAgentTool`，但是一直没有接到命令行里。它的核心很简单：

```
task 工具被调用
  → 新的 AgentContext（只有 prompt）
  → 再运行一次 AgentLoop
  → 最后一条消息就是工具的结果
```

主循环不知道有子 agent，它只看到一个比较慢的工具。并行也不需要新代码：第 7 篇的批量执行器本来就会同时运行多个 `Parallel` 工具。

新的 `TaskTool` 只加了三样东西：给模型看的说明、同时工作的数量、以及“这一次运行用什么模型和工具”。

## 4. 子 agent 有什么，没有什么

| | 子 agent | 原因 |
|---|---------|------|
| 模型 | 和主 agent 相同 | |
| 文件、搜索、网页、skill 工具 | 有 | 也遵守 `--allowed-tools` 和 `--disallowed-tools` |
| `task` | **没有** | 否则子 agent 可以再启动子 agent，没有尽头 |
| 后台命令 | **没有** | 子 agent 结束以后，没有人知道这个命令还在运行 |
| 工作目录、日期、`AGENTS.md` | 有 | 见下 |
| 之前的对话 | 没有 | 这正是目的 |

pigo 的子 agent 只收到一段通用的说明，没有工作目录，也没有 `AGENTS.md`。如果项目规定“用 tab 缩进”，主 agent 会遵守，子 agent 不会。pi-net 的子 agent 使用和主 agent 相同的后半部分，只换掉开头一段。

> 不给一个工具时，说明里也不要提到它。子 agent 的 `bash` 说明和参数里，没有“后台”这个词。

## 5. 一个包装，解决三个问题

子 agent 运行时，外面需要知道三件事：

1. 进度：它在做什么？
2. 询问：它要执行命令，谁来问用户？
3. 统计：它用了多少 token？

pigo 为进度加了一种新事件，内容是 `Reading`、`Editing` 这样的词，并通过 `context.Context` 把发送函数传进工具。询问和统计没有做：**在 pigo 里，子 agent 执行 `bash` 不会问用户**，即使主 agent 会问。

pi-net 只做了一件事：把子 agent 的事件原样交给外面，放在一个包装里。

```csharp
public sealed record SubAgentProgress(AgentEvent Event);

onUpdate?.Invoke(new AgentToolResult([]) { Details = new SubAgentProgress(ev) });
```

`onUpdate` 是第 5 篇就有的工具进度回调，它的事件里已经有工具调用的 id。于是每个使用者自己拆开包装，取需要的部分：

| 使用者 | 代码 |
|-------|------|
| 界面 | 看到 `ToolExecutionStartEvent`，显示这个调用 |
| 界面 | 看到 `ToolApprovalEvent`，像平时一样询问，并说明是哪个子 agent |
| `RunStats` | `Apply(of.Event)`，和自己的事件一样相加 |
| `stream-json` | 放在 `"event"` 里 |

为什么不直接把事件放进主流，不要包装？因为界面看到 `TurnEndEvent`，会以为主 agent 的这一轮结束了。包装说明了“这是别人的事”。

正在增长的文字（`MessageUpdateEvent`）不转发：每个字都有一次，但是没有人使用。

## 6. 等一下，流还不存在

询问的检查函数要把问题发到子 agent 的流上。但是：

- 启动运行，需要配置；
- 配置里有检查函数；
- 检查函数需要流；
- 流在启动以后才有。

这是一个圆。`TaskCompletionSource` 可以打开它：

```csharp
var started = new TaskCompletionSource<LoopEventStream>(...);
var config = spec.NewRunConfig(async (ev, ct) => await (await started.Task).EmitAsync(ev, ct));
var stream = AgentLoop.Start(context, config, cancellationToken);
started.SetResult(stream);
```

它是“以后会有的值”。检查函数先等这个值，等到了再发。

## 7. 同时工作带来的问题

### 太多请求

5 个子 agent 就是 5 倍的请求。`SemaphoreSlim` 限制同时工作的数量，默认 4 个，其他的排队：

```csharp
await _places.WaitAsync(cancellationToken);
try { ... } finally { _places.Release(); }
```

`WaitAsync` 在 `try` **外面**：如果等待时被取消，就没有拿到位置，也不能归还。

这个数量可以用 `PINET_MAX_SUBAGENTS` 修改（1～16）。写错时 pinet 不启动；pigo 会悄悄地用 4。

### 同一个文件

`edit` 的步骤是：读取整个文件 → 替换 → 写回整个文件。两个子 agent 同时修改一个文件的不同位置：

```
A 读取 ─────────── A 写回
     B 读取 ─────────── B 写回   ← A 的修改没有了
```

两个人都收到“成功”。以前不会发生，因为 `edit` 是 `Sequential`。但是这个规则只管**一个 agent 的一批调用**，不管两个 agent 之间。

现在 `edit` 和 `write` 共用一把锁。它们只需要几毫秒，所以一把锁就够了，不需要每个文件一把。

锁不能解决所有问题：A 把函数改了名字，B 还在用旧的名字。所以工具说明里要求模型：不要让两个子 agent 修改同一个文件。

### 一个 `todo`，全部排队

第 7 篇的规则是：一批调用里有一个串行工具，整批都串行。模型很喜欢在一条消息里同时更新任务列表和启动子 agent。那样子 agent 就会一个接一个地工作。

`todo` 原来是串行的，理由是“两个列表时，后一个有效”。但是执行顺序和结果顺序是两件事：结果永远按调用的顺序排列。所以 `todo` 可以并行，后一个仍然有效。

## 8. 界面

每个子 agent 的调用占一行。REPL 的每一行前面有任务的名字，因为几个子 agent 的行会混在一起。报告那一行一开始只写了 `← task:`。真实运行时出现了两行一样的开头，分不清是谁的，所以也加上了名字。

TUI 里，信息显示在调用的下面，并且原地更新：

```
⚙ task Read api/auth.py bug
  2 tool calls · read api/auth.py
```

结束以后只留下 `2 tool calls`。

子 agent 需要确认时，问题里会说明是谁：

```
allow bash?
(sub-agent: Review folder api)
git status
```

## 9. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 子 agent 执行命令、写文件 | 不询问 | 和主 agent 一样询问 |
| 结果里的 key | 不处理 | 替换成 `[REDACTED:…]` |
| 工作目录、`AGENTS.md` | 不知道 | 知道 |
| 进度 | `Reading`、`Editing` | 完整的调用，例如 `read api/auth.py` |
| token | 按字数估计，只显示不相加 | 服务商给的数字，计入 `/status` |
| 两个子 agent 改同一个文件 | 可能丢失修改 | 都保留 |
| 和 `todo` 一起调用 | 一个接一个 | 同时 |
| `PIGO_MAX_SUBAGENTS` 写错 | 用 4 | 报错 |
| 使用说明 | 系统提示词和工具说明各写一次 | 只在工具说明里 |
| `-p` 的进度 | 写到 stderr | 只在 `stream-json` 里 |

`/rewind` 也包括子 agent 写的文件：它们使用同一个文件历史。

## 10. 没有做的

- **单独的进程**（pigo 61、78）：下一部分。
- **可以展开的面板**（pigo 290）：下一部分再决定。
- **`-p` 输出文字时的进度**：`-p` 现在不显示任何工具调用，只为子 agent 破例不合理。
- **保存子 agent 的对话**：会话文件里只有报告。
- **每个子 agent 用不同的模型**：可以省钱，但是 pigo 也没有，先看看有没有需要。

## 11. 测试

| 测试 | 检查什么 |
|------|---------|
| `ReportsComeBackInTheOrderOfTheCalls` | 第一个必须等第二个，所以只有真正并行才能通过；统计包括子 agent |
| `OnlySoManyWorkAtOnceOverAllRuns` | 数量限制在多次运行之间也有效 |
| `AFailureGivesThePlaceBackAndWaitingCanBeCancelled` | 失败后归还位置，等待可以取消 |
| `WhatTheSubAgentEmitsReachesTheParent` | 第 6 节 |
| `EditsOfSubAgentsSideBySideAreAllKept` | 40 个编辑同时改一个文件，一个都不能丢 |
| `ASubAgentKnowsTheFolderButNothingOfTheConversation` | 对着一个本地服务器运行整个命令，检查真正发出的请求 |
| `ASubAgentAsksToo` | 允许和拒绝 |
| `RewindTakesBackWhatASubAgentWrote` | 文件历史 |
| `TheCallShowsWhatItsSubAgentDoes` | 界面上的进度 |

一共 1801 个测试，全部通过。

**破坏实验**：改坏 49 处，发现 44 处（其中两处是不归还锁，测试会一直等下去）。没有发现的五处：

- 子 agent 的工作目录传错、数量设置没有传给工具、子 agent 没有收到 skill 列表：都是“接线”的错误。三处都加了测试。
- 界面不忘记用过的 id：有的服务商会重复使用 id，这时 `read` 的结果会显示成子 agent 的报告。加了测试。
- 运行中断时清空记录：没有作用，因为下次使用同一个 id 时会重新记录。删除了这一行。

**真实验证**（Gemini 免费额度）：

- 两个子 agent 同时读两个文件，都正确，一共 6 次请求。
- 子 agent 想执行 `git status`，pinet 询问了；拒绝以后，它仍然完成了报告。
- 三个子 agent 检查三个文件夹：确实同时工作，但是大约 16 秒里用了 20 多次请求，超过了免费的每分钟 15 次，全部失败。

最后一个结果很有用。Gemini 的 429 没有 `Retry-After` 头，pi-net 只等很短的时间就再试，两次以后放弃。这个问题以前就有，子 agent 让它容易出现。使用免费额度时，请设置 `PINET_MAX_SUBAGENTS=1`，并只交出小任务。

## 12. 动手实验

**实验 1**：让 pinet 用两个子 agent 同时阅读两个文件夹。运行 `/status`，看看一共用了多少请求。

**实验 2**：把 `EditTool` 里的 `WaitAsync` 一行和对应的 `Release` 去掉，运行 `EditsOfSubAgentsSideBySideAreAllKept`。看看少了哪些行。

**实验 3**：把 `TodoTool.ExecutionMode` 改回 `Sequential`，让模型在一条消息里更新列表并启动两个子 agent。观察 REPL 里各行的顺序。

## 13. 自测题

**Q1.** 子 agent 除了快，还有什么好处？

<details><summary>参考答案</summary>

中间读到的内容留在子 agent 的上下文里，主对话只收到报告。主对话的上下文更小，以后每次请求也更便宜。

</details>

**Q2.** 为什么转发事件时要加一个包装？

<details><summary>参考答案</summary>

使用者要能分清是谁的事件。例如没有包装的 `TurnEndEvent` 会让界面以为主 agent 的这一轮结束了。包装加上工具调用的 id，还能说明是哪一个子 agent。

</details>

**Q3.** `edit` 已经是 `Sequential`，为什么还需要锁？

<details><summary>参考答案</summary>

`Sequential` 只管一个 agent 的一批调用。两个子 agent 有各自的循环和各自的批次，它们的 `edit` 可以同时执行。

</details>

**Q4.** 一批里有一个 `todo` 和三个 `task`。`todo` 是 `Sequential` 时会怎样？改成 `Parallel` 以后，两个列表里为什么还是后一个有效？

<details><summary>参考答案</summary>

整批变成串行，三个子 agent 一个接一个地工作。改成并行以后，执行的先后不确定，但是结果按调用的顺序排列，模型和提醒都从结果里读取列表，所以最后一个仍然有效。

</details>

**Q5.** `await _places.WaitAsync(ct)` 为什么写在 `try` 的外面？

<details><summary>参考答案</summary>

如果写在里面，等待时被取消，`finally` 会归还一个没有拿到的位置。这样同时工作的数量会超过限制，或者抛出 `SemaphoreFullException`。

</details>

## 14. 掌握标准

- [ ] 能说出子 agent 的两个好处和一个代价
- [ ] 能画出子 agent 的事件怎样到达界面
- [ ] 能解释“丢失的修改”是怎样发生的
- [ ] 能区分“执行方式”和“结果顺序”
- [ ] 完成实验 1、2

## 15. 下一站预告

第 2 部分：子 agent 在单独的进程里运行。两个进程怎样对话（JSON-RPC），以及什么时候值得这样做。
