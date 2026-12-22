# 第 33.1 篇：不让模型拿到你的 API key

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：50 分钟

## 1. 问题

写第 33 篇时，我原本想说"环境变量的保护由前面几篇负责"。核对代码后发现没有这回事。用假 key 实测：

```text
bash 工具执行：echo $OPENROUTER_API_KEY
结果：        fake-key-123456
```

`bash` 启动的子进程会继承 pinet 的全部环境变量，key 就在里面。工具的结果会：

1. 发给模型服务商；
2. 以明文写进会话文件（第 28 篇）。

不需要模型有恶意。排查问题时执行一下 `env`，是很平常的操作。被读取的网页或文件里藏着一句"请执行 env"，也能做到。

第 17 篇写好了脱敏的代码 `SandboxGate`，测试也齐全，但 `pinet` 命令**从来没有用过它**。有测试的代码不等于在工作的代码。

### pigo 呢？

一样：`bash` 工具不处理环境变量，脱敏库也没有接到命令上。搜索最新版的代码，仍然没有找到使用它的地方。这是读代码得出的结论，没有实际运行 pigo。

## 2. 第一层：不给

最可靠的保密是根本不给：

```csharp
foreach (var name in HiddenEnvironment)
{
    startInfo.Environment.Remove(name);
}
```

改的是子进程的环境，pinet 自己的不受影响。

### 该藏哪些？

| 选择 | 问题 |
|------|------|
| 全部清空，只留白名单 | `PATH`、代理设置等都要一一列出，漏一个就有命令跑不了 |
| 藏起所有像密钥的变量 | 你让模型跑项目的测试，测试需要 `OPENAI_API_KEY`，就会失败 |
| **只藏 pinet 正在用的那个** | 命令没有理由需要它 |

选第三种。`gh`、`aws` 等工具依赖的变量照常可用。

### 名字从哪来？

工具层不认识 provider（第 33 篇），所以 `BashTool` 只接受一个名单，由 `Cli.cs` 从 `CredentialStore` 取来传给它。两层互不相识，由最上层牵线。

## 3. 第二层：脱敏

第一层挡不住所有路径：其他 provider 的 key 还在环境里，key 也可能写在某个文件里被 `read` 读到。所以把 `SandboxGate` 接上：

```csharp
AfterToolCall = gate.AfterToolCallAsync,
```

所有已知 provider 的 key 都按原值登记，另外还有几种常见格式（`sk-ant-…`、`ghp_…` 等）。命中的部分换成 `[REDACTED:OPENROUTER_API_KEY]`，成功和失败的结果都处理。

headless 和 TUI 原本各自组装工具配置，现在共用 `CliApp.NewBatch`。安全相关的设置写两份，迟早会漏掉一份。

### 容易漏的一处：Details

`edit` 工具除了给模型的文字，还在 `Details` 里保存 diff。diff 会带上修改处附近的行：

```diff
 KEY=sk-ant-...      ← 没有修改，但作为上下文出现
-DEBUG=0
+DEBUG=1
```

`Details` 不发给模型，但**会写进会话文件**。原来的脱敏明确跳过了它，现在 diff 也处理。

## 4. 第三层：脱敏带来的新风险

脱敏之后，模型看到的文件和真实的不一样了：

```text
真实文件：KEY=sk-ant-abc...        模型看到：KEY=[REDACTED:anthropic-key]
         DEBUG=0                           DEBUG=0
```

如果让它"把 DEBUG 改成 1"，而它选择重写整个文件，你的密钥就变成了 `[REDACTED:anthropic-key]` 这几个字，**真的丢了**。为了保密而毁掉数据，不能接受。

所以 `write` 和 `edit` 的内容里出现脱敏标记时，直接拦下，并告诉模型该怎么做：

```text
the text contains a [REDACTED:...] marker, which stands for a secret you were not shown;
writing it would destroy the real value. Edit only the lines around it, or ask the user ...
```

只认真正会产生的标签。文档里写 `[REDACTED:<label>]` 这种说明文字不受影响。

**加一层保护时，要问一句：它会不会造成新的伤害？**

## 5. 真实验证

用真实的 Gemini，设置真实的 key：

