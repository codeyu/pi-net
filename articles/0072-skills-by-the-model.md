# 第 72 篇：让模型自己选用 skill

> [路线图](roadmap.md)第 10 组，第 1 部分
> 对应 pigo 提交：166、180～185、196（以最终代码为准）
> 预计学习时间：45 分钟

## 1. 做什么

到第 71 篇为止，skill 要由你输入 `/名字` 才会使用。你必须记得它，也必须知道它适合现在的工作。

这一篇之后，模型知道有哪些 skill，需要时自己加载：

```
> 根据 log.txt 写发布说明
told the model: 1 skill can be loaded with the skill tool
→ skill release-notes
← skill: Read reference/style.md of this skill first …
→ read C:\Users\…\release-notes\reference\style.md
```

## 2. 渐进披露

一个 skill 的正文可能有几万个字符。如果把所有正文都放进对话，每次请求都要付费，而大部分内容用不到。

所以分三层，用到时才给：

| 层 | 内容 | 什么时候给模型 |
|----|------|--------------|
| 1 | 名字和一句描述 | 对话开始时，全部 |
| 2 | `SKILL.md` 的正文 | 模型加载这个 skill 时 |
| 3 | 文件夹里的其他文件 | 正文提到，模型去读时 |

> 这叫**渐进披露**（progressive disclosure）。先给目录，再给需要的章节。

所以**描述**很重要：模型只看描述来决定用不用。好的描述要写“做什么”和“什么时候用”。

## 3. 名单放在哪里？

pigo 放在 system prompt 里。这对 pi-net 有一个问题：恢复会话时，system prompt 是当时保存的。昨天的会话今天恢复，新安装的 skill 就不在里面。

能不能在恢复时换掉 system prompt？也不好：第 70 篇说过，已经发给模型的内容最好不要改变。

所以 pi-net 用第 70 篇的**提醒**。提醒只加在后面，不改前面：

| 情况 | 怎么做 |
|------|------|
| 新的对话 | 在第一个问题后面给出名单 |
| 名单没有变 | 什么都不做 |
| 恢复会话，名单不一样了 | 再给一次新的名单 |
| 名单被压缩成了摘要 | 再给一次 |

判断方法很简单：在上次摘要之后，找最后一条名单，和现在的名单比较。不需要另外保存状态，所以 `/tree`、`/fork` 之后也是对的。

### 压缩以后，正文也不见了

模型加载了一个 skill，工作做到一半，对话被压缩。这时 skill 的正文已经不在了，但模型可能以为自己还在按照它做。

所以压缩以后的提醒会多说一句：

> You had loaded release-notes. The instructions were in the messages that are now summarized; if you still need them, load them again.

不会自动再放一次正文：工作可能早就不需要它了，由模型决定。

## 4. 怎样得到正文？

pigo 让模型用 `read` 读 `SKILL.md`。但是 `read` 只能读工作目录，而 skill 在用户目录里。pigo 先做了名单，后来（第 196 个提交）才发现读不到，于是让文件工具也能访问 skill 目录，**包括 `write` 和 `edit`**。

写权限有风险。skill 是给以后所有会话的指令，`~/.agents/skills` 还是多个 agent 工具共用的。如果一个网页骗模型改了 skill，那么明天的会话、别的工具，都会执行那条指令。

pi-net 的做法：

| 需要 | 怎么给 |
|------|------|
| 正文 | 专门的 `skill` 工具，参数是名字，不是路径 |
| 其他文件 | `read` 可以读 skill 的文件夹 |
| 修改 skill | 不提供 |

这个限制只对文件工具有效，`bash` 能写任何地方，所以它要先问你。

用名字还有一个好处：没有 `read` 工具时，skill 也能用。

`skill` 工具不改变任何东西，内容也是你自己安装的，所以执行前不询问。加载以后，模型要做的事（例如 `bash`）还是会询问。

## 5. 只给用户用的 skill

有些 skill 不应该由模型决定，例如“部署到生产环境”。在开头写：

```yaml
disable-model-invocation: true
```

模型就不知道它。如果模型听说了名字并尝试加载，会得到：

```
only the user can start the skill "deploy", by typing /deploy
```

> 注意：这不是安全边界。模型仍然可以用别的方法做同样的事。真正的边界是执行前的询问。

## 6. 名单的长度

名单会留在对话里，每次请求都要带上。有人装了一百多个 skill，每个描述最多 1024 个字符，就是十万个字符。

所以所有描述加起来最多 16000 个字符。超过时怎么分？平均分不好：很短的描述用不完自己的份额。`Share` 从最短的开始，短的保持完整，剩下的由长的平分。这和第 70 篇分配工具结果是同一个办法。

## 7. 真实测试发现的问题

所有测试都通过以后，用真实的 Gemini（一个小模型）试，结果 skill 加载了，但它的附带文件读不到：

| 第几次 | 给模型的信息 | 模型怎么做 |
|------|------------|----------|
| 1 | 文件夹的路径，和相对的文件名 | 读 `../skills/…/style.md`，被拒绝，然后到处找 |
| 2 | 每个文件的完整路径 | 还是用相对路径，读不到 |
| 3 | 同上，并且改了 `read` 的参数说明 | 连续 3 次都一步读对 |

第 2 次最值得注意。完整路径就在眼前，模型为什么不用？因为 `read` 的参数说明写着“相对于工作目录”。模型遵守了说明。

> **工具的说明也是 prompt。** 新功能改变了工具能做的事，就要检查它的说明是不是还正确。

第 1 次也说明了一点：那个相对路径指向的文件其实是对的。所以现在 `read` 看的是最后得到的位置，而不是写法。

没有真实测试，就不会发现这个问题：假的模型只会按照我们写好的顺序调用工具。

