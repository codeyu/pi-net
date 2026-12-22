# 第 29 篇：子 agent、skills 和斜杠命令

> 对应 pigo 提交：`1644cc6` Add sub-agent orchestration, skills, and slash-commands (#45) (#73)
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 1644cc6
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/subagent.go` | `src/PiNet.Agent/SubAgent.cs` | 子 agent 就是一个工具 |
| `internal/agent/skills.go` | `src/PiNet.Agent/Skills.cs` | 用 markdown 文件定义子 agent |
| `internal/agent/slashcommand.go` | `src/PiNet.Agent/SlashCommand.cs` | `/name` 快捷输入 |
| `internal/tui/*`、`cmd/pigo/interactive.go` | `Tui/TuiState.cs`、`Tui/TuiApp.cs`、`Interactive.cs`、`Cli.cs` | 把斜杠命令接到界面 |
| `internal/agent/orchestration_test.go` | `tests/PiNet.Agent.Tests/OrchestrationTests.cs` | 移植 + 新增 |
| `gopkg.in/yaml.v3` | NuGet `YamlDotNet` 18.1.2 | 解析 YAML |

三样东西名字很像，先分清楚：

| | 谁来触发 | 做什么 | 现在能在 `pinet` 里用吗 |
|-|---------|--------|---------------------|
| 子 agent | **模型**，通过工具调用 | 开一个独立的循环去做一件事 | 还不能，只有库 |
| skill | **模型**，同上 | 从 markdown 文件生成的子 agent | 还不能，只有库 |
| 斜杠命令 | **你**，在输入框里打 `/name` | 把一段模板换成 prompt | 能 |

和 pigo 一样，这个提交只把斜杠命令接到了界面上。

## 2. 子 agent：循环套循环

### 为什么需要

让 agent "找出项目里所有用到旧接口的地方"，它可能要读 50 个文件。这些内容全留在对话里，之后每次请求都要重新发一遍，又贵又容易让模型分心。

子 agent 的做法：开一个**全新的上下文**去读那 50 个文件，只把结论带回来。

```text
父：[user: ...] [assistant: 调用 researcher("找出旧接口的用法")]
                          │
                          ▼
      子：[user: 找出旧接口的用法] [读文件] [读文件] ... [assistant: 有 3 处：a.cs:12 ...]
                          │ 只有最后一段文字
                          ▼
父：                 [toolResult: 有 3 处：a.cs:12 ...] [assistant: ...]
```

### 为什么几乎不用写代码

子 agent 实现了 `IAgentTool`，所以对父循环来说，它和 `read` 没有区别：

```csharp
public async Task<AgentToolResult> ExecuteAsync(...)
{
    var context = new AgentContext { SystemPrompt = ..., Messages = [new UserMessage(prompt)], Tools = ... };
    var stream = AgentLoop.Start(context, spec.NewRunConfig(), cancellationToken);
    await foreach (var ev in stream.Events(CancellationToken.None)) { ... }   // 读到底
    return new AgentToolResult([new TextContent(最后一段文字)]);
}
```

以前做好的东西直接能用：

- **并行**：第 7 篇的批量执行器本来就并行跑工具，所以两个子 agent 自然同时跑。
- **取消**：父循环的 `CancellationToken` 传给子循环，Ctrl+C 一起停。
- **出错**：工具抛异常，会变成一条 `isError` 的结果（第 5 篇）。

注意 `Events(CancellationToken.None)`：流没有缓冲，不管发生什么都要读到底，否则子循环会卡在发事件上（第 27 篇实验 7）。取消靠的是传给 `Start` 的那个 token。

### 失败不能当成成功

子 agent 失败时，父 agent 必须知道。pigo 检查了 `StopReason`，但漏了两种情况：

| 情况 | pigo | pi-net |
|------|------|--------|
| 服务器返回 429 | 报失败，但原因丢了：`failed (error): (sub-agent "x" produced no text output)` | `failed (error): 429 ...` |
| 缺 API key，请求没发出去 | **成功**：`(sub-agent "x" produced no text output)` | `failed (error): ... missing API key` |

原因：

1. 真实的失败消息内容是空的，原因在 `ErrorMessage` 里，pigo 只看内容。pigo 的测试把原因写在内容里，所以没发现。
2. 请求没发出去时，那条错误消息不在 run 的消息列表里，只出现在 `turn_end` 事件里。pigo 从列表里找最后一条，什么都没找到。

第 2 点和第 24.1 篇是**同一个坑**：判断 run 的结果，要看最后一个 `turn_end`。加上第 27 篇的界面，这是第三次了。

## 3. Skill：把子 agent 写成文件

```markdown
---
name: reader
description: 读一个文件，报告里面的数字。每个文件调用一次。
allowed-tools: [read]
---
用 read 工具读指定的文件，只回答数字。
```

| 部分 | 变成 |
|------|------|
| `name` | 工具名 |
| `description` | 工具说明，模型靠它决定**什么时候用**，所以必填 |
| `allowed-tools` | 子 agent 能用的工具 |
| 正文 | 子 agent 的系统提示 |

`Skill.ToTool(...)` 直接返回 `SubAgentTool`，没有第二条执行路径。

`Skill.LoadDirectory` 支持 `reader.md` 和 `reader/SKILL.md` 两种放法。目录不存在就是没有 skill；某个文件写错了就报错，并指出是哪个文件，否则你会一直奇怪"为什么模型不用我的 skill"。

> 后来改了：写错的文件仍然会报告，但不再影响其他 skill；`pinet` 里也可以用 `/<名字>` 调用 skill。见[第 50 篇](0050-tolerant-skills.md)。

### 两处和 pigo 不同

- **`reader/SKILL.md` 不写 `name`**：pigo 用文件名，每个都叫 `SKILL`。pi-net 用文件夹名。
- **`allowed-tools: []`**：pigo 用 `len(allow) == 0` 判断"没限制"，于是写明"一个工具都不给"，反而得到**全部**工具，包括 `bash`。pi-net 区分 null（没写）和空列表（不给）。又是"没设"和"设成空"的区别（第 26 篇）。

`model` 字段会解析，但不会自动生效，需要调用方在 `newRunConfig` 里使用。pigo 也是这样。

## 4. 斜杠命令

在 `~/.pinet/commands/review.md` 里写：

```markdown
---
description: 审查一个文件
---
审查 $ARGUMENTS，只指出会导致错误的问题，按严重程度排序。
```

然后在界面里输入 `/review src/a.cs`。界面显示你输入的原文，发给模型的是展开后的模板。没写 `$ARGUMENTS` 时，参数接在模板后面，不会丢。

规则：

- 内置命令优先于同名的用户命令，被挡住的会提示你改名。
- 不认识的命令直接报错，不发给模型。`/reveiw` 这种拼写错误，发过去只会浪费一次请求。
- 所以以 `/` 开头的普通内容（比如一个绝对路径）也会被当成命令。前面加几个字就行。

现在还没有任何内置命令，只有注册的机制（`SlashRegistry.RegisterBuiltin`）。

### Go 的 init() 在 C# 里没有对应

pigo 把内置命令放在一个全局 map 里，在 `init()` 里注册，不加锁：Go 保证所有 `init()` 都在 `main` 之前、单线程执行完。C# 没有这个阶段，静态构造函数和模块初始化器都是"第一次用到时"才运行，可能在任何线程上。所以 pi-net 加了锁。

### 三处和 pigo 不同

| | pigo | pi-net |
|-|------|--------|
| run 进行中输入 `/review` | 原样发给模型，模型看到的是 `/review` | 也展开 |
| 未知命令 | 先开始一个 run，再撤销（`abortStartedRun`） | 先解析，不开始 |
| 加载出错的提示 | 写到 stderr，马上被全屏界面盖住 | 显示在界面里 |

## 5. 真实测试，以及挖出来的 bug

用真实的 Gemini，加上面那个 `reader` skill，问"a.txt 和 b.txt 里的数字之和"。

**逐个委托：正常。** 日志是这样的：

```text
调用 reader("读 a.txt 和 b.txt，提取数字，求和")  → 失败：upstream 400
调用 reader("Read a.txt")                        → 17
调用 reader("Read b.txt")                        → 25
```

第一次失败的原因传给了父 agent，它自己换了一种做法。这就是上面要把失败原因带回去的意义。

**并行委托：失败。** 模型一次发出两个调用，却变成了一个，参数是 `{"prompt":"..."}{"prompt":"..."}`。看录下来的真实数据：

```json
{"tool_calls":[{"id":"call_...061","function":{"name":"read","arguments":"{\"path\":\"a.txt\"}"}}]}
{"tool_calls":[{"id":"call_...636","function":{"name":"read","arguments":"{\"path\":\"b.txt\"}"}}]}
```

Gemini 没有发 `index`，只靠 `id` 区分。解码器（第 20 篇）按 `index` 归并，缺了就当 0，于是两个拼成一个。这不是本篇的代码，但只要模型想并行，就会出错。pigo 到最新版也是按 `index`。见[第 29.1 篇](0029-1-parallel-calls-without-index.md)。

## 6. 测试

```bash
dotnet test
```

740 个测试全部通过（第 28.1 篇的 697 个 + 本篇 43 个）。

| 测试 | 验证什么 |
|------|---------|
| `SubAgentParentChildParent` 等 | 移植自 pigo |
| `SubAgentConcurrent` | 两个子 agent **真的**同时在跑 |
| `AChildThatCouldNotStartIsAFailureNotASuccess` / `AFailureReasonInErrorMessageReachesTheParent` | 失败不被吞掉 |
| `CancellingTheParentStopsTheChild` | 取消传到子循环 |
| `SkillToSubAgentSpec` | 工具过滤，包括空列表 |
| `ASkillRunsAsASubAgent` | 从文件到运行，文件带 BOM 和 CRLF |
| `SlashResolve` | 9 种输入 |
| `SlashCommandsAreExpandedWhenTypedDuringARunToo` | 插话也展开 |

`SubAgentConcurrent` 值得一看。pigo 的版本只检查两个结果都回来了，一个接一个跑也能通过。pi-net 用 `Barrier(2)` 让两个子 agent 互相等：不同时跑，就等不到对方。

## 7. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 失败当成成功 | 3 个失败 |
| 2 | 不看 `ErrorMessage` | 2 个失败 |
| 3 | 子 agent 改成串行 | `SubAgentConcurrent` 失败 |
| 4 | 子循环不理会取消 | `CancellingTheParentStopsTheChild` 失败 |
| 5 | 空的 `allowed-tools` 当成全部 | `SkillToSubAgentSpec` 失败 |
| 6 | 名字总是取文件名 | 2 个失败 |
| 7 | 用户命令覆盖内置 | 2 个失败 |
| 8 | 没有 `$ARGUMENTS` 时丢掉参数 | `ParseUserCommand` 失败 |
| 9 | run 进行中不展开 | `SlashCommandsAreExpandedWhenTypedDuringARunToo` 失败 |
| 10 | 从消息列表判断结果 | `AChildThatCouldNotStartIsAFailureNotASuccess` 失败 |

都做过，代码都已恢复。

**实验 11（动手）：** 照第 4 节建一个 `~/.pinet/commands/review.md`，在 `pinet` 里试 `/review` 和一个不存在的命令。

## 8. 开放问题

- **没有嵌套深度限制**（沿用 pigo）。子 agent 的工具里如果又有子 agent，可以无限委托下去。
- **恢复会话时看到的是展开后的模板**，不是当时输入的 `/review a.cs`，因为存下来的是发给模型的内容。
- **回复输出到一半时插话，已经显示的半句会重复出现**。第 27 篇就有，pigo 的写法相同。写本篇测试时发现的。

## 9. 自测题

**Q1.** 子 agent 能省什么？

<details><summary>参考答案</summary>

省父 agent 的上下文。中间过程留在子 agent 自己的上下文里，父 agent 只收到结论，之后的请求不用再带着那些内容。

</details>

**Q2.** 为什么两个子 agent 能并行，却没有写任何并行代码？

<details><summary>参考答案</summary>

子 agent 是普通工具，批量执行器本来就并行执行标记为 Parallel 的工具。每个子 agent 有自己的上下文，没有共享的可变状态。

</details>

**Q3.** 为什么用最后一个 `turn_end`，而不是最后一条消息来判断子 agent 的结果？

<details><summary>参考答案</summary>

请求没能发出去时，错误消息不在消息列表里，只在 `turn_end` 事件里。看列表会以为没有出错。

</details>

**Q4.** `allowed-tools: []` 为什么不能当成"没限制"？

<details><summary>参考答案</summary>

写的人明确表示不给工具，结果却给了全部，包括能执行命令的 `bash`。权限相关的配置，含糊时应该偏向更严。

</details>

**Q5.** 为什么 Go 的内置命令 map 不用锁，C# 要用？

<details><summary>参考答案</summary>

Go 的 `init()` 都在 `main` 之前单线程执行。C# 没有这个阶段，初始化可能发生在任何线程、任何时刻。

</details>

**Q6.** skill 和斜杠命令的区别？

<details><summary>参考答案</summary>

skill 由模型决定何时用，在独立的上下文里跑；斜杠命令由你触发，只是把模板换成当前对话里的 prompt。

</details>

## 10. 掌握标准

- [ ] 能画出父 → 子 → 父的过程
- [ ] 能说出子 agent 复用了哪些已有机制
- [ ] 能解释"失败当成成功"的两种情况
- [ ] 能分清子 agent、skill、斜杠命令
- [ ] 完成实验 3、10、11
- [ ] 自测题至少答对 5 道

## 11. 下一站预告

[第 29.1 篇](0029-1-parallel-calls-without-index.md)先修并行工具调用的 bug。之后第 30 篇对应 pigo `5c285b2`：Add PRD for splitting internal/agent into sub-packages。
