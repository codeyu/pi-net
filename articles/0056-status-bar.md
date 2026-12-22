# 第 56 篇：状态栏，以及 git status 的陷阱

> 路线图第 4 组（TUI：看得清），第 2 篇
> 对应的 pigo 提交：232 `632268a`、238～241、244、245、247～249、252（滚动条和状态栏）、256 `48e3a37`（启动信息）、274 `ad9c8b5`
> 230（主题层）、233（滚动）、239（滚轮）和 250（终端查询）在前面的文章里已经有了，或不需要

## 1. 现在的样子

```text
Enter to send · Ctrl+C twice to quit
>
nvidia/nemotron-3.5-lightning:free · context 33% of 128k · main (3 changed, 2 not pushed) · ~\src\app
```

最下面一行依次是：模型、上下文用了多少、git 分支、当前目录。内容放不下时，右边出现滚动条。启动时显示版本、会话 id 和两个基本命令。

## 2. 改了哪些文件

| 文件 | 内容 |
|------|------|
| `Runtime/ContextMeter.cs`（新） | 上下文用了多少 token |
| `Cli/GitState.cs`（新） | 分支、改动的文件数、未推送的提交数 |
| `Cli/Tui/StatusBar.cs`（新） | 状态栏的文字 |
| `Cli/Tui/TuiApp.cs` | 状态栏、滚动条、后台读取 git |
| `Cli/Conversation.cs` | `Welcome`：两个界面共用的启动信息 |

## 3. git status 会运行别人的程序

这是本篇最重要的一点。`git status` 看起来只是读取，但 git 会执行**仓库自己的** `.git/config` 里写的程序。我用一个测试仓库确认了两种：

| 配置 | 什么时候运行 |
|------|------------|
| `core.fsmonitor` | 每次 `git status` |
| `filter.<名字>.clean` | 需要比较文件内容时 |

`git clone` 不会带来对方的 `.git/config`。但是下载的压缩包可以包含整个 `.git` 目录。在里面运行 `git status`，就等于运行了对方的程序。

只关掉 `core.fsmonitor` 不够，第二种仍然会运行。pi-net 的做法利用了第 53 篇的信任目录：

| 目录 | 做法 |
|------|------|
| 已信任 | 运行 `git status`，显示改动数和未推送数 |
| 未信任 | **不运行 git**，只读 `.git/HEAD` 文件得到分支名 |

pigo 一启动就运行 `git status`，不管目录是否可信。

还有两个细节：

- **Windows 会先在当前目录查找程序。** 项目里放一个 `git.exe` 就可能被运行。所以 pi-net 自己在 `PATH` 里找到完整路径。
- **`--no-optional-locks`**：`git status` 会顺便更新索引文件，可能和模型正在运行的 git 命令冲突。

## 4. 上下文用了多少

第 54 篇已经能估算，但有一个线程问题：运行中，消息列表由 agent 的线程修改，界面线程不能去读它。

`ContextMeter` 分两种情况：

- **运行中**：只看事件。每一轮结束时，用量在 `TurnEndEvent` 里，再加上工具结果的估算。
- **运行结束后**：`Refresh()` 重新读取整个对话。

所以数字在长任务中途也会更新。

## 5. 放不下时，去掉哪一段

窗口窄时，整段地去掉，顺序是：目录、git、上下文，最后才是模型。

为什么不截断？`context 33%` 截成 `context 3` 就成了错误的信息。**缺少的信息比错误的信息好。** 只剩模型名还放不下时才截断，并且有 `…`。

屏幕低于 8 行时，状态栏整行不显示，把位置让给对话。

## 6. 滚动条

pigo 为滚动条改了 8 个提交：加上、去掉、恢复、换颜色、一直显示、只在需要时显示。pi-net 直接采用最后的结论：**内容放不下时才显示**，并让出一列。

pi-net 有三点不同：

- **用背景色画，不用 `█` 字符。** 有些中日文控制台里它是两列宽，画在最后一列会出错。`NO_COLOR` 时用反色，仍然看得见。
- **没有轨道。** 轨道需要一种在深色和浅色背景上都很淡的颜色，16 色里没有。
- **只有真的到头，滑块才碰到头。** 简单的比例计算会取整，离最新内容还差几行时，滑块看起来已经到底了。

