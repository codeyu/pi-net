# 第 55 篇：看清每一次工具调用

> 路线图第 4 组（TUI：看得清），第 1 篇
> 对应的 pigo 提交：234 `8f6c237`、238 `bad39c2`、251 `d830b0d`、272 `09125aa`，以及 edit 差异显示（pigo issue #560）的最终代码

## 1. 要解决什么问题

以前的 TUI 里，一次工具调用是这样的：

```text
⚙ bash {"command":"seq 12"}
  ↳ 1
```

有四点看不清：

- 结果只有第一行，后面的内容无法查看。
- 看不出它还在运行、成功了，还是失败了。
- 参数是 JSON，要在引号里找重点。
- `edit` 改了什么，看不到。

## 2. 现在的样子

这是真实控制台里的内容：

```text
✓ bash seq 12
  ↳ 1
    2
    3
    4
    5
    … 7 more rows · Ctrl+O
! grep TODO {"path":"src"}
  ↳ no such directory
✓ edit a.txt
  ↳ Edited a.txt (1 replacement(s))
    … 27 unchanged
     line 28
     line 29
    -旧的一行
    +新的一行
     line 31
     line 32
```

| 标记 | 含义 |
|------|------|
| `⚙` | 正在运行 |
| `✓` | 成功 |
| `!` | 失败、被拒绝，或被中断 |

**Ctrl+O** 展开所有的调用和结果，再按一次收起。展开后还能看到完整的参数。

## 3. 改了哪些文件

| 文件 | 内容 |
|------|------|
| `Tui/ToolCard.cs`（新） | 一次调用和它的结果怎样排成行 |
| `RunReader.cs` | `Label`（一行的摘要）、`Detail`（完整参数）、结果里有没有差异 |
| `Tui/TuiState.cs` | 条目多了 `Status`、`Detail`、`IsDiff` |
| `Tui/TuiApp.cs` | Ctrl+O；每一轮对话之前空一行；保留排好的行 |
| `Tui/TuiTheme.cs` | 新增、删除两种颜色 |

`Label` 写在 `RunReader`，所以行式 REPL 也得到了更短的 `→ read a.txt`。

## 4. 摘要：先说重点

每个内置工具都有一个最重要的参数，直接写成文字，其余的仍是 JSON：

```csharp
["bash"] = "command", ["read"] = "path", ["grep"] = "pattern", ["find"] = "glob", …
```

`write` 的内容和 `edit` 的新旧文字太长，摘要里省略。不认识的工具，全部参数按 JSON 显示。

pigo 只为 `bash` 和文件工具指定了重点，其他工具取**按字母排序的第一个参数**。所以对 `grep` 来说，标题里出现的是目录 `path`，不是搜索的内容 `pattern`。

## 5. 截断：数"行"还是数"屏幕上的行"

pigo 显示结果的前 5 **行**。但是一行可以有一万个字符，折行之后会占满整个屏幕。pi-net 先折行，再数屏幕上的行：

```csharp
expanded || rows.Count <= max + 1 ? rows : [.. rows.Take(max), 提示]
```

为什么是 `max + 1`？提示自己也占一行。只多出一行时，直接显示它，比写"还有 1 行"更好。

## 6. 差异：只显示改动的地方

`edit` 返回的差异包含**整个文件**，每行前面是空格、`-` 或 `+`。如果只显示前 12 行，改动在第 300 行时，看到的全是没有变化的内容。

`Changes` 只留下离改动两行以内的内容，其余合并成 `… 27 unchanged`。展开后仍然是全部。

**怎么知道结果里有差异？** 不能只看内容：用 `bash` 运行 `git diff`，或者读一个 Markdown 列表，也会有 `-` 开头的行。所以由工具说明：结果的 `Details` 是 `EditDetails`，才按差异上色。

这里有一个容易漏的地方。`Details` 的类型是 `object?`，实时运行时是 `EditDetails` 对象，从会话文件读回来却是 `JsonElement`。两种都要认，否则恢复对话之后颜色就没有了：

```csharp
details is EditDetails || (details is JsonElement { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("diff", out _))
```

## 7. 状态：不能一直停在"运行中"

正常情况下，工具结束时状态会改变。但按 Ctrl+C 之后，有的调用永远等不到结果。`FinishRun` 会把还没有结果的调用都标成 `!`；恢复旧对话时也一样。

