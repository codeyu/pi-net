# 第 13 篇：write 工具

> 对应 pigo 提交：`8cc630b` Add write tool (#35)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：2 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 8cc630b
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/write_tool.go` | `src/PiNet.Agent/WriteTool.cs` | write 工具 |
| `internal/agent/write_tool_test.go` | `tests/PiNet.Agent.Tests/WriteToolTests.cs` | 7 个测试移植 + 5 个新增 |
| `docs/issue#0035.html` | `docs/issue-0035.html` | 实现笔记 |
| （每个工具复制一份 `resolvePath`） | `src/PiNet.Agent/WorkspacePaths.cs` | 共享的越界检查，见第 3 节 |

第 12 篇让 Agent 能读，这一篇让它能写。

## 2. write 工具做什么

```json
{ "path": "src/hello.cs", "content": "Console.WriteLine(\"hi\");\n" }
```

| 行为 | 说明 |
|------|------|
| 写入 | 把 `content` **整个**写进文件（不是追加，也不是局部修改） |
| 创建父目录 | `a/b/c/deep.txt` 的 `a/b/c` 不存在就自动创建 |
| 报告覆盖 | 结果文字是 `Created out.txt (5 bytes)` 或 `Overwrote out.txt (3 bytes)` |
| 目标是目录 | 报错 |
| 越界 | 报错（和 read 相同的规则） |

**为什么要区分 Created 和 Overwrote？** 覆盖一个已有的文件是**有破坏性的**：原来的内容没了。明确告诉模型"你覆盖了一个文件"，它就有机会意识到"我是不是不该整个重写，应该用 edit 做局部修改"。工具的输出又一次在**引导模型的行为**（第 12 篇的截断提示也是这样）。

结果里还带了结构化的 `Details`，给 UI 用，比如把覆盖操作高亮显示：

```csharp
public sealed record WriteDetails(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] int Bytes,
    [property: JsonPropertyName("overwrote")] bool Overwrote);
```

Go 版用的是 `map[string]any{"path": ..., "bytes": ..., "overwrote": ...}`。C# 用强类型 record：调用方写 `details is WriteDetails d` 就能拿到 `d.Overwrote`，拼错字段名会**编译失败**，而不是运行时拿到 null。序列化成 JSON 时字段名完全一样。

## 3. 第一个串行工具

```csharp
public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
```

第 7 篇讲过：只要一批里有一个工具是 `Sequential`，**整批**都按顺序执行。当时只有测试里的假工具，现在有了真实的例子。

模型在同一轮里调用：`write a.txt` → `read a.txt`。如果并行执行，read 可能在 write 之前完成，读到旧内容甚至"文件不存在"。write 声明为串行，整批就会按模型给出的顺序依次执行，read 一定能读到刚写的内容。

（还记得第 6～9 篇测验的第 3 题吗？这就是"一个串行，整批串行"要防的情况。）

## 4. 一份越界检查，而不是两份

Go 版的 `WriteTool.resolvePath` 是 `ReadTool.resolvePath` **逐行复制**过来的，注释写着 "mirrors ReadTool.resolvePath"。pigo 的笔记说"共享一份边界策略保证 read/write 安全语义一致"，但实际上是**两份**代码，靠人工保持一致。

这有什么问题？假设以后发现越界检查有漏洞（比如第 12 篇提到的符号链接），修了 read 却忘了修 write，write 就成了突破口。**安全检查最怕"大部分地方都修了"。**

C# 版把它抽成了一个共享的方法：

```csharp
internal static class WorkspacePaths
{
    public static bool TryResolve(string root, string p, out string full, out string error) { ... }
}
```

read 和 write 都调用它。第 12 篇专门为 Windows 盘符加的 `IsPathRooted` 检查，write **自动就有了**。新增测试 `SiblingWithRootPrefixIsOutside` 验证 write 也拦住了同名前缀的兄弟目录。以后 edit 等工具也会用它。

这属于 .NET 版"自己的节奏"里的代码优化：行为和 pigo 完全一样，只是不重复。

## 5. 字节数：`Length` 不是字节

结果里报告写了多少字节。Go 是 `len(a.Content)`，Go 的字符串是 UTF-8 字节，`len` 就是字节数。

C# 不能直接写 `content.Length`：第 12 篇说过，`Length` 是 UTF-16 的 `char` 个数，不是字节数。

```csharp
var bytes = Utf8NoBom.GetBytes(a.Content ?? "");
await File.WriteAllBytesAsync(full, bytes, cancellationToken);
// 报告 bytes.Length
```

先编码成字节，写的是这些字节，报告的也是这些字节的个数，三者保证一致。

我做了实验：改成报告 `content.Length`，测试 `ByteCountIsUtf8WithoutBom` 失败：

```
"中文😀"
Expected: 10     ← 3 + 3 + 4 字节
Actual:   4      ← 4 个 char（😀 占 2 个）
```

## 6. BOM：一个隐蔽的坑

为什么不直接用 `File.WriteAllTextAsync(full, content, Encoding.UTF8)`？

我做了实验，测试失败了：

```
Expected: [228, 184, 173, ...]           ← "中" 的 UTF-8 字节
Actual:   [239, 187, 191, 228, 184, ...]   ← 前面多了 EF BB BF
```

`EF BB BF` 就是 **BOM**（字节顺序标记）。坑在这里：**`Encoding.UTF8` 这个静态属性是"带 BOM 的 UTF-8"**，用它写文本文件，开头会多 3 个字节。

| 写法 | 有没有 BOM |
|------|-----------|
| `File.WriteAllText(path, text)`（不传编码） | 没有 |
| `File.WriteAllText(path, text, Encoding.UTF8)` | **有** |
| `File.WriteAllText(path, text, new UTF8Encoding(false))` | 没有 |
| `Encoding.UTF8.GetBytes(text)` | 没有（`GetBytes` 从不加 BOM） |

模型写的大多是源代码、配置文件、脚本。BOM 会在很多地方惹麻烦：Unix 的 shell 脚本第一行 `#!/bin/bash` 前面多了 3 个字节就无法执行；一些 JSON 解析器会报错；git diff 里会出现莫名其妙的改动。Go 写的就是原始字节，没有 BOM，C# 版要保持一致。

所以代码里显式定义了不带 BOM 的编码，并且写了注释：

```csharp
// UTF-8 without a byte-order mark: what Go writes, and what source files expect.
private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
```

第 12 篇的 read 工具会自动去掉 BOM，所以就算有 BOM，read 读出来也看不出差别，只有直接看文件字节才能发现。这就是为什么测试要用 `File.ReadAllBytes` 比较字节，而不是用 read 工具读回来比较文字。

## 7. 失败时抛异常

pigo 的 write 工具和 read 一样，失败时返回一段不带错误标志的文字。pi-net 在 12.1 已经约定：**工具失败就抛异常，由执行器标记 `IsError`**。write 直接沿用这个约定：

| 失败 | 异常 |
|------|------|
| 缺少 path、参数无效 | `ArgumentException` |
| 越界 | `UnauthorizedAccessException` |
| 目标是目录 | `IOException` |
| 父目录建不了（比如路径中间有一段是文件） | `IOException`，内层是原始异常 |
| 写不进去（比如文件是只读的） | `IOException`，内层是原始异常 |

测试也和 12.1 一样，经过 `ToolExecutor` 调用，所有失败用例都断言 `IsError` 为 true。新增的两个测试覆盖了 pigo 没测的失败分支：

- `ParentThatIsAFileFails`：要写 `plain.txt/child.txt`，可是 `plain.txt` 是个文件，没法在它下面建目录。
- `ReadOnlyFileFails`：覆盖一个只读文件，报错，**原内容保持不变**。

## 8. 还没解决的问题

### 8.1 写到一半失败

`File.WriteAllBytesAsync` 先把文件**清空**，再写入新内容。如果写到一半失败（磁盘满了），或者被取消（用户按了 Ctrl+C），文件就只剩一半：旧内容没了，新内容也不完整。

更安全的做法是**原子写**：先写到一个临时文件，写完后用 `File.Move(temp, target, overwrite: true)` 替换。替换这一步在同一个磁盘上是原子的，要么是旧文件，要么是新文件，不会出现半截。

pigo 选择了直接覆盖（笔记里的理由：和 pi 一致，单次写入量小），把原子写列为以后的增强。C# 版照原样移植。

### 8.2 先检查、后写入

工具先检查"是不是目录、存不存在"，再写入。两步之间，别的进程可能改了文件系统。这类问题叫 **TOCTOU**（Time Of Check to Time Of Use，检查时间与使用时间不一致）。在这里影响不大：最坏是 Created/Overwrote 报错，写入本身仍然由操作系统把关。但在安全相关的代码里，TOCTOU 常常是漏洞的来源。

### 8.3 符号链接

和 read 一样，越界检查只看路径字符串，符号链接可以绕过。因为检查是共享的，以后修的时候改一处就行。

## 9. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 共享的越界检查 | 每个工具复制一份 `resolvePath` | `WorkspacePaths.TryResolve` |
| 创建多级目录 | `os.MkdirAll` | `Directory.CreateDirectory`（已存在不报错） |
| 写文件 | `os.WriteFile(path, []byte(s), 0o644)` | `File.WriteAllBytesAsync(path, bytes, ct)` |
| 字节数 | `len(s)` | `Encoding.GetBytes(s).Length`（不是 `s.Length`） |
| UTF-8 无 BOM | 默认就是 | `new UTF8Encoding(false)`；`Encoding.UTF8` **带 BOM** |
| 结构化 Details | `map[string]any{...}` | 强类型 record + `JsonPropertyName` |
| 文件权限 | `0o644` | Windows 上没有这个概念，用文件属性（如 `ReadOnly`） |

## 10. 测试

```bash
dotnet test
```

应该看到 131 个测试通过（原有 119 个 + 本篇 12 个）。

| 测试 | 验证什么 |
|------|---------|
| `WriteToolCreate` | 新建文件，报告 Created |
| `WriteToolCreatesParentDirs` | 自动创建多级父目录 |
| `WriteToolOverwrite` | 覆盖，报告 Overwrote，`Details.Overwrote` 为 true |
| `WriteToolPathTraversal` | `../escape.txt` → 越界，根外没有生成文件 |
| `WriteToolDirectoryTarget` | 目标是目录 → 报错 |
| `WriteToolMissingArgs` | 缺少 path → `ArgumentException` |
| `WriteToolMode` | 名字、**串行**模式、Schema |
| `ByteCountIsUtf8WithoutBom` | **新增**：按 UTF-8 计字节；文件开头没有 BOM |
| `SiblingWithRootPrefixIsOutside` | **新增**：共享的越界检查对 write 同样生效 |
| `ParentThatIsAFileFails` | **新增**：路径中间是文件 → 报错 |
| `ReadOnlyFileFails` | **新增**：只读文件 → 报错，原内容不变 |
| `WriteThenReadRoundTrips` | **新增**：write 写、read 读，内容一致 |

## 11. 动手实验

**实验 1：字节还是字符。** 按第 5 节，把报告的字节数改成 `content.Length`，看 `ByteCountIsUtf8WithoutBom` 的失败信息。做完改回来。

**实验 2：BOM。** 按第 6 节，改用 `File.WriteAllTextAsync(full, a.Content, Encoding.UTF8, cancellationToken)`，看失败信息里多出来的三个字节。然后不传编码参数（`File.WriteAllTextAsync(full, a.Content, cancellationToken)`）再试一次，测试通过了吗？做完改回来。

**实验 3：串行的效果。** 写一个临时测试：用第 7 篇的 `BatchExecutor` 执行一批 `[write a.txt "v2", read a.txt]`（`a.txt` 原来是 "v1"），检查 read 读到的是 v1 还是 v2。然后把 `WriteTool.ExecutionMode` 临时改成 `Parallel`，多跑几次，结果稳定吗？做完改回来。

**实验 4（思考）：** 按第 8.1 节，把写入改成"先写临时文件，再 `File.Move` 替换"。临时文件应该放在哪个目录？为什么不能放在系统的临时目录（`Path.GetTempPath()`）？（提示：`File.Move` 跨磁盘时会发生什么？）

## 12. 自测题

**Q1.** write 工具为什么要在结果里区分 Created 和 Overwrote？

<details><summary>参考答案</summary>

覆盖已有文件会丢掉原来的内容，是破坏性操作。明确告诉模型它覆盖了一个文件，模型就能意识到这一点，比如改用 edit 做局部修改；`Details.Overwrote` 也方便 UI 高亮提醒用户。

</details>

**Q2.** write 为什么是串行工具？它和第 7 篇"一个串行，整批串行"是什么关系？

<details><summary>参考答案</summary>

写文件有副作用。同一批里如果有"先写再读"，并行执行时 read 可能先完成，读到旧内容。write 声明为串行后，只要批次里有它，整批就按顺序执行，保证后面的调用能看到前面写入的结果。

</details>

**Q3.** C# 版为什么把越界检查抽成 `WorkspacePaths`，而不是像 Go 那样每个工具复制一份？

<details><summary>参考答案</summary>

两份拷贝要靠人工保持一致，以后修一个漏洞时很容易只改了一处，没改的那个工具就成了突破口。共享一份实现，所有工具的规则由代码本身保证一致，比如第 12 篇加的盘符检查，write 自动就有了。

</details>

**Q4.** 为什么报告字节数不能用 `content.Length`？

<details><summary>参考答案</summary>

`Length` 是 UTF-16 `char` 的个数，不是写到磁盘上的 UTF-8 字节数。中文字符占 1 个 char 但 3 个字节，emoji 占 2 个 char 但 4 个字节。应该先编码成字节，写入并报告这些字节的个数。

</details>

**Q5.** `File.WriteAllText(path, text, Encoding.UTF8)` 有什么问题？

<details><summary>参考答案</summary>

`Encoding.UTF8` 是带 BOM 的 UTF-8，写出来的文件开头会多 `EF BB BF` 三个字节。这会让 shell 脚本无法执行、部分 JSON 解析器报错、git diff 出现多余改动。应该用 `new UTF8Encoding(false)`，或者不传编码参数。

</details>

**Q6.** write 工具直接覆盖文件，可能出什么问题？更安全的做法是什么？

<details><summary>参考答案</summary>

写入时先清空文件再写新内容，如果中途失败或被取消，文件会只剩一半，旧内容和新内容都不完整。更安全的做法是原子写：先写到同一目录下的临时文件，写完后用 `File.Move(..., overwrite: true)` 替换目标文件。

</details>

## 13. 掌握标准

- [ ] 能说出 write 工具的行为，以及区分 Created/Overwrote 的意义
- [ ] 能把 write 的串行模式和第 7 篇的批处理规则联系起来
- [ ] 能解释为什么共享越界检查比复制更安全
- [ ] 知道 `Length` 和字节数的区别、`Encoding.UTF8` 带 BOM
- [ ] 能解释直接覆盖的风险和原子写的做法
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 5 道

## 14. 下一站预告

pigo 第 14 个提交 `91e1939`：**带 diff 的 edit 工具**。write 只能整个重写文件，改一行也要把全文发一遍，既费 token 又容易出错。edit 只替换文件里的一段文字，并返回一个 diff，让模型和用户都能看到改了什么。会用到字符串匹配和 diff 算法。再下一篇（`9c182a4`）是 bash 工具：流式输出、超时和取消。
