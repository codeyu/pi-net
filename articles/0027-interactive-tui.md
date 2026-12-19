# 第 27 篇：交互式 TUI

> 对应 pigo 提交：`a2f2573` Add interactive TUI with bubbletea v2 (#41) (#71)
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat a2f2573
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/tui/state.go` | `src/PiNet.Cli/Tui/TuiState.cs` | 纯状态机：transcript、run、steering、Ctrl+C |
| `internal/tui/model.go` | `src/PiNet.Cli/Tui/TuiApp.cs` | 界面：按键 → 状态，状态 → 屏幕 |
| `cmd/pigo/main.go`（TUI 分支） | `src/PiNet.Cli/Interactive.cs` + `Cli.cs` | 不带 prompt 且是终端时进入 TUI |
| `internal/agent/loop.go` 导出 `StartRun` | `AgentRunner.StartRun/ContinueRun` | 让 CLI 能在库外启动循环 |
| `internal/tui/state_test.go` | `TuiStateTests.cs` | 10 个移植 + 11 个新增 |
| — | `TuiAppTests.cs` | 13 个：用虚拟终端测整个界面 |
| — | `CliTests.cs` | 3 个：什么时候进入 TUI |
| `docs/issue#0041.html` | `docs/issue-0041.html` | 实现笔记 |

到这一篇为止，`pinet` 只能 `-p "..."` 跑一次就退出。现在直接敲 `pinet`，会进入一个全屏界面：输入问题，看 agent 一边流式输出一边调用工具，跑的过程中还能继续打字"插话"（steering），Ctrl+C 打断，再按一次退出。

## 2. TUI 和行式 REPL

| | 行式 REPL | 全屏 TUI |
|-|----------|---------|
| 输出 | 一行一行往下打印，终端自己滚动 | 程序接管整个屏幕，每一帧重画 |
| 输入 | `Console.ReadLine()`，等用户敲回车 | 每个按键都是一个事件 |
| 跑的时候能打字吗 | 不能，ReadLine 和输出抢同一个终端 | 能，输入框和输出区各占一块 |
| 例子 | `python`、`node` | `vim`、`htop`、`lazygit` |

pigo 的历史是：第 27 篇先做 TUI，第 53 篇换成行式 REPL，第 229 篇起 TUI 又回来了，最后两种都保留（`--no-tui` 或输出被重定向时用 REPL）。

## 3. 选库：bubbletea ↔ Tuinet

pigo 用 [bubbletea](https://github.com/charmbracelet/bubbletea)，它是 Elm 架构：

```go
type Model interface {
    Init() Cmd
    Update(Msg) (Model, Cmd)   // 事件 → 新状态
    View() string              // 状态 → 字符串
}
```

.NET 这边用 [Tuinet](https://github.com/lmaslanka/tuinet)（NuGet `Tuinet` 0.1.0，Apache-2.0）。它是**立即模式**（immediate mode）：每一帧把整个屏幕画一遍，没有控件树要同步。

```csharp
public interface IApp
{
    bool Handle(Event ev, long nowMs);       // 事件 → 改状态；返回 false 退出
    void Render(CellBuffer buffer, long nowMs); // 状态 → 屏幕格子
    bool IsAnimating { get; }
    long NextDueMs { get; }
}
```

| bubbletea | Tuinet | 说明 |
|-----------|--------|------|
| `Update(msg)` | `Handle(ev, now)` | 处理一个事件 |
| `View() string` | `Render(CellBuffer, now)` | 画一帧；Tuinet 直接写格子，不拼字符串 |
| `tea.Quit` | `Handle` 返回 `false` | 退出 |
| `p.Send(msg)` | `terminal.Post(msg)` | 别的线程把消息送进 UI 线程（线程安全） |
| `textinput` 组件 | `TextInputState` + `TextInput` | 输入框，支持中文、光标移动 |
| `teatest` | `Tuinet.Testing.TestTerminal` | 内存里的假终端，测试用 |

为什么不用微软的库：`System.CommandLine` 只管参数解析，`Spectre.Console` 擅长漂亮的输出但不适合全屏交互，`Terminal.Gui` 是控件树（保留模式），和 bubbletea 的思路差得远。Tuinet 的 `Handle/Render` 和 `Update/View` 几乎一一对应，最适合对照学习。

风险：Tuinet 是 0.x，API 还可能变；它的 README 写着 Windows "not yet tested"，但我们在 Windows Terminal 里试过，中文输入法也正常。

## 4. 架构：状态机和界面分开

pigo 把逻辑拆成两层，pi-net 照搬：

```text
按键 ──► TuiApp.Handle ──► TuiState.Submit / PressCtrlC
                                     │
                     StartRun（后台 Task 读事件流）
                                     │ terminal.Post(AgentEventMessage)
                                     ▼
         TuiApp.Handle(Message) ──► TuiState.ApplyEvent / FinishRun
                                     │
                         TuiApp.Render ◄── 每一帧读 TuiState
```

`TuiState` 不知道终端存在，只有普通方法，所以可以直接单元测试（pigo 的 10 个测试都在这一层）。`TuiApp` 只做翻译：按键变成方法调用，状态变成屏幕。

### 4.1 为什么要 Post，不能在后台线程直接改状态

agent 循环在后台跑，事件一个个出来。如果后台线程直接改 `TuiState.Transcript`，UI 线程同时在 `Render` 里遍历它，就是数据竞争，可能抛 `InvalidOperationException: Collection was modified`。

所以后台线程只做一件事：把事件包成消息 `Post` 出去。Tuinet 把消息排进事件队列，在 UI 线程上调用 `Handle`。**状态只在 UI 线程上改**，这和 bubbletea 的 `p.Send` 是同一个设计。

```csharp
Drain = Task.Run(async () =>
{
    Exception? error = null;
    try
    {
        await foreach (var ev in stream.Events(CancellationToken.None))
        {
            post(new AgentEventMessage(runId, ev));
        }
        await stream.ResultAsync();
    }
    catch (Exception e) { error = e; }
    post(new RunDoneMessage(runId, error));
});
```

### 4.2 RunId：丢掉过期事件

用户 Ctrl+C 打断 run 1，马上又提交 run 2。run 1 的后台任务可能还有几个事件在路上，它们到达时不能写进 run 2 的输出里。

每次提交 `RunId++`，消息里带着自己的 runId，`ApplyEvent` 和 `FinishRun` 看到旧的 runId 直接丢弃。`FinishRun` 尤其重要：迟到的 run 1 完成消息如果把 `Running` 设成 false，run 2 还在跑，界面却显示空闲了。

### 4.3 Steering：跑的时候插话

run 进行中按回车，输入不会开新的 run，而是放进 steering 队列。循环每执行完一轮工具后调用 `GetSteeringMessages`，把队列里的话作为新的 user 消息发给模型（第 9 篇的机制）。

```csharp
GetSteeringMessages = _ => ValueTask.FromResult<IReadOnlyList<Message>>(
    [.. steering().Select(text => new UserMessage([new TextContent(text)]))]),
```

注意：`Submit` 在 UI 线程往队列里加，`DrainSteering` 在循环的线程里取，是**两个线程**访问同一个 `List<string>`。pigo 这里是个数据竞争（Go 的 slice 没加锁），pi-net 用 C# 13 的 `Lock` 保护。

### 4.4 两段式 Ctrl+C

| 状态 | 按 Ctrl+C |
|------|----------|
| 正在跑 | 打断：取消 run 的 `CancellationTokenSource`，输出 `^C interrupt` |
| 空闲，没有待确认 | 提示"press Ctrl+C again to quit" |
| 空闲，已经按过一次 | 退出 |
| 两次之间按了别的键 | 取消待确认 |

防止误按一次就把整个会话关掉。

## 5. 和 pigo 的差异

| | pigo a2f2573 | pi-net |
|-|--------------|--------|
| 输入框 | 自己拼字符串，退格按**字节**删，默认分支只接收单个 ASCII 字符，**中文打不进去** | `TextInputState`：按字符删，支持中文和光标 |
| steering 队列 | 无锁，数据竞争 | `Lock` |
| 长输出 | 没有滚动，超出屏幕的部分看不见 | 永远显示最新的那部分（自动滚到底） |
| 粘贴 | 无 | 开 bracketed paste，换行变空格 |
| provider 错误 | 不显示，界面直接回到空闲（pigo 第 349 个提交才修） | 显示为 `· error: ...`（见下） |

**照搬的行为**：每个 prompt 都用一个全新的 `AgentContext`，模型不记得上一个问题。这是 pigo 当时的行为，`EveryPromptStartsAFreshContext` 把它固定下来，以后 pigo 加记忆时再跟着改。

### 修了一个 pigo 也有的 bug：错误被吞掉了

不带 API key 跑 `pinet`，输入问题后界面"running"一闪就回到空闲，什么都没显示。

原因：之前定下的约定（FR-13），provider 和传输层的失败**不会让事件流抛异常**，而是作为一条 `StopReason = "error"` 的 assistant 消息走 `turn_end`。headless 模式处理了这件事（看最后一条消息的 stop reason，第 24.1 篇），TUI 却只在 `FinishRun(error)` 里显示异常，而这里根本没有异常。

**pigo 在这个提交里有一模一样的问题**，可以自己对照：

```bash
git -C C:/github/pigo show a2f2573:internal/agent/transport.go | sed -n 185,200p   # 失败变成 StopReasonError 消息
git -C C:/github/pigo show a2f2573:internal/agent/loop.go | sed -n 178,182p        # 只发 TurnEndEvent，正常结束
git -C C:/github/pigo show a2f2573:internal/tui/state.go | sed -n 146,158p         # turn_end 不看 stop reason
```

pigo 后来分两次修掉：

| pigo 提交 | 序号 | 修了什么 |
|-----------|------|---------|
| `7a5c87c` fix(repl): surface provider errors and empty responses in interactive loop | 第 340 个 | 行式 REPL |
| `15c7c6d` feat(tui): /status and /session slash commands, turn-error surfacing | 第 349 个 | TUI |

pi-net 在本篇就提前修了（按复刻规则，.NET 版的 bug 修复不用等 pigo）：`ApplyEvent` 处理 `turn_end` 时，`StopReason` 是 `error` 或 `aborted` 就加一行 `error: <ErrorMessage>`，没有消息时退回显示 stop reason。这和 pigo `15c7c6d` 的做法一致。`15c7c6d` 还会在"正常结束但什么都没返回"时提示 `note: empty response`，这部分等对照到那个提交时再做。

`ProviderConfigFailureAppearsInTranscript` 用真实的 `Providers.OpenRouter` 和空的凭据库验证：屏幕上出现 `· error: openrouter: missing API key`。

教训：**同一个约定，每个消费者都要处理一遍**。headless 处理过的情况，换个入口（TUI、REPL）就又漏了，pigo 也是一个入口一个入口补上的。

## 6. CLI 怎么决定进不进 TUI

```csharp
// Program.cs
return await CliApp.RunAsync(args, ..., interactive: Console.IsOutputRedirected ? null : Interactive.Run);
```

| 情况 | 结果 |
|------|------|
| 有 `-p` | headless，和以前一样 |
| 没 prompt，stdout 是终端 | TUI |
| 没 prompt，stdout 被重定向（管道、CI） | 用法错误，退出码 2 |

`interactive` 作为参数传进去，而不是在 `CliApp` 里直接判断 `Console.IsOutputRedirected`：测试里传一个假的委托，就能检查 CLI 解析出的模型、provider、工具、系统提示对不对，不用真的打开终端。AGENTS.md 读不了时，TUI 不启动，退出码 1（和 headless 一致）。

## 7. 测试

```bash
dotnet test
```

648 个测试全部通过（第 26 篇的 611 个 + 本篇 37 个）。

| 测试 | 验证什么 |
|------|---------|
| `SubmitStartsRunWhenIdle` / `SubmitWhileRunningQueuesSteering` / `SubmitIgnoresEmptyInput` / `StaleRunIdEventsDropped` / `StreamingAssistantUpsert` / `TwoPhaseCtrlCQuitWhenIdle` / `CtrlCDisarmedByOtherKey` / `CtrlCInterruptsRun` / `FinishRunClearsRunning` / `FenceBufferClosesDanglingFence` | 移植自 pigo |
| `SteeringQueueIsSafeAcrossThreads` | 20 万次提交和取出并发，一条不丢 |
| `TextOnlyTurnEndFinalizesTheEntry` / `SecondTurnStartsANewAssistantEntry` | 每轮的文字是独立的一条 |
| `ErrorTurnEndAddsASystemLine` 等 | 错误显示 |
| `TypingAndEnterRunsTheAgentAndShowsTheAnswer` | 虚拟终端 + 真实循环 + FauxProvider |
| `CjkInputCanBeTypedAndEdited` | 输入"你好吗"、退格，模型收到"你好" |
| `CtrlCDuringARunCancelsTheProvider` | 取消真的传到 provider |
| `SteeringTypedDuringARunReachesTheNextTurn` | 插话出现在第 2 轮的请求里 |
| `ALongTranscriptShowsItsNewestLines` | 自动滚到底 |
| `NoPromptOnATerminalStartsTheTui` 等 3 个 | CLI 分支 |

### 怎么测一个全屏程序

`Tuinet.Testing.TestTerminal` 是内存里的终端：`Press("hello\n")` 模拟按键，`Text` 读出屏幕上的字。

难点是 agent 在后台线程跑，事件什么时候到不确定。测试里不用真的 `terminal.Post`，而是把消息先存进 `ConcurrentQueue`，等后台任务 `Drain` 结束后再按顺序灌进假终端：

```csharp
public async Task Settle()
{
    await App.Drain.WaitAsync(TimeSpan.FromSeconds(10));
    while (_posted.TryDequeue(out var message))
    {
        Term.Post(message);
    }
}
```

这样每次运行，屏幕上出现的顺序都一样，测试不会时好时坏。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 去掉 RunId 检查 | `StaleRunIdEventsDropped` 失败 |
| 2 | 跑的时候回车也开新 run | 3 个测试失败 |
| 3 | 跑的时候 Ctrl+C 直接退出 | 3 个测试失败 |
| 4 | `turn_end` 不结束当前条目 | `TextOnlyTurnEndFinalizesTheEntry` 失败 |
| 5 | Ctrl+C 不取消 | `CtrlCDuringARunCancelsTheProvider` 失败 |
| 6 | 不自动滚到底 | `ALongTranscriptShowsItsNewestLines` 失败 |
| 7 | 后台只读第一个事件就退出 | 9 个测试失败 |
| 8 | steering 不接到循环 | `SteeringTypedDuringARunReachesTheNextTurn` 失败 |
| 9 | steering 队列去掉锁 | `SteeringQueueIsSafeAcrossThreads` 失败（连跑 3 次都失败） |

都做过，代码都已恢复。

做实验时发现了两个**测试本身**的问题，值得记下来：

- 实验 4、9 一开始没被抓到。实验 4 原来的测试每轮后面都有工具调用，工具那几行顺带把"当前条目"结束了；补了一个纯文字的用例。实验 9 原来只并发 2000 次，而且取的一方每次都 `Task.Yield`，几乎碰不到竞争；改成 20 万次、不让出 CPU 地空转。
- 实验 7 一开始让整个测试进程卡住。后台不读事件，循环卡在发出下一个事件，永远不调用 provider；Ctrl+C 测试里 `while (provider.CallCount == 0)` 就成了死循环。**测试里的每个等待都要有超时**，否则一个 bug 会变成"CI 卡了一小时"。

**实验 10（动手）：** 在真实终端里运行（换成你自己的 key，不要写进文件）：

```powershell
$env:OPENROUTER_API_KEY = "<你的 key>"; dotnet run --project src/PiNet.Cli
```

1. 问一个需要读文件的问题，看工具调用一行行出现。
2. 在它调用工具时输入"顺便看一下 README"并回车，看下一轮有没有理会。
3. 跑的时候按 Ctrl+C，再连按两次退出，确认终端恢复原样。
4. 不设 key 再跑一次，确认看到 `error: ... missing API key`。

## 9. 自测题

**Q1.** 为什么后台线程不能直接改 `TuiState`？pi-net 怎么解决？

<details><summary>参考答案</summary>

UI 线程在 Render 里同时读它，会数据竞争。后台线程只 `terminal.Post` 消息，Tuinet 在 UI 线程上调用 `Handle`，状态只在一个线程上改。对应 bubbletea 的 `p.Send`。

</details>

**Q2.** RunId 防的是什么情况？为什么 `FinishRun` 也要检查？

<details><summary>参考答案</summary>

打断 run 1 后马上开 run 2，run 1 迟到的事件不能写进 run 2。迟到的 run 1 完成消息如果不检查，会把 Running 设成 false，run 2 还在跑界面却显示空闲。

</details>

**Q3.** steering 队列为什么要加锁？既然状态都在 UI 线程上改了。

<details><summary>参考答案</summary>

steering 是例外：`Submit` 在 UI 线程写，`DrainSteering` 在循环的线程里被 `GetSteeringMessages` 调用。两个线程访问同一个 List，必须加锁。pigo 这里是数据竞争。

</details>

**Q4.** 为什么不带 key 跑 TUI，一开始什么都不显示？

<details><summary>参考答案</summary>

provider 错误不抛异常，而是作为 `StopReason = error` 的消息走 turn_end。TUI 只在 FinishRun 的异常里显示错误，所以错误被吞掉。修法是在 turn_end 检查 stop reason。

</details>

**Q5.** 测试里为什么不直接用 `terminal.Post`，而是先存进队列、等 Drain 结束再灌进去？

<details><summary>参考答案</summary>

后台线程的事件什么时候到达不确定，直接 Post 会让屏幕内容和断言时机竞争，测试时好时坏。先收集再按顺序回放，每次结果都一样。

</details>

**Q6.** `CliApp.RunAsync` 为什么接收一个 `interactive` 委托，而不是自己判断是不是终端？

<details><summary>参考答案</summary>

让 CLI 可测：测试传假委托，检查解析出的配置；也把"是不是终端"这种环境判断集中在 Program.cs。

</details>

## 10. 掌握标准

- [ ] 能画出按键 → 状态 → 后台 run → Post → 状态 → 屏幕的流程
- [ ] 能对照说出 bubbletea 和 Tuinet 的对应关系
- [ ] 能解释 RunId、两段式 Ctrl+C、steering 队列各自防的是什么
- [ ] 能说出"错误被吞掉"的原因
- [ ] 完成实验 1、9、10
- [ ] 自测题至少答对 5 道

## 11. 下一站预告

第 28 篇对应 pigo `858c18f`：**本地 JSONL 会话持久化与恢复**。本篇留下的两个问题之一（prompt 之间没有对话记忆）会在之后的提交里解决；另一个（Ctrl+C 打断后，没用掉的 steering 会留到下一个 run）pigo 当前也存在，记为开放问题。
