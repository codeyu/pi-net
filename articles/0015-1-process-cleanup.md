# 第 15.1 篇：bash 工具的进程清理：Job Object、宽限期与找不到 bash

> 类型：.NET 专属修复（pigo 没有对应提交）
> 修复对象：第 15 篇发现的"复合命令超时不生效"，以及后台进程让工具卡住
> 预计学习时间：2.5 小时

## 1. 要修什么

第 15 篇留下了三个问题：

| 问题 | 现象 | 平台 |
|------|------|------|
| 复合命令超时不生效 | `sleep 5; echo x` 超时 300 毫秒，实际等了 5.2 秒；换成 `tail -f` 会永远卡住 | **Windows 独有**（Git Bash 模拟 fork） |
| 后台进程让工具卡住 | `npm run dev &` 命令马上结束，但工具一直等后台进程 | **所有平台** |
| 找不到 Git Bash | 退回去执行 `bash`，可能碰到 WSL 启动器，模型看到一段莫名其妙的报错 | Windows |

对应三处修改：

| 修改 | 文件 |
|------|------|
| 把命令的所有进程放进 **Job Object**，超时/取消时整体杀掉 | `src/PiNet.Agent/ProcessJob.cs`（新） |
| 读输出加 **宽限期** `WaitDelay`，进程结束后最多再读 2 秒 | `src/PiNet.Agent/BashTool.cs` |
| 找不到 bash 时**直接报错**，告诉用户怎么办 | `src/PiNet.Agent/BashTool.cs` |
| 打开 `AllowUnsafeBlocks` | `src/PiNet.Agent/PiNet.Agent.csproj` |
| 6 个新测试 | `tests/PiNet.Agent.Tests/BashToolTests.cs` |

## 2. 先写会失败的测试

和 10.1、12.1 一样，先写测试，确认它们在**修复前失败**：

```
失敗 MissingBashOnWindowsIsExplained          No exception was thrown
失敗 BackgroundProcessDoesNotHangTheTool      tool waited for the background process: 00:00:05.07
失敗 CompoundCommandTimeoutKillsEverything    timeout took too long: 00:00:05.08
失敗 CompoundCommandCancelKillsEverything     cancel took too long: 00:00:05.07
```

为了让测试能控制一些行为，先加了三个"接缝"（只是把写死的东西变成可替换的，行为不变）：

- `WaitDelay` 属性：宽限期，测试里可以设得很短或很长
- `ShellResolver` 属性（internal）：测试里换成 `() => null`，模拟"找不到 bash"
- `ResolveShell` 拆出一个纯函数版本：平台、已知位置、PATH、判断文件是否存在都由参数传入，不依赖这台机器上装了什么

## 3. Job Object：一个装进程的袋子

### 3.1 为什么 Kill(entireProcessTree) 不够

`Kill(entireProcessTree: true)` 的做法是：从 bash 开始，找出"父进程是 bash 的进程"，再找它们的子进程……一层层往下找。它依赖**父子关系**。

Git Bash 模拟 fork 时，复合命令里的 `sleep` 在 Windows 看来已经和 bash 没有父子关系了，所以找不到它。

### 3.2 Job Object 怎么解决

Job Object（作业对象）是 Windows 内核提供的"进程袋子"：

1. 创建一个作业
2. 把 bash 放进去
3. bash 之后启动的**所有**进程，不管父子关系变成什么样，都**自动**进入同一个作业
4. 超时时 `TerminateJobObject`，袋子里的进程一个不落地杀掉

关键在第 3 步：进入作业是由**创建进程**这个动作决定的，和以后谁是谁的父进程无关。

### 3.3 P/Invoke：从 C# 调用 Win32 API

.NET 没有封装 Job Object，要直接调用 Windows 的 `kernel32.dll`。这叫 **P/Invoke**（Platform Invoke）：

```csharp
[LibraryImport("kernel32.dll", SetLastError = true)]
private static partial SafeJobHandle CreateJobObjectW(IntPtr jobAttributes, IntPtr name);

[LibraryImport("kernel32.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
private static partial bool AssignProcessToJobObject(SafeJobHandle job, SafeProcessHandle process);

[LibraryImport("kernel32.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
private static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);
```

