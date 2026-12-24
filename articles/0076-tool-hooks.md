# 第 76 篇：工具执行前后，运行你的脚本

> [路线图](roadmap.md)第 12 组，第 1 部分
> 对应 pigo 提交：257～261、266～268、270（以最终代码为准）
> 预计学习时间：70 分钟

## 1. 做什么

在 `AGENTS.md` 里写“不要用 `rm -r`”，模型**通常**会遵守。Hook 是另一种办法：在工具执行之前运行你的脚本，由脚本决定可不可以。模型没有办法忘记它。

写在 `~/.pinet/config.toml` 里：

```toml
[[hooks.PreToolUse]]
matcher = "bash"
command = '''
if grep -Eq 'rm +-[a-zA-Z]*r'; then
  echo "rm -r is not allowed here; move the folder to ./trash instead" >&2
  exit 2
fi
'''

[[hooks.PostToolUse]]
matcher = "write|edit"
command = 'case "$PINET_FILE" in *.json) python -m json.tool "$PINET_FILE" "$PINET_FILE" ;; esac'
```

这一篇有两个时刻：

| 时刻 | 用来做什么 |
|------|-----------|
| `PreToolUse` | 禁止一个调用，或者修改它的参数 |
| `PostToolUse` | 格式化、检查，把结果告诉模型 |

提交 prompt、停止、会话开始等时刻在第 2 部分。

## 2. Hook 怎样和 pinet 说话

Hook 是一个普通的命令，用 bash 运行。它从标准输入得到一行 JSON：

```json
{"event_type":"PreToolUse","session_id":"…","project_dir":"C:/work/app",
 "tool_name":"bash","tool_input":{"command":"rm -rf old"}}
```

`PostToolUse` 还有 `tool_response`（结果的文字）和 `is_error`。

它用**退出码**回答：

| 退出码 | `PreToolUse` | `PostToolUse` |
|--------|-------------|---------------|
| 0 | 可以 | 没有话说 |
| 2 | 不可以，stderr 是原因 | stderr 告诉模型 |
| 其他 | 出错了：不执行 | 出错了：告诉用户 |

退出码是 0 时，也可以打印 JSON，做更细的控制：

```json
{"decision":"block","reason":"…"}
{"updatedInput":{"command":"ls -la"}}
{"additionalContext":"2 warnings"}
```

为什么用命令，而不是 C# 接口？任何语言都可以写，不需要编译。标准输入、退出码和环境变量是所有程序都懂的语言。

**没有 JSON 工具怎么办？** 很多例子用 `jq` 读取 JSON，但是 Git Bash 里没有 `jq`。所以 pinet 还提供环境变量：`PINET_EVENT`、`PINET_TOOL`、`PINET_FILE`、`PINET_PROJECT_DIR`。大部分 hook 只需要它们。

## 3. 出错时，可以还是不可以？

这是最重要的一个决定。

- **fail-open**：hook 出错时，继续执行。
- **fail-closed**：hook 出错时，不执行。

pigo 是 fail-open。我们在它的副本里运行了它自己的例子 `block-rm-rf`，这台电脑没有安装 `jq`：

```text
pigo: hooks: PreToolUse: hook exited with code 127: … jq: command not found
  RAN with {"command":"rm -rf /tmp/x"}
```

用户以为受到保护，其实没有。

pi-net 选择 fail-closed：`PreToolUse` 出错、超时，或者说了看不懂的话，工具都不执行，并说明怎样修。代价是：一个只写日志的 hook 坏了，工具也会停。但是这个错误**马上能看到**，而前一种错误要等文件丢了才看到。

> 安全检查没有得到回答，不等于得到了“可以”。

同样的理由，这些都是错误，而不是忽略：

