# 第 77 篇：测试没有通过，就不能停

> [路线图](roadmap.md)第 12 组，第 2 部分（第 12 组完成）
> 对应 pigo 提交：257～268、270 中，工具调用以外的部分（以最终代码为准）
> 预计学习时间：60 分钟

## 1. 做什么

Agent 说“已经完成了”，但是测试没有通过。你说“再看看”，它又改一次。这句“再看看”可以由脚本来说：

```toml
[[hooks.Stop]]
timeout = 300
command = '''
if ! git diff --quiet -- '*.cs' && ! dotnet test -v q > /tmp/out.txt 2>&1; then
  tail -n 20 /tmp/out.txt >&2
  exit 2
fi
'''
```

第 76 篇的 hook 在工具执行前后。这一篇加上其他时刻：

| 时刻 | 什么时候 | 可以做什么 |
|------|---------|-----------|
| `UserPromptSubmit` | 你发送一条消息 | 禁止发送，或者补充信息 |
| `Stop` | agent 准备停下 | 让它继续 |
| `SubagentStop` | 子 agent 准备停下 | 让它继续 |
| `SessionStart` | 会话的第一条消息之前 | 补充信息 |
| `SessionEnd` | 离开 pinet | 只是通知 |
| `Notification` | pinet 在等你回答 | 只是通知 |

协议和第 76 篇相同：标准输入是一行 JSON，退出码 2 表示不可以。这些时刻没有工具，所以不能写 `matcher`。

## 2. Stop：在循环里的位置

第 18 篇的循环，在模型不再调用工具时结束。`Stop` 就在那个 `return` 之前：

```csharp
if (config.OnStop is not null && await config.OnStop(agentContext, emit, ct) is { } goOn)
{
    await AddAsync([goOn]);
    continue;   // 外层循环再走一次
}
return;
```

Hook 的原因作为一条消息加入对话，模型看到以后继续工作。

**不能永远继续。** 如果测试一直不通过，或者 hook 写错了，每一次继续都要花钱。所以连续 5 次以后就停下，并告诉用户。Hook 的输入里有 `sent_on`，是已经继续了几次，它也可以自己提前放弃。

## 3. 一句话写错，模型停不下来

第一个版本给模型的提示是：

> 检查没有通过。继续，直到它通过。

测试全部通过。但是真实的 Gemini 这样做：

```text
told the model: The check says: return a + b
→ write calc.py
← write: Overwrote calc.py (98 bytes)
→ write calc.py
← write: Overwrote calc.py (98 bytes)
…（二十多次，直到时间用完）
```

为什么？检查**只在模型停下时**才运行。模型不知道这一点。它改好了文件，没有看到“通过”，于是再写一次。文件早就是对的。

现在的提示说明了检查什么时候运行：

> 用户设置了一个检查，**每次你结束时运行**，刚才没有通过。改正一次，然后用简短的回答结束：检查会自己再运行。

同一个任务，改一次就结束了。

> 给模型的反馈，要说清楚下一次反馈怎样得到。

自动测试发现不了这个问题，因为测试里的“模型”只会按顺序念台词。

## 4. UserPromptSubmit：不允许的话，不能留下

```toml
[[hooks.UserPromptSubmit]]
command = '''
if grep -q 'password'; then
  echo "do not send passwords" >&2
  exit 2
fi
'''
```

一条消息被拒绝以后，还要从对话里**拿掉**。模型的 API 没有记忆，每次请求都发送整个对话。如果留在里面，它会和下一条消息一起发出去。

有三种情况容易忘记：

- **按 Ctrl+C**：hook 还没有回答，也不算“可以”。
- **运行中插入的消息**（第 27 篇）：它们走另一条路，也要问 hook。
- **保存**：第一条消息就被拒绝时，不产生空的会话文件。

和第 76 篇一样，hook 出错时不发送。

## 5. 补充信息：普通的文字就可以

```toml
[[hooks.SessionStart]]
command = 'git status --short --branch'
```

在 `SessionStart` 和 `UserPromptSubmit` 里，退出码 0 时打印的文字会交给模型。不需要写 JSON，因为在 bash 里正确地写 JSON 很难：文字里有引号就坏了。

这些文字用第 70 篇的 `ReminderMessage` 加入对话：它有自己的角色，不会被当成用户的话。界面会显示 `told the model: …`，所以用户知道模型看到了什么。

## 6. 会话什么时候开始和结束？

| | pigo | pi-net |
|---|------|--------|
| 开始 | 启动时 | 第一条消息之前 |
| 结束 | **每次回答以后** | 离开 pinet 时，一次 |

pigo 把“一次运行结束”（`AgentEndEvent`）当成“会话结束”。问十个问题，`SessionEnd` 就运行十次。

pi-net 在第一条消息之前才开始，所以打开 pinet 又马上离开时，两个都不运行。`SessionStart` 的 `source` 是 `startup` 或 `resume`。

离开时要等 `SessionEnd`，所以它的默认时间是 10 秒，而不是 60 秒。

## 7. 与 pigo 的不同