逐个看：

| 写法 | 意思 |
|------|------|
| `[LibraryImport("kernel32.dll")]` | 这个方法的实现在 kernel32.dll 里，名字和方法名相同 |
| `static partial` | 只写声明，方法体由**源代码生成器**在编译时生成 |
| `SetLastError = true` | 调用后保存 Win32 错误码，可以用 `Marshal.GetLastPInvokeError()` 读取 |
| `IntPtr.Zero` | 对应 C 里的 `NULL`：不需要安全属性，作业不需要名字 |
| `[return: MarshalAs(UnmanagedType.Bool)]` | Win32 的 `BOOL` 是 4 字节整数，不是 C# 的 1 字节 `bool`，要说明怎么转换 |
| `CreateJobObjectW` 的 `W` | Win32 API 的宽字符（UTF-16）版本 |

**LibraryImport 和 DllImport**：老写法是 `[DllImport]`，封送代码（把 C# 参数转换成 C 参数）在**运行时**生成。.NET 7 起推荐 `[LibraryImport]`，在**编译时**生成，启动更快，也能做 AOT 编译。代价是它生成的代码用到了指针，项目必须打开 `AllowUnsafeBlocks`：

```
error SYSLIB1062: LibraryImportAttribute には安全でないコードが必要です。
プロジェクトは '<AllowUnsafeBlocks>true</AllowUnsafeBlocks>' で更新する必要があります。
```

这只是允许编译器生成的代码使用 `unsafe`，我们自己写的代码里一个 `unsafe` 都没有（`grep -rn unsafe src` 为空）。

### 3.4 SafeHandle：句柄只关一次

`CreateJobObjectW` 返回一个**句柄**（handle），用完要调用 `CloseHandle` 关闭，否则就是资源泄漏。如果直接返回 `IntPtr`，忘了关、关两次都有可能。

```csharp
internal sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle() => CloseHandle(handle);
}
```

`SafeHandle` 是 .NET 包装句柄的标准做法：

- `Dispose()` 时关闭，并且保证**只关一次**
- 忘了 `Dispose`，终结器（finalizer）兜底关闭
- 传给 P/Invoke 时会**加引用计数**，调用进行中句柄不会被别的线程关掉
- `SafeHandleZeroOrMinusOneIsInvalid`：返回 0 或 -1 表示失败，用 `IsInvalid` 判断

`AssignProcessToJobObject` 的进程参数用的是 .NET 自带的 `SafeProcessHandle`（`process.SafeHandle`），同样的道理。

### 3.5 什么时候加入作业

```csharp
process.Start();
// Right after Start, before bash has had time to start anything.
using var job = OperatingSystem.IsWindows() ? ProcessJob.TryAssign(process) : null;
```

**加入作业之前就启动了的进程，不会被收进去。** 所以 `TryAssign` 必须紧跟在 `Start` 之后。从 `Start` 返回到 `TryAssign` 只有几微秒，bash 光是启动就要几十毫秒，来不及启动任何东西。

严格地说这里有一个很小的竞态窗口。彻底消除它，需要用"挂起"状态创建进程（`CREATE_SUSPENDED`），加入作业后再恢复运行，但 .NET 的 `Process` 类不支持，要整个改用 `CreateProcess` 自己创建进程，代价太大。实验 4 会把这个窗口人为放大，看看后果。

`TryAssign` 失败时返回 `null`（比如某些受限环境不允许），这时退回到 `Kill(entireProcessTree)`，不会比修复前更差。

### 3.6 关闭作业时不杀进程

