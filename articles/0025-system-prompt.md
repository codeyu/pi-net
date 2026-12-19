# 第 25 篇：系统提示组装与 AGENTS.md 注入

> 对应 pigo 提交：`b9548ff` Add system-prompt assembly with AGENTS.md injection (#40) (#69)
> 对应 pi-net 提交：本篇
> 预计学习时间：1 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat b9548ff
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/prompt.go` | `src/PiNet.Agent/SystemPrompt.cs` | 组装系统提示 |
| `cmd/pigo/main.go` | `src/PiNet.Cli/Cli.cs` | 用新函数替换第 24 篇的临时版本 |
| `internal/agent/prompt_test.go` | `tests/PiNet.Agent.Tests/SystemPromptTests.cs` | 5 个移植 + 9 个新增 |
| `docs/issue#0040.html` | `docs/issue-0040.html` | 实现笔记 |

## 2. 系统提示是什么

每次请求模型，消息列表前面都有一段**系统提示**（system prompt）。它不是用户说的话，而是告诉模型"你是谁、在什么环境里、要遵守什么规则"。

模型每一轮都会看到它，所以它决定了 agent 的基本行为。第 24 篇写了一个最小版本，这一篇把它换成三层结构：

```text
You are pi-net, a helpful coding agent. Use the available tools ...   ← 1. 基础指令

Environment:                                                           ← 2. 环境块
- Working directory: C:\github\pi-net
- OS: windows/amd64
- Date: 2026-12-19

# Project instructions (C:\github\pi-net\AGENTS.md)                    ← 3. AGENTS.md
- 用 C# 14
- 测试用 xUnit
```

**为什么要告诉模型环境？** 模型不知道自己在什么机器上运行：不知道路径分隔符是 `\` 还是 `/`，不知道该用 PowerShell 还是 bash，也不知道今天是哪天。这些信息写在提示里，它就不用猜。

## 3. AGENTS.md：给 agent 看的 README

README 是写给人看的，**AGENTS.md** 是写给 coding agent 看的：项目用什么语言版本、怎么跑测试、有哪些禁忌。很多 coding agent 都约定读这个文件。

agent 启动时把它读进系统提示，模型一开始就知道这个项目的规矩。你不用每次都在提问里重复一遍"测试用 xUnit"。

### 从通用到具体

在一个 monorepo 里，可能有好几层 AGENTS.md：

```text
/repo/AGENTS.md                  "所有代码用英文注释"
/repo/services/AGENTS.md         "服务都用 gRPC"
/repo/services/api/AGENTS.md     "这个服务的端口是 8080"
```

在 `/repo/services/api` 里工作时，三个文件都相关。pigo 的顺序是**根在前、具体的在后**：

```csharp
// 从工作目录往上走到 Root，收集每一层，再反转
for (var cur = wd; cur is not null; cur = Path.GetDirectoryName(cur))
{
    up.Add(cur);
    if (SamePath(cur, top))
    {
        up.Reverse();      // 根在前
        return up;
    }
}
return [wd];               // 走到磁盘根都没遇到 Root：wd 不在 Root 下面
```

为什么具体的放后面？两层规则冲突时，模型一般更看重后出现的内容。子目录的规则是对根目录规则的细化，应该覆盖它。

为什么要"往上走再反转"，而不是从根往下拼路径？往下拼要自己处理分隔符、盘符、`..`；往上走只用 `GetDirectoryName`，而且"工作目录不在 Root 下面"的情况自然就处理了：一直走到磁盘根都没遇到 Root，就只用工作目录。

### Root 由调用方决定

`Root` 为空时，只读工作目录自己的 AGENTS.md。CLI 传的是 `Root = WorkingDir = cwd`，所以**现在 pinet 只读当前目录的 AGENTS.md**，不会往上读。

为什么不一直往上读到磁盘根？那样可能读到用户主目录、甚至 `C:\` 下面一个毫不相干的 AGENTS.md。读到哪一层为止，由调用方明确决定。

真实运行验证了这一点：

```text
live25/AGENTS.md       "PARENT: always answer in French."
live25/app/AGENTS.md   "End every answer with the exact word: BANANA"

> cd live25/app; pinet -p "What is 2+2? One short sentence."
Two plus two equals four. BANANA          ← 用了 app 的规则，没有用法语
```

把 `app/AGENTS.md` 改名后再问一次，回答就是普通的 `2 + 2 equals 4.`。

## 4. "没有"和"读不了"不一样

```csharp
try
{
    text = readFile(path);
}
catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
{
    continue;     // 没有 AGENTS.md：大多数目录都没有，这是常态
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    throw new IOException($"read {path}: {e.Message}", e);   // 有，但读不了：报错
}
```

为什么"读不了"要报错，而不是也跳过？

如果文件存在但因为权限问题读不了，悄悄跳过的话，agent 会在不知道项目规则的情况下工作，而用户以为规则生效了。**宁可明确地失败，也不要悄悄地表现异常。**

一个容易构造的"读不了"：一个**目录**的名字叫 `AGENTS.md`。它存在，但不是文件：

```text
> mkdir AGENTS.md; pinet -p hi
pinet: read ...\app\AGENTS.md: Access to the path '...\app\AGENTS.md' is denied.
exit=1
```

测试 `AnAgentsDirectoryIsAnError` 在真实磁盘上验证了这个场景。

> **C# 小知识：** `catch (...) when (...)` 叫**异常过滤器**。条件不满足时，异常不会被这个 catch 捕获，而是继续往外抛，栈也不会被展开。Go 里对应的写法是 `if os.IsNotExist(err) { continue }`。

## 5. 可注入的时钟和文件读取

```csharp
public sealed class PromptConfig
{
    public Func<DateTimeOffset>? Now { get; init; }
    public Func<string, string>? ReadFile { get; init; }
    ...
}
```

两个"缝"：

- **Now**：环境块里有日期，真实时钟每天不同，测试没法断言。注入一个固定时间就行。
- **ReadFile**：测试 AGENTS.md 的顺序，不想真的建一堆目录。注入一个查字典的函数：

```csharp
private static Func<string, string> Fake(Dictionary<string, string> files) =>
    path => files.TryGetValue(path, out var content) ? content : throw new FileNotFoundException(path);
```

这是第 12 篇（凭据的环境变量）、第 24 篇（CLI 的 writer）里用过的同一个技巧：**把外部依赖变成参数，默认值用真实实现**。

pigo 的 `ReadFile` 返回 `([]byte, error)`，pi-net 返回 `string`，用异常表示"不存在"，这是 C# 的习惯。默认的 `File.ReadAllText` 还会顺便去掉 UTF-8 BOM。用记事本保存的文件可能带 BOM，Go 的 `TrimSpace` 不会去掉它。

## 6. Windows 上的路径比较

Go 用 `cur == root` 比较路径。在 Windows 上，`C:\Repo` 和 `c:\repo` 是同一个目录，但字符串不相等，于是会被当成"不在 Root 下面"。

pi-net 先规范化路径，再按文件系统的规则比较：

```csharp
// 对应 Go 的 filepath.Clean：解析 . 和 ..，统一分隔符，去掉末尾的分隔符
private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

// Windows 和 macOS 默认不区分大小写
private static bool SamePath(string a, string b) =>
    string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal);
