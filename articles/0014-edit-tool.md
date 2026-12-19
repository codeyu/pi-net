# 第 14 篇：带 diff 的 edit 工具

> 对应 pigo 提交：`91e1939` Add edit tool with diff (#36)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：3 小时（diff 算法需要动手推一遍）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 91e1939
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/edit_tool.go` 的工具部分 | `src/PiNet.Agent/EditTool.cs` | edit 工具 |
| `internal/agent/edit_tool.go` 的 diff 部分 | `src/PiNet.Agent/LineDiff.cs` | 行级 diff（LCS） |
| `internal/agent/edit_tool_test.go` | `tests/PiNet.Agent.Tests/EditToolTests.cs` | 9 个测试移植 + 6 个新增 |
| `docs/issue#0036.html` | `docs/issue-0036.html` | 实现笔记 |

## 2. 为什么需要 edit

第 13 篇的 write 只能**整个重写**文件。一个 500 行的文件改一个变量名，模型也得把 500 行全部输出一遍：

- **费钱**：输出 token 比输入贵得多。
- **容易出错**：模型在复述 500 行时可能悄悄改掉别的地方、漏掉一行。
- **看不出改了什么**：用户只看到"Overwrote main.cs"，不知道动了哪里。

edit 只做一件事：**把文件里的一段文字精确替换成另一段**。

```json
{ "path": "main.cs", "old_string": "var count = 0;", "new_string": "var total = 0;" }
```

返回一个 diff，让模型和用户都看到改了什么：

```
Edited main.cs (1 replacement(s))
--- a/main.cs
+++ b/main.cs
 using System;
-var count = 0;
+var total = 0;
 Console.WriteLine(count);
```

（这里的输出顺便暴露了一个问题：第 4 行还在用 `count`。diff 让模型自己就能看到"我只改了一半"。）

## 3. 唯一性：强迫模型说清楚改哪里

规则只有三条：

| `old_string` 出现次数 | 结果 |
|---------------------|------|
| 0 次 | 报错 `old_string not found` |
| 1 次 | 替换 |
| 多于 1 次 | 报错 `not unique (3 matches); provide more context or set replace_all`，除非 `replace_all: true` |

为什么出现多次时要报错，而不是替换第一个？假设文件里有三处 `return null;`，模型想改第二处，只给了 `return null;`。如果直接替换第一处，就改错了地方，而且**悄无声息**。

报错并提示"给更多上下文"，模型下一轮就会给出带上下文的 `old_string`，比如连同上一行一起给，这样就唯一了。错误信息里带上匹配次数（3 matches），也是在帮模型判断该怎么做。

**"必须唯一"是一种约束，用来强迫调用方把意图说清楚。** 这是 Claude Code 等 Agent 的 edit 工具普遍采用的设计。

### 3.1 计数：不重叠

```csharp
internal static int CountOrdinal(string s, string value)
{
    var count = 0;
    for (var at = s.IndexOf(value, StringComparison.Ordinal);
         at >= 0;
         at = s.IndexOf(value, at + value.Length, StringComparison.Ordinal))
    {
        count++;
    }
    return count;
}
```

C# 没有现成的"数子串出现几次"的方法，自己写一个。每找到一次，就从**这次匹配的末尾**继续找，所以是不重叠的：`"aaa"` 里的 `"aa"` 算 1 次，不是 2 次。这和 Go 的 `strings.Count` 一致，也和"替换"的行为一致：`"aaa"` 把 `"aa"` 换成 `"b"` 得到 `"ba"`。新增测试 `CountIsNonOverlapping` 验证这一点。

`StringComparison.Ordinal`：逐个字符精确比较，不受系统语言影响（第 10 篇的老朋友）。

### 3.2 空的 old_string

如果 `old_string` 是空字符串会怎样？

Go 的 `strings.Count(s, "")` 返回"字符数 + 1"（空串在每两个字符之间都"出现"了一次），所以会报"不唯一"。但如果加上 `replace_all: true`，`strings.ReplaceAll(s, "", "X")` 会在**每两个字符之间都插入 X**：`"abc"` → `"XaXbXcX"`。文件被改得面目全非。

C# 版直接拒绝空的 `old_string`。这个检查还保护了上面的 `CountOrdinal`：如果 `value` 是空串，`at + value.Length` 等于 `at`，`IndexOf` 永远返回同一个位置，**死循环**。

新增测试 `EmptyOldStringIsRejected` 守住这一点。

## 4. 编码：C# 比 Go 多出来的麻烦

Go 版读写文件非常直接：

```go
data, _ := os.ReadFile(full)        // 原始字节
original := string(data)            // 直接当字符串用，不检查
updated := strings.Replace(original, old, new, 1)
os.WriteFile(full, []byte(updated), 0o644)
```

Go 的字符串就是字节序列，`string(data)` 不做任何转换。文件里有什么字节，替换后就原样写回什么字节，包括 BOM 和非 UTF-8 的内容。

C# 不行。C# 的字符串是 UTF-16，必须先把字节**解码**成字符串才能替换，替换完再**编码**回字节。一来一回，有两个地方可能悄悄改坏文件。

### 4.1 BOM 会被悄悄删掉

第 13 篇说过，`File.ReadAllText` 会自动去掉 BOM。如果用它读、再不带 BOM 写回去，文件开头的 BOM 就没了。用户只是让 Agent 改一个变量名，结果文件的编码也被改了，git diff 里还多出一行看不懂的改动。

C# 版按字节读，自己处理 BOM：

```csharp
var hasBom = data.AsSpan().StartsWith(Utf8Bom);             // 记下有没有 BOM
original = StrictUtf8.GetString(data, hasBom ? 3 : 0, ...); // 解码时跳过它
...
byte[] output = hasBom ? [.. Utf8Bom, .. StrictUtf8.GetBytes(updated)] : StrictUtf8.GetBytes(updated);
```

原来有就加回去，原来没有就不加。**改什么就只改什么。**

我做了实验：改成 `File.ReadAllText` 读、不带 BOM 写回，测试 `ByteOrderMarkIsPreserved` 失败：

```
Expected: [239, 187, 191]    ← EF BB BF，BOM
Actual:   [228, 189, 160]    ← "你" 的 UTF-8，BOM 没了
```

`[.. Utf8Bom, .. bytes]` 是 C# 12 的**集合表达式 + 展开运算符**，把两个数组拼成一个新数组。

### 4.2 非 UTF-8 文件会被改坏

更危险的情况：文件根本不是 UTF-8。比如一个老项目里用 Latin-1 编码保存的文件，`café` 的 `é` 是单个字节 `0xE9`，这在 UTF-8 里是无效的。

`Encoding.UTF8.GetString` 遇到无效字节**不会报错**，而是悄悄换成替换字符 `U+FFFD`（就是 `�`）。替换完写回去，原来的 `0xE9` 就变成了 `EF BF BD`（`�` 的 UTF-8 编码），**文件被永久改坏了**。

C# 版用**严格模式**解码：

```csharp
// Strict UTF-8: invalid bytes throw instead of silently becoming U+FFFD,
// which would corrupt the file when it is written back.
private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
```

遇到无效字节就抛 `DecoderFallbackException`，工具报错 "is not valid UTF-8 text; refusing to edit it"，文件保持原样。

我做了实验：换回 `Encoding.UTF8`，测试 `InvalidUtf8IsRefused` 失败。工具报告**成功**（`IsError` 为 false），文件却已经被改坏了。这是最糟的一种失败：**没有任何报错，数据却坏了。**

| | Go | C# |
|--|----|----|
| 字符串是 | 字节序列 | UTF-16 字符序列 |
| 读文件后 | 直接用，不转换 | 必须解码 |
| BOM | 原样保留 | `ReadAllText` 会去掉，要自己处理 |
| 无效字节 | 原样保留 | 默认换成 `U+FFFD`，要用严格模式 |

**教训**：在 C# 里"读出来、改一下、写回去"，要想清楚一来一回的解码和编码会不会丢东西。拒绝编辑，好过悄悄改坏。

### 4.3 CRLF

Windows 上很多文件用 `\r\n` 换行。edit 精确匹配原文，不做换行转换，所以 CRLF 文件改完后换行仍是 CRLF（测试 `CrlfFileKeepsItsLineEndings`）。

但要注意：如果模型给的 `old_string` 跨了行，而且用的是 `\n`，在 CRLF 文件里就会找不到，因为文件里实际是 `\r\n`。pigo 也是这样，这个问题记在实现笔记里。

## 5. diff 算法：最长公共子序列

改完文件后，要生成一个 diff：哪些行没变（空格开头）、哪些行删了（`-`）、哪些行加了（`+`）。

### 5.1 思路

把旧文件和新文件都看成"行的列表"。diff 的本质是：**找出两个列表里最长的、顺序一致的公共部分**，这部分就是"没变的行"，旧列表里剩下的是"删掉的"，新列表里剩下的是"加上的"。

这个"最长的、顺序一致的公共部分"叫**最长公共子序列**（LCS，Longest Common Subsequence）。"子序列"不要求连续，只要求顺序一致。

```
旧: a  b  c  d
新: a  x  c  d  e
LCS: a     c  d        （长度 3）
diff: " a"  "-b"  "+x"  " c"  " d"  "+e"
```

### 5.2 动态规划表

`lcs[i, j]` 表示"旧文件从第 i 行到结尾"和"新文件从第 j 行到结尾"的 LCS 长度。从后往前填表：

```csharp
var lcs = new int[n + 1, m + 1];   // 最后一行、最后一列都是 0（空列表的 LCS 是 0）
for (var i = n - 1; i >= 0; i--)
    for (var j = m - 1; j >= 0; j--)
        lcs[i, j] = a[i] == b[j]
            ? lcs[i + 1, j + 1] + 1                    // 这两行相同：都算进 LCS，各往后走一步
            : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);  // 不同：跳过旧的一行，或跳过新的一行，取较好的
```

以 `旧 = [a, b, c]`、`新 = [a, B, c]` 为例（建议在纸上画一遍）：

|        | j=0 (a) | j=1 (B) | j=2 (c) | j=3 |
|--------|---------|---------|---------|-----|
| i=0 (a) | **2** | 1 | 1 | 0 |
| i=1 (b) | 1 | **1** | 1 | 0 |
| i=2 (c) | 1 | 1 | **1** | 0 |
| i=3    | 0 | 0 | 0 | 0 |

`lcs[0, 0] = 2`：两个文件的 LCS 长度是 2（就是 a 和 c）。

### 5.3 回溯生成 diff

从 `(0, 0)` 出发往右下走：

```csharp
if (a[x] == b[y])                          { 输出 " " + a[x]; x++; y++; }   // 相同：没变的行
else if (lcs[x + 1, y] >= lcs[x, y + 1])   { 输出 "-" + a[x]; x++; }        // 跳过旧行更好（或一样好）：删除
else                                       { 输出 "+" + b[y]; y++; }        // 跳过新行更好：插入
```

走到 `(1, 1)` 时，`b ≠ B`。`lcs[2, 1] = 1`，`lcs[1, 2] = 1`，**一样大**。这时选哪个都能得到正确的 diff，只是顺序不同：

- 用 `>=`：先删后加，输出 `-b` `+B`
- 用 `>`：先加后删，输出 `+B` `-b`

几乎所有 diff 工具都是"先显示旧的、再显示新的"，所以用 `>=`。我做了实验：改成 `>`，新增测试 `UnifiedDiffExactOutput` 失败：

```
Expected: "... a\n-b\n+B\n c\n"
Actual:   "... a\n+B\n-b\n c\n"
```

pigo 原来的测试只检查 `diff` 里**包含** `-b` 和 `+B`，抓不住顺序问题。所以新增了一个比较完整输出的测试。**只用 `Contains` 的测试，能证明"有"，证明不了"对"。**

### 5.4 矩形数组 vs 交错数组

Go 的二维表是"切片的切片"：先建一个有 n+1 个元素的切片，每个元素再建一个切片，一共分配 n+2 次。

C# 有两种二维数组：

| 写法 | 名字 | 内存 |
|------|------|------|
| `int[,]` | 矩形数组 | 一整块，一次分配 |
| `int[][]` | 交错数组 | 和 Go 一样，每行单独分配 |

这里每行长度相同，用矩形数组 `new int[n + 1, m + 1]` 更自然，访问写成 `lcs[i, j]`。

### 5.5 内存问题

这张表有 `(n+1) × (m+1)` 个格子。pigo 的笔记里提了一个问题：超大文件会不会占用太多内存？

我实测了一下：一个 3000 行的文件，只改其中一行，LCS 表就分配了 **34 MB**，耗时约 100 毫秒。照这个算：

| 文件行数 | LCS 表大小 |
|---------|-----------|
| 3,000 | 约 34 MB（实测） |
| 10,000 | 约 400 MB |
| 30,000 | 约 3.6 GB |

真实项目里几万行的文件并不少见（自动生成的代码、大的数据文件）。问题在于：**只改了一行，前后几千行没变的内容也全进了表。**

常见的优化是先去掉首尾相同的行，只对中间变化的部分算 LCS。改一行的话，表只有几个格子。pigo 没有做，C# 版照原样移植，在 [第 14.1 篇](0014-1-diff-trim.md) 里优化。

## 6. 其他细节

**失败时抛异常**，沿用 12.1 的约定：

| 失败 | 异常 |
|------|------|
| 参数无效、缺 path、空的 old_string、old 和 new 相同 | `ArgumentException` |
| 越界 | `UnauthorizedAccessException` |
| 文件不存在 | `FileNotFoundException` |
| 找不到、不唯一 | `InvalidOperationException` |
| 读写失败、不是 UTF-8 | `IOException` |

**old 和 new 相同时报错**：替换了也没有变化，多半是模型搞错了，告诉它比假装成功好。

**串行执行**：和 write 一样，edit 改文件系统，是 `Sequential`。

**替换第一个**：`IndexOf` 找到位置，用 `string.Concat(前半段, new, 后半段)` 拼起来。`AsSpan` 取前后两段，不会额外复制出中间字符串。

**Details**：强类型 `EditDetails(Path, Replacements, Diff)`，和第 13 篇的 `WriteDetails` 一样。

## 7. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 数子串 | `strings.Count` | 手写 `IndexOf` 循环（`Ordinal`） |
| 替换第一个 | `strings.Replace(s, old, new, 1)` | `IndexOf` + `string.Concat` |
| 全部替换 | `strings.ReplaceAll` | `s.Replace(old, new, StringComparison.Ordinal)` |
| 读文件成字符串 | `string(os.ReadFile(...))`，不转换 | 读字节 + 严格 UTF-8 解码 + 自己处理 BOM |
| 无效 UTF-8 | 原样保留 | 默认变 `U+FFFD`；`throwOnInvalidBytes: true` 报错 |
| 二维表 | `[][]int`（切片的切片） | `int[,]`（矩形数组） |
| 拼接字节数组 | `append(bom, data...)` | `[.. bom, .. data]` |

## 8. 测试

```bash
dotnet test
```

应该看到 146 个测试通过（原有 131 个 + 本篇 15 个）。

| 测试 | 验证什么 |
|------|---------|
| `EditToolUniqueMatch` | 唯一匹配：替换，diff 里有 `-beta` `+BETA` |
| `EditToolNonUniqueErrors` | 不唯一：报错带匹配数，文件不变 |
| `EditToolReplaceAll` | 全部替换，`Replacements` 为 3 |
| `EditToolNotFound` | 找不到 → 报错 |
| `EditToolMissingFile` | 文件不存在 → 报错 |
| `EditToolIdenticalStrings` | old 和 new 相同 → 报错 |
| `EditToolPathTraversal` | 越界 → 报错 |
| `EditToolMode` | 名字、串行模式、Schema |
| `UnifiedDiff` | diff 的头、`-`/`+`/空格标记 |
| `UnifiedDiffExactOutput` | **新增**：完整输出和先删后加的顺序；纯插入、纯删除 |
| `EmptyOldStringIsRejected` | **新增**：空 old_string → 报错，文件不变 |
| `CountIsNonOverlapping` | **新增**：不重叠计数 |
| `ByteOrderMarkIsPreserved` | **新增**：BOM 原样保留，不进 diff |
| `InvalidUtf8IsRefused` | **新增**：非 UTF-8 → 拒绝，文件一个字节都不变 |
| `CrlfFileKeepsItsLineEndings` | **新增**：CRLF 换行保持不变 |

## 9. 动手实验

**实验 1：手推 LCS 表。** 在纸上为 `旧 = [a, b, c, d]`、`新 = [a, x, c, d, e]` 填一张 LCS 表，再按回溯规则走一遍，写出 diff。和 `LineDiff.Unified` 的输出对比（写个临时测试打印出来）。

**实验 2：平局的顺序。** 按 5.3 节，把 `>=` 改成 `>`，看 `UnifiedDiffExactOutput` 的失败信息。做完改回来。

**实验 3：改坏一个文件。** 按 4.2 节，把 `StrictUtf8.GetString` 换成 `Encoding.UTF8.GetString`，跑 `InvalidUtf8IsRefused`。然后在测试里打印文件被改后的字节，找到 `EF BF BD`。做完改回来。

**实验 4：内存。** 写一个临时测试：生成一个 3000 行的数组，复制一份改一行，用 `GC.GetAllocatedBytesForCurrentThread()` 量一下 `LineDiff.Lines` 分配了多少内存。改成 6000 行，内存变成几倍？为什么？

**实验 5（思考）：** 先去掉首尾相同的行再算 LCS，对一个"只改了一行"的 10000 行文件，表会有多大？有没有哪种修改，这个优化完全帮不上忙？

## 10. 自测题

**Q1.** 为什么 `old_string` 出现多次时要报错，而不是替换第一个？

<details><summary>参考答案</summary>

模型可能想改的不是第一个。直接替换第一个可能改错地方，而且不会有任何提示。报错并提示补充上下文，迫使模型给出能唯一定位的 `old_string`，把意图说清楚。错误信息里的匹配次数也帮助模型判断该补上下文还是用 replace_all。

</details>

**Q2.** 空的 `old_string` 有什么危险？

<details><summary>参考答案</summary>

空串在每两个字符之间都算"出现"一次。Go 版加上 replace_all 时会在每两个字符之间都插入 new_string，把文件改坏。C# 版如果不拦，手写的计数循环会因为每次前进 0 个字符而死循环。所以要直接拒绝。

</details>

**Q3.** 在 C# 里"读文件 → 替换 → 写回"，有哪两个地方可能悄悄改坏文件？怎么避免？

<details><summary>参考答案</summary>

一是 BOM：`File.ReadAllText` 会去掉 BOM，不带 BOM 写回就把它删了。解决办法是按字节读，自己检测 BOM，写回时原样加上。二是非 UTF-8 文件：默认的 UTF-8 解码会把无效字节换成 U+FFFD，写回后文件被破坏。解决办法是用 `throwOnInvalidBytes: true` 的严格解码，遇到无效字节就拒绝编辑。

</details>

**Q4.** LCS 表里 `lcs[i, j]` 的含义是什么？两行不同时为什么取 `Math.Max(lcs[i + 1, j], lcs[i, j + 1])`？

<details><summary>参考答案</summary>

`lcs[i, j]` 是旧文件从第 i 行起、新文件从第 j 行起这两段的最长公共子序列长度。两行不同时，它们不可能同时属于 LCS，只能跳过旧文件的这一行（`lcs[i + 1, j]`）或者跳过新文件的这一行（`lcs[i, j + 1]`），取两者中较大的那个。

</details>

**Q5.** 回溯时 `>=` 和 `>` 有什么区别？为什么原来的测试发现不了？

<details><summary>参考答案</summary>

两个方向一样好时，`>=` 先输出删除、`>` 先输出插入，两种 diff 都正确，只是修改的行显示为"先旧后新"还是"先新后旧"。原测试只用 `Contains` 检查有没有 `-b` 和 `+B`，不检查顺序，所以要加一个比较完整输出的测试。

</details>

**Q6.** LCS diff 的内存问题是什么？怎么优化？

<details><summary>参考答案</summary>

LCS 表有 (n+1)×(m+1) 个格子，内存随文件行数的平方增长：3000 行约 34 MB，10000 行约 400 MB。改一行时，前后大量没变的行也都进了表。优化方法是先去掉首尾相同的行，只对中间变化的部分计算 LCS。

</details>

## 11. 掌握标准

- [ ] 能说出 edit 的三条匹配规则，以及"必须唯一"的设计意图
- [ ] 能解释空 old_string 的两种危险
- [ ] 能解释 C# 读写文件时 BOM 和无效 UTF-8 的坑，以及怎么避免
- [ ] 能在纸上填 LCS 表并回溯出 diff
- [ ] 能解释回溯时平局的处理和 diff 的顺序
- [ ] 知道 LCS 表的内存问题和首尾裁剪的优化
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 5 道

## 12. 下一站预告

pigo 第 15 个提交 `9c182a4`：**bash 工具**，支持流式输出、超时和取消。这是最强大也最危险的工具：模型可以执行任意命令。会用到 `System.Diagnostics.Process`、异步读取标准输出、第 2 篇定义但一直没用上的 `onUpdate` 回调（边执行边把输出推给 UI），以及超时后怎么可靠地杀掉整个进程树。
