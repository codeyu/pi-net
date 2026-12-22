# 第 53 篇：先问，再动手

> [路线图](roadmap.md)第 2 组：安全
> 对应 pigo 提交：`45524ed`、`823ff6a`、`4254447`、`fdc26f2`、`c8fa36b`、`ebb0a5e`、`4a0994d`、`9cc0d1f`（第 60、77、91、216、356、357、371、374 个）
> 预计学习时间：75 分钟

## 1. 这次改了什么

以前模型说执行什么，pinet 就执行什么。现在，在交互界面里执行命令或修改文件之前，会先问你：

```text
pinet(m/x)> go
第 1 次：
allow bash?
echo 你好 > made1.txt
[y]es, this once / [a]ll of this session / [N]o: y
→ bash {"command":"echo 你好 > made1.txt"}
```

不想每次都回答，可以信任一个目录，或者直接减少模型能用的工具：

| 新增 | 作用 |
|------|------|
| `/trust` | 显示当前目录是否受信任 |
| `/trust on`、`/trust off` | 信任或不信任这个目录及其子目录，会保存 |
| `/trust once` | 只在这次会话里信任，不保存 |
| `--approve`、`-a` | 启动时就做 `/trust once` |
| `--allowed-tools read,grep` | 只提供这些工具 |
| `--disallowed-tools bash` | 去掉这些工具，优先于上一个 |
| `--no-skills` | 不加载 skill |

| 文件 | 作用 |
|------|------|
| `PiNet.Runtime/TrustStore.cs`（新） | 读写 `~/.pinet/trust.json` |
| `PiNet.Cli/Approvals.cs`（新） | 什么时候要问、问题里写什么；`ToolPolicy` 处理工具名单 |
| `PiNet.AgentCore/Event.cs` | 新事件 `ToolApprovalEvent` |
| `Repl.cs`、`Tui/` | 各自的提问方式 |

## 2. 两道门

```text
全部工具 ──► 工具名单 ──► 模型看得到的工具 ──► 模型调用 ──► 确认 ──► 执行
            启动时决定                                    每次决定
```

**名单**在注册时就把工具去掉。模型不知道有这个工具，也就没有"批准"可言。它在单次执行（`-p`）里同样有效。

**确认**针对每一次调用。单次执行没有人可以回答，所以不会问，这一点和 pigo 相同。因此在脚本里运行时，要靠名单来限制：

```powershell
pinet -p "总结这个项目" --allowed-tools read,grep,find
```

名单写错必须报错。`--disallowed-tools bsh` 如果只是被忽略，你会以为 `bash` 已经禁用。所以不认识的名字、空的名单、一个工具都不剩，都会以退出码 2 结束。

## 3. 出错时偏向哪一边

安全代码最重要的问题是：**遇到没想到的情况，它会放行还是拦下？** 拦下叫 fail closed，放行叫 fail open。

| 情况 | pigo | pi-net |
|------|------|--------|
| `trust.json` 损坏 | 整个检查关闭，不再询问 | 什么都不信任，照常询问，也不覆盖这个文件 |
| 以后新增的工具、插件工具 | 不问（只列出三个要问的工具） | 要问（只列出三个不用问的工具） |
| 命令很长 | 只显示前 200 个字符 | 全部显示 |
| 使用 TUI 时 | 从不询问 | 与 REPL 一样 |
| 等待回答时被打断 | — | 当作"不" |

第二行只差一个写法：

```csharp
internal static readonly string[] FreeTools = ["read", "grep", "find"];
```

列出"要问的"，忘记更新时会漏掉危险的工具。列出"不用问的"，忘记更新时只是多问一次。

C# 里还有一个小办法：让 `No` 成为枚举的 0，这样忘记赋值时得到的就是"不"。

```csharp
public enum ToolApproval { No = 0, Once, Session }
```

## 4. 让人看清楚要批准什么

用户只能批准自己看到的内容，所以问题本身也可能被攻击：

- **藏在后面**：`echo ok` 加 5000 个空格，再加 `; rm -rf ~`。截断之后只看得到 `echo ok`。所以命令完整显示。
- **看不见的字符**：ESC 序列可以把后面的文字变成隐藏，回车可以让后面的内容盖住前面的，Unicode 的"从右到左"标记可以颠倒显示顺序。这些字符写成 `\u001b`、`\u202e` 这样的形式，既不执行，也不悄悄删除。

写文件的内容可能很长，只显示前 30 行，并说明还有多少行。