```

还有一个细节：`Path.GetDirectoryName("C:\")` 返回 `null`，Go 的 `filepath.Dir("/")` 返回 `"/"` 本身。所以 Go 用 `parent == cur` 判断走到了根，C# 用 `null` 判断。

## 7. 测试

```bash
dotnet test
```

579 个测试全部通过（第 24.1 篇的 564 个，加上本篇的 14 个和 2 个 CLI 测试，减去被替换的 1 个旧测试）。

| 测试 | 验证什么 |
|------|---------|
| `BaseAndEnv` / `AgentsOrdering` / `SkipsMissingIntermediate` / `NoRootOnlyWorkingDir` / `ReadErrorSurfaces` | 移植自 pigo |
| `LayoutOfTheInjectedSection` | 注入段的确切格式 |
| `BlankAgentsFileIsSkipped` / `CustomBaseInstructionReplacesTheDefault` | 空白文件、自定义基础指令 |
| `WorkingDirOutsideRootUsesOnlyWorkingDir` / `RootEqualToWorkingDirIsASingleDirectory` | Root 的边界 |
| `DirChainNormalizesPaths` / `DirChainIgnoresCaseOnWindows` | 路径规范化、大小写 |
| `RealFilesOnDisk` / `AnAgentsDirectoryIsAnError` | 真实磁盘、BOM、目录冒充文件 |
| `SystemPromptReadsOnlyTheWorkingDirectorysAgentsFile` / `UnreadableAgentsFileFailsWithExitOne` | CLI 的接线与退出码 |

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不反转（具体的在前） | 4 个测试失败 |
| 2 | 所有读取错误都当作"没有" | 3 个测试失败 |
| 3 | 不 Trim | 2 个测试失败 |
| 4 | 忽略 Root，一直走到磁盘根 | 4 个测试失败 |
| 5 | 区分大小写比较 | `DirChainIgnoresCaseOnWindows` 失败 |
| 6 | 不规范化路径 | `DirChainNormalizesPaths` 失败 |
| 7 | CLI 把 Root 设成磁盘根 | CLI 测试失败 |

都做过，代码都已恢复。

**实验 8（动手）：** 在 pi-net 仓库根目录写一个 AGENTS.md，比如"每个回答都用一个 emoji 开头"，然后用你自己的 key 运行 `pinet`，看看模型是否照做。再到 `src` 子目录里运行一次，想一想为什么这次它不生效了。

## 9. 自测题

**Q1.** 系统提示的三层分别是什么？为什么要写环境信息？

<details><summary>参考答案</summary>

基础指令、环境块（工作目录、OS/架构、日期）、AGENTS.md。模型不知道自己在什么机器上运行，写明环境它就不用猜路径格式、shell、日期。

</details>

**Q2.** 多个 AGENTS.md 为什么是根目录的在前？

<details><summary>参考答案</summary>

子目录的规则是对根目录规则的细化，应该优先；模型一般更看重后出现的内容，所以具体的放在后面。

</details>

**Q3.** AGENTS.md 不存在和读不了，处理方式为什么不同？

<details><summary>参考答案</summary>

大多数目录本来就没有 AGENTS.md，不存在是常态，跳过即可。存在但读不了是真实故障，悄悄跳过会让 agent 在不知道项目规则的情况下工作，所以要报错。

</details>

**Q4.** 为什么 pinet 在 `src` 子目录里运行时，读不到仓库根的 AGENTS.md？

<details><summary>参考答案</summary>

CLI 传的是 Root = WorkingDir = cwd，只读当前目录。这样不会读到主目录等无关位置的 AGENTS.md；代价是在 monorepo 子目录里看不到根目录的规则。

</details>

**Q5.** 在 Windows 上，Go 版本的 `cur == root` 会有什么问题？

<details><summary>参考答案</summary>

Windows 路径不区分大小写，`C:\Repo` 和 `c:\repo` 是同一个目录，但字符串不相等，会被误判为"不在 Root 下面"，只读工作目录。

</details>

## 10. 掌握标准

- [ ] 能说出系统提示的三层结构
- [ ] 能解释 AGENTS.md 的注入顺序，以及"往上走再反转"的写法
- [ ] 能解释"没有"和"读不了"的区别处理
- [ ] 能说出 Now/ReadFile 注入的用途
- [ ] 完成实验 1、8
- [ ] 自测题至少答对 4 道

## 11. 下一站预告

第 26 篇对应 pigo `2e50015`：**分层配置系统**。现在模型、base URL 都只能从命令行传，下一篇加上配置文件，按优先级分层合并。