| 你写的 | pigo | pi-net |
|--------|------|--------|
| `{"decision":"deny"}` | 执行 | 不执行：只能是 `block` 或 `approve` |
| 别的 agent 的格式（`hookSpecificOutput`） | 执行 | 不执行：不认识这个字段 |
| 事件写成 `PreTooluse` | 永远不运行 | pinet 不启动，说明原因 |
| `matcher = "Bash"` | 永远不匹配 | 不区分大小写 |
| `matcher = "Reed"` | 永远不匹配 | 启动时提示没有这个工具 |

`PostToolUse` 不一样：工具已经执行了，不能取消。它出错时只告诉用户。

## 4. 顺序

一个调用经过这些步骤：

```
参数检查 → PreToolUse → 再次检查参数 → 询问用户 → 执行 → 隐藏密钥 → PostToolUse → 模型
```

**为什么 hook 在询问之前？** Hook 可以修改参数。pigo 的顺序相反，我们实际得到的输出是：

```text
user is ASKED about {"command":"rm -rf /tmp/x"}
RAN with {"command":"something else"}
```

用户同意了一个命令，执行的是另一个。在 pi-net 里，用户看到的就是最后要执行的。这也避免了多余的询问：hook 禁止的调用不会再问你。

**`{"decision":"approve"}` 能跳过询问吗？** 不能。它只表示“我没有意见”。

**为什么隐藏密钥在 PostToolUse 之前？** Hook 可能把结果写进日志或发到别处。它自己输出的文字也要再检查一次，才能给模型。

**多个 hook** 按顺序运行，后一个看到前一个修改过的参数。pigo 里每个 hook 都看到原来的参数，最后一个修改生效，前面的修改会丢失。

## 5. 告诉模型真相

有两种情况，模型的记忆会和事实不同：

1. **参数被修改了。** 对话里记录的是模型要求的命令。所以结果的末尾会加上：`[a hook of the user changed the arguments of this call to …]`。
2. **格式化程序修改了文件。** 模型记得它写的内容，下一次 `edit` 会找不到 `old_string`。pinet 在 hook 前后比较文件，有变化就告诉模型先重新读取。

`/rewind` 不需要修改：第 66 篇在每一轮**结束时**才记录文件，所以格式化也算在这一轮里。

## 6. 项目的 hook

项目可以有自己的 hook，写在 `.pinet/hooks.toml`，格式相同。这很方便，也很危险：克隆一个仓库，就可能执行别人写的命令。

规则和第 73 篇的项目命令一样：**信任目录之后才运行**。没有信任时，启动时会说有几个 hook 没有运行，`/hooks` 列出完整的命令，方便你决定。

- 这个文件里只能写 hook。如果可以写 `base_url`，你的 key 就会发到别人的服务器。
- 文件只在启动时读取。agent 在运行中修改了它，要到下一次启动才有效。
- 单次执行（`-p`）没有人回答问题，所以只看以前保存的信任，或者 `--approve`。

## 7. Hook 不是沙箱

上面的例子禁止 `rm -r`，但是模型还可以用 `find -delete`，或者写一个 Python 脚本。Hook 能防止**常见的错误**，不能防止故意绕过。

Hook 以你的身份运行，拥有你的全部权限。

## 8. 与 pigo 的不同

除了上面说过的：

| | pigo | pi-net |
|---|------|--------|
| 配置 | `config.json`，三层结构 | `config.toml`，一个 hook 一段 |
| 正则 | 匹配名字的一部分：`bash.*` 也匹配 `kill_bash` | 匹配整个名字 |
| 一个写错的 hook | 跳过并警告 | 说明错误，不启动 |
| 出错的提示 | 写到 stderr，全屏界面里看不到 | 显示在对话里 |
| 超时 | 结束 shell，它启动的程序还在 | 全部结束 |
| 有哪些 hook | 看不到 | `/hooks` |
| `tool_response` | 内容的 JSON 数组 | 文字 |

## 9. 没有做的

- **其他时刻**：第 2 部分。
- **同时运行多个 hook**：参数要一个接一个地传，所以按顺序。
- **`PreToolUse` 的 `additionalContext`**：pigo 会悄悄忽略；这里是错误。

