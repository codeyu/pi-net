# 第 51 篇：命令菜单和模型选择器

> 对应 pigo 提交：`4b9af6c` Add slash-command autocomplete menu and model picker to TUI
> 预计学习时间：60 分钟

## 1. 这次改了什么

**命令菜单**：输入 `/`，匹配的命令会列在输入框上方，继续输入就继续筛选。

```text
  /paseo — Paseo reference for managing hosts, projects, workspaces, workspac…
▸ /paseo-advisor — Spin up a single agent as an advisor — second opinion on t…
  /paseo-committee — Form a committee of two high-reasoning agents to step ba…
2/6 · ↑↓ to choose · Tab to complete · Esc to close
> /pas
```

**模型选择器**：输入 `/models`，用方向键选一个模型，按 Enter 切换。

```text
choose a model · ↑↓ to move · Enter to switch · Esc to cancel

  ✓ openrouter · openrouter/free — free, a model picked by OpenRouter (default)
▸ openrouter · ~z-ai/glm-latest:free — free, GLM
```

`▸` 是当前选中的，`✓` 是正在使用的模型。`/models nvidia` 仍然以文字列出一家的模型。

| 文件 | 改动 |
|------|------|
| `src/PiNet.Cli/Tui/SelectList.cs` | 新文件：带高亮的列表，菜单和选择器共用 |
| `src/PiNet.Cli/Tui/TuiApp.cs` | 按键分派和绘制 |
| `src/PiNet.Cli/Interactive.cs` | `NewModelPicker`：把模型目录交给界面 |

## 2. 两种弹出方式

它们看起来相似，但对按键的处理完全不同：

| | 命令菜单 | 模型选择器 |
|---|---|---|
| 占用 | 对话区下方的几行 | 整个屏幕 |
| 你还能打字吗 | 能，打字就是筛选 | 不能 |
| 按键 | 只拿走需要的几个 | 全部拿走 |
| 术语 | 非模态 | 模态 |

`HandleKey` 的开头就是这个区别：

```csharp
if (_picker is not null)
{
    HandlePickerKey(_picker, key);
    return true;                       // 不管是什么键，到此为止
}
if (_menu is not null && HandleMenuKey(_menu, key))
{
    return true;                       // 菜单不要的键，继续往下走
}
```

模态界面容易漏掉的是**按键以外的输入**：选择器打开时粘贴文字，也要丢掉，否则关闭以后输入框里会多出一段内容。

## 3. Enter 应该做什么

菜单打开时，Enter 有两种合理的意思：

- 输入 `/ref`：没有这个命令，应该补全成 `/refactor `；
- 输入 `/help`：已经是完整的命令，应该直接执行。

pigo 的规则是"输入的是完整命令就执行"。但是还有第三种情况：输入 `/model`，再按 `↓` 选中 `/models`，然后按 Enter。pigo 会执行 `/model`，忽略你刚才的选择。

pi-net 的规则是**看高亮的那一行**：

```csharp
_input.Text != "/" + menu.Current.Name   // 高亮的不是输入的 → 补全
```

三种情况都符合屏幕上显示的内容。

> 屏幕上高亮了什么，Enter 就应该作用于什么。

## 4. 筛选以后，高亮在哪里

假设有 `xa1`、`xb1`、`xb2`，输入 `/x`，按 `↓` 选中 `xb1`，再输入 `b`。列表变成 `xb1`、`xb2`。

| 记住什么 | 结果 |
|---------|------|
| 行号（pigo） | 还是第 2 行，变成了 `xb2` |
| **名字（pi-net）** | 还是 `xb1` |

列表的内容会变时，行号没有稳定的含义。第 42 篇的滚动位置也是同样的道理：记住"哪一条"，而不是"第几行"。

如果输入的正好是完整的名字，就高亮它，这样第 3 节的 `/help` 才能直接执行。

## 5. 列表比屏幕长

pigo 的菜单最多列 8 条，**其余的直接丢掉**，按 `↓` 也到不了。我的电脑上有 12 条命令，只输入 `/` 会有 4 条看不见。选择器则相反，画出全部的行，超出屏幕的部分看不到。

pi-net 只画高亮附近的一段：

```csharp
public int First(int height) =>
    Math.Clamp(Index - height / 2, 0, Math.Max(0, Items.Count - height));
```

高亮尽量在中间；到了两头，就不留空行。它只由 `Index` 和高度算出来，没有另外保存滚动位置，改变窗口大小时也不需要特别处理。

## 6. 菜单从哪里借地方

菜单的行数从对话区里扣除，所以不会盖住内容；关闭后还回去。高亮不只靠颜色，还有 `▸`，关掉颜色也看得出来（第 39 篇）。

skill 的说明可能有近千个字符，还可能换行。每条先合并成一行，再按显示宽度截断。