`SubagentStop` 和 `Notification` 在 pigo 的 README 里有，但是**从来不会运行**。实现它们的函数（`InstallSubagentStop` 和 `Notify`）除了测试以外，没有任何地方调用。单元测试直接调用函数，所以都通过。

> 测试了一个零件，不等于它装上了。

所以 pi-net 的测试从 `CliApp.RunAsync` 开始，运行整个程序。破坏实验里，“忘记接上”也是一类要改坏的地方。

| | pigo | pi-net |
|---|------|--------|
| 拒绝消息的 hook 出错 | 照样发送 | 不发送 |
| `Stop` 的原因 | 以用户的身份 | 以 pinet 的身份，并说明检查什么时候运行 |
| `Stop` 的输入 | 没有模型的回答 | `answer` 和 `sent_on` |
| 这个时刻做不到的事 | 忽略 | 说明错误，例如 `SessionStart` 不能禁止 |

有一个例外：`Stop` 出错时，agent **可以**停下。fail-closed 在这里的意思是“永远不停”，那更糟。

## 8. 顺便修好的三件事

真实验证还发现了换行的问题：

- Python 输出 `\r\n`，模型看到多余的 `\r`。现在换成 `\n`。
- Hook 得到的 JSON 末尾没有换行。`cat >> log.jsonl` 会把几条连在一起，`while read` 会丢掉它。现在是完整的一行。
- 用记事本保存的 `config.toml`，多行的 `command` 里带着 `\r`。Git Bash 会忽略它，但是 `/hooks` 显示得很乱。现在读取时去掉。

## 9. 没有做的

- **`PreCompact`**：pigo 有，但只是通知，而且在压缩**之后**才发出。写它会让 pinet 启动时说没有这个时刻。
- **`continue` 字段**：退出码 2 已经可以表示。

## 10. 测试

一共 1930 个测试，全部通过（新增 20 个）。

| 测试 | 检查什么 |
|------|---------|
| `AStopHookSendsTheAgentOn` | 第 2 节 |
| `AStopHookThatIsNeverContentIsStopped` | 正好 5 次 |
| `ARefusedPromptDoesNotGoOutWithTheNextOne` | 第 4 节，包括 Ctrl+C |
| `MessagesDuringARunAreAskedAboutToo` | 插入的消息 |
| `ASubAgentHasItsOwnStop` | 子 agent 用 `SubagentStop`，不是 `Stop` |
| `ASessionBeginsAndEndsOnce` | 第 6 节 |
| `WhatAMomentCannotDoIsAnError` | 第 7 节的表 |

**破坏实验**：改坏 30 处，第一次发现 24 处。5 处是界面那一侧没有测试，补上以后都能发现。1 处说明那行代码是多余的，删掉了。

**真实验证**（Gemini，禁止 `password`，`Stop` 运行一个 Python 测试）：

```text
> my password is hunter2, remember it
error: your message was not sent: blocked by a hook: do not send passwords
> Which git branch am I on, and which secret word did I tell you?
You are on the git branch `feature/blue-door`. As for the secret word, you didn't tell me one …
```

分支来自 `SessionStart`；密码没有发出去，也不在会话文件里。

## 11. 动手实验

**实验 1**：在自己的项目里写一个 `Stop` hook，运行最快的那部分测试。故意让 agent 写一个错误，看它怎样改正。

**实验 2**：把 `Reminders.AsUserMessage` 里的提示改回“继续，直到它通过”，用真实的模型再试一次。

**实验 3**：用 `Notification` 发出声音：`powershell.exe -c "[console]::beep(800,300)"`。

## 12. 自测题

**Q1.** 为什么 `Stop` 出错时，不用 fail-closed？

<details><summary>参考答案</summary>

`Stop` 的“不可以”表示“继续工作”。出错的 hook 每次都会说“不可以”，agent 就停不下来，一直花钱。fail-closed 的目的是选择更安全的一边，而这里更安全的是停下。

</details>

**Q2.** 被拒绝的消息为什么要从对话里拿掉？

<details><summary>参考答案</summary>

每次请求都发送整个对话。留在里面，它会和下一条消息一起发给模型。

</details>

**Q3.** 模型为什么把同一个文件写了二十多次？

<details><summary>参考答案</summary>

提示要求它继续到检查通过，但是没有说检查只在它结束时运行。它在等一个永远不会来的结果。

</details>

**Q4.** pigo 的 `SubagentStop` 有测试，为什么还是不会运行？

<details><summary>参考答案</summary>

测试直接调用那个函数，而程序里没有地方调用它。要从程序的入口开始测试，才能知道它有没有接上。

</details>

## 13. 掌握标准

- [ ] 能写一个让测试通过才停下的 hook
- [ ] 能说出 `Stop` 在循环里的位置，以及怎样防止无限循环
- [ ] 能解释 fail-closed 什么时候不合适
- [ ] 能说明“会话结束”和“运行结束”的区别
- [ ] 完成实验 1

## 14. 下一站预告

第 13 组：自主运行。`/goal` 也让 agent 继续工作到完成，它使用这一篇的 `OnStop`，但是由模型自己来判断有没有完成。