## 8. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 名单 | 在 system prompt 里 | 提醒；会话恢复后也是新的 |
| 得到正文 | `read` 读完整路径 | `skill` 工具 |
| 访问 skill 目录 | 读、写、编辑、搜索 | 只能读 |
| 压缩以后 | 正文丢失，不说明 | 说明哪些需要重新加载 |
| 名单的长度 | 没有限制 | 描述一共 16000 个字符 |
| 附带的文件 | 说明规则，模型自己拼路径 | 列出完整路径（最多 50 个） |
| `/名字` | 不说文件在哪里 | 也列出文件 |
| 名字不规范（例如大写） | 拒绝加载 | 照样加载 |
| 描述太长 | 拒绝加载 | 截短 |

## 9. 没有做的

- **内置 skill**（pigo 第 166 个提交）。pigo 带有 16 个 skill，第一次启动时复制到 `~/.agents/skills`。不做的理由：
  - 大部分是 Go 语言和作者自己的 GitHub 流程，对别人没有用。
  - 这个目录是多个工具共用的。没有问过你就放进 16 个文件夹，你的其他 agent 也会看到它们。
  - 每个 skill 的描述都要花 token。
- **`allowed-tools`**：仍然不起作用。正文进入当前的对话，工具还是原来的。第 11 组做子 agent 时再看。
- **参数和项目级模板**：第 2 部分。

## 10. 测试

| 测试 | 检查什么 |
|------|---------|
| `TheListHasOneLineForEachSkillOfTheModel` | 排序、重名、只给用户用的 skill、描述里的 `</system-reminder>` |
| `LongDescriptionsAreCut`、`Share` | 长度限制；不切断表情符号 |
| `ItRefusesWhatItDoesNotHave` | 错误里列出有哪些 |
| `InstructionsSayWhereTheFilesAre` | 两种文件布局，文件太多，文件夹已被删除 |
| `TheListIsToldOnceAndAgainWhenItIsAnotherOrGone` | 第 3 节的表格 |
| `SkillsLostInTheSummaryAreNamed` | 第二次压缩时，不重复说第一次的 |
| `OtherFoldersCanBeReadToo` | 只有 skill 的文件夹，旁边的文件不行 |
| `TheModelLoadsASkillByItself` | 从头到尾，`-p` 和交互界面，没有询问 |
| `TheSkillToolIsThereOnlyWhenTheModelHasASkill` | 和各个参数的组合 |

一共 1726 个测试，全部通过。

**破坏实验**：改坏 45 处，发现 43 处。没有发现的两处：

- 去掉“每个描述最多 1024 个字符”没有被发现。测试的描述太短，换成更长的以后就发现了。
- 去掉一处 `Distinct()` 没有被发现，因为后面的 `Except` 本来就会去重。这是多余的代码，已删除。

改了 `read` 之后又做了一次，发现一个测试把 skill 放在工作目录的旁边，所以路径算错了也碰巧是对的。把它移到更深的目录以后，就能发现了。

## 11. 动手实验

**实验 1**：写一个自己的 skill。

```powershell
mkdir $HOME\.agents\skills\haiku
"---`ndescription: Write a haiku. Use when the user asks for a poem.`n---`nThree lines. End with the word plum." > $HOME\.agents\skills\haiku\SKILL.md
```

启动 pinet，说“写一首关于雨的诗”。它加载了吗？把描述改成 `d`，重新启动再试一次。

**实验 2**：加上 `disable-model-invocation: true`，再问一次。然后输入 `/haiku 雨`。

**实验 3**：在 `ReadTool.cs` 里把 `path` 的说明改回 `File path to read, relative to the workspace root.`，给 skill 加一个附带文件，看模型怎么读。换一个大一些的模型，结果一样吗？

## 12. 自测题

**Q1.** 为什么不把所有 skill 的正文放进 system prompt？

<details><summary>参考答案</summary>

每次请求都要带上，花 token，也占上下文，而且大部分和现在的工作无关，会干扰模型。先给描述，需要时再给正文。

</details>

**Q2.** 名单放在 system prompt 里，恢复会话时会有什么问题？

<details><summary>参考答案</summary>

恢复的会话使用当时保存的 system prompt。之后安装或删除的 skill 不会反映出来。如果换掉它，又改变了已经发给模型的内容。

</details>

**Q3.** 模型可以读 skill 的文件夹。为什么不能写？

<details><summary>参考答案</summary>

skill 是以后所有会话的指令，其他 agent 工具也会用。一次成功的 prompt 注入改了它，影响就会一直留下来，而且离开了这个项目。

</details>

**Q4.** 完整路径已经告诉了模型，它为什么还是用相对路径？

<details><summary>参考答案</summary>

`read` 的参数说明写着路径相对于工作目录。工具的说明也是模型看到的 prompt，两条信息矛盾时，模型选了说明。

</details>

**Q5.** 怎样知道哪些 skill 的正文在压缩时丢了，而不另外保存状态？

<details><summary>参考答案</summary>

摘要之前的消息还在对话记录里，只是不再发送。找出其中 `skill` 工具的成功结果，去掉摘要之后重新加载过的，剩下的就是丢了的。

</details>

## 13. 掌握标准

- [ ] 能说出渐进披露的三层，各在什么时候给模型
- [ ] 能解释名单为什么用提醒，而不放在 system prompt 里
- [ ] 能说明写权限的风险为什么比读权限大
- [ ] 能举例说明“工具的说明也是 prompt”
- [ ] 完成实验 1、2

## 14. 下一站预告

第 2 部分是**模板**：命令可以用 `$1`、`${1:-默认值}` 等参数，项目可以有自己的命令。
