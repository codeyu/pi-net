# 第 52 篇：一个核心，两个界面

> [路线图](roadmap.md)第 1 组：会话核心与行式 REPL
> 对应 pigo 提交：`c6211e7`、`f94c352`、`f05ab88`、`575f7f2`、`62befa5`、`6f0a7a0`、`e391308`、`8dcea75`、`71a74b4`、`71945c0`、`8482468`、`939d392`、`eaa2bf5`、`c127a9a`、`97cf163`、`7a5c87c`（第 53～58、97、163、175、214、225、228、229、231、235、340 个），以及需求文档 `cfe8f3a`（第 52 个）
> 预计学习时间：75 分钟

从这一篇起，不再一个提交一篇，而是把相关的功能放在一起。做法是看 pigo 的**最终代码**，用提交历史了解原因。

## 1. 这次改了什么

**新的界面**：`pinet --no-tui` 使用行式 REPL。它像普通的命令行程序那样一行一行输出：

```text
session 20261222-142839-536768 · /help lists the commands, /exit leaves

pinet(openrouter/free)> 用 read 工具读 note.txt，然后用一句中文说里面写了什么。
→ read {"path":"note.txt"}
← read: 1	hello from a file
文件内容为“hello from a file”。
```

**两个界面都得到的改进**：

- 工具**开始执行时**就显示，带参数；以前要等整轮结束。
- 多个工具同时执行时，结果显示在各自的调用下面。
- 模型返回空回复时会说明，以前什么都不显示。
- `/exit` 和 `/quit` 退出。
- 回复途中插话，不会再把回复显示两遍。

| 文件 | 作用 |
|------|------|
| `Conversation.cs`（新） | 会话核心：模型、会话保存、斜杠命令、输入的含义、启动和结束一次运行 |
| `RunReader.cs`（新） | 把运行的事件翻译成"用户应该看到什么" |
| `Repl.cs`（新） | 行式 REPL，172 行 |
| `Interactive.cs` | 只剩启动两个界面的代码 |
| `Tui/TuiApp.cs`、`Tui/TuiState.cs` | 改为使用上面的核心 |

## 2. 为什么先抽出核心

pigo 先有 REPL，后来写第二代 TUI 时，把要用的功能重新接了一遍。结果：

- `/compact`、`/fork`、`/tree`、`/goal` 等 11 个命令只有 REPL 有；
- 执行命令前的询问也只有 REPL 有；
- TUI 在工具开始时显示，REPL 要等一轮结束。

没有人决定过要这样，只是每次都要做两遍，总会漏掉一些。所以分成三层：

```text
AgentEvent ──► RunReader ──► IRunView ─┬─► TuiState（全屏）
              决定显示什么               └─► Repl（逐行）
                                          决定怎么显示
```

`IRunView` 只有五个方法：

```csharp
void Reply(string text);          // 到目前为止的全部文字
void ReplyDone();
void ToolStarted(string id, string label);
void ToolEnded(string id, string name, string text, bool isError);
void Notice(string text);
```

"空回复要说明"、"错误怎么写"这样的决定，都只在 `RunReader` 里写一次。

> 判断一段代码该放在哪里：如果换一个界面，它还需要吗？需要，就放进核心。

pigo 用 `cli.Host` 接口做类似的事（`71945c0`），但方向相反：它让共用的命令去访问界面的状态，共 26 个方法。所以每加一个界面，都要实现一遍这些方法。

## 3. 同一行输入，同一种含义

`UserLine.Read` 判断输入的一行是什么：

| 种类 | 例子 | 界面要做的事 |
|------|------|-------------|
| `Blank` | 空行 | 忽略 |
| `Exit` | `/exit`、`/quit` | 退出 |
| `Notice` | `/model`，或者不认识的命令 | 显示文字 |
| `Prompt` | 普通文字，或者展开后的 `/review` | 发给模型 |

`/exit` 也注册为内置命令，这样 `/help` 和菜单里能看到它，用户的命令也不会占用这个名字。

在 TUI 里，运行中输入 `/exit` 不会立即退出：会话在运行结束时才保存，现在退出会丢掉这一轮。它会提示先按 Ctrl+C。

