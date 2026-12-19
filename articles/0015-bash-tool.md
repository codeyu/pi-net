# 第 15 篇：bash 工具：流式输出、超时与取消

> 对应 pigo 提交：`9c182a4` Add bash tool with streaming, timeout, cancellation (#37)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 9c182a4
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/bash_tool.go` | `src/PiNet.Agent/BashTool.cs` | bash 工具 |
| `internal/agent/bash_tool_test.go` | `tests/PiNet.Agent.Tests/BashToolTests.cs` | 7 个测试移植 + 8 个新增 |
| `docs/issue#0037.html` | `docs/issue-0037.html` | 实现笔记 |

bash 是 Agent 最强大的工具：编译、跑测试、用 git、装依赖……几乎什么都能做。也是最危险的：模型可以执行**任意命令**。本篇只实现"能跑、能停"，安全限制在第 17 篇（沙箱）。

> 安全提醒：做本篇实验时，只运行你看得懂的命令，不要让测试执行删除文件之类的操作。

## 2. bash 工具做什么

```json
{ "command": "dotnet test", "timeout_ms": 300000 }
```

| 行为 | 说明 |
|------|------|
| 执行 | `bash -c "<command>"` |
| 流式输出 | stdout 和 stderr 合并，每有新输出就通过 `onUpdate` 推给 UI |
| 超时 | 默认 2 分钟，最多 10 分钟，到时杀掉进程 |
| 取消 | 用户按 Ctrl+C（`CancellationToken`）时杀掉进程 |
| 退出码非 0 | 报错，错误信息里带退出码和完整输出 |
| 串行 | 命令有副作用 → `Sequential` |

**为什么退出码非 0 要报错？** `dotnet test` 有测试失败时退出码是 1。如果当成功处理，模型可能以为"测试跑完了"就往下走。标记为错误（`IsError`），模型就知道要去看输出、修问题。

pigo 的笔记里有一句很关键的话：执行器"只在工具返回 Go error 时才置 isError=true；普通 errorResult 结果不会"。所以 pigo 的 bash 工具在退出码非 0 时返回的是 Go error。这正是我们在 12.1 里发现、修复 read 工具的那个问题：**pigo 的作者在写 bash 时已经意识到了，但没有回头修 read 和 write。**

C# 版抛一个自定义异常，执行器捕获后标记 `IsError`：

```csharp
public sealed class BashCommandException(int exitCode, string output)
    : Exception($"command exited with code {exitCode}\n{output}")
{
    public int ExitCode { get; } = exitCode;
    public string Output { get; } = output;
}
```

自定义异常类型的好处是**能带数据**：直接调用工具的代码可以 `catch (BashCommandException e)` 拿到 `e.ExitCode`，不用从消息字符串里解析。这里用了 C# 12 的**主构造函数**（类名后面的参数列表）。

## 3. 第一道坎：在 Windows 上找到 bash

pigo 的测试在 Windows 上**全部跳过**（`t.Skip("bash not available on windows")`）。pi-net 要在 Windows 上用，不能跳过。

Windows 上有 bash 吗？装了 Git for Windows 就有 Git Bash（基于 MSYS2）。但直接执行 `bash` 不可靠，我在这台机器上查了一下：

```powershell
PS> where.exe bash
C:\Users\...\AppData\Local\Microsoft\WindowsApps\bash.exe
```

找到的是 `WindowsApps\bash.exe`，一个 **0 字节**的文件。它是 WSL（Windows 上的 Linux 子系统）的**应用执行别名**：执行它会尝试启动 WSL，没装 Linux 发行版的话就会报错或者弹出安装提示。老版本 Windows 上还可能有 `System32\bash.exe`，也是 WSL 的。

而在 Git Bash 里运行 `dotnet test` 时，PATH 最前面是 Git 自己的 `/usr/bin`，`bash` 又会找到 Git Bash。**同一个程序，从不同的终端启动，找到的 bash 不一样。**

所以 C# 版写了一个 `ResolveShell()`，在 Windows 上按顺序找：

1. Git for Windows 的常见安装位置（`C:\Program Files\Git\bin\bash.exe` 等）
2. PATH 上如果有 `git.exe`（通常在 `...\Git\cmd`），找它旁边的 `..\bin\bash.exe`
3. PATH 上其他的 `bash.exe`，但排除 `WindowsApps` 和 `System32` 里的 WSL 启动器

在其他系统上就是 `bash`。用户也可以通过 `Shell` 属性指定。

测试在没有 bash 的机器上会直接返回（xUnit v2 不支持运行时跳过）。我确认了测试是**真的跑了**：从 Git Bash 和从 PowerShell 启动都通过，每个测试耗时约 200 毫秒（启动 bash 进程的时间），如果是提前返回，应该接近 0 毫秒。

**教训**：照搬一个"在作者平台上理所当然"的东西（`bash` 就在 PATH 上）时，要想想你的平台上是不是也成立。

## 4. 启动进程

```csharp
var startInfo = new ProcessStartInfo(shell)
{
    UseShellExecute = false,         // 直接创建进程，才能重定向输入输出
    CreateNoWindow = true,           // 不弹出控制台窗口
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    WorkingDirectory = Dir,
};
startInfo.ArgumentList.Add("-c");
startInfo.ArgumentList.Add(a.Command);
```

**用 `ArgumentList`，不要自己拼命令行。** 如果写成 `Arguments = "-c \"" + command + "\""`，命令里一旦有双引号、反斜杠，就会被拆错，甚至被利用来注入额外的参数。`ArgumentList` 的每一项由 .NET 负责正确转义。（Go 的 `exec.Command(shell, "-c", cmd)` 本来就是按参数传的，没有这个问题。）

### 4.1 关闭 stdin

```csharp
process.StandardInput.Close();
```

如果模型执行了一个会读输入的命令（比如不带参数的 `cat`，或者一个会问"确定吗？[y/N]"的脚本），它会**一直等待输入**。关闭 stdin，它马上读到"输入结束"（EOF），就不会卡住。Go 的 `cmd.Stdin` 为 nil 时，子进程的输入就是 `/dev/null`，效果一样。

新增测试 `StdinIsClosed` 运行 `cat; echo done`，要求很快结束。

我做了实验：不关 stdin。我以为测试会在 5 秒超时后失败，结果**整个测试卡住了**，10 分钟都没结束，最后我手动停掉了它。为什么超时也救不了？这引出了本篇最重要的发现，见第 7 节。

## 5. 流式输出

`dotnet test` 可能跑好几分钟。如果等命令结束才显示输出，用户这几分钟什么都看不到。所以要边执行边推送：

```csharp
public Task PumpAsync(Stream stream) => Task.Run(async () =>
{
    var decoder = Encoding.UTF8.GetDecoder();
    var bytes = new byte[4096];
    var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
    int read;
    while ((read = await stream.ReadAsync(bytes)) > 0)
        Append(chars, decoder.GetChars(bytes, 0, read, chars, 0, flush: false));
    Append(chars, decoder.GetChars(bytes, 0, 0, chars, 0, flush: true));
});
```

stdout 和 stderr 各开一个 `PumpAsync`，都往同一个缓冲区里追加。每次追加后，把**到目前为止的完整输出**（快照）通过 `onUpdate` 推出去。第 2 篇定义的 `onUpdate` 回调，到这里第一次被真实的工具用上。执行器把它变成 `ToolExecutionUpdateEvent`（第 5 篇），UI 收到就刷新显示。

### 5.1 为什么不用 OutputDataReceived

.NET 的 `Process` 有现成的事件 `OutputDataReceived`，但它是**按行**回调的：

- `printf 'a'` 这种不带换行的输出，要等到进程结束才回调，就谈不上"流式"了
- 回调给出的是去掉换行符的行，`\r\n` 和 `\n` 的区别没了

所以直接读底层的字节流 `BaseStream`，有多少读多少。

### 5.2 为什么每个流要一个 Decoder

`ReadAsync` 一次最多读 4096 字节，但字节流不知道"字符"的边界。一个中文字符是 3 个字节，可能前 2 个字节在这一次，第 3 个字节在下一次。

如果每次都用 `Encoding.UTF8.GetString(bytes, 0, read)`，被拆开的字符两边都会变成 `�`。`Decoder` 是**有状态的**：这次剩下的半个字符它先留着，等下一批字节来了再拼起来。`flush: true` 表示流结束了，把剩下的都吐出来。

stdout 和 stderr 是两个独立的字节流，各自可能拆字符，所以要**各用一个** `Decoder`。共用一个的话，stdout 的半个字符可能和 stderr 的字节拼在一起。

新增测试 `WorkingDirectoryAndUtf8Output` 验证中文和 emoji 能正确输出。（这个测试的输出很短，抓不住"被拆开"的情况，它主要验证编码。拆字符的情况要靠上面的分析来保证。）

### 5.3 快照只能变长，不能倒退

```csharp
private void Append(char[] chars, int count)
{
    lock (gate)
    {
        combined.Append(chars, 0, count);
        onUpdate?.Invoke(new AgentToolResult([new TextContent(combined.ToString())]));
    }
}
```

注意 `onUpdate` 是在**锁里面**调用的。pigo 是在锁里取快照、锁外调用：

```go
w.mu.Lock()
w.buf.Write(p)
snapshot := w.buf.String()
w.mu.Unlock()
w.onUpdate(...snapshot...)        // 锁外
```

问题在哪？stdout 线程取了快照 "out1"，还没来得及调用 `onUpdate`，stderr 线程追加 "err1"，取了快照 "out1err1" 并立刻调用了 `onUpdate`。然后 stdout 线程才调用 `onUpdate("out1")`。UI 先显示 "out1err1"，又变回 "out1"：**输出倒退了**。

新增测试 `SnapshotsOnlyGrow` 让 stdout 和 stderr 交替输出，检查每个快照都是下一个快照的前缀。我做了实验：改成锁外调用，跑 8 次，**失败 2 次，通过 6 次**。

这就是**竞态条件**最让人头疼的地方：大部分时候是好的，偶尔出错，出错时也很难复现。如果只跑一次测试，很可能看到"通过"就以为没问题了。

在锁里调用回调也有代价：执行器的 `emit` 如果很慢，会挡住另一个流的读取。这里宁可慢一点，也要保证顺序正确。

## 6. 超时与取消

```csharp
using var timeoutCts = new CancellationTokenSource(timeout);
using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
try
{
    await process.WaitForExitAsync(linked.Token);
}
catch (OperationCanceledException)
{
    stopped = true;
    process.Kill(entireProcessTree: true);
}
await pumps;          // 等输出读完
```

第 8 篇的看门狗也是这个套路：**一个超时的 token + 外部的取消 token，链接成一个**，任何一个触发都会停下来。停下来以后再看是哪个触发的：外部 token 触发了是"取消"，否则是"超时"，给出不同的错误信息。

### 6.1 杀掉整个进程树

`bash -c "sleep 5"` 实际上有两个进程：bash 和它启动的 `sleep`。只杀 bash 会怎样？

我做了实验：把 `Kill(entireProcessTree: true)` 改成 `Kill()`，超时和取消两个测试都失败了：

```
BashToolTimeout   timeout took too long: 00:00:05.17 (process not killed?)
BashToolCancel    cancel took too long: 00:00:05.17 (process not killed?)
```

bash 被杀了，但 `sleep` 还在跑。更要命的是，**`sleep` 继承了 bash 的输出管道**，只要它还活着，管道就不会关闭，`PumpAsync` 就读不到 EOF，工具就一直等，直到 `sleep` 自己结束。

pigo 用的 `exec.CommandContext` 只杀直接子进程，它的笔记把"孙进程残留"列为 Open Question。.NET 的 `Kill(entireProcessTree: true)` 会沿着父子关系找到所有后代一起杀掉，这是 C# 版比 pigo 进了一步的地方。

但这还不够。

## 7. 一个真实的 bug：复合命令的超时不生效

回到第 4.1 节那个卡住的实验：不关 stdin，`cat` 等待输入，5 秒超时会杀掉整个进程树，为什么还卡住？

我加了诊断输出，重新跑，并且这次加了 2 分钟的硬性时间限制（**跑可能卡住的实验，一定要加时间限制**）：

```
DIAG stopped=True exited=True        ← 超时触发了，bash 已经退出
（之后再也没有 "pumps done"）         ← 输出一直读不完
```

再列一下还活着的进程：`cat` 还在。**进程树里明明有它，`Kill(entireProcessTree)` 却没杀掉它。**

原因在 Git Bash 的实现上。Unix 启动子进程靠 `fork`（复制自己）+ `exec`（换成新程序），Windows 没有 `fork`。MSYS2 用一套复杂的方式**模拟** fork/exec，结果是：复合命令里的 `cat` 跑在一个新的 Windows 进程里，**它在 Windows 看来的父进程可能已经不在了**。`Kill(entireProcessTree)` 是沿着 Windows 的父子关系往下找的，找不到这个"孤儿"。

这不只是 stdin 的问题。我又测了三条命令，超时都设成 300 毫秒：

| 命令 | 实际耗时 |
|------|---------|
| `sleep 5` | 0.5 秒 ✓ |
| `echo start; sleep 5` | 0.4 秒 ✓ |
| `sleep 5; echo x` | **5.2 秒** ✗ |

`sleep` 是最后一条命令时，bash 会直接用它"替换"自己，进程树正常；`sleep` 后面还有命令时，就要走 fork 模拟，`sleep` 成了杀不到的孤儿，**超时形同虚设**。换成 `tail -f log.txt; echo done` 这种不会自己结束的命令，工具会**永远卡住**。

pigo 在 Linux 上也有同类问题：它只杀直接子进程，`bash -c "sleep 5; echo x"` 的 `sleep` 同样会留下来、持有管道。

### 7.1 怎么修

两件事：

1. **Windows 上用 Job Object（作业对象）**。启动进程后把它放进一个"作业"，它之后创建的所有进程（不管父子关系怎么乱）都自动属于这个作业。超时或取消时，一句 `TerminateJobObject` 杀掉作业里的所有进程。这是 Windows 上管理进程组的标准做法，需要调用 Win32 API（P/Invoke）。
2. **给读取管道加一个宽限期**（类似 Go 1.20 新增的 `cmd.WaitDelay`）。进程结束后，最多再等几秒；输出还没读完，就主动关闭管道，不再无限等待。这是最后的兜底：哪怕有漏网的进程，工具也不会卡死。

这两项改动不小，又涉及 P/Invoke 这个新话题，所以本篇先把问题完整记录下来（实现笔记的 Open Questions 里也有），作为 **15.1** 单独修复。现在的测试都能通过，因为它们恰好没有用到"sleep 在中间"的复合命令。**测试通过，不代表没有 bug，只代表测到的情况没有 bug。**

## 8. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 启动命令 | `exec.CommandContext(ctx, shell, "-c", cmd)` | `Process` + `ProcessStartInfo.ArgumentList` |
| 超时 | `context.WithTimeout` | `CancellationTokenSource(timeout)` + `CreateLinkedTokenSource` |
| 杀进程 | `CommandContext` 自动杀**直接子进程** | `Kill(entireProcessTree: true)`（MSYS 孤儿仍会漏掉） |
| 读输出 | `cmd.Stdout = writer`（`io.Writer`） | 读 `BaseStream` + `Decoder` |
| stdin | `nil` → `/dev/null` | 重定向后立刻 `Close()` |
| 退出码 | `*exec.ExitError` 的 `ExitCode()` | `process.ExitCode` |
| 带数据的错误 | 返回 `(result, error)`，result 里带 `Details` | 自定义异常 `BashCommandException(ExitCode, Output)` |
| Windows 上的 bash | 测试跳过 | `ResolveShell()` 找 Git Bash，避开 WSL 别名 |

## 9. 测试

```bash
dotnet test
```

应该看到 169 个测试通过（原有 154 个 + 本篇 15 个）。需要装有 Git for Windows（或者其他系统上有 bash）。

| 测试 | 验证什么 |
|------|---------|
| `BashToolSuccess` | `echo hello`，`ExitCode` 为 0 |
| `BashToolNonZeroExitIsError` | 退出码 3 → `BashCommandException`，消息带退出码和输出 |
| `BashToolStreaming` | 有流式更新，最后一次是完整输出 |
| `BashToolTimeout` | `sleep 5` + 100 毫秒超时 → 3 秒内结束 |
| `BashToolCancel` | 100 毫秒后取消 → 3 秒内结束 |
| `BashToolMissingCommand` | 空命令 → `ArgumentException` |
| `BashToolMode` | 名字、串行模式、Schema |
| `ExecutorFlagsFailuresAsErrors` | **新增**：经过执行器，失败时 `IsError` 为 true |
| `SnapshotsOnlyGrow` | **新增**：stdout/stderr 交错时快照只增不减 |
| `StdinIsClosed` | **新增**：`cat` 不会卡住 |
| `WorkingDirectoryAndUtf8Output` | **新增**：工作目录生效，中文和 emoji 正确 |
| `MissingShellIsReported` | **新增**：shell 不存在 → `InvalidOperationException` |
| `DurationFormatMatchesGo` | **新增**：超时信息的格式和 Go 一致（3 组） |

## 10. 动手实验

> 本篇的实验可能让测试卡住。在 Git Bash 里运行时，用 `timeout 120 dotnet test ...` 给它加一个时间上限。

**实验 1：只杀 bash。** 按 6.1 节，把 `Kill(entireProcessTree: true)` 改成 `Kill()`，跑 `BashToolTimeout` 和 `BashToolCancel`。做完改回来。

**实验 2：快照倒退。** 按 5.3 节，把 `onUpdate` 挪到锁外面，把 `SnapshotsOnlyGrow` 跑 10 次，记录失败几次。做完改回来。

**实验 3：复合命令。** 写一个临时测试，用 300 毫秒超时分别执行 `sleep 5`、`echo start; sleep 5`、`sleep 5; echo x`，用 `Stopwatch` 量耗时，看你的机器上结果是否和第 7 节一致。

**实验 4：找 bash。** 在 PowerShell 里运行 `where.exe bash`，在 Git Bash 里运行 `which -a bash`，比较两边的结果。查看找到的每个文件的大小。

**实验 5（思考）：** 模型执行 `npm run dev &`（在后台启动一个开发服务器）。命令本身马上就结束了，但后台的服务器继续运行、继续持有输出管道。现在的实现会怎样？15.1 计划的"宽限期"能解决吗？工具结束时要不要把这个后台服务器也杀掉？

## 11. 自测题

**Q1.** 为什么退出码非 0 要标记为错误？pigo 的 bash 工具是怎么做到的，这和 12.1 有什么关系？

<details><summary>参考答案</summary>

很多命令用非 0 退出码表示失败（比如测试没通过）。当成功处理的话，模型可能误以为一切正常。pigo 在退出码非 0 时返回 Go error，因为执行器只在工具返回 error 时才设置 isError。这正是 12.1 发现的问题：read 工具失败时返回的是普通结果，所以 isError 没有被设置。pigo 在写 bash 时已经意识到了，但没有回头修 read 和 write。

</details>

**Q2.** 在 Windows 上为什么不能直接执行 `bash`？

<details><summary>参考答案</summary>

PATH 里可能先找到 `WindowsApps\bash.exe`，那是 WSL 的应用执行别名，或者老系统上的 `System32\bash.exe`，它们会去启动 WSL，而不是 Git Bash。从不同终端启动程序，PATH 不同，找到的 bash 也不同。所以要主动去找 Git for Windows 的 bash，并排除 WSL 的启动器。

</details>

**Q3.** 为什么不用 `OutputDataReceived` 读输出？为什么 stdout 和 stderr 要各用一个 `Decoder`？

<details><summary>参考答案</summary>

`OutputDataReceived` 按行回调，不带换行的输出要等进程结束才出来，换行符本身也丢了。直接读字节流才能真正流式输出。一次读取可能把一个多字节字符拆成两半，`Decoder` 会保留剩下的半个字符等下一批字节；两个流各自可能拆字符，共用一个 `Decoder` 会把不同流的字节拼在一起。

</details>

**Q4.** `onUpdate` 为什么要在锁里调用？

<details><summary>参考答案</summary>

两个线程（stdout、stderr）都会追加输出并推送快照。如果在锁里取快照、锁外推送，一个线程取了较旧的快照还没推送，另一个线程已经推送了较新的快照，旧快照随后才到，UI 上的输出就会倒退。在锁里推送，快照的顺序和追加的顺序一致。实验中改成锁外推送，8 次里失败 2 次。

</details>

**Q5.** 超时后为什么要杀整个进程树？只杀 bash 会怎样？

<details><summary>参考答案</summary>

bash 启动的子进程（如 sleep）会继承输出管道。只杀 bash，子进程还在运行、还持有管道，读取输出就一直等不到 EOF，工具要等子进程自己结束才返回，超时就失效了。实验中只杀 bash，超时和取消测试都等满了 5 秒。

</details>

**Q6.** 为什么 `sleep 5; echo x` 的超时在 Git Bash 下不生效，而 `sleep 5` 生效？怎么修？

<details><summary>参考答案</summary>

Git Bash 在 Windows 上模拟 fork/exec。`sleep` 是最后一条命令时，bash 直接用它替换自己，进程树正常；后面还有命令时，`sleep` 跑在一个新进程里，它在 Windows 看来的父进程可能已经不在了，`Kill(entireProcessTree)` 沿父子关系找不到它。它继续持有输出管道，工具一直等到它结束。修法：Windows 上用 Job Object 管理所有子孙进程，超时时整体杀掉；再给读取管道加宽限期，进程结束后最多等几秒，避免无限等待。

</details>

## 12. 掌握标准

- [ ] 能说出 bash 工具的行为，以及退出码非 0 为什么要报错
- [ ] 能解释 Windows 上找 bash 的问题和 `ResolveShell` 的做法
- [ ] 知道为什么要用 `ArgumentList`、为什么要关闭 stdin
- [ ] 能解释流式读取、`Decoder`、快照顺序的问题
- [ ] 能解释杀进程树的必要性，以及 MSYS 孤儿进程为什么能逃过它
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 5 道

## 13. 下一站预告

下一步是 **15.1**：用 Job Object 和管道宽限期修好复合命令的超时，会第一次用到 P/Invoke 调用 Win32 API。

之后是 pigo 第 16 个提交 `ef6b8eb`：**grep / find / ls 三个搜索工具**，并且遵守 `.gitignore`。模型在陌生的代码库里先要能找到文件，才谈得上读和改。再下一篇（`95f8f97`）是进程内沙箱和密钥脱敏：给 bash 这类危险工具加上限制。