pigo 在运行结束时不处理这些卡片，所以它们会一直显示 `…`，像是还在运行。

## 8. 排好的行要保留下来

现在每个结果可能有几百行，而运行时屏幕每秒刷新 12 次。`TuiApp` 为每个条目保留排好的行，满足三个条件就直接使用：同一个条目、同样的宽度、同样的展开状态。

"同一个条目"用 `ReferenceEquals` 判断。`TranscriptEntry` 是不可变的 `record`，内容变化时总是换成新的对象，所以引用相同就说明内容相同。如果用 `==`，`record` 会逐个字段比较，长文本每次都要比较一遍。

## 9. 和 pigo 不同的地方

| | pigo | pi-net | 原因 |
|---|------|--------|------|
| 边框 | 每个工具一个圆角框 | 没有，用缩进 | 省两行；复制出来没有边框字符；有些中日文控制台把框线字符当作两列宽，会错位 |
| 参数 | 总是全部显示 | 摘要一行，展开才显示全部 | `write` 的内容会占满屏幕 |
| Ctrl+O | 只作用于最后一个调用 | 作用于全部 | 两个工具同时运行时，pigo 打不开前一个；更早的也打不开 |
| 截断 | 按文本行 | 按屏幕行 | 见第 5 节 |
| 中断后 | 停在 `…` | 变成 `!` | 见第 7 节 |

## 10. 测试

| 测试 | 说明 |
|------|------|
| `ALongResultIsCutUntilCtrlO` | 展开、收起 |
| `TheMarkerShowsHowTheCallWent` | 三种结局的标记和颜色 |
| `ADiffIsColoredWhetherLiveOrStored` | 两种 `Details` 都能认出 |
| `OutputThatOnlyLooksLikeADiffIsShownAsItIs` | `git diff` 的输出不上色 |
| `ADiffOfALongFileShowsTheChange` | 只显示改动附近 |
| `OneRowTooManyIsShownInsteadOfCounted` | `max + 1` |
| `ScrollingAndOpeningShowTheSameAsAFreshScreen` | 保留的行和重新排的结果一致 |
| `ALabelBeginsWithWhatTheCallIsAbout` | 每个工具的摘要 |

## 11. 动手实验

每次只改一处，运行 `dotnet test tests/PiNet.Cli.Tests`，看看哪个测试失败，然后改回来。

1. `Layout` 里去掉 `kept.Expanded == _expanded`。
2. `FinishRun` 里去掉 `StopPending()`。
3. `HasDiff` 里只留下 `details is EditDetails`。
4. `ToolCard.Result` 里不看 `IsDiff`，总是查找 `--- a/`。
5. 展开和收起都使用 `lines`，不调用 `Changes`。

> 我做实验时踩了一个坑：`dotnet test -v q` 不显示失败的测试名，我的脚本因此以为"全部通过"。对照组也通过，所以看不出异常。**破坏实验一个都没抓到时，先怀疑检查的工具。**

## 12. 自测题

**Q1.** 为什么不能根据"以 `-` 开头"判断一行是被删除的？

<details><summary>参考答案</summary>

普通内容也会以 `-` 开头，例如 Markdown 列表或 `git diff` 的输出。只有工具自己知道结果里有没有差异。

</details>

**Q2.** 为什么 `Details` 要认两种类型？

<details><summary>参考答案</summary>

它声明为 `object?`。实时运行时是工具创建的对象，从 JSON 文件读回来时没有类型信息，得到的是 `JsonElement`。

</details>

**Q3.** 为什么可以用引用是否相同来判断内容没有变化？

<details><summary>参考答案</summary>

条目是不可变的，任何变化都会产生新的对象。如果可以原地修改，这个办法就会显示旧内容。

</details>

**Q4.** 标记为什么要用不同的字符，而不只是不同的颜色？

<details><summary>参考答案</summary>

设置了 `NO_COLOR`，或者看不清颜色差别时，仍然要能区分。

</details>

## 13. 掌握标准

- [ ] 能说出按文本行截断的问题
- [ ] 能解释保留排好的行需要哪些条件
- [ ] 能说明 `object?` 经过 JSON 之后会变成什么
- [ ] 完成实验 1、3、4
- [ ] 自测题至少答对 3 道

## 14. 下一站预告

第 56 篇：状态栏、滚动条，以及为什么在陌生的目录里运行 `git status` 并不安全。
