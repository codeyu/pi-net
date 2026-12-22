# 第 57 篇：多行输入、历史和长粘贴

> 路线图第 5 组（TUI：写得顺），第 1 篇
> 对应的 pigo 提交：161、162、165、186～193、195、197、227、236、237、242、243、246、253～255、300 中与输入有关的部分（鼠标和复制在第 58 篇）

## 1. 现在的样子

```text
Enter to send · \ and Enter for a new line · Ctrl+C twice to quit
> 看一下这段日志，
  [Pasted text #1 +30 lines] 为什么失败？
```

- 输入框随内容变高，最多 6 行，也不超过屏幕的三分之一。
- `↑` / `↓` 先在输入框里移动；没有上一行时，才取出以前的输入。
- 长粘贴显示成一个占位符，发送时换回全文。

## 2. 改了哪些文件

| 文件 | 内容 |
|------|------|
| `Cli/Tui/InputBox.cs`（新） | 输入框：文字、历史、粘贴 |
| `Cli/Tui/TuiApp.cs` | 使用 `InputBox`；高度可变的底部 |
| `Cli/Interactive.cs` | 终端选项 |
| `Cli/Tui/ToolCard.cs` | 你发送的长消息只显示前面几行，Ctrl+O 展开 |

编辑功能由 Tuinet 的 `TextArea` 提供，就像 pigo 使用 textarea 组件。`InputBox` 只写它没有的部分。

## 3. 换行键：为什么需要 `\`

按键在终端里只是几个字节。很多终端对 Enter 和 Shift+Enter 发送**相同的**字节，程序无法区分。