> 第 52 篇在输出普通文字时直接去掉控制字符。这里却要显示出来，因为它们的存在本身就是你该知道的事。

## 5. 问题怎样到达界面

确认的 hook 在 agent 循环的线程上运行，界面在自己的线程上绘制。最直接的办法是给 hook 一个回调函数，但是这样问题可能比前面的文字先显示出来，因为那些文字还在事件流里排队。

所以问题本身也是一个事件，走同一条流：

```text
循环：  … 文字 ─ 文字 ─ 要调用 bash ─ ToolApprovalEvent ─(等待)─► 执行
                                            │              ▲
界面：  … 文字 ─ 文字 ──────────────────── 显示问题 ── 回答 ─┘
```

事件里带着一个 `TaskCompletionSource<ToolApproval>`。这相当于 Go 里在消息中放一个应答用的 channel：

```csharp
await ask(question);
answer = await question.Answer.Task.WaitAsync(cancellationToken);
```

`WaitAsync` 使打断有效：按 Ctrl+C 后不再等待，当作拒绝。

还有两点要注意：

- `RunContinuationsAsynchronously` 必须写。否则界面线程一回答，就会接着执行工具，界面会卡住。
- 工具可能并行执行，而界面一次只能问一个问题。所以用 `SemaphoreSlim` 排队；轮到自己时再检查一次信任，因为前一个回答可能是"这次会话都可以"。

## 6. 两个界面各自的陷阱

**TUI：你可能正在打字。** 运行中可以输入插话。如果问题出现时按 `y` 就算同意，那么正在输入 "yay" 的人就会批准一个没看过的命令。所以：

- 光标默认在"No"；
- 只有 ↑/↓、Enter、Esc 用来回答，字母仍然进入输入框。

**REPL：控制台的读取不能取消。** 第一版在 Ctrl+C 之后仍然停在问题上，要再按一次 Enter 才能继续。原因是 `ReadLine` 没有办法中途停下。解决办法是不去停它，而是让下一个提示符**接手同一个读取**：

```csharp
var reading = _reading ??= Task.Run(input.ReadLine);
Task.WaitAny([reading], cancellationToken);
```

这个问题是在真实的控制台里发现的，用 `StringReader` 的测试都通过了，因为它从不等待。

## 7. 信任文件

```json
{
  "C:\\work": true,
  "C:\\work\\downloads": false
}
```

从当前目录开始往上找，**最近的决定**有效。所以可以信任 `C:\work`，但排除里面的 `downloads`。`C:\workshop` 不受影响，因为是按目录比较，而不是按文字开头比较。

每次询问都重新读文件，每次保存前也先读一遍。这样同时运行两个 pinet，不会互相覆盖对方的决定。两个进程恰好在同一瞬间保存时，仍可能丢掉其中一个，结果只是再问一次。

`/trust off` 会同时取消"这次会话都可以"，而且是先取消、再保存，这样即使保存失败，也会重新开始询问。

## 8. 没有照做的地方

| pigo | pi-net | 原因 |
|------|--------|------|
| 第一次进入目录时弹出对话框 | 启动时提示一行，用到时才问 | 刚启动时，你还不知道它要做什么 |
| 单独的 `/trust` 表示信任 | 只显示状态 | 想看一眼状态的人，不应该因此给出权限 |
| 拒绝后只说被拦下 | 告诉模型不要换个办法绕过，去问用户 | 否则模型可能改用另一个工具做同样的事 |
| 配置文件里的命名密钥（`4a0994d`） | 移到第 6 组 | 需要先有配置文件 |
| 清理子 agent 的环境变量 | 移到第 11 组 | 子 agent 还没有独立进程 |

`45524ed` 限制文件工具只能访问当前目录，第 12～16 篇做这些工具时已经实现。

## 9. 它不能保证什么

确认是**准入控制**，不是隔离。你批准的命令以你的权限运行，可以做任何事。`read`、`grep`、`find` 不会问，它们能读到的内容会发给模型服务商。信任一个目录，也就信任了模型在那里读到的一切，包括别人写的文件里的指令。

处理不信任的内容时，请在容器或虚拟机里运行。

## 10. 测试

1061 个测试通过（之前 1013 个，新增 48 个）。