## 7. `/models` 在哪里拦截

选择器在 `Submit` **之前**拦截。pigo 先提交，再撤销：

```text
pigo：提交（运行编号 +1，写入对话）→ 发现是 /models → 撤销
pi-net：发现是 /models → 打开选择器
```

除了多一步，pigo 还有一个问题：agent 正在运行时，提交会把文字排队发给模型，不会走到撤销那一步，所以 `/models` 会被当成普通消息发给模型。pi-net 在运行中也能打开选择器，换的模型从下一条消息开始使用。

选择器打开时，高亮在正在使用的模型上；pigo 总是从第一个开始。

## 8. 没有做鼠标点击

pigo 这次还支持用鼠标点击选择，为此它让程序接管了鼠标。代价是**不能直接拖动鼠标来选择和复制文字**，大多数终端需要按住 Shift。

Tuinet 的鼠标设置在启动时决定，不能只在选择器打开时开启。从回复里复制代码，比点击选择常用得多，所以没有做。

滚轮一般仍然可用：很多终端在全屏程序里会把它转换成 `↑` / `↓`。

## 9. 测试

986 个测试通过（之前 950 个，新增 36 个）。

| 测试 | 验证什么 |
|------|---------|
| `TypingFiltersByPrefix` 等 | 从 pigo 移植的菜单行为 |
| `AChosenRowBeatsANameTypedInFull` | 第 3 节 |
| `FilteringKeepsTheChosenCommandNotTheRowNumber` | 第 4 节 |
| `EveryMatchCanBeReached`、`EveryRowOfAListIsVisibleWhenHighlighted` | 第 5 节；后者检查 1～12 的所有组合 |
| `TheMenuTakesRowsFromTheTranscriptAndGivesThemBack` | 第 6 节 |
| `ThePickerOpensDuringARun` | 第 7 节 |
| `ThePickerCanBeLeftWithoutSwitching` | 三种退出方式，以及其他按键和粘贴都不会漏出去 |
| `ATinyWindowDoesNotFail` | 1～4 行高的窗口 |

另外用本机真实的 skill 和模型目录画出了屏幕，第 1 节的例子就来自那里。**没有在真实的终端窗口里操作过**，请自己试一试，包括滚轮。

## 10. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | Enter 用 pigo 的规则 | `AChosenRowBeatsANameTypedInFull` 失败 |
| 2 | 每次按键都刷新菜单，不看文字有没有变 | `EscClosesTheMenuAndKeepsTheInput` 失败：按 `←` 又打开了 |
| 3 | 筛选时保留行号 | `FilteringKeepsTheChosenCommandNotTheRowNumber` 失败 |
| 4 | `First` 总是返回 0 | 3 个测试失败 |
| 5 | 菜单不从对话区扣除行数 | `TheMenuTakesRowsFromTheTranscriptAndGivesThemBack` 失败 |
| 6 | 选择器打开时不拦截粘贴 | `ThePickerCanBeLeftWithoutSwitching` 3 个都失败 |

都在临时副本里做过。

## 11. 自测题

**Q1.** 菜单和选择器处理按键的方式有什么区别？

<details><summary>参考答案</summary>

选择器是模态的，拿走所有输入。菜单只拿走方向键、Tab、Esc 和部分 Enter，其余的继续交给输入框，用来筛选。

</details>

**Q2.** 输入 `/model`，按 `↓` 选中 `/models`，再按 Enter，应该发生什么？

<details><summary>参考答案</summary>

补全成 `/models `，因为屏幕上高亮的是它。

</details>

**Q3.** 筛选以后，为什么不能保留行号？

<details><summary>参考答案</summary>

列表的内容变了，同一个行号可能是另一条命令。用户选的是命令，不是第几行。

</details>

**Q4.** `SelectList` 为什么不保存滚动位置？

<details><summary>参考答案</summary>

它可以由高亮的位置和高度算出来。少保存一个状态，就少一种不一致的可能，窗口大小改变时也自动正确。

</details>

**Q5.** 支持鼠标点击的代价是什么？

<details><summary>参考答案</summary>

程序接管鼠标后，终端自己的拖动选择和复制就不能直接使用了。

</details>

## 12. 掌握标准

- [ ] 能解释模态和非模态，并说出各自容易漏掉的输入
- [ ] 能说出 Enter 的规则和理由
- [ ] 能写出"高亮始终可见"的计算
- [ ] 自己打开界面，试过菜单和选择器
- [ ] 完成实验 1、3、4
- [ ] 自测题至少答对 4 道

## 13. 下一站预告

pigo 接下来删掉了全屏 TUI，改成行式 REPL，到第 229 个提交又重新写了一个 TUI。所以从第 52 篇起，不再逐个提交移植，而是按功能分组。见[移植路线图](roadmap.md)。
