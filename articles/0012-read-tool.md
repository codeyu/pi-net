# 第 12 篇：第一个内置工具 read

> 对应 pigo 提交：`f26301a` Add read tool (#34)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：2.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat f26301a
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/read_tool.go` | `src/PiNet.Agent/ReadTool.cs` | read 工具 |
| `internal/agent/read_tool_test.go` | `tests/PiNet.Agent.Tests/ReadToolTests.cs` | 8 个测试移植 + 6 个新增 |
| `docs/issue#0034.html` | `docs/issue-0034.html` | 实现笔记 |

从这一篇开始进入第 3 阶段"内置工具"。前 11 篇搭好了 Agent 的骨架：工具接口（第 2 篇）、注册表和参数校验（第 3 篇）、三阶段执行（第 5 篇）、并行批处理（第 7 篇）。但一直只有测试里的假工具。**`ReadTool` 是第一个真正干活的工具**：让模型能读文件。

## 2. read 工具长什么样

模型调用它时传入的参数：

```json
{ "path": "src/main.cs", "offset": 100, "limit": 50 }
```

| 参数 | 含义 |
|------|------|
| `path`（必填） | 文件路径，相对于工作区根目录 |
| `offset` | 从第几行开始（从 1 开始数，0 和 1 都表示第 1 行） |
| `limit` | 最多返回几行（0 表示用默认上限 2000） |

返回带行号的内容：

```
   100	public static void Main()
   101	{
   102	    Console.WriteLine("hi");
```

行号右对齐占 6 位，后面跟一个制表符。`$"{lineNo,6}\t{line}\n"` 里的 `,6` 就是"右对齐，宽度 6"，相当于 Go 的 `%6d`。

**为什么要带行号？** 模型看到第 102 行有问题，下一步就能说"把第 102 行改成……"，或者用 `offset` 精确地翻到某一段。后面的 edit 工具也会用到行号这种定位方式。

它实现的就是第 2 篇定义的 `IAgentTool` 接口：`Name`、`Description`、`Schema`、`ExecutionMode`、`ExecuteAsync`。读文件没有副作用，所以 `ExecutionMode` 是 `Parallel`：模型一次要读 5 个文件，第 7 篇的批处理会同时读。

## 3. 保护模型的上下文：截断

模型的上下文窗口是有限的（第 10 篇的 `ContextWindow`）。如果模型读了一个 10 万行的日志文件，上下文一下就满了。所以有两道上限：

| 上限 | 值 | 超出时 |
|------|----|-------|
| 每次最多返回的行数 | 2000 | 末尾加 `... (output truncated at 2000 lines; use offset to read more)` |
| 每行最多的长度 | 2000 字符 | 行尾加 `… (line truncated)` |

截断提示里写明了"用 offset 继续读"，**这句话是写给模型看的**，告诉它下一步该怎么做。工具的输出不只是数据，也是给模型的指引。

### 3.1 怎么判断"真的被截断了"

```csharp
while (await reader.ReadLineAsync(cancellationToken) is { } line)
{
    lineNo++;
    if (lineNo < offset) continue;
    if (emitted >= max) { truncated = true; break; }   // 已经够数了，还有下一行 → 真截断
    ...
}
```

满 2000 行之后，**再读一行**，确实还有内容才算截断。一个正好 2000 行的文件不会显示截断提示，否则模型会去读一个根本不存在的第 2001 行。新增测试 `ExactlyMaxLinesIsNotTruncated` 守住这个边界。

### 3.2 单行截断不能切开 emoji

Go 版按**字节**截断：`line[:2000]`。UTF-8 里一个中文字符占 3 个字节、一个 emoji 占 4 个字节，按字节切可能正好切在一个字符中间，产生无效的 UTF-8。

C# 的 `string` 是 **UTF-16**，按**字符**截断：`line[..2000]`。大多数字符（包括中文）占 1 个 `char`，但 emoji 这类字符要占 **2 个 `char`**，叫**代理对**（surrogate pair）：前一个叫高代理（high surrogate），后一个叫低代理。只留前一半，就是一个无效字符。

所以要多一个判断：

```csharp
var cut = char.IsHighSurrogate(line[MaxLineLength - 1]) ? MaxLineLength - 1 : MaxLineLength;
```

如果切点前的最后一个字符是高代理，就少截一个，把整个 emoji 留到截断部分里。

我做了实验：去掉这个判断，测试 `LongLineTruncationKeepsSurrogatePairs` 失败。半个 emoji 经过 UTF-8 编码再解码，变成了替换字符 `�`（U+FFFD）。

| | Go | C# |
|--|----|----|
| 字符串内部编码 | UTF-8 字节 | UTF-16 `char` |
| `s[:n]` / `s[..n]` 按什么切 | 字节 | `char` |
| 切坏的是 | 多字节字符（中文、emoji） | 代理对（emoji 等） |
| `len(s)` / `s.Length` 数的是 | 字节数 | `char` 数 |

`"中".Length` 是 1，Go 的 `len("中")` 是 3；`"😀".Length` 是 2，`len("😀")` 是 4。

## 4. 安全：不能读工作区以外的文件

这是本篇最重要的部分。

模型可能会（被诱导、或者自己出错）尝试读 `../../.ssh/id_rsa` 或 `C:\Users\you\.aws\credentials`。**工具必须把读取范围限制在工作区根目录（Root）里。** 这种攻击叫**路径穿越**（path traversal）。

> 想一想：模型读到的文件内容会被发送给大模型服务商。读到了你的私钥，就等于把私钥发出去了。

### 4.1 正确的做法

```csharp
var absRoot = Path.GetFullPath(root);
var full = Path.GetFullPath(Path.Combine(absRoot, p));   // 1. 拼接并规范化
var rel = Path.GetRelativePath(absRoot, full);            // 2. 求相对路径
if (rel == ".."
    || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
    || Path.IsPathRooted(rel))                            // 3. 判断是否在根外
{
    error = $"path \"{p}\" is outside the workspace root";
    return false;
}
```

逐步看：

1. **`Path.Combine(absRoot, p)`**：如果 `p` 是相对路径，拼到根目录后面；如果 `p` 本身是绝对路径，直接返回 `p`。**`Path.GetFullPath`** 把 `.` 和 `..` 都算掉：`C:\ws\sub\..\..\secret.txt` → `C:\secret.txt`。
2. **`Path.GetRelativePath(absRoot, full)`**：从根目录出发，怎么走到目标。`C:\ws` → `C:\secret.txt` 得到 `..\secret.txt`。
3. 相对路径以 `..` 开头，说明要先**往上走出根目录**，拒绝。

### 4.2 三个容易写错的地方

每个错误写法我都做了实验，都有测试能抓住它。

**错误 1：用字符串前缀判断。**

```csharp
if (!full.StartsWith(absRoot)) reject;    // ❌
```

根目录是 `C:\tmp\ws`，那 `C:\tmp\ws-evil\x.txt` 也以 `C:\tmp\ws` 开头，会被放行！实验中 `AbsolutePaths` 测试失败。路径要按**路径段**比较，不能按字符比较，`GetRelativePath` 就是按段比较的。

**错误 2：只判断 `rel.StartsWith("..")`。**

```csharp
if (rel.StartsWith("..")) reject;         // ❌
```

工作区里一个叫 `..notes.txt` 的文件，相对路径就是 `..notes.txt`，它是一个普通文件名，不是"上一级目录"，却会被误拒。正确的判断是：**恰好是 `..`，或者以 `..` 加路径分隔符开头**。实验中 `FileNameStartingWithDotsIsInside` 测试失败。

**错误 3：忘了 Windows 的盘符。**

根目录在 `C:\`，模型传入 `D:\secret.txt`。从 `C:\ws` 根本没法"走到" D 盘，相对路径不存在。

- Go 的 `filepath.Rel` 这时**返回错误**，代码把错误也当越界处理了。
- .NET 的 `Path.GetRelativePath` **不报错，而是原样返回 `D:\secret.txt`**。它不以 `..` 开头，前两条检查都会放过！

所以要加第三条 `Path.IsPathRooted(rel)`：相对路径居然是个绝对路径，说明根本不在根下。实验去掉这一条，`OtherDriveIsOutside` 测试失败（工具去 D 盘找文件，报的是"不存在"而不是"越界"。如果 D 盘上真有这个文件，就读出来了）。

**这是一个典型的"照搬会出错"的例子**：Go 和 C# 的两个函数看起来功能一样，但边界情况的行为不同。移植时不能只看正常路径，要看文档里每个函数在边界情况下怎么表现。

### 4.3 还没堵上的洞：符号链接

上面的检查只看**路径字符串**。如果工作区里有一个符号链接 `link → C:\Users\you\.ssh`，那么 `link/id_rsa` 在字符串层面完全在根内，实际读到的却是根外的文件。

pigo 这一篇也没有处理，C# 版照原样移植，记在实现笔记里，以后的提交再处理。安全检查往往是一层一层加上去的，**知道哪里还没防住，和防住了什么一样重要。**

## 5. 读失败：告诉模型，而不是抛异常

文件不存在、是个目录、路径越界……这些情况 read 工具**不抛异常**，而是返回一段文字：

```csharp
if (!File.Exists(full))
    return ErrorResult($"read: file \"{a.Path}\" does not exist");
```

模型看到 "does not exist"，下一轮就可以换个路径，或者先用其他工具列一下目录。这是第 5 篇的思路：**工具出错是正常情况，要让模型看到并自己修正，不能中断循环。**

### 5.1 一个发现：错误标志没有设置

pigo 的笔记说读失败会返回 "IsError result"。但看代码：

```go
func errorResult(msg string) AgentToolResult {
    return AgentToolResult{Content: ContentList{NewTextContent(msg)}}   // 只有文字，没有错误标志
}
```

第 5 篇的执行器只在工具**返回 Go error（C# 里是抛异常）**时才把 `IsError` 设成 true。read 工具返回的是普通结果，所以 `IsError` 是 **false**。

我写了个临时测试验证：通过 `ToolExecutor` 读一个不存在的文件，得到 `IsError=False`，文字是 `read: file "..." does not exist`。

影响有多大？模型照样能看到错误文字，大多数时候能理解。但 Anthropic 等 API 的 `tool_result` 有一个专门的 `is_error` 字段，告诉模型"这次工具调用失败了"。不设置的话，模型只能从文字里猜。

这是继第 10 篇之后，第二次发现 **pigo 的笔记和代码不一致**。C# 版按复刻规则照原样移植，在 [第 12.1 篇](0012-1-read-error-flag.md) 里修复：读失败时抛异常，交给执行器统一标记为错误。

## 6. Windows 上读文件：FileShare

```csharp
stream = new FileStream(full, FileMode.Open, FileAccess.Read,
    FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
```

为什么不直接用 `File.OpenRead(full)`？

Windows 打开文件时要声明**允许别人同时做什么**（`FileShare`）。`File.OpenRead` 声明的是 `FileShare.Read`：我在读的时候，别人只能读。这个声明同时也是一个**要求**：如果别人已经以写方式打开了这个文件，我的打开请求就和它冲突，直接失败。

Agent 经常要读正在被写的文件：正在跑的构建日志、正在输出的测试结果。用 `File.OpenRead` 就会报"文件正由另一进程使用"。

`FileShare.ReadWrite | FileShare.Delete` 表示"别人写、删都可以"，和 Go 的 `os.Open`（不加任何锁）行为一致。

我做了实验：改成 `FileShare.Read`，测试 `ReadsFileOpenForWriting` 失败。测试里先用一个 `FileStream` 以写方式打开文件，模拟正在写日志的进程。

Linux 和 macOS 默认不强制这种锁，所以这个问题主要在 Windows 上出现。pi-net 要在 Windows 上用，就得考虑它。

## 7. 其他细节

**异步读取。** `ReadLineAsync(cancellationToken)` 逐行异步读，读一个大文件时可以被取消。`useAsync: true` 让 `FileStream` 使用操作系统的异步 IO。`await using (stream)` 在结束时释放文件句柄，相当于 Go 的 `defer f.Close()`。

**BOM。** 有些编辑器（比如老版本的记事本）保存的 UTF-8 文件开头有 3 个字节的 BOM（`EF BB BF`）。`StreamReader` 会自动识别并去掉它；Go 的 `bufio.Scanner` 不会，BOM 会留在第 1 行开头。

**换行。** `StreamReader.ReadLine` 把 `\n`、`\r\n` 和单独的 `\r` 都当作换行；Go 只认 `\n`（会去掉行尾的 `\r`）。只有极少见的、只用 `\r` 换行的老式 Mac 文件，两边的行号会不一样。

**Schema 只解析一次。** `Schema` 是一个 `static readonly JsonElement`，类加载时解析一次，所有实例共享。Go 版每次调用 `Schema()` 都返回同一段字节，再由调用方解析。

## 8. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 拼接 + 规范化路径 | `filepath.Join` / `filepath.Clean` | `Path.Combine` + `Path.GetFullPath` |
| 相对路径 | `filepath.Rel`（不同盘符返回错误） | `Path.GetRelativePath`（不同盘符**原样返回**） |
| 打开文件 | `os.Open`（不加锁） | `new FileStream(..., FileShare.ReadWrite \| FileShare.Delete)` |
| 逐行读 | `bufio.Scanner` | `StreamReader.ReadLineAsync` |
| 关闭文件 | `defer f.Close()` | `await using` |
| 字符串长度 | 字节数 | UTF-16 `char` 数 |
| 截断的风险 | 切开多字节 UTF-8 字符 | 切开代理对 |
| 右对齐格式化 | `%6d` | `{lineNo,6}` |
| 临时目录 | `t.TempDir()`（自动删除） | 构造函数里创建，`IDisposable.Dispose` 里删除 |

最后一行：xUnit 会为**每个测试方法新建一个测试类实例**，测试结束后调用 `Dispose`。所以在构造函数里建临时目录、在 `Dispose` 里删掉，每个测试都有自己干净的目录，效果和 Go 的 `t.TempDir()` 一样。

## 9. 测试

```bash
dotnet test
```

应该看到 118 个测试通过（原有 104 个 + 本篇 14 个）。

| 测试 | 验证什么 |
|------|---------|
| `ReadToolBasic` | 读出内容，带行号 |
| `ReadToolOffsetLimit` | offset=3、limit=2 只返回第 3、4 行 |
| `ReadToolMissingFile` | 不存在 → "does not exist" |
| `ReadToolPathTraversal` | `../secret.txt` → 越界，内容没有泄露 |
| `ReadToolDirectory` | 目录 → "is a directory" |
| `ReadToolTruncation` | 2050 行 → 截断提示 |
| `ReadToolMissingPathArg` | 没传 path → "path is required" |
| `ReadToolSchemaAndMode` | 名字、并行模式、Schema |
| `AbsolutePaths` | **新增**：根内绝对路径；同名前缀的兄弟目录；根外绝对路径；中间带 `..` 但仍在根内 |
| `FileNameStartingWithDotsIsInside` | **新增**：`..notes.txt` 不是越界 |
| `OtherDriveIsOutside` | **新增**：其他盘符是越界（仅 Windows） |
| `ReadsFileOpenForWriting` | **新增**：能读别人正在写的文件 |
| `LongLineTruncationKeepsSurrogatePairs` | **新增**：截断不切开 emoji |
| `ExactlyMaxLinesIsNotTruncated` | **新增**：正好 2000 行不算截断 |

## 10. 动手实验

**实验 1：三个越界检查的错误写法。** 按 4.2 节，分别换成三种错误写法（字符串前缀、只判断 `".."`、去掉 `IsPathRooted`），每次看哪个测试失败。做完改回来。

**实验 2：亲眼看看 GetRelativePath。** 在一个测试里打印：

```csharp
Console.WriteLine(Path.GetRelativePath(@"C:\ws", @"C:\ws\a\b.txt"));
Console.WriteLine(Path.GetRelativePath(@"C:\ws", @"C:\secret.txt"));
Console.WriteLine(Path.GetRelativePath(@"C:\ws", @"C:\ws-evil\x.txt"));
Console.WriteLine(Path.GetRelativePath(@"C:\ws", @"D:\secret.txt"));
```

每一行的输出是什么？哪一行最出乎你的意料？

**实验 3：FileShare。** 按第 6 节，把 `FileShare.ReadWrite | FileShare.Delete` 改成 `FileShare.Read`，运行 `ReadsFileOpenForWriting`，看 read 工具返回了什么文字。做完改回来。

**实验 4：代理对。** 在 C# Interactive 或测试里试试：`"中".Length`、`"😀".Length`、`"😀"[0]` 是什么？`char.IsHighSurrogate("😀"[0])` 呢？

**实验 5（思考）：** 在工作区里建一个指向根外目录的符号链接（Windows 上用 `mklink /D`，需要管理员权限或开发者模式），用 read 工具读链接里的文件，能读到吗？要堵住这个洞，检查应该怎么改？（提示：`FileSystemInfo.ResolveLinkTarget`。）

## 11. 自测题

**Q1.** read 工具为什么要限制行数和单行长度？截断提示为什么要写"use offset to read more"？

<details><summary>参考答案</summary>

模型的上下文窗口有限，读一个很大的文件会把上下文占满。限制行数防止整体过大，限制单行长度防止一行特别长的内容（比如压缩过的 JS）撑爆输出。截断提示是写给模型看的，告诉它内容没读完，以及下一步怎么继续读。

</details>

**Q2.** 为什么 `full.StartsWith(absRoot)` 不能用来判断越界？

<details><summary>参考答案</summary>

它按字符比较，不按路径段比较。根目录是 `C:\tmp\ws` 时，`C:\tmp\ws-evil\x.txt` 也以它开头，会被误判为在根内。应该求相对路径，看它是否以 `..` 加分隔符开头。

</details>

**Q3.** C# 版为什么比 Go 版多一条 `Path.IsPathRooted(rel)` 检查？

<details><summary>参考答案</summary>

目标在另一个盘符时，Go 的 `filepath.Rel` 返回错误，代码把错误当作越界拒绝。.NET 的 `Path.GetRelativePath` 不报错，而是原样返回目标的绝对路径，它不以 `..` 开头，会通过前两条检查。所以要额外判断：相对路径如果是绝对路径，说明目标不在根下。

</details>

**Q4.** 为什么打开文件要用 `FileShare.ReadWrite | FileShare.Delete`，而不是 `File.OpenRead`？

<details><summary>参考答案</summary>

`File.OpenRead` 声明 `FileShare.Read`，在 Windows 上，如果别的进程正以写方式打开这个文件，打开会失败。Agent 经常要读正在写的日志、构建输出等文件。允许别人同时写、删，才能读到它们，行为也和 Go 的 `os.Open` 一致。

</details>

**Q5.** C# 里截断字符串，什么情况下会产生无效字符？怎么避免？

<details><summary>参考答案</summary>

C# 的字符串是 UTF-16，emoji 等字符占两个 `char`（代理对）。如果切点正好落在代理对中间，留下的高代理就是一个无效字符，编码成 UTF-8 时会变成 U+FFFD。避免办法是检查切点前的最后一个 `char` 是不是高代理，是的话少截一个。

</details>

**Q6.** read 工具读失败时为什么返回文字而不是抛异常？pigo 在这里有什么问题？

<details><summary>参考答案</summary>

返回文字让模型看到失败原因，下一轮自己修正（换个路径等），而不是中断循环。问题是：pigo 的笔记说返回的是"错误结果"，但代码里的结果没有错误标志，执行器只在工具抛异常（Go 里是返回 error）时才设置 `IsError`。所以模型看到的 `is_error` 是 false，只能从文字里判断失败。

</details>

## 12. 掌握标准

- [ ] 能说出 read 工具的参数和输出格式，以及行号的用处
- [ ] 能解释两道截断上限，以及"再读一行才算截断"
- [ ] 能写出正确的越界检查，并说出三种错误写法各自错在哪里
- [ ] 知道符号链接还能绕过当前的检查
- [ ] 能解释 `FileShare` 的作用
- [ ] 能解释 UTF-16 代理对，以及 Go 和 C# 字符串长度的区别
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 5 道

## 13. 下一站预告

pigo 第 13 个提交 `8cc630b`：**write 工具**。能读了，下一步是能写。写文件有副作用，所以它是第一个 `Sequential` 工具，第 7 篇"一个串行，整批串行"的规则终于有了真实的用武之地。越界检查会被复用，还要考虑目录不存在时要不要自动创建、写到一半失败了怎么办。再下一篇（`91e1939`）是带 diff 的 edit 工具。