## 4. 事件的顺序

一轮的事件是这样到达的：

```text
message_update …  回复逐渐变长
message_end       回复完整
tool_start A
tool_start B
tool_end   B      ← B 比较快
tool_end   A
turn_end          ← 回复、调用和结果，全部再来一次
```

有三个容易出错的地方。

**`turn_end` 包含了已经显示的内容。** `RunReader` 记住这一轮已经显示过的调用编号，只补上缺少的。

**不能干脆忽略 `turn_end`。** 不认识的工具，或者参数不正确的调用，只有结束事件，没有开始事件。它们要等 `turn_end` 才能完整显示。

**编号会重复使用。** 有些服务每次回复都从 0 开始给调用编号，所以"已经显示过"只在一轮之内有效。被打断的运行没有 `turn_end`，因此开始新的运行时也要清空。

## 5. 流必须读到最后

事件流没有缓冲：没有人读，agent 循环就会停在那里。如果显示时出错（例如输出被关闭），直接停止读取，循环会永远等待，而会话也会在它仍在使用时被保存。

`StartedRun.DrainAsync` 的做法是：**取消运行，但继续读到最后**，然后保存。

```csharp
try { onEvent(ev); }
catch (Exception e)
{
    error = e;
    Cancel.Cancel();   // 之后的事件仍然读，只是不再显示
}
```

以前这段代码写在 TUI 里，出错时会停止读取。现在两个界面用的是同一份。

## 6. REPL 里的三个终端问题

**中文输入。** Windows 默认按系统的旧代码页读取控制台。在日文系统上，简体字"们"、"这"不在代码页里，会变成 `?`。设置 `Console.InputEncoding = Encoding.Unicode` 后，.NET 改用宽字符的系统调用。管道则要用 UTF-8。

**Ctrl+C。** 运行中只停止这次运行；在提示符处按系统的默认方式退出：

```csharp
ConsoleCancelEventHandler onCancel = (_, e) => e.Cancel = repl.Interrupt();
```

`Interrupt` 返回"有没有运行可以停止"，正好就是"要不要拦下这个信号"。

**控制字符。** TUI 自己画每一格，而 REPL 直接把文字写到终端。终端会执行文字里的转义序列：agent 读到一个恶意文件，里面的 `ESC[2J` 可以清屏，`ESC]52` 可以改写剪贴板。所以 REPL 去掉换行和制表符以外的控制字符。pigo 没有处理这一点。

## 7. 没有照做的地方

| pigo | pi-net | 原因 |
|------|--------|------|
| 删掉 TUI（`c6211e7`），后来重写（`eaa2bf5`） | 一直保留 | 见路线图 |
| REPL 缓存整个回复，再按 Markdown 显示（`8dcea75`） | 边收边显示原文 | 逐行输出不能回头修改，只能二选一；TUI 两样都有 |
| 自己写行编辑器（766 行） | 使用控制台自带的 | 需要更好的编辑时用 TUI |
| 工具在一轮结束后显示 | 开始时就显示 | 长时间的命令执行时，应该知道在等什么 |
| 标签按字节截断 | 不会截断在字符中间 | 按字节会切坏汉字 |
| 默认界面要求输出是终端 | 一样；但明确写了 `--no-tui` 就不检查 | 可以用管道输入，也方便测试 |

`71a74b4`（跨运行保留统计）属于第 9 组，那时再做。

REPL 里没有插话：运行中输入的内容，会成为下一条 prompt。

## 8. 测试

1013 个测试通过（之前 986 个，新增 27 个）。

| 测试 | 验证什么 |
|------|---------|
| `AToolShowsWhenItStartsAndItsResultWhenItEnds` | 及时显示，`turn_end` 不重复 |
| `AResultGoesUnderItsOwnCallLiveAndReplayed` | 并行的工具；实时显示和恢复会话的结果相同 |
| `ACallThatWasRefusedStillShowsWithItsReason` | 只有结束事件的调用 |
| `AnIdUsedAgainInALaterTurnIsAnotherCall`、`AnInterruptedTurnDoesNotHideTheNextOne` | 编号重复使用 |
| `AFailingViewCancelsTheRunAndTheRunStillSettles` | 第 5 节 |
| `ControlCharactersDoNotReachTheTerminal` | 第 6 节 |
| `TheConversationDoesNotKnowItsFrontEnds` | 核心代码里不能出现 TUI 或控制台 |

