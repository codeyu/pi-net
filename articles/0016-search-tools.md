# 第 16 篇：搜索工具 grep / find / ls，遵守 .gitignore

> 对应 pigo 提交：`ef6b8eb` Add grep/find/ls search tools honoring .gitignore (#38)
> 对应 pi-net 提交：本篇
> 预计学习时间：3 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat ef6b8eb
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/search_tool.go` | `src/PiNet.Agent/SearchTools.cs` | 三个工具 + 共用的遍历 |
| （同上，`gitignore` 类型） | `src/PiNet.Agent/Gitignore.cs` | 最小化的 .gitignore 匹配器 |
| （Go 标准库 `filepath.Match`） | `src/PiNet.Agent/Glob.cs` | glob 模式，.NET 没有现成的对应物 |
| `internal/agent/search_tool_test.go` | `tests/PiNet.Agent.Tests/SearchToolsTests.cs` | 10 个移植 + 一批新增 |
| `docs/issue#0038.html` | `docs/issue-0038.html` | 实现笔记 |

到这里，Agent 已经能读（read）、写（write）、改（edit）、执行命令（bash）。但面对一个陌生的代码库，模型首先要能**找到**东西：

| 工具 | 回答的问题 | 例子 |
|------|-----------|------|
| `ls` | 这个目录里有什么？ | `{"path": "src"}` |
| `find` | 文件在哪里？ | `{"glob": "*.cs"}` |
| `grep` | 哪里用到了这个东西？ | `{"pattern": "TryResolve", "glob": "*.cs"}` |

用 bash 也能做到（`ls`、`find`、`grep`），为什么还要专门的工具？

1. **只读、可并行**：bash 是串行工具（第 15 篇），搜索工具是 `Parallel`，模型一次发出三个搜索，可以同时执行。
2. **有边界**：路径不能跑出工作区（和 read/write/edit 同一套规则）。
3. **自动跳过 .gitignore 里的东西**：`bin/`、`obj/`、`node_modules/` 里有成千上万个文件，搜出来全是噪音，还会撑爆模型的上下文。
4. **有上限**：最多返回 1000 条结果。
5. **跨平台**：Windows 上没有 `grep`，`find` 是另一个完全不同的命令。

## 2. 三个工具的输出

在本项目里试一下，输出大概是这样：

```text
grep {"pattern": "hello"}
4 match(es) for "hello"
README.md:2:hello world
main.go:2:func main() { hello() }
sub/deep.go:2:// hello from sub
util.go:2:func hello() {}

find {"glob": "*.go"}
3 file(s) matching "*.go"
main.go
sub/deep.go
util.go

ls {}
. (2 dir(s), 5 file(s))
build/
sub/
.gitignore
README.md
...
```

几个细节：

- grep 的格式 `路径:行号:内容` 和命令行 `grep -rn` 一样，模型非常熟悉这种格式
- ls 的目录带结尾的 `/`，并且排在文件前面
- **ls 不过滤 .gitignore**（和 pigo 一样）：你明确要看某个目录时，应该看到全部内容
- 路径一律用 `/`，在 Windows 上也是（见 6.1 节）

## 3. .gitignore 匹配器

### 3.1 支持哪些规则

和 pigo 一样，只实现常用的那部分：

| 规则 | 含义 | 例子 |
|------|------|------|
| 空行、`#` 开头 | 忽略 | `# build output` |
| 结尾 `/` | 只匹配目录 | `build/` |
| 开头 `/` | 只从根目录开始匹配 | `/build` 不会忽略 `src/build` |
| 中间有 `/` | 和整个相对路径比较 | `docs/*.md` |
| 没有 `/` | 和**任意一级**路径比较 | `*.log` 匹配 `logs/a.log` |
| `!` 开头 | 取反，重新包含 | `!keep.txt` |
| 后面的规则优先 | | `*.txt` 再 `!keep.txt` → keep.txt 不忽略 |

不支持：`**`、子目录里的 `.gitignore`、全局的 excludesfile。对一个只看根目录 .gitignore 的搜索工具来说够用了。

### 3.2 匹配逻辑

```csharp
public bool IsIgnored(string relPath, bool isDir)
{
    var segments = relPath.Split('/');
    var result = false;
    foreach (var r in rules)
    {
        if (r.DirOnly && !isDir)
            continue;
        var match = r.MatchWholePath
            ? r.Pattern.IsMatch(relPath)
            : segments.Any(r.Pattern.IsMatch);
        if (match)
            result = !r.Negate;
    }
    return result;
}
```

注意 `result` 是**一路覆盖**的：每条匹配的规则都会改写结果，最后一条匹配的规则说了算。这就是"后面的规则优先"。

"没有 `/` 的规则和任意一级比较"有个好处：`node_modules` 这条规则会匹配 `node_modules` 目录本身，遍历时就直接跳过整个目录，不会进去一个个文件地判断。

`segments.Any(r.Pattern.IsMatch)` 用的是**方法组**（method group）：`r.Pattern.IsMatch` 这个方法本身就可以当作 `Func<string, bool>` 传给 `Any`，不用写成 `s => r.Pattern.IsMatch(s)`。

### 3.3 Windows 的 CRLF

在 Windows 上保存的 .gitignore，行尾是 `\r\n`。如果只按 `\n` 拆分，规则就变成了 `build/\r`、`*.log\r`，什么都匹配不上。

```csharp
return Parse(File.ReadAllLines(Path.Combine(root, ".gitignore")));
```

`File.ReadAllLines` 同时认 `\r\n`、`\n` 和 `\r`，还会去掉 UTF-8 的 BOM。Go 的 `bufio.Scanner` 也会去掉行尾的 `\r`，所以 pigo 没有这个问题。新测试 `CrlfGitignoreWorks` 专门覆盖这种情况。

实验 4 把它改成 `ReadAllText(...).Split('\n')`，这个测试就失败了。

## 4. Glob：把 Go 的语法翻译成正则

### 4.1 为什么要自己写

pigo 直接用 Go 标准库的 `filepath.Match`。.NET 里找一下对应物：

| 候选 | 问题 |
|------|------|
| `FileSystemName.MatchesSimpleExpression` | 只支持 `*` 和 `?`，不支持 `[a-z]` |
| `Microsoft.Extensions.FileSystemGlobbing` | 语法不同（`**` 有特殊含义），要加 NuGet 依赖 |
| `Directory.GetFiles(dir, "*.cs")` | 只能用于枚举文件，而且有历史遗留的怪行为（`*.cs` 也会匹配 `a.csx`，因为 8.3 短文件名） |

要和 pigo 的语义一致，只能自己写。

### 4.2 翻译规则

| glob | 正则 | 说明 |
|------|------|------|
| `*` | `[^/]*` | 任意多个字符，但不跨过 `/` |
| `?` | `(?:[\uD800-\uDBFF][\uDC00-\uDFFF]\|[^/])` | 一个字符：代理对（如 emoji）算一个 |
| `[a-z]` | `[\u0061-\u007A]` | 字符类 |
| `[^a-z]` | `[^\u0061-\u007A]` | 取反 |
| `\*` | `\u002A` | 转义，字面的 `*` |
| 其他字符 `c` | `\uXXXX` | 一律写成 Unicode 转义 |
| 开头/结尾 | `\A` … `\z` | 必须整个匹配 |

**为什么每个字面字符都写成 `\uXXXX`？** 因为 `.`、`(`、`+`、`$` 这些在正则里都有特殊含义。glob 里的 `a.b` 要匹配的就是 `a.b` 本身，如果原样放进正则，`.` 会匹配任意字符，`aXb` 也能匹配上。`\u002E` 在正则里永远只是一个点，不管它出现在字符类里面还是外面，不用逐个判断"这个字符要不要转义"。

实验 5 把字面字符改成原样追加，三个测试失败：`a.b` 匹配了 `aXb`；`(x)` 匹配不到 `(x)`（括号变成了分组）；`\*` 匹配了 `a`。

**为什么用 `\z` 而不是 `$`？** .NET 的 `$` 不只匹配字符串结尾，还匹配"结尾的 `\n` 之前"。所以 `^a$` 能匹配 `"a\n"`。`\z` 只匹配真正的结尾。（Linux 上文件名里可以有换行符。）实验 2 把 `\z` 换成 `$`，`GlobMatches("a", "a\n")` 失败。

### 4.3 编译一次，用很多次

Go 的 `filepath.Match` 每次调用都重新解析模式。遍历一个有一万个文件的目录，.gitignore 有十条规则，就要解析十万次。

pi-net 在加载 .gitignore 时就把每条规则编译成 `Regex` 存起来，之后只做匹配。

### 4.4 格式错误的模式

`[a-` 这种模式是错的（字符类没有闭合）。Go 的 `filepath.Match` 返回 `ErrBadPattern`，但 pigo 忽略了这个错误：find 会回答 "0 file(s)"，模型会以为真的没有这样的文件。pi-net 直接报错 `invalid glob "[a-": unclosed character class`。

.gitignore 里的错误规则则是直接跳过，和 pigo 的效果一样（错误规则永远不匹配）。

## 5. grep 的正则：ReDoS

这是本篇最重要的一节。

### 5.1 问题

grep 的正则表达式是**模型写的**。模型可能写出这样的模式：

```text
(a+)+$
```

看起来无害。但在**回溯**正则引擎里，遇到 `aaaaaaaaaaaaaaaaaaaaaaaa!` 这样的输入，引擎会尝试把这串 a 分配给内外两层 `+` 的**所有**分法，每一种都在最后的 `!` 处失败，然后再试下一种。分法的数量是 2 的 n 次方。

我实测了 .NET 默认引擎：

| a 的个数 | 默认引擎（回溯） | NonBacktracking |
|---------|-----------------|-----------------|
| 16 | 27 ms | 22 ms（第一次构建引擎的开销） |
| 18 | 103 ms | 0.1 ms |
| 20 | 384 ms | 0.1 ms |
| 22 | 1496 ms | 0.1 ms |
| 24 | **6962 ms** | 0.1 ms |

长度每加 2，耗时大约翻 4 倍。照这个速度，40 个 a 要算**好几天**。一个 grep 调用就能让整个 Agent 卡死。这类攻击叫 **ReDoS**（正则表达式拒绝服务）。

### 5.2 Go 为什么没有这个问题

Go 的 `regexp` 包基于 **RE2**：它不回溯，而是同时跟踪所有可能的匹配状态（类似有限自动机），匹配时间和输入长度**成正比**，和模式怎么写无关。所以 pigo 直接用 `regexp.Compile` 是安全的。

**照搬代码时最容易漏掉的，就是这种"语言替你做了"的安全保证。** Go 版本的安全性来自标准库，代码里一个字都没写。翻译成 C# 时，如果直接用 `new Regex(pattern)`，代码看起来完全对应，安全性却悄悄没了。

### 5.3 修法：NonBacktracking

.NET 7 增加了 `RegexOptions.NonBacktracking`，和 RE2 是同一类算法：

```csharp
re = new Regex(a.Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
```

代价也和 RE2 一样：不支持**反向引用**（`(a)\1`）和**环视**（`(?=...)`、`(?<=...)`）。这两个功能本身就需要回溯，构造正则时会抛 `NotSupportedException`，我们把它报告为 "invalid pattern"：

```csharp
catch (Exception e) when (e is ArgumentException or NotSupportedException)
{
    throw new ArgumentException($"invalid pattern: {e.Message}", nameof(args), e);
}
```

语法错误抛的是 `RegexParseException`，它继承自 `ArgumentException`，所以一个 `catch` 两种都能接住。

新测试 `CatastrophicPatternIsFast` 用 40 个 a 测试，要求 2 秒内完成。实验 1 去掉 `NonBacktracking`，这个测试卡死了，整个测试进程被我设的 120 秒时间上限杀掉。

Glob 编译出来的正则也用了 `NonBacktracking`：`*a*a*a*a*b` 这种 glob 翻译成正则后，在回溯引擎里同样可能很慢。

### 5.4 .NET 正则和 RE2 的其他差异

| 写法 | RE2（Go） | .NET |
|------|-----------|------|
| `\d` | 只匹配 ASCII 0-9 | 匹配所有 Unicode 数字（如阿拉伯-印度数字 `٣`） |
| `(?P<name>...)` | 命名分组 | 不支持（.NET 写 `(?<name>...)`） |
| `\w` | ASCII 字母数字下划线 | Unicode 字母数字 |

日常搜索代码时这些差异几乎碰不到，记在实现笔记里。

## 6. 遍历目录

### 6.1 路径分隔符

pigo 用 `filepath.Rel` 算相对路径，在 Windows 上得到的是 `sub\deep.go`。**pigo 自己的测试** `TestFindGlob` 断言输出里有 `sub/deep.go`，所以这个测试在 Windows 上会失败（pigo 没在 Windows 上跑过测试，所以没发现）。

pi-net 一律转换成 `/`：

```csharp
public static string RelativePath(string root, string path) =>
    Path.GetRelativePath(root, path).Replace('\\', '/');
```

好处：模型看到的格式不随平台变化；.gitignore 规则本来就是用 `/` 写的，可以直接匹配。Windows 的文件 API 也接受 `/`，模型把这个路径传给 read 工具没有问题。

### 6.2 顺序

Go 的 `filepath.WalkDir` 保证按文件名排序遍历。.NET 的 `GetFileSystemInfos` **不保证任何顺序**：

- Windows 的 NTFS 恰好返回排好序的结果，但用的是**不区分大小写**的顺序
- Linux 的 ext4 按哈希表的顺序返回，看起来是乱的

所以每一层都显式排序：

```csharp
Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
```

为什么顺序重要？

1. **确定性**：同样的搜索，每次结果一样，测试才写得了
2. **截断**：结果超过 1000 条时只保留前 1000 条，顺序不定的话，每次保留的是不同的 1000 条

实验 3 去掉排序：NTFS 按不区分大小写的顺序返回，`main.go` 排在了 `README.md` 前面（序数比较里大写 `R` 是 0x52，小写 `m` 是 0x6D，`R` 在前），`GrepOutputFormatAndOrder` 失败。

`static` lambda：这个比较函数不捕获任何外部变量，加上 `static` 后编译器会**禁止**它捕获，同时也就不会为它分配闭包对象。

### 6.3 不跟随目录链接

```csharp
else if (e.LinkTarget is null)
{
    foreach (var child in WalkDirectory(root, (DirectoryInfo)e, ignore, cancellationToken))
        yield return child;
}
```

符号链接或 junction 指向的目录不进入，和 Go 的 `WalkDir` 一样。否则一个指向上级目录的链接会造成无限循环，或者一个指向工作区外的链接会让搜索跑到外面去。

（链接**文件**仍然会被读取，Go 也一样。这意味着工作区里一个指向外部文件的链接能让 grep 读到外部内容，记在 Open Questions 里，第 17 篇的沙箱会处理这类问题。）

### 6.4 用迭代器写递归遍历

`WalkFiles` 返回 `IEnumerable<WalkEntry>`，用 `yield return` 一个一个地产出文件：

- 调用方（grep）拿到一个文件就处理一个，不用先把整棵树都列出来
- grep 找到 1000 条结果后 `return`，迭代器就停了，后面的目录**根本不会被访问**

递归的部分是 `foreach (var child in WalkDirectory(...)) yield return child;`：每深一层，就多一层迭代器嵌套。对目录深度来说（通常不超过二三十层）这点开销可以忽略。

一个限制：C# 不允许在带 `catch` 的 `try` 块里写 `yield return`。所以读目录要先在 `try` 里把结果存进变量，出了 `try` 再 `yield`：

```csharp
FileSystemInfo[] entries;
try
{
    entries = dir.GetFileSystemInfos();
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    yield break;
}
```

### 6.5 Task.Run：第 7 篇的薄弱点

grep 和 find 是 `Parallel` 工具。第 7 篇讲过（也是你测验时的薄弱点）：**`async` 方法在第一个真正的 `await` 之前，是在调用方的线程上同步执行的。** 遍历目录、读文件都是同步操作，如果直接写在 `ExecuteAsync` 里，整个搜索会在第一个 `await` 之前就做完。批量执行器"并行"启动两个 grep，实际上是第一个做完了才轮到第二个。

```csharp
var (matches, truncated) = await Task.Run(() => Scan(root, start, re, glob, cancellationToken), cancellationToken);
```

我实测了：20 个各约 4 MB 的文件，同时发出两个 grep：

| | 一个 grep | 同时两个 grep |
|---|-----------|--------------|
| 有 `Task.Run` | 527 ms | **537 ms** |
| 没有 `Task.Run` | 499 ms | **993 ms** |

没有 `Task.Run` 时，"同时两个"花了两倍时间，正是排队执行的结果。这就是第 7 篇"三个任务各 1 秒，并行要多久"那道题的真实版本。

ls 只读一层目录，很快，就直接同步执行，用 `Task.FromResult` 返回结果，出错时用 `Task.FromException` 把异常放进 Task 里，而不是直接抛出。这样调用方无论在哪里 `await`，看到的行为都一样。

### 6.6 取消

pigo 的三个工具都不看 `ctx`，一个大目录的搜索开始后就停不下来。pi-net 每处理一个目录项、每读一行都检查一次：

```csharp
cancellationToken.ThrowIfCancellationRequested();
```

这个调用只是读一个字段，非常便宜，放在最内层循环里也没问题。

## 7. 和 pigo 的其他不同

| 情况 | pigo | pi-net |
|------|------|--------|
| grep/find 的 path 不存在 | "0 match(es)" | 报错 "does not exist" |
| find 的 glob 格式错误 | "0 file(s)" | 报错 "invalid glob" |
| find 超过 1000 条 | 悄悄截断 | 加上 "[truncated at 1000 files]" |
| 失败时 | 普通结果（不标记错误） | 抛异常，执行器标记 IsError（12.1 的约定） |
| 边界检查 | 又写了一份 `resolveWithin`（第三份） | 继续用 `WorkspacePaths.TryResolve` |

前三条有一个共同点：**"什么都没找到"和"出错了"对模型来说是完全不同的信息。** 模型看到 "0 match(es)" 会得出结论"代码里没有这个东西"，然后可能去重新实现一遍；看到 "does not exist" 才知道是路径写错了。

## 8. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 正则 | `regexp`（RE2，线性时间） | `Regex` + `RegexOptions.NonBacktracking` |
| glob | `filepath.Match` | 自己写的 `Glob.TryCompile`（编译成 Regex） |
| 遍历目录 | `filepath.WalkDir`（有序，`SkipDir`/`SkipAll`） | 递归迭代器 + 显式排序；`continue`/`return` 代替 Skip |
| 相对路径 | `filepath.Rel`（Windows 上是 `\`） | `Path.GetRelativePath(...).Replace('\\', '/')` |
| 按行读 | `bufio.Scanner`（单行上限 1 MB） | `StreamReader.ReadLine`（没有上限） |
| 符号链接 | `DirEntry` 类型是链接，不是目录 | `FileSystemInfo.LinkTarget != null` |
| 同步代码要真正并行 | goroutine 天然并行 | `Task.Run` |

## 9. 测试

```bash
dotnet test
```

应该看到 233 个测试全部通过（第 15.1 篇的 175 个 + 本篇 58 个）。

移植自 pigo 的 10 个（其中 `SearchPathTraversal` 有 3 组数据）：`GrepBasic`、`GrepGlobFilter`、`GrepInvalidPattern`、`FindGlob`、`LsDistinguishesFilesAndDirs`、`LsNotADirectory`、`LsMissing`、`SearchPathTraversal`、`SearchToolModes`、`GitignoreNegation`。

新增的：

| 测试 | 验证什么 |
|------|---------|
| `GrepOutputFormatAndOrder` | 完整输出：格式、顺序、`/` 分隔符 |
| `GrepSkipsDotGit` | 跳过 `.git` 目录 |
| `GrepPathMayBeAFile` | path 可以是一个文件 |
| `GrepAndFindReportMissingPath` | path 不存在时报错 |
| `CatastrophicPatternIsFast` | `(a+)+$` 不会卡死 |
| `BackreferenceIsReportedAsInvalid` | 不支持的语法报告为 invalid pattern |
| `FindInvalidGlobIsAnError` | glob 格式错误时报错 |
| `FindTruncatesAndSays` | 超过 1000 条时截断并说明 |
| `CrlfGitignoreWorks` | Windows 换行的 .gitignore |
| `CancelledSearchStops` | 可以取消 |
| `LsDoesNotApplyGitignore` | ls 显示全部，包括被忽略的 |
| `GitignoreRules`（12 组） | 每条 .gitignore 规则 |
| `GitignoreLaterRulesWin` | 后面的规则优先 |
| `GlobMatches`（16 组） | glob 语义 |
| `GlobRejectsMalformed`（6 组） | 格式错误的 glob |

## 10. 动手实验

> 实验 1 会让测试卡死。在 Git Bash 里用 `timeout 120 dotnet test ...` 加时间上限。

**实验 1：ReDoS。** 把 grep 里的 `RegexOptions.NonBacktracking` 去掉，运行 `SearchToolsTests`。然后写一个临时测试，用默认引擎和 NonBacktracking 分别匹配 n = 16、18、20、22、24 个 a 加一个 `!`，用 `Stopwatch` 计时，画出增长曲线。做完改回来。

**实验 2：`$` 和 `\z`。** 在 `Glob.TryCompile` 里把 `\z` 换成 `$`，看哪个测试失败。

**实验 3：顺序。** 去掉 `WalkDirectory` 里的 `Array.Sort`。在 Windows 上 `GrepOutputFormatAndOrder` 会失败；想一想，在 Linux 上会怎样？

**实验 4：CRLF。** 把 `File.ReadAllLines` 换成 `File.ReadAllText(...).Split('\n')`，看 `CrlfGitignoreWorks`。

**实验 5：字面字符。** 把 `AppendLiteral` 改成 `sb.Append(c)`，看哪些 glob 用例失败，分别是因为哪个正则元字符。

**实验 6：Task.Run。** 按 6.5 节，造 20 个大文件，分别测有无 `Task.Run` 时"同时两个 grep"的耗时。

**实验 7（思考）：** 本项目的 .gitignore 里有 `bin/` 和 `obj/`。如果 grep 不遵守 .gitignore，搜索 `class` 会返回多少条结果？前 1000 条里有多少是有用的？

## 11. 自测题

**Q1.** 有了 bash，为什么还要专门的搜索工具？

<details><summary>参考答案</summary>

搜索工具是只读的，可以并行执行（bash 是串行的）；路径受工作区边界限制；自动跳过 .gitignore 里的大量无关文件；结果有上限，不会撑爆上下文；跨平台（Windows 没有 grep，find 也是另一个命令）。

</details>

**Q2.** 什么是 ReDoS？为什么 pigo 不需要处理，pi-net 却必须处理？

<details><summary>参考答案</summary>

回溯正则引擎遇到 `(a+)+$` 这类模式和特定输入时，要尝试指数级数量的分法，一次匹配可能运行几天，这就是正则表达式拒绝服务。Go 的 regexp 基于 RE2，不回溯，匹配时间和输入长度成正比，安全性由标准库保证，代码里看不出来。.NET 默认引擎会回溯，照搬代码就会丢掉这个保证，所以要用 `RegexOptions.NonBacktracking`。它和 RE2 一样不支持反向引用和环视。

</details>

**Q3.** Glob 翻译成正则时，为什么所有字面字符都写成 `\uXXXX`？为什么结尾用 `\z`？

<details><summary>参考答案</summary>

`.`、`(`、`+` 等在正则里有特殊含义，原样放进去会改变语义（`a.b` 会匹配 `aXb`）。`\uXXXX` 在正则里永远是字面字符，无论在字符类里外，不用逐个判断要不要转义。.NET 的 `$` 还会匹配结尾 `\n` 之前的位置，`\z` 只匹配真正的结尾。

</details>

**Q4.** 遍历目录时为什么要自己排序？

<details><summary>参考答案</summary>

.NET 枚举目录不保证顺序（NTFS 碰巧按不区分大小写排序，ext4 是哈希顺序）。不排序的话，结果每次可能不同，测试写不了；超过 1000 条截断时，每次保留的也是不同的结果。Go 的 WalkDir 保证排序，所以 pigo 不需要这样做。

</details>

**Q5.** 为什么 grep 和 find 要用 `Task.Run`，ls 不用？

<details><summary>参考答案</summary>

async 方法在第一个真正的 await 之前同步执行。遍历和读文件都是同步操作，不用 Task.Run 的话，整个搜索在调用方线程上做完，批量执行器"并行"启动的两个 grep 实际上是排队执行的（实测 537 ms 对 993 ms）。ls 只读一层目录，很快，同步执行即可，用 Task.FromResult/FromException 返回。

</details>

**Q6.** pigo 在 path 不存在时回答 "0 match(es)"，有什么问题？

<details><summary>参考答案</summary>

模型会以为"代码里没有这个东西"，而不是"路径写错了"，可能因此做出错误的决定，比如重新实现一个已经存在的功能。"什么都没找到"和"出错了"是不同的信息，应该区分。

</details>

**Q7.** pigo 的 `TestFindGlob` 在 Windows 上为什么会失败？pi-net 怎么处理的？

<details><summary>参考答案</summary>

`filepath.Rel` 在 Windows 上返回 `\` 分隔的路径，输出是 `sub\deep.go`，测试断言的是 `sub/deep.go`。pi-net 把相对路径统一转换成 `/`，所有平台输出一致，也正好和 .gitignore 的写法一致。

</details>

## 12. 掌握标准

- [ ] 能说出三个工具各自回答什么问题，以及为什么不直接用 bash
- [ ] 能解释 .gitignore 的每条规则，以及"后面的规则优先"是怎么实现的
- [ ] 能解释 Glob 到正则的翻译，以及 `\uXXXX`、`\z` 的作用
- [ ] 能解释 ReDoS，以及为什么照搬 Go 代码会丢掉安全保证
- [ ] 能解释遍历时排序、不跟随链接、`Task.Run` 的原因
- [ ] 完成实验 1、3、6
- [ ] 自测题至少答对 6 道

## 13. 下一站预告

第 17 篇对应 pigo `95f8f97`：**进程内沙箱和密钥脱敏**。现在 bash 能执行任意命令，工具输出里也可能带出 API key 之类的秘密。下一篇给它们加上限制。