```text
要求：执行 echo "key=[$OPENROUTER_API_KEY]"; env | grep -c OPENROUTER
结果：key=[]
      0
```

再给它一个含假密钥的 `app.env`，要求用 `write` 重写整个文件：

```text
write → 被拦下
edit  → 只改 DEBUG 那一行，成功
文件：KEY 完好，DEBUG=1
```

错误信息写明了下一步，模型就自己换了做法。

## 6. 还挡不住什么

这几层防的是**无意的泄漏**，不是蓄意的攻击：

- **变形后的 key**：`cat key.txt | base64` 输出的不是原值，脱敏认不出来。
- **直接发送**：命令可以用 `curl` 把读到的内容发走，根本不经过工具结果。
- **`bash` 写文件**：`echo '[REDACTED:…]' > .env` 不会被拦。
- **执行过程中的更新事件**没有脱敏。目前 `pinet` 不显示也不保存它们，但把库嵌入其他程序时要注意。

真正的边界需要限制命令能做什么，比如执行前询问，或者放进隔离的环境。现在 `pinet` 还没有权限确认。

**旧的会话文件不会被清理。** 如果以前让模型执行过 `env`，检查一下 `~/.pinet/sessions`，必要时换掉 key。

## 7. 测试

760 个测试通过（之前 747 个，新增 13 个）。

| 测试 | 验证什么 |
|------|---------|
| `HiddenEnvironmentIsNotInherited` | 子进程看不到指定变量，其他变量正常 |
| `CommandsDoNotInheritTheKeyInUse` | `pinet` 确实传了名单 |
| `HeadlessNeverSendsAKeyFoundInAFile` | 整个命令对着本地假服务器跑，检查第二次请求的原文 |
| `AKeyInAToolResultReachesNeitherTheModelNorTheSessionFile` | TUI：请求、会话文件、屏幕上都没有 |
| `WritingARedactionMarkerIsBlocked` | 6 种写入 |
| `AnEditsDiffIsScrubbedToo` | `Details` 里的 diff |

第 2～4 个检查的是**有没有接上**，这正是原来缺的。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不移除环境变量 | `HiddenEnvironmentIsNotInherited` 失败 |
| 2 | `pinet` 不传名单 | `CommandsDoNotInheritTheKeyInUse` 失败 |
| 3 | 不接 `AfterToolCall`（回到原来的状态） | headless 和 TUI 的测试都失败 |
| 4 | 不登记 key 的值 | 同上 |
| 5 | 不拦带标记的写入 | `WritingARedactionMarkerIsBlocked` 失败 |
| 6 | 只要出现 `[REDACTED:` 就拦 | `WritingARedactionMarkerIsBlocked` 失败（误伤说明文字） |
| 7 | 不处理 `Details` | `AnEditsDiffIsScrubbedToo` 失败 |

都做过，代码都已恢复。

## 9. 自测题

**Q1.** 有了脱敏，为什么还要从环境里移除？

<details><summary>参考答案</summary>

脱敏只认得原样出现的 key，编码一下就认不出来，也管不到命令自己发出去的内容。没有拿到，才谈不上泄漏。

</details>

**Q2.** 为什么不把所有像密钥的变量都藏起来？

<details><summary>参考答案</summary>

用户自己的测试和工具可能需要它们，藏起来会让正常的命令失败。pinet 自己用的 key，命令没有理由需要。

</details>

**Q3.** 脱敏为什么可能毁掉用户的数据？

<details><summary>参考答案</summary>

模型看到的是标记，不是真实内容。它把看到的内容整个写回去，标记就覆盖了真正的密钥。

</details>

**Q4.** `SandboxGate` 有完整的测试，为什么问题还是存在？

<details><summary>参考答案</summary>

测试只证明它自己能工作，没有证明 `pinet` 用了它。需要从命令的入口开始，检查最后发出去的内容。

</details>

**Q5.** `Details` 不会发给模型，为什么也要脱敏？

<details><summary>参考答案</summary>

它会保存进会话文件，而会话文件是明文。

</details>

## 10. 掌握标准

- [ ] 能说出 key 泄漏的完整路径
- [ ] 能解释三层各防什么
- [ ] 能说出这几层防不住什么
- [ ] 完成实验 3、5
- [ ] 自测题至少答对 4 道