## 10. 测试

一共 1910 个测试，全部通过（新增 50 个）。Hook 都在真正的 bash 里运行。

| 测试 | 检查什么 |
|------|---------|
| `AHookThatFailsStopsTheCallToo` | 七种出错的方式 |
| `ChangedArgumentsAreWhatTheUserIsAskedAbout` | 第 4 节的顺序 |
| `AfterACallThatDidNotRunThereIsNothingToSay` | 被禁止的调用没有 `PostToolUse` |
| `TheModelIsToldWhenAFormatterChangedTheFile` | 第 5 节 |
| `HooksMayBehaveBadly` | 不读输入、留下后台程序、输出 3 MB |
| `AFolderThatIsNotTrustedRunsNothing` | 第 6 节 |
| `ASubAgentHasTheHooksToo` | 子 agent 不能绕过 hook |

**破坏实验**：改坏 42 处，第一次发现 33 处。7 处是测试不够，补上以后都能发现，例如：模型的 key 是否真的没有给 hook，界面里的子 agent 是否也有 hook。另外 2 处测试看不到：限制内存的上限，和忽略“hook 没有读输入就结束”的异常。

**真实验证**（Gemini，用上面的两个 hook）：

```text
→ bash rm -rf old
← bash failed: blocked by a hook of the user: rm -r is not allowed here; move the folder to ./trash instead
→ bash mkdir -p trash && mv old trash/
```

模型照着原因换了做法。所以**原因要写清楚应该怎样做**，不要只写“禁止”。写入 `a.json` 之后，它也发现文件被重新格式化了。

## 11. 动手实验

**实验 1**：写一个 `PostToolUse`，在修改 `.cs` 文件以后运行 `dotnet build`，失败时用退出码 2 把错误告诉模型。看它会不会自己修复。

**实验 2**：把 `command` 改成一个不存在的程序，让 agent 执行 `ls`。你看到什么？

**实验 3**：在 `ToolExecutor` 里把 `PreToolUse` 移到 `BeforeToolCall` 之后。哪个测试会失败？

## 12. 自测题

**Q1.** `AGENTS.md` 里的规则和 hook 有什么不同？

<details><summary>参考答案</summary>

`AGENTS.md` 是给模型的文字，它可能忘记或误解。Hook 是程序，每次都会执行，由退出码决定。需要保证的规则用 hook，需要判断的规则用文字。

</details>

**Q2.** fail-open 和 fail-closed 分别适合什么？

<details><summary>参考答案</summary>

安全检查适合 fail-closed：没有得到“可以”就不做。日志、通知这样的附加功能适合 fail-open，它们坏了不应该影响主要的工作。

</details>

**Q3.** 为什么先运行 hook，再询问用户？

<details><summary>参考答案</summary>

Hook 可能修改参数。如果先询问，用户同意的内容和真正执行的内容可能不同。

</details>

**Q4.** 为什么格式化以后要提醒模型重新读取？

<details><summary>参考答案</summary>

模型记得的是它写入的内容。`edit` 要求 `old_string` 和文件完全一致，格式化以后就找不到了。

</details>

**Q5.** 为什么项目的 `hooks.toml` 需要信任？

<details><summary>参考答案</summary>

里面是可以执行任何操作的命令，可能是别人写的。没有这个限制，只要在克隆的仓库里启动 pinet 并让它读一个文件，就会执行别人的代码。

</details>

## 13. 掌握标准

- [ ] 能写一个禁止某个命令的 hook
- [ ] 能写一个修改文件以后自动检查的 hook
- [ ] 能解释 fail-open 和 fail-closed
- [ ] 能画出一个工具调用经过的步骤
- [ ] 完成实验 1

## 14. 下一站预告

第 2 部分：其他时刻的 hook。其中最有意思的是 `Stop`：agent 准备停下时，你的脚本可以说“测试还没有通过，继续”。