| 测试 | 验证什么 |
|------|---------|
| `OnlyToolsKnownToBeHarmlessDoNotAsk` | 不认识的工具也要问 |
| `ADamagedTrustFileTrustsNothingAndIsNotOverwritten` | 第 3 节 |
| `ACommandIsShownInFull`、`NothingInACommandCanHideOrReorderIt` | 第 4 节 |
| `ParallelCallsAskOneAfterTheOther` | 第 5 节 |
| `FinishingALineThatWasBeingTypedAgreesToNothing` | 第 6 节，TUI |
| `CtrlCAtAQuestionIsANoAndTheNextLineIsAPrompt` | 第 6 节，REPL |
| `TheNearestDecisionCounts`、`TwoProcessesKeepEachOthersDecisions` | 第 7 节 |
| `AToolListThatDoesNotDoWhatItSaysIsAnError` | 第 2 节，交互和单次执行 |

在真实的 Windows 控制台里，TUI 和 REPL 都验证过：回答之前文件没有出现；同意后出现；第二次拒绝后没有出现。这也是 TUI 第一次在真实控制台里运行。免费模型的真实调用也试过一次：拒绝后，模型没有绕过，而是告诉用户无法创建文件。

> 在日文系统的旧式控制台里，TUI 提示行中的 `↑↓` 会与后面的文字重叠，因为那里把箭头算作两格宽。这不影响选择，命令菜单也有同样的问题，还没有修。

## 11. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 改成列出"要问的工具" | 7 个测试失败 |
| 2 | 命令截断到 200 个字符 | `ACommandIsShownInFull` 失败 |
| 3 | 信任文件损坏时返回 `true` | `ADamagedTrustFileTrustsNothingAndIsNotOverwritten` 失败 |
| 4 | `/trust off` 不取消会话的信任 | `OffAlsoEndsTheTrustOfTheSession` 失败 |
| 5 | TUI 默认选中"Yes" | 2 个测试失败 |
| 6 | 忽略名单里不认识的名字 | `AToolListThatDoesNotDoWhatItSaysIsAnError` 失败 |
| 7 | 按文字开头判断上级目录 | `TheNearestDecisionCounts` 失败 |
| 8 | 提问不排队 | `ParallelCallsAskOneAfterTheOther` 失败 |
| 9 | 去掉 `ReadLine` 里对取消的再次检查 | `ALineThatComesWithCtrlCIsNotLost` 失败 |

都在临时副本里做过。

第 9 个实验一开始没有被抓到，重复 20 次也没有。查下去才发现，是对后果的理解错了：原以为与 Ctrl+C 同时到达的 "yes" 会让工具运行，其实不会，因为运行已经取消。真正的后果是那一行输入会丢失。**实验没有被抓到时，可能是测试不够，也可能是你对代码的理解不对。**

## 12. 自测题

**Q1.** 为什么列出"不用问的工具"，而不是"要问的工具"？

<details><summary>参考答案</summary>

名单总有忘记更新的时候。列出不用问的，新工具默认会问，最多是麻烦一点；列出要问的，新工具默认放行，可能造成损害。

</details>

**Q2.** `trust.json` 损坏时，为什么不能当作空文件，然后继续保存？

<details><summary>参考答案</summary>

判断时当作"什么都不信任"是对的。但是保存会覆盖原来的内容，丢掉用户之前的决定，包括"不信任"的决定。

</details>

**Q3.** 为什么问题要作为事件走同一条流，而不是直接调用界面？

<details><summary>参考答案</summary>

这样它会排在前面的文字之后，而且由界面自己的线程处理，不需要加锁。

</details>

**Q4.** 为什么控制字符在问题里要显示成 `\u001b`，而不是直接去掉？

<details><summary>参考答案</summary>

去掉之后，看到的内容与要执行的内容不同。命令里出现这样的字符本身就很可疑，用户应该知道。

</details>

**Q5.** 有了执行前的确认，为什么仍然需要工具名单？

<details><summary>参考答案</summary>

单次执行没有人回答，只能靠名单限制。而且名单不依赖人的注意力，被问很多次之后，人会习惯性地同意。

</details>

## 13. 掌握标准

- [ ] 能说出两道门各在什么时候起作用
- [ ] 能解释 fail closed，并举出本篇的两个例子
- [ ] 能画出问题和回答经过的路线
- [ ] 能说出确认不能防止什么
- [ ] 自己试过同意、拒绝、`/trust on` 和 `/trust off`
- [ ] 完成实验 1、3、5
- [ ] 自测题至少答对 4 道

## 14. 下一站预告

第 3 组：上下文压缩。对话越长，每次发送的内容越多，最后会超出模型的上限。下一篇估算 token、选择切点，并把较早的内容换成摘要。