内存里的读写器测不出第 6 节的前两个问题，所以另外在**真实的 Windows 控制台**里验证过：用脚本往控制台写入按键，再读取屏幕。简体中文和 emoji 完整到达；Ctrl+C 停止了运行，之后还能继续聊；空闲时按 Ctrl+C 会退出，会话已经保存。

还用真实的免费模型完成了一次工具调用，第 1 节的例子就是那次的输出。

TUI 只在内存终端里测试过，没有在真实窗口里操作。

> 第一次验证时，Ctrl+C 没有反应。原因在测试脚本：Windows 会让子进程继承"忽略 Ctrl+C"的设置，而脚本正好是在后台启动的。测试失败时，也要检查测试本身。

## 9. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不处理工具开始事件 | 4 个测试失败 |
| 2 | 结果总是加在最后 | `AResultGoesUnderItsOwnCallLiveAndReplayed` 失败 |
| 3 | 新的运行不清空上一次的编号 | `AnInterruptedTurnDoesNotHideTheNextOne` 失败 |
| 4 | 显示出错时停止读取 | `AFailingViewCancelsTheRunAndTheRunStillSettles` 失败 |
| 5 | 不过滤控制字符 | `ControlCharactersDoNotReachTheTerminal` 失败 |
| 6 | 不记录正在进行的运行 | `InterruptStopsTheRunNotTheRepl` 失败 |
| 7 | 在 `Repl.cs` 里使用 TUI 的类型 | `TheConversationDoesNotKnowItsFrontEnds` 失败 |

都在临时副本里做过。还有第 8 个实验：去掉每轮结束时的清空，所有测试仍然通过。原因是那行代码多余，编号已经逐个移除，所以把它删掉了。

## 10. 自测题

**Q1.** `RunReader` 和 `IRunView` 的实现各负责什么？

<details><summary>参考答案</summary>

`RunReader` 决定显示什么：哪些内容、什么时候、错误怎么写。`IRunView` 的实现决定怎么显示：颜色、位置、是全屏还是逐行。

</details>

**Q2.** `turn_end` 已经包含一切，为什么不只用它？反过来，为什么不能忽略它？

<details><summary>参考答案</summary>

只用它，要等所有工具结束才能看到，长时间的命令执行时不知道在做什么。忽略它，会漏掉被拒绝的调用，因为它们没有开始事件。

</details>

**Q3.** 显示时出错，为什么还要继续读事件？

<details><summary>参考答案</summary>

流没有缓冲，没有人读，循环就会一直等待。而且必须等它结束，才能安全地保存会话。

</details>

**Q4.** 为什么 REPL 要过滤控制字符，TUI 却没有这个问题？

<details><summary>参考答案</summary>

REPL 把文字直接写到终端，终端会执行里面的转义序列。TUI 是按格子绘制的，文字只会作为字符放进格子。

</details>

**Q5.** `e.Cancel = repl.Interrupt()` 为什么正好正确？

<details><summary>参考答案</summary>

`e.Cancel = true` 表示拦下信号，不结束程序。有运行时，停止它并拦下信号；没有运行时返回 `false`，程序按默认方式退出。

</details>

## 11. 掌握标准

- [ ] 能画出第 2 节的三层，并说出新功能应该放在哪一层
- [ ] 能说出一轮事件的顺序，以及三个容易出错的地方
- [ ] 能解释"取消，但继续读"
- [ ] 自己运行过 `pinet --no-tui`，试过 Ctrl+C
- [ ] 完成实验 1、2、4
- [ ] 自测题至少答对 4 道

## 12. 下一站预告

第 2 组：安全。pinet 现在执行命令、修改文件之前不会询问。下一篇加入信任目录和执行前的确认，两个界面都会有。
