# 第 50 篇：一个坏文件，不该影响其他文件

> 对应 pigo 提交：`4e41e3f` Fix skill loading: tolerate scalar allowed-tools, don't abort on bad file
> 预计学习时间：50 分钟

## 1. 这次改了什么

第 29 篇写好了读取 skill 的代码，但 `pinet` 命令一直没有用它。这次接上：放在 `~/.agents/skills` 里的 skill，可以在界面里用 `/<名字>` 调用。

```text
~/.agents/skills/
├── summarize/SKILL.md      →  /summarize
└── review.md               →  /review
```

`~/.agents/skills` 是多个 agent 工具共用的目录，里面的文件是不同的人按不同的习惯写的。原来的代码遇到这种目录有两个问题：

1. 有一个文件写错，**所有** skill 都消失；
2. `allowed-tools` 只接受列表，而很多真实的 skill 写成一个字符串，会被当成写错。

两个问题叠加，后果就很严重：一个写法稍有不同的 skill，会让整个目录失效。

| 文件 | 改动 |
|------|------|
| `src/PiNet.Runtime/Skills.cs` | 逐个文件处理错误；`allowed-tools` 接受字符串；`ToSlashCommand` |
| `src/PiNet.Runtime/SlashCommand.cs` | 斜杠命令同样逐个文件处理 |
| `src/PiNet.Cli/Interactive.cs` | 加载 skill；提示；`/help` 缩短说明 |
| `src/PiNet.Cli/Cli.cs` | `PINET_SKILLS_DIR` |

## 2. 逐个处理错误

第 29 篇的想法是：文件写错就报错，否则你会奇怪"为什么我的 skill 不见了"。这个想法没有错，错在**报错的范围**：一个文件的问题，变成了整个目录的问题。

现在同时返回两样东西：

```csharp
public sealed record LoadedFiles<T>(IReadOnlyList<T> Items, IReadOnlyList<string> Errors);

var (skills, errors) = Skill.LoadDirectory(directory);
```

能用的照常用，不能用的说明原因。Go 里返回"结果和错误"是常见写法，而 C# 的异常只能二选一：要么有结果，要么有异常。所以这里不用异常，把错误当作普通数据返回。

| 做法 | 坏文件 | 其他文件 | 用户知道吗 |
|------|--------|---------|-----------|
| 遇到错误就停（原来） | 不能用 | **不能用** | 知道 |
| 忽略错误 | 不能用 | 能用 | **不知道** |
| **收集错误（现在）** | 不能用 | 能用 | 知道 |

> 处理一批互不相关的东西时，让每一个独立成败，最后一起报告。

界面里这样显示：

```text
skills not loaded:
  skill …/broken/SKILL.md: missing YAML frontmatter (file must start with '---')
```

最多列出 5 个，多出来的写"… and 2 more"，免得一打开就是满屏的错误。

### 斜杠命令也有这个问题

`~/.pinet/commands` 用的是同一段读取代码，同样会因为一个文件写错而全部消失。pigo 这次只修了 skill。pi-net 的两者共用代码，所以一起修好。

## 3. 接受不同的写法

```yaml
allowed-tools: [read, bash]             # 列表
allowed-tools: Bash(git:*), Read        # 字符串，用逗号分隔
allowed-tools: Bash(git:*) Read         # 字符串，用空格分隔
```

YamlDotNet 默认按属性的类型解析，`List<string>` 遇到字符串就报错。用 `IYamlTypeConverter` 可以自己决定怎么读：

```csharp
if (parser.TryConsume<Scalar>(out var scalar))
{
    return /* 空 */ ? null : Split(scalar.Value);
}
parser.Consume<SequenceStart>();
```

### 括号里的分隔符

`Bash(npm run test:*)` 是**一个**条目，里面的空格不是分隔符。所以拆分时要记住当前在几层括号里，只在括号外拆。

用真正的 pigo 解析同样的内容：

| 写法 | pigo | pi-net |
|------|------|--------|
| `Bash(git:*) Read` | 一个条目：`Bash(git:*) Read` | 两个条目 |
| `Bash(npm run a, b:*), Read` | 三个条目，括号被拆开 | 两个条目 |

### "没写"和"写了空的"

第 29 篇规定：没有 `allowed-tools` 表示全部工具，空列表表示一个都不给。字符串也要保持这个区别：

| 写法 | 含义 |
|------|------|
| `allowed-tools:`（后面什么都没有） | 没写，全部工具 |
| `allowed-tools: ""` | 空的，一个都不给 |

pigo 把两种都当成全部工具。涉及权限时，拿不准就少给。

## 4. 作为斜杠命令的 skill

```csharp
public SlashCommand ToSlashCommand() =>
    new(Name, Description, SlashCommandSource.User, args => SlashCommand.Expand(Body, args));
```

现在 skill 有两种用法：

| | 斜杠命令（这次接上） | 子 agent（第 29 篇，仍只有库） |
|---|---|---|
| 谁触发 | 你输入 `/名字` | 模型 |
| 在哪里运行 | 当前对话 | 独立的上下文 |
| 正文 | 作为你的下一条消息 | 作为系统提示 |
| `allowed-tools`、`model` | **没有作用** | `allowed-tools` 有作用 |

