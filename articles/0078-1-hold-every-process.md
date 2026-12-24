# 第 78.1 篇：偶尔失败的测试，说的是真话

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：35 分钟

## 1. 发现了什么

写第 78 篇时，全部测试跑了十几次，有两次各失败了一个测试，重跑又通过：

```text
失敗 CompoundCommandTimeoutKillsEverything
失敗 WhatACommandLeftBehindEndsWithPinet   Expected: 8  Actual: 20
```

这种测试叫做 **flaky test**。常见的做法是再跑一次，通过了就忘记它。

但是第二次失败以后，电脑上真的留下了一个循环的 bash 进程。测试没有错：pinet 说“都结束了”，其实没有。对用户来说，就是**退出 pinet 以后，后台命令还在运行**。

> 偶尔失败的测试，先假设它是对的。

## 2. 作业对象

在 Windows 上，pinet 把每个命令放进一个**作业对象**（Job Object，第 15.1 篇）。放进去以后，它启动的所有进程也自动在里面，可以一次全部结束。

但是有两步：

```csharp
process.Start();                       // ① bash 开始运行
ProcessJob.TryAssign(process, …);      // ② 放进作业对象
```

① 和 ② 之间很短，通常不到 1 毫秒。但是操作系统可以在这里让 pinet 停一下，先运行别的程序。这时 bash 启动的进程就不在作业对象里。

原来的注释写着：“Right after Start, before bash has had time to start anything.” 这不是事实，只是希望。

**还有一个让它更容易发生的原因**：Git 的 `bin\bash.exe` 不是真正的 bash，而是一个启动器。它马上启动 `usr\bin\bash.exe`。所以“bash 还没有启动任何东西”的时间特别短。

## 3. 先让它每次都失败

十几次才失败两次，怎样知道修好了没有？不能靠运气。所以把那个很短的时间变长：

```csharp
/// <summary>For tests: how long pinet does nothing between starting a process and putting it in a job.</summary>
internal static readonly AsyncLocal<int> LateBy = new();
```

测试设置 700 毫秒，后台命令的测试就**每次**都失败。用 `AsyncLocal`，是因为测试同时运行：只有设置它的那个测试会变慢。

我们也试过让 CPU 很忙，然后反复运行：新旧代码各 13 次，一次都没有失败。所以“多跑几次都通过”不能证明什么。

## 4. 修复

最好的办法是让 Windows 在创建进程的同时放进作业对象。但 .NET 10 的 `Process` 没有这个功能，自己调用 `CreateProcess` 就要重写管道、环境变量和命令行。

所以分成两步：

**第一步：bash 先等着。**

```csharp
internal static string Gate(string command) => OperatingSystem.IsWindows() ? "read -r; " + command : command;
```

真正的 bash 启动以后，第一件事是等一行输入。pinet 准备好了，才给它一个换行，或者关闭输入。在那之前，它不会启动任何东西。

**第二步：找到已经启动的子进程。** 放好启动器以后，查看电脑上所有的进程，把它的子进程也放进去。

为什么这样就完整了？真正的 bash 只有两种可能：

- 启动器进入作业对象**之前**启动的：第二步找得到，因为它在等，没有离开；
- **之后**启动的：自动在作业对象里。

第二步有一个细节：Windows 会重复使用进程的编号。所以要比较启动时间，比父进程更早的不是它的子进程。放错了，就会结束别人的程序。

## 5. 换行去了哪里？

`read -r;` 会读走一行输入。

- **bash 工具**：输入马上关闭，`read` 得到“没有了”，命令继续，和以前一样。
- **hook**：输入是 JSON。所以先发一个空行，再发 JSON。hook 看到的内容没有变化。

`read -r;` 和命令在同一行，这样错误信息里的行号不变。只有一个地方看得出来：第一行有语法错误时，bash 会把整行显示出来，包括 `read -r;`。

## 6. 还剩下什么

- **JSON-RPC 的程序**（第 75 篇）不是 bash，不会等。第二步可以找到大部分，但是如果中间的进程已经结束，就找不到它启动的进程。
- **Linux 和 macOS** 没有作业对象，和以前一样。

代价：每个命令大约多 1 毫秒（37 → 38）。

## 7. 测试

一共 1959 个测试，全部通过（新增 4 个）。四个新测试都晚 700 毫秒：

| 测试 | 情况 |
|------|------|
| `ACommandThatTimesOut` | 超时 |
| `ABackgroundCommandWhenPinetEnds` | 退出 pinet |
| `AHookThatTimesOut` | hook，同时检查它的输入 |
| `AProgramThatHasStartedOthers` | JSON-RPC 的程序 |

它们的循环只运行几秒。这样测试失败时，也不会在电脑上留下永远运行的程序。

**破坏实验**：改坏 6 处，发现 5 处，包括分别去掉两步中的一步。没有发现的一处是“只查看一次进程”：第二次查看是为了非常短的时间，测试制造不出来。

破坏实验还让代码变少了：第一个版本有一个 `Open` 方法，在 bash 工具里去掉它也没有测试失败，因为关闭输入已经足够。所以整个方法都删掉了。

## 8. 自测题

**Q1.** 为什么“在 Start 之后马上放进去”不够？

<details><summary>参考答案</summary>

两行代码之间，操作系统可以先运行别的程序。bash 可能已经启动了子进程，它们不在作业对象里。

</details>

**Q2.** 为什么要在测试里加延迟，而不是多跑几次？

<details><summary>参考答案</summary>

多跑几次通过，只说明这几次运气好。把很短的时间变长，问题每次都会出现，修复以后也能确定。

</details>

**Q3.** 只有第二步，没有第一步，会漏掉什么？

<details><summary>参考答案</summary>

bash 可能已经启动了一个进程，它又启动了另一个，然后自己结束。这样就找不到最后那个进程和 bash 的关系了。让 bash 先等着，就不会有这种情况。

</details>

## 9. 掌握标准

- [ ] 能解释什么是竞争条件，并指出这里的那个时间
- [ ] 能说出处理偶尔失败的测试的步骤
- [ ] 能解释为什么两步都需要