```csharp
above >= hidden ? 底部 : Math.Clamp(比例, 1, room - 1)
```

需要知道全部内容的高度，才能画滚动条。第 55 篇保留的行正好用上：用一段 3600 条消息的对话试过，从启动到显示约 1 秒，短对话约 0.8 秒。

## 7. 和 pigo 不同的地方

| | pigo | pi-net | 原因 |
|---|------|--------|------|
| 样式 | 彩色方块，用箭头连接 | 普通文字 | 箭头需要 Nerd Font，没有时显示成方框 |
| git 数字 | `●3 ⇡4` | `3 changed, 4 not pushed` | 不用记符号 |
| 启动画面 | 13 行彩色 logo 和配置 | 一行 | 模型和目录已经在状态栏里 |
| 当前活动 | 在状态栏里 | 在输入框上面的提示行里 | 已经有了 |
| 拖动滑块 | 可以 | 不可以 | 接管鼠标后，终端自己的选择和复制会失效；第 5 组再考虑 |
| 思考等级 | 显示 | 没有 | 第 6 组才有这个功能 |

## 8. 测试

| 测试 | 说明 |
|------|------|
| `ARepositoryThatIsNotTrustedStartsNoProgram` | 未信任时不运行；信任后运行，证明这个检查真的有效 |
| `ATrustedRepositoryIsCountedAndAnotherOnlyNamed` | 两种目录的显示 |
| `AWorktreeHasItsOwnBranch` | `.git` 是文件而不是目录的情况 |
| `WhatDoesNotFitIsLeftOutByImportance` | 每一种宽度 |
| `ARunUpdatesTheStatusBar` | 运行中就更新；结束后重新读取 git |
| `TheThumbTouchesAnEndOnlyWhenTheViewDoes` | 各种高度和位置都试一遍 |
| `TextStaysClearOfTheScrollbar` | 文字不会盖住滚动条 |
| `TheModelsCountIsUsedAndResultsAreAdded` | 按事件计算和重新计算，结果相同 |

注意第一个测试的后半部分。只检查"没有运行"时，如果测试仓库配置错了，它也会通过。先证明程序**能**运行，"没有运行"才有意义。

## 9. 动手实验

1. `GitState.Read` 里去掉 `trusted &&`。
2. `StatusBar.Render` 里把 `Take` 改成 `TakeLast`。
3. `Thumb` 里去掉 `Math.Clamp`，只留比例。
4. 去掉 `status?.Meter.Apply(...)`。
5. 亲自看一次陷阱（在一个新建的临时目录里做）：

```bash
git init -q demo && cd demo
git config core.fsmonitor "echo 我被运行了 >> ran.txt; false"
git status
cat ran.txt
```

## 10. 自测题

**Q1.** 为什么 `git clone` 得到的仓库没有这个问题，压缩包却有？

<details><summary>参考答案</summary>

克隆只传送提交和分支，`.git/config` 由本机的 git 新建。压缩包里可以有对方准备好的整个 `.git` 目录。

</details>

**Q2.** 运行中为什么不能直接重新估算整个对话？

<details><summary>参考答案</summary>

agent 的线程正在往列表里添加消息。另一个线程同时读取，可能读到一半的状态，或者抛出"集合已修改"的异常。

</details>

**Q3.** 为什么整段去掉，而不是截断？

<details><summary>参考答案</summary>

截断的数字看起来仍然是一个正常的数字，但它是错的。

</details>

**Q4.** 测试"某件事没有发生"时，还要检查什么？

<details><summary>参考答案</summary>

检查在另一种条件下它会发生。否则测试的准备工作出错时，它也会通过。

</details>

## 11. 掌握标准

- [ ] 能说出 `git status` 会运行程序的两种配置
- [ ] 能解释两种目录为什么做法不同
- [ ] 能说明 `ContextMeter` 为什么有 `Apply` 和 `Refresh` 两个方法
- [ ] 完成实验 1、3、5
- [ ] 自测题至少答对 3 道

## 12. 下一站预告

第 5 组：TUI 写得顺。多行输入、输入历史、长粘贴折叠成占位符、复制与图片粘贴。