| 按键 | 什么时候有效 |
|------|------------|
| `\` 然后 Enter | 总是有效 |
| Shift+Enter | 终端支持 kitty 键盘协议时 |
| Alt+Enter | 多数终端；但 Windows Terminal 默认用它切换全屏 |

所以提示行写的是第一种。它有一个例外：`看一下 C:\src\` 后面按 Enter 应该发送，不是换行。最后一个词里已经有 `\` 或 `:` 时，就当作路径。

kitty 协议分几级。pigo 的 #408 要求的级别太高，输入法不能用了，#411 又改回来。pi-net 只要求第一级，并且用测试固定下来。

## 4. 折行以后，“第一行”是哪一行

一行很长的文字，在屏幕上可能是两行。pigo 用**文字里的行**判断 `↑` 是移动还是取历史，所以在折成两行的文字里，按 `↑` 会直接跳到历史。

pi-net 用**屏幕上的行**判断。但只有 `TextArea` 知道自己怎么折行，它又没有提供这个数字。办法是在一块看不见的画布上画一次，看光标落在哪一行：

```csharp
var screen = new CellBuffer(width, MaxRows);
new TextArea { Focused = true }.Render(screen.Area, screen, ref copy);
return screen.CursorY;
```

输入框的高度也这样得到。自己写一份折行算法，迟早会和组件不一致。

## 5. 历史

- 正在写的内容会保留：`↓` 走到底就回来。
- 改过的旧输入会成为新的草稿，再按方向键也不会丢失。
- 连续相同的输入只记一次。
- 恢复会话时，历史里有那个会话的输入。
- 不另外写入磁盘。

## 6. 长粘贴

超过 5 行或 1000 个字符，就折叠成占位符。pigo 从 2 行开始折叠；几行的内容直接显示更好，还能修改。

占位符旁边按 Backspace，会把它整个删除。只删掉一个字符的话，发送的就是残缺的占位符，而不是粘贴的内容。

### pigo 的缺陷：从历史里取出来的是空壳

pigo 发送后就清空保存的粘贴内容。这时按 `↑` 取出刚才的输入再发送，模型只收到一行字：

```text
[Pasted text #1 +30 lines]
```

我在 pigo 的副本里运行确认过。pi-net 在程序运行期间一直保留这些内容。

### 粘贴的 `/` 不是命令

折叠的日志如果以 `/usr/bin/…` 开头，不应该被当作命令。判断是否为命令时，看的是输入框里的文字，不是展开后的文字。

## 7. 顺带修好：空的 Enter 会重发上一条

这是 pi-net 自己的缺陷，第 56 篇的版本里也有：发送一条消息后，在空输入框里再按 Enter，**上一条消息会再发送一次**。

原因在 Tuinet 0.1.0。读取过 `Text` 之后把内容清空，`Text` 仍然返回旧文字，而 `Length` 已经是 0。屏幕上是空的，所以看不出来。

```csharp
state.Set("");      // Length 是 0，Text 还是旧文字
state = new("");    // pi-net 的做法：换一个新的
```

它是在写“发送后输入框变回一行”的测试时发现的：高度是用旧文字算的，所以没有变回去。

## 8. 和 pigo 不同的地方

| | pigo | pi-net |
|---|------|--------|
| 换行 | Shift+Enter、Ctrl+J、Alt+Enter | 还有 `\` 加 Enter |
| 折叠 | 2 行起 | 超过 5 行或 1000 个字符 |
| 从历史取出的粘贴 | 只剩占位符 | 全文 |
| `↑` 的判断 | 文字里的行 | 屏幕上的行 |
| 运行中 | 不能输入 | 可以输入（插话，以前就有） |
| 图片粘贴 | 有（Windows 上没有） | **没有**，移到第 8 组 |

图片粘贴为什么推后？pi-net 的各家协议还都不能发送图片。现在做，粘贴了也送不到模型。第 8 组有“图像输入”，两件事一起做。

## 9. 测试

| 测试 | 说明 |
|------|------|
| `ANewLineGrowsTheBox` | 三种换行键，用真实的字节 |
| `APathThatEndsInABackslashIsSent` | 路径不会变成换行 |
| `ArrowsMoveInsideAWrappedLineToo` | 折行后的 `↑` |
| `AnEditedInputIsNotLostToTheNextArrow` | 改过的旧输入 |
| `AFoldedPasteFromTheHistoryIsStillSentInFull` | pigo 的缺陷 |
| `APasteWithTabsKeepsThem` | 输入框会把制表符变成空格，Makefile 就坏了，所以这种粘贴也折叠 |
| `AFoldedPasteThatStartsWithASlashIsNoCommand` | 粘贴不是命令 |
| `EnterOnAnEmptyBoxSendsNothing` | 第 7 节的缺陷 |

## 10. 动手实验

1. `InputBox.Set` 里改回 `_text.Set(text)`，看哪两个测试失败。
2. `ContinueLine` 里去掉对路径的判断。
3. `Browse` 里去掉 `at.Shown == text`。
4. `Handle` 里把 `RowOf(…) == RowOf(…)` 改成 `_text.CaretLine == (up ? 0 : _text.LineCount - 1)`。
5. 在你的终端里试 Shift+Enter 和 Alt+Enter，看哪个有效。

## 11. 自测题

**Q1.** 为什么程序有时分不清 Enter 和 Shift+Enter？

<details><summary>参考答案</summary>

程序收到的是字节，不是按键。没有 kitty 键盘协议时，很多终端对两者发送同样的 `\r`。

</details>

**Q2.** 为什么不自己计算折行？

<details><summary>参考答案</summary>

折行的规则在组件里。另写一份，在宽字符、空格等细节上可能不同，高度和光标就会错。

</details>

**Q3.** 粘贴的内容为什么不能在发送后删除？

<details><summary>参考答案</summary>

历史里保存的是带占位符的文字。内容删除后，再次发送时就无法展开。

</details>

**Q4.** 第 7 节的缺陷，为什么以前的测试没有发现？

<details><summary>参考答案</summary>

以前的测试看的是屏幕，屏幕上是空的。没有测试在清空之后再按一次 Enter。

</details>

## 12. 掌握标准

- [ ] 能说出三种换行键各自的限制
- [ ] 能解释“在看不见的画布上画一次”解决了什么问题
- [ ] 能说明占位符、历史和全文之间的关系
- [ ] 完成实验 1、3、4
- [ ] 自测题至少答对 3 道

## 13. 下一站预告

第 58 篇：鼠标。滚轮、选择文字、复制，以及拖动滚动条。