Job Object 有一个选项 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`：作业句柄关闭时，杀掉里面所有进程。我**没有**打开它，原因是：

- 正常结束时，`npm run dev &` 启动的开发服务器应该继续运行，用户就是要它在后台跑
- 只在**超时或取消**时才 `Terminate`

代价是：如果 pi-net 自己崩溃了，命令启动的进程会留下来。这是一个取舍，记在实现笔记的 Open Questions 里。

### 3.7 平台分析器

第一次编译时有一个警告：

```
warning CA1416: この呼び出しサイトはすべてのプラットフォームで到達可能です。
'ProcessJob.Terminate()' は 'windows' でのみサポートされています。
```

`ProcessJob` 标了 `[SupportedOSPlatform("windows")]`。`job` 只会在 Windows 上非空，但分析器不会推理这么远。加上显式判断：

```csharp
if (OperatingSystem.IsWindows())
{
    job?.Terminate();
}
```

分析器认识 `OperatingSystem.IsWindows()`，知道里面的代码只在 Windows 上运行。这种分析叫**平台兼容性分析**，能防止在 Linux 上调用 kernel32.dll（那样会抛 `DllNotFoundException`）。

## 4. 宽限期：别等后台进程

### 4.1 问题

```bash
echo started; (sleep 1; echo late) &
```

bash 执行完 `echo started` 就退出了，但后台的子 shell 继承了输出管道。读取输出的 `PumpAsync` 要等到**所有**持有管道写端的进程都退出，才读到 EOF。修复前，工具会一直等到后台进程结束；如果后台是开发服务器，就是永远。

这个问题**和平台无关**，Linux 上一样。

### 4.2 修复

```csharp
await process.WaitForExitAsync(CancellationToken.None);
var drained = await Task.WhenAny(pumps, Task.Delay(WaitDelay, CancellationToken.None)) == pumps;
var text = output.Detach();
if (drained)
{
    await pumps;
}
else
{
    _ = pumps.ContinueWith(t => _ = t.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    text += $"\n[output still held open by a background process; stopped reading after {FormatDuration(WaitDelay)}]";
}
```

- bash 退出后，最多再读 `WaitDelay`（默认 2 秒）。这和 Go 1.20 给 `exec.Cmd` 加的 `WaitDelay` 是同一个思路。
- `Task.WhenAny(pumps, Task.Delay(...))`：哪个先完成就返回哪个。返回的是 `pumps`，说明输出读完了。这个"和一个延时赛跑"的写法很常用。
- 没读完：在输出末尾加一句说明，让模型知道"后台还有进程在跑，输出可能不完整"。

### 4.3 读取任务还在跑怎么办

没读完就返回时，两个 `PumpAsync` 还在后台读。有两件事要处理。

**一、返回之后不能再调用 onUpdate。** 工具已经返回了，执行器已经发出了最终结果，这时再推送一个"部分结果"，UI 会乱。所以加了 `Detach()`：

```csharp
public string Detach()
{
    lock (gate)
    {
        detached = true;
        return combined.ToString();
    }
}
```

`Append` 在锁里检查 `detached`，为 true 就直接丢弃。取最终文本和设置标志在**同一把锁**里，所以不会有"取完文本后、设标志前"又追加进来一段的情况。

**二、不能让异常没人管。** `using var process` 在方法结束时会释放进程对象和它的流。之后后台进程再写输出，读取任务会因为流已释放而抛异常。一个出了异常却没人 `await` 的 Task，异常会在垃圾回收时触发 `TaskScheduler.UnobservedTaskException`。`ContinueWith(t => _ = t.Exception, ..., OnlyOnFaulted)` 读一下 `Exception` 属性，表示"我知道它可能失败，不关心"。

`_ =` 这个写法叫**弃元**（discard）：明确表示"返回值我不要"，同时消除"没有 await 这个 Task"的编译器警告。

## 5. 找不到 bash 时直接报错

```csharp
var shell = Shell.Length > 0 ? Shell : ShellResolver() ?? throw new InvalidOperationException(
    "bash not found: install Git for Windows (https://git-scm.com/download/win), " +
    "or set BashTool.Shell to the path of a bash executable");
```

`?? throw` 是 C# 7 的 **throw 表达式**：左边为 null 时抛异常，否则取左边的值，一行写完。

修复前退回执行 `bash`，可能执行到 WSL 启动器，模型看到的是 WSL 的报错（比如"没有安装 Linux 发行版"），它和用户都很难看出真正的原因。现在的报错直接说明两个解决办法。

这条报错会经过执行器变成 `tool "bash" failed: bash not found: ...`，模型看到后可以转告用户。

`ResolveShell` 本身没变，只是拆出了纯函数版本，便于测试：

```csharp
internal static string? ResolveShell(bool isWindows, IEnumerable<string> known,
    string? pathVariable, Func<string, bool> exists)
```

新测试 `ResolveShellSkipsWslLaunchers` 和 `ResolveShellOrder` 用假的文件列表和 PATH 验证查找顺序，不依赖这台机器上装了什么。这是一个常用的可测试性技巧：**把"读环境"和"做判断"分开**，判断部分写成纯函数。

## 6. 动手实验

> 本篇的实验可能让测试卡住，在 Git Bash 里用 `timeout 150 dotnet test ...` 加时间上限。

**实验 1：去掉 Job Object。** 把 `job?.Terminate();` 改成 `_ = job;`。

第一次做这个实验时，结果出乎意料：**测试全部通过**，只是总耗时从 2 秒变成了 7 秒。

原因：孤儿 `sleep` 确实没被杀掉，但默认 2 秒宽限期到了以后工具就返回了，2.3 秒仍然在测试的 3 秒阈值之内。**宽限期把 Job Object 的缺失掩盖了。**

所以我修改了测试：复合命令测试的 `WaitDelay` 设成 10 秒，这样只有真正杀掉 `sleep` 才能快速结束，同时断言输出里**没有**"stopped reading"。改完再做实验：

```
失敗 CompoundCommandTimeoutKillsEverything   timeout took too long: 00:00:05.07
失敗 CompoundCommandCancelKillsEverything    cancel took too long: 00:00:05.07
```

**教训**：一个修复有多道防线时，测试要分别验证每一道，不然一道防线会替另一道防线"顶包"，让测试失去作用。

**实验 2：去掉宽限期。** 把 `Task.WhenAny(...)` 改回 `await pumps`。`BackgroundProcessDoesNotHangTheTool` 失败（等了 1.1 秒，阈值 1 秒）。

**实验 3：去掉 Detach 检查。** 删掉 `Append` 里的 `if (detached) return;`：

```
Assert.Equal() Failure: Values differ
Expected: 0
Actual:   1
```

后台进程 1 秒后输出的 "late" 在工具返回之后又触发了一次 `onUpdate`。

这个测试也是改过的：最初的版本里后台进程只 `sleep`，不输出任何东西，去掉 Detach 也抓不到问题。改成 `(sleep 1; echo late) &` 才有效。**写完测试，想想"如果代码错了，这个测试真的会失败吗？"**

**实验 4：晚一点加入作业。** 在 `TryAssign` 前面加 `await Task.Delay(200)`。两个复合命令测试失败：200 毫秒里 bash 已经启动了 `sleep`，它不在作业里。这就是 3.5 节说的竞态窗口，被人为放大了。

**实验 5：残留检查。** 跑完全部测试后，在 Git Bash 里运行：

```bash
tasklist //FI "IMAGENAME eq sleep.exe"
```

应该显示没有匹配的进程。然后做一遍实验 1，测试一结束马上运行这条命令，看看能不能看到那个孤儿 `sleep`。

## 7. 测试

```bash
dotnet test
```

175 个测试全部通过（第 15 篇 169 个 + 本篇 6 个），0 个警告。

| 新测试 | 验证什么 |
|--------|---------|
| `CompoundCommandTimeoutKillsEverything` | `sleep 5; echo x` 超时 300 毫秒，3 秒内结束（宽限期设成 10 秒，排除宽限期的掩盖） |
| `CompoundCommandCancelKillsEverything` | 同上，取消 |
| `BackgroundProcessDoesNotHangTheTool` | 后台进程不会让工具卡住；返回后不再调用 onUpdate |
| `MissingBashOnWindowsIsExplained` | 找不到 bash 时报错，提到 Git for Windows 和 Shell |
| `ResolveShellSkipsWslLaunchers` | PATH 里只有 WSL 启动器时返回 null |
| `ResolveShellOrder` | 查找顺序：已知位置 → git.exe 旁边 → PATH 上其他 bash.exe |

## 8. 自测题

**Q1.** 为什么 `Kill(entireProcessTree: true)` 杀不掉 Git Bash 复合命令里的 `sleep`，而 Job Object 可以？

<details><summary>参考答案</summary>

`Kill(entireProcessTree)` 沿父子关系往下找进程，Git Bash 模拟 fork 后，`sleep` 在 Windows 看来已经不是 bash 的后代了。Job Object 是按"创建"归属的：作业里的进程创建的新进程自动进入同一个作业，和之后的父子关系无关，所以 `TerminateJobObject` 能把它们全杀掉。

</details>

**Q2.** 为什么 `TryAssign` 必须紧跟在 `Start` 之后？

<details><summary>参考答案</summary>

加入作业之前就已经启动的子进程不会被收进作业。如果中间有延迟，bash 可能已经启动了子进程，这些子进程就漏掉了。实验 4 在中间加了 200 毫秒延迟，两个复合命令测试都失败了。

</details>

**Q3.** `LibraryImport` 和 `DllImport` 有什么区别？为什么要打开 `AllowUnsafeBlocks`？

<details><summary>参考答案</summary>

`DllImport` 在运行时生成封送代码；`LibraryImport` 用源代码生成器在编译时生成，启动更快，也支持 AOT。生成的代码用到了指针，所以项目要允许 unsafe 代码，但我们手写的代码里没有 unsafe。

</details>

**Q4.** 为什么要用 `SafeHandle`，而不是直接用 `IntPtr` 保存作业句柄？

<details><summary>参考答案</summary>

`SafeHandle` 保证句柄只关一次；忘了 Dispose 时终结器会兜底关闭；传给 P/Invoke 时会加引用计数，调用进行中不会被其他线程关掉。用 `IntPtr` 这些都要自己保证，容易泄漏或重复关闭。

</details>

**Q5.** 宽限期解决什么问题？宽限期到了以后，为什么还要 `Detach`？

<details><summary>参考答案</summary>

后台进程（`cmd &`）继承了输出管道，bash 退出后管道仍然不关闭，读取任务读不到 EOF，工具会一直等下去，这在所有平台都会发生。宽限期让工具最多再等几秒就返回。返回后读取任务还在跑，后台进程之后的输出不能再触发 onUpdate，否则执行器已经发出最终结果后又会收到部分结果。`Detach` 在锁里取最终文本并设置标志，之后的输出都被丢弃。

</details>

**Q6.** 实验 1 第一次为什么没有失败？从中学到什么？

<details><summary>参考答案</summary>

去掉 Job Object 后，孤儿 `sleep` 没被杀掉，但 2 秒宽限期到了工具就返回了，仍然在 3 秒阈值之内，宽限期掩盖了 Job Object 的缺失。修法是在复合命令测试里把宽限期设得很长，并断言没有出现"stopped reading"。教训：一个修复有多道防线时，要分别测试每一道，不能让一道防线替另一道顶包。

</details>

**Q7.** 为什么没有打开 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`？代价是什么？

<details><summary>参考答案</summary>

打开后，作业句柄关闭（工具结束）时会杀掉作业里的所有进程，`npm run dev &` 这种用户希望在后台继续运行的进程也会被杀掉。所以只在超时或取消时 `Terminate`。代价是 pi-net 自己崩溃时，命令启动的进程会残留。

</details>

## 9. 掌握标准

- [ ] 能解释 Job Object 为什么能杀掉 `Kill(entireProcessTree)` 漏掉的进程
- [ ] 能读懂 `LibraryImport` 声明里每个部分的作用
- [ ] 知道 `SafeHandle` 解决什么问题
- [ ] 能解释宽限期、`Detach` 和 `ContinueWith` 观察异常的必要性
- [ ] 知道"多道防线要分别测试"，以及怎样检查一个测试真的能抓住问题
- [ ] 完成实验 1、3、4
- [ ] 自测题至少答对 6 道

## 10. 下一站预告

第 16 篇回到 pigo 主线，对应 `ef6b8eb`：**grep / find / ls 三个搜索工具**，并且遵守 `.gitignore`。