请注意最后一行：一个写着 `allowed-tools: Read` 的 skill，用 `/名字` 调用时，模型仍然可以执行 `bash`。pigo 相同。skill 的正文会原样成为你说的话，所以只安装你信任的 skill。

### 重名时谁优先

内置命令 > 你在 `~/.pinet/commands` 里写的命令 > skill。

pigo 里 skill 会覆盖你自己的命令，而且没有提示。共用目录里的 skill 可能是别的工具装进来的，不应该悄悄换掉你专门为 pinet 写的命令。被挡住的 skill 会在启动时列出。

### `/help` 要缩短说明

skill 的说明是写给模型看的，可以很长。我电脑上的 9 个 skill 里，最长的有 991 个字符。`/help` 现在每条只显示前 80 个字符。

## 5. pigo 的这个提交无法编译

用 pigo 的这个提交实际编译，结果是：

```text
interactive.go:179:4: m.SetModelPicker undefined
interactive.go:385:32: undefined: tui.PickerItem
```

它提前用了下一个提交才加入的模型选择器。应该是提交时把一部分改动分错了。pi-net 把选择器留给第 51 篇。

> 每个提交都应该能单独编译，否则以后用 `git bisect` 查问题时，会停在一个无法测试的地方。

## 6. 还没有做的

- **模型不知道有哪些 skill**，只能由你输入 `/名字`。pigo 后来在 `a83814c`（#302）里把清单放进系统提示。
- **相对路径**：skill 正文里写"参考 `reference.md`"时，模型不知道文件在哪个目录。pigo 也是在同一个提交里说明的。
- **不检查名字**：名字里有空格的 skill 无法用 `/` 调用。pigo 后来在 `48aaba9`（#301）里加入检查。
- **工具名要完全一致**：`allowed-tools` 里写 `Read`，匹配不到 pinet 的 `read`。只影响子 agent 的用法，结果是少给工具。

## 7. 测试

950 个测试通过（之前 933 个，新增 17 个）。另外用本机真实的 `~/.agents/skills` 读了一遍：9 个全部成功。没有用真实的模型执行 skill，因为它展开后就是一条普通的消息。

| 测试 | 验证什么 |
|------|---------|
| `ABadSkillIsReportedAndHidesNoOther` | 写错的文件和打不开的文件，都不影响其他 |
| `AllowedToolsMayBeAListOrAString` | 10 种写法 |
| `AnUnusableToolListIsAnError` | 其他形状仍然报错，不会当成"全部工具" |
| `ASkillIsAlsoASlashCommand` | 展开和参数 |
| `SkillsAreSlashCommands` | 整个命令：好的能用，坏的有提示 |
| `YourOwnCommandWinsOverASkill` | 重名时的顺序和提示 |
| `ManyBadSkillsGiveOneShortNotice` | 提示不会太长 |

测试把 skill 目录指向临时目录，不会读到你真实的 skill。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 遇到坏文件就抛出异常（回到原来的状态） | 4 个测试失败 |
| 2 | 不用 `ToolListConverter` | 所有字符串的写法都失败，`SkillsAreSlashCommands` 也失败 |
| 3 | 拆分时不看括号 | `Bash(npm run a, b:*)` 那一项失败 |
| 4 | "没写"当成空列表 | `allowed-tools:` 和 `allowed-tools: null` 两项失败 |
| 5 | 先加命令，再加 skill（pigo 的顺序） | `YourOwnCommandWinsOverASkill` 失败 |
| 6 | `/help` 不缩短说明 | `HelpListsEveryCommandWithItsDescription` 失败 |

都在临时副本里做过。

## 9. 自测题

**Q1.** 为什么不干脆忽略写错的 skill？

<details><summary>参考答案</summary>

用户会发现 skill 不见了，却不知道为什么。跳过它，但要说明原因。

</details>

**Q2.** `LoadDirectory` 为什么不再抛出异常？

<details><summary>参考答案</summary>

抛出异常就不能返回结果，已经成功读取的 skill 会一起丢掉。部分成功要同时返回结果和错误。

</details>

**Q3.** 为什么不能简单地用逗号和空格拆分 `allowed-tools`？

<details><summary>参考答案</summary>

`Bash(npm run test:*)` 里的空格属于这个条目。只能在括号外拆分。

</details>

**Q4.** `allowed-tools: Read` 的 skill，用 `/名字` 调用时能执行 `bash` 吗？

<details><summary>参考答案</summary>

能。斜杠命令只是把正文变成当前对话里的一条消息，工具还是当前对话的工具。这个限制只对子 agent 有效。

</details>

**Q5.** 为什么你自己的命令要优先于同名的 skill？

<details><summary>参考答案</summary>

skill 目录由多个工具共用，里面的文件不一定是你放的。装一个 skill 不应该悄悄改变你已有的命令。

</details>

## 10. 掌握标准

- [ ] 能说出处理一批文件时的三种错误策略和各自的后果
- [ ] 能解释什么时候该返回错误，而不是抛出异常
- [ ] 能写出一个简单的 `IYamlTypeConverter`
- [ ] 能分清 skill 的两种用法
- [ ] 完成实验 1、3、5
- [ ] 自测题至少答对 4 道

## 11. 下一站预告

第 51 篇对应 pigo `4b9af6c`：输入 `/` 时弹出命令菜单，并用列表选择模型。
