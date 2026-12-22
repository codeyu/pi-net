# 第 28 篇：会话持久化与恢复

> 对应 pigo 提交：`858c18f` Add local JSONL session persistence and resume (#43) (#72)
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 858c18f
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/session/session.go` | `src/PiNet.Agent/Session.cs` | 会话文件的读、写、列出、恢复 |
| `internal/session/session_test.go` | `tests/PiNet.Agent.Tests/SessionTests.cs` | 7 个移植 + 新增 |
| `cmd/pigo/interactive.go` | `src/PiNet.Cli/Interactive.cs` | 一个会话共用一个上下文，每次跑完保存 |
| `cmd/pigo/main.go` | `src/PiNet.Cli/Cli.cs` | `--list-sessions` / `--resume` / `--continue` |
| `internal/tui/state.go` 的 `replay` | `TuiState.Replay` | 恢复时把旧对话显示出来 |
| `docs/issue#0043.html` | `docs/issue-0043.html` | 实现笔记 |

这一篇解决了两件事：

1. **对话能连续了。** 第 27 篇里每个 prompt 都是新对话，追问"那第二个呢？"模型听不懂。现在同一个界面里的 prompt 共用一个上下文。
2. **关掉还能接着聊。** 对话存在本地文件里，下次用 `pinet --continue` 接上。

## 2. "记忆"其实是什么

模型本身没有记忆。每次请求都要把**整段对话**重新发过去：

```text
第 1 次请求：[user: 读 main.go]
第 2 次请求：[user: 读 main.go] [assistant: ...] [toolResult: ...] [assistant: ...] [user: 那第二个呢？]
```

所以"让 agent 记住"只需要不丢掉 `AgentContext.Messages`。改动只有几行：

```csharp
// 第 27 篇：每次新建
var agentContext = new AgentContext { Messages = [new UserMessage(...)] };

// 第 28 篇：一直用同一个，往后追加
var agentContext = setup.Session.Context;
agentContext.Messages.Add(new UserMessage([new TextContent(prompt)]));
```

循环本来就会把回复和工具结果追加到这个列表里（第 4 篇的回填），所以下一次请求自然带着全部历史。代价是对话越长，每次请求越贵，以后需要"压缩"。

## 3. 文件格式：JSONL

JSONL 就是**一行一个 JSON**。会话文件第 1 行是头，之后每行一条消息：

```json
{"version":1,"id":"20260710-142530-123456","createdAt":"...","updatedAt":"...","model":"openai/gpt-4o","systemPrompt":"..."}
{"role":"user","content":[{"type":"text","text":"读 main.go"}],"timestamp":0}
{"role":"assistant","content":[{"type":"toolCall","id":"c1","name":"read","arguments":{"path":"main.go"}}],"stopReason":"tool_use","timestamp":0}
{"role":"toolResult","toolCallId":"c1","toolName":"read","content":[...],"isError":false,"timestamp":0}
```

为什么不用一个大 JSON 数组：

| | 一个大 JSON | JSONL |
|-|------------|-------|
| 列出所有会话 | 每个文件都要整个解析 | 只读第 1 行 |
| 某一行坏了 | 整个文件报一个含糊的错 | 能说出是第几行 |
| 用 `grep`、`head` 看 | 不方便 | 直接能用 |

消息内容里的换行会被 JSON 转义成 `\n`，所以一条消息永远只占一行。

文件放在 `~/.pinet/sessions/`，设置了 `PINET_HOME` 就放在 `$PINET_HOME/sessions/`。

### 版本号

头里的 `version` 是给未来用的。读到比自己支持的更新的版本，**直接拒绝**。否则旧程序会忽略不认识的字段，再保存一次，数据就悄悄丢了。

### 会话 ID

`20260710-142530-123456`：UTC 时间 + 微秒。按字母排序就是按创建时间排序，而且人能看懂。

## 4. 三个 C# 的坑

### 4.1 序列化时的静态类型

```csharp
JsonSerializer.Serialize<Message>(message, Json)          // 有 "role"
JsonSerializer.Serialize(message, message.GetType(), Json) // 没有 "role"！
```

`[JsonPolymorphic]` 声明在基类 `Message` 上。只有按 `Message` 序列化时，才会写出 `role`。按具体类型序列化，写出来的文件自己都读不回来。实验 3 里一共 14 个测试因此失败。

### 4.2 中文变成 `\uXXXX`

System.Text.Json 默认把中文写成 `\u4F60`，文件变大，打开也看不懂。会话文件只在本地读，不会嵌进 HTML，所以用：

```csharp
new JsonSerializerOptions(AgentJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
```

### 4.3 时间要用 UTC

`DateTime` 的 `Kind` 是 Utc 时，序列化成 `...Z`，读回来还是 Utc。只在显示列表时才转成本地时间。

## 5. 原子写入

直接覆盖原文件，写到一半断电，新旧内容都没了。所以先写临时文件，再改名：

```csharp
using (var writer = new StreamWriter(tmp, ...)) { ... }   // 写 xxx.jsonl.tmp
File.Move(tmp, path, overwrite: true);                    // 一步换上
```

中途失败时，坏的只是 `.tmp`，原来的会话还在。`AFailedSaveKeepsTheOldFile` 让第二条消息抛出"disk full"，确认旧内容没动。

## 6. 什么时候保存

pigo 在每次 run 结束后保存，用一个**单独的 goroutine**：

```go
go func() {
    _, _ = stream.Result(context.Background())   // 等 run 结束
    store.Save(header, agentCtx.Messages)
}()
```

同一时刻，界面也收到"run 结束"的消息，允许用户继续输入。两件事没有先后顺序，于是有两个问题：

- 用户马上按回车，`agentCtx.Messages = append(...)` 和 `Save` 同时访问一个切片：数据竞争。
- 用户马上退出，保存还没完成，最后一轮丢了。

pi-net 把顺序固定下来：**先保存，再告诉界面跑完了**。

```text
事件流结束 ──► settled()（保存） ──► post(RunDoneMessage) ──► 界面变回空闲
```

保存期间界面还处于"running"，用户不能开新的 run，也不能退出，所以不需要锁。

保存失败时，pigo 往 stderr 打印，会弄乱全屏界面。pi-net 显示成一行 `· error: session: save ...`，对话可以继续。

## 7. 恢复

| 命令 | 作用 |
|------|------|
| `pinet --list-sessions` | 列出会话：ID、最后更新时间、模型 |
| `pinet --resume <id>` | 恢复指定的会话 |
| `pinet --continue` | 恢复最近更新的会话 |

`SessionStore.Resume` 要求最后一条**不是** assistant 消息，因为它给 `ContinueRun` 用，模型已经说完就没有可继续的（第 18 篇）。但界面不用它，改用 `Load`：正常结束的会话最后一条都是 assistant，而用户恢复后一定会先输入一句话，那句话就成了最后一条。

恢复后，`TuiState.Replay` 把消息翻译成界面条目，看起来和当时一样。错误也会显示：实时和重放共用同一个 `AddOutcome` 方法，不会一边有一边没有。

## 8. 和 pigo 的差异

| | pigo 858c18f | pi-net |
|-|--------------|--------|
| 保存时机 | 单独的 goroutine，和下一个 prompt 竞争 | 先保存，再通知界面 |
| `--resume ../../x` | 会去读会话目录以外的文件 | 拒绝，`invalid session id` |
| 单行长度 | 能写任意长，但读的时候超过 16 MB 报错 | 没有上限 |
| `--continue -p "..."` | 悄悄忽略 `--continue`，回答时没有历史 | 用法错误，退出码 2 |
| `--resume` 且输出被重定向 | 仍然启动 TUI | 用法错误，退出码 2 |

pigo 在第 90 个提交才让 `-p` 支持恢复会话，在那之前明确报错比悄悄忽略好。

### 照搬下来、需要知道的行为

- **恢复时不会恢复模型。** 头里存了 `model`，但只用来显示。用 `--model x` 建的会话，恢复时也要再写一次 `--model x`，否则用默认模型。
- **系统提示用保存的那份**，里面的日期和工作目录是当时的，而工具用的是现在的目录。换个目录恢复会话，模型会看到错误的路径。
- **run 中途崩溃，这一轮不会被保存。** 只有 run 结束才写文件。
- **会话是明文。** agent 读过的文件内容也在里面，而且不会自动清理。

### 一个遗留的 bug

写这篇时，我检查了 Ctrl+C 打断后会留下什么：

| 打断的时刻 | 留下的消息 | 结果 |
|-----------|-----------|------|
| 工具正在执行 | assistant（工具调用）+ 工具结果（"被取消"） | 正常 |
| 模型还在输出工具调用 | assistant（工具调用），**没有结果** | 残缺 |

OpenAI 和 Anthropic 的协议都要求每个工具调用后面有对应的结果。第 27 篇每次都是新对话，留下什么都无所谓；现在残缺的消息会跟着后面每一次请求，还会存进文件。我用真实的 Gemini 试过，它能接受；OpenAI 和 Anthropic 没有 key，没有实测。pigo 的循环是同样的写法。

本篇没有修，见[第 28.1 篇](0028-1-context-repair.md)。

## 9. 测试

```bash
dotnet test
```

688 个测试全部通过（第 27 篇的 648 个 + 本篇 40 个）。

| 测试 | 验证什么 |
|------|---------|
| `SaveLoadRoundTrip` / `SaveOverwrites` / `ListSortedByUpdatedDesc` / `ResumeReconstructsContext` / `ResumeRejectsTrailingAssistant` / `LoadRejectsNewerSchema` / `AppendGrowsSession` / `ReplaySeedsTranscript` | 移植自 pigo |
| `EveryMessageFieldSurvives` | 存、读、再存，文件一字不差；`thoughtSignature` 没丢 |
| `FileIsOneHeaderLineThenOneLinePerMessage` | 文件格式：没有 BOM，换行是 `\n`，中文可读 |
| `LoadReportsWhatIsWrong` / `ListSkipsCorruptSessions` | 坏文件：单独打开说清哪一行，列表里跳过 |
| `IdsCannotLeaveTheStore` | 路径穿越 |
| `PromptsShareOneConversation` | 第二个 prompt 带着第一轮 |
| `EveryRunIsSavedBeforeTheUiHearsItIsDone` | 保存顺序 |
| `AResumedSessionShowsAndContinuesTheConversation` | 两个虚拟终端：第一个聊，第二个恢复后接着聊 |

真实测试：用 Gemini 读一个文件，重新打开会话，问"不用工具，刚才读的是哪个文件，数字加一是多少"，回答正确。

## 10. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 直接写目标文件 | `AFailedSaveKeepsTheOldFile` 失败 |
| 2 | 不检查版本 | `LoadRejectsNewerSchema` 失败 |
| 3 | 按具体类型序列化 | 14 个失败 |
| 4 | 不检查 ID | 4 个失败 |
| 5 | 列表遇到坏文件就报错 | `ListSkipsCorruptSessions` 失败 |
| 6 | 先通知界面，再保存 | 2 个失败 |
| 7 | 每个 prompt 清空上下文 | 3 个失败 |
| 8 | 界面改用 `SessionStore.Resume` | 5 个失败 |
| 9 | 不重放历史 | `AResumedSessionShowsAndContinuesTheConversation` 失败 |
| 10 | 列表不排序 | 3 个失败 |

都做过，代码都已恢复。实验 6 一开始只有 1 个失败，而且不是专门为它写的那个：`EveryRunIsSaved...` 原来等后台任务全部结束才检查文件，顺序反了也能通过。现在它在"跑完了"消息发出的那一刻检查。

**实验 11（动手）：** 在真实终端里：

1. `pinet`，说"记住数字 42"，退出。
2. `pinet --list-sessions`，看到刚才的会话。
3. `pinet --continue`，确认旧对话显示出来，再问"我让你记住的数字是几？"
4. 打开 `~/.pinet/sessions/` 里的文件，对照第 3 节看每一行。

## 11. 自测题

**Q1.** 模型是怎么"记住"上一个问题的？

<details><summary>参考答案</summary>

模型不记。每次请求都把完整的消息列表重新发过去，只要 `AgentContext.Messages` 一直保留就行。

</details>

**Q2.** 为什么用 JSONL，而不是一个大 JSON？

<details><summary>参考答案</summary>

列出会话只需读第 1 行；坏了能指出第几行；用命令行工具能直接看。

</details>

**Q3.** 为什么先写 `.tmp` 再改名？

<details><summary>参考答案</summary>

写到一半崩溃时，坏的只是临时文件，原来的会话还完整。读的一方也不会看到写了一半的内容。

</details>

**Q4.** pigo 的保存 goroutine 有什么问题？pi-net 为什么不需要锁？

<details><summary>参考答案</summary>

它和"run 结束"的通知没有先后顺序，用户马上输入会和保存同时访问消息列表，马上退出会丢最后一轮。pi-net 保存完才通知界面，期间界面仍是 running，没有别人会碰这个列表。

</details>

**Q5.** `Serialize<Message>(m)` 和按 `m.GetType()` 序列化有什么区别？

<details><summary>参考答案</summary>

多态声明在基类上，按基类序列化才会写 `role`。按具体类型写出来的没有 `role`，读不回来。

</details>

**Q6.** 为什么界面恢复会话不用 `SessionStore.Resume`？

<details><summary>参考答案</summary>

Resume 拒绝以 assistant 结尾的会话，而正常结束的会话都是这样。界面里用户会先输入新的一句，所以直接 Load 就行。

</details>

## 12. 掌握标准

- [ ] 能解释"记忆"就是重发消息列表
- [ ] 能画出会话文件的结构，说出版本号的作用
- [ ] 能解释原子写入
- [ ] 能说出保存和通知界面的顺序为什么重要
- [ ] 完成实验 3、6、11
- [ ] 自测题至少答对 5 道

## 13. 下一站预告

第 29 篇对应 pigo `1644cc6`：Add sub-agent orchestration, skills, and slash-commands (#45) (#73)。在那之前，[第 28.1 篇](0028-1-context-repair.md)先修掉第 8 节那个遗留的 bug。
