# 第 17 篇：进程内沙箱与密钥脱敏

> 对应 pigo 提交：`95f8f97` Add in-process sandbox gate and secret redaction (#44)
> 对应 pi-net 提交：本篇
> 预计学习时间：4 小时（本系列目前最大的一篇）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 95f8f97
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/sandbox.go` | `src/PiNet.Agent/Sandbox.cs` | 策略引擎：允许 / 询问 / 拒绝 |
| `internal/agent/sandbox_exec.go` | `src/PiNet.Agent/ShellCommands.cs` | shell 命令风险分类（**自己写了解析器**） |
| `internal/agent/sandbox_secrets.go` | `src/PiNet.Agent/SandboxGate.cs` | 密钥脱敏 + 接入执行器 hook |
| `go.mod`：`mvdan.cc/sh/v3` | （无） | .NET 没有对应的库 |
| 两个测试文件 | `SandboxTests.cs`、`SandboxGateTests.cs` | 31 个移植 + 大量新增 |
| `docs/issue#0044.html` | `docs/issue-0044.html` | 实现笔记 |

到第 16 篇为止，Agent 什么都能做：读任何文件、写任何文件、执行任何命令。模型一个误判（或者被网页里藏着的指令"提示注入"），就可能删掉你的代码、把 `.git` 搞坏，或者把 API key 打印出来再发给模型服务商。

这一篇加两道防线：

```text
                       ┌─────────────────────────────┐
  模型发出工具调用 ──→  │ BeforeToolCall：沙箱策略    │──拒绝──→ 错误结果（工具没执行）
                       └─────────────────────────────┘
                                    │ 允许（或人工批准）
                                    ↓
                               工具执行
                                    ↓
                       ┌─────────────────────────────┐
                       │ AfterToolCall：密钥脱敏     │──→ 结果交给模型
                       └─────────────────────────────┘
```

两道防线都挂在第 4 篇写的执行器 hook 上，**不用改任何一个工具**。这就是当初设计 hook 的意义。

## 2. 先说清楚：这不是真正的沙箱

pigo 的笔记明确写了："OS 隔离不做"。没有容器、没有虚拟机、没有系统级的权限限制。所谓"沙箱"是**进程内的检查**：工具执行之前，看一眼要做什么，决定放不放行。

这意味着：

- 它防的是**手滑**：模型想清理目录，写了 `rm -rf build` 却多了个空格变成 `rm -rf / build`
- 它**防不住刻意绕过**：第 8 节会演示 `bash -c 'rm -rf /'` 是怎么溜过去的

真正的隔离要靠操作系统（容器、虚拟机、Windows 的 AppContainer 等）。学这一篇时，心里要一直记着这个边界。

## 3. 策略引擎

### 3.1 三种结果

```csharp
public enum SandboxDecision
{
    Deny = 0,
    Prompt,
    Allow,
}
```

**为什么 `Deny` 要放在第一个、值为 0？** C# 里枚举的默认值是 0（`default(SandboxDecision)`）。如果某个代码路径忘了赋值，或者一个字段没初始化，得到的就是 `Deny`。**用类型系统的默认值兜底安全**：出错时往"拒绝"的方向错，而不是往"允许"的方向错。

这叫 **fail-closed**（失败时关闭）。它的反面 **fail-open**（失败时放行）是安全代码里最危险的 bug 类型。本篇所有设计都围绕这一条。

### 3.2 四种访问

| 类型 | 规则 |
|------|------|
| `Read` | **全都允许**，除非在 `DenyPaths` 里 |
| `Write` | 只允许写在工作区（`Root`）或 `AllowWritePaths` 里；不能写 `.git` |
| `Exec` | 按命令的风险分类 |
| `Network` | 只允许 `AllowHosts` 里的主机；清单为空就全部拒绝 |

"读全部、写受限"（read-all / write-jail）是个务实的取舍：Agent 经常要读系统头文件、读其他项目的代码作参考，限制读会处处碰壁；而写操作的破坏性大得多。

### 3.3 纯函数

```csharp
public SandboxDecision Evaluate(SandboxRequest request) => request.Kind switch
{
    AccessKind.Read => EvaluateRead(request),
    AccessKind.Write => EvaluateWrite(request),
    AccessKind.Exec => EvaluateExec(request),
    AccessKind.Network => EvaluateNetwork(request),
    _ => SandboxDecision.Deny,
};
```

`Evaluate` 是**纯函数**：同样的请求，在同样的策略和文件系统下，永远给出同样的结果，不修改任何东西。好处是测试极其简单：构造请求、调用、断言，不需要启动 Agent、不需要假的模型。

注意最后的 `_ => SandboxDecision.Deny`：不认识的访问类型一律拒绝。测试 `EvaluateUnknownKindDenies` 用 `(AccessKind)99` 验证这一点（C# 允许把任意整数强制转换成枚举）。

### 3.4 默认值就是安全的

```csharp
public bool ProtectGit { get; init; } = true;
public bool PromptOnRiskyExec { get; init; } = true;
```

Go 的结构体零值里 `bool` 都是 `false`，所以 pigo 要提供 `NewPolicy()` 来打开这两项。直接写 `Policy{}` 的人就得不到 .git 保护。

C# 的属性可以有默认值，`new SandboxPolicy()` 本身就是安全的。`SandboxPolicy` 是 `record`，要改某一项用 `with`：

```csharp
var strict = policy with { PromptOnRiskyExec = false };
```

## 4. 路径检查

### 4.1 链接越狱

假设工作区里有一个链接 `escape`，指向工作区外面的 `C:\outside`。模型要写 `escape/pwned.txt`：

- 字面路径是 `工作区\escape\pwned.txt`，看起来在工作区里
- 实际写入的是 `C:\outside\pwned.txt`

所以判断边界之前，必须先**把链接解析成真实路径**。

Go 有 `filepath.EvalSymlinks`，路径里的每一段都会解析。.NET 的 `ResolveLinkTarget` 只解析**最后一段**：`工作区\escape\pwned.txt` 的最后一段 `pwned.txt` 不是链接，什么都不做。所以要自己一段一段地走：

```csharp
for (var k = 0; k < parts.Length; k++)
{
    var next = Path.Combine(current, parts[k]);
    FileSystemInfo? info = Directory.Exists(next) ? new DirectoryInfo(next)
        : File.Exists(next) ? new FileInfo(next)
        : null;
    if (info is null)
        return Path.Combine([current, .. parts[k..]]);   // 还不存在：剩下的原样拼回
    if (info.LinkTarget is not null && depth < MaxLinkDepth
        && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
        current = Resolve(target.FullName, depth + 1);   // 目标的上级目录也可能是链接
    else
        current = next;
}
```

几个细节：

- **写入目标常常还不存在**（要创建新文件），所以遇到不存在的部分就停下，把剩下的拼回去。`工作区\escape\new\file.txt` 中，`escape` 会被解析成 `C:\outside`，结果是 `C:\outside\new\file.txt`，判定在工作区外。
- **深度上限 40**：链接可以指向链接，甚至形成环（A → B → A）。Linux 内核也是 40 层后放弃。
- `Path.Combine([current, .. parts[k..]])`：集合表达式加展开运算符，把一个字符串和一个数组拼成参数数组。

### 4.2 在 Windows 上测试：junction

我第一次运行越狱测试时，创建符号链接失败了：

```
symlink: この操作には管理者特権が必要です。
```

Windows 上创建符号链接需要管理员权限（或者打开"开发人员模式"）。但 Windows 还有一种更老的目录链接叫 **junction**（`mklink /J`），**不需要任何权限**。.NET 的 `LinkTarget` 两种都认得。

所以测试先尝试符号链接，失败就用 junction：

```csharp
using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { ... })!;
```

我确认了测试是真的在测（而不是提前返回）：junction 创建成功，`ResolveLinksLenient` 把 `jail\escape\pwned.txt` 解析成了 `out\pwned.txt`。

这也说明了：**普通用户就能在 Windows 上创建 junction**，链接越狱不是理论问题。

### 4.3 大小写：Windows 的绕过

Go 版本的路径比较是逐字节的：

```go
strings.HasPrefix(path, prefix+string(filepath.Separator))
```

在 Linux 上没问题。但 Windows 的 NTFS（以及 macOS 的 APFS）默认**不区分大小写**：`secrets\key.pem` 和 `SECRETS\key.pem` 是同一个文件。

如果按字节比较，`DenyPaths = ["secrets"]` 拦得住 `secrets/key.pem`，却拦不住 `SECRETS/key.pem`，读的是同一个文件。`.git` 保护同理：写 `.GIT/config` 就绕过去了。

```csharp
internal static readonly StringComparison PathComparison =
    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
```

实验 2 把它改回 `Ordinal`，`PathRulesFollowFileSystemCase` 失败。

**一份在 Linux 上安全的代码，原样搬到 Windows 上就不安全了。** 安全检查要和它保护的东西（这里是文件系统）用同样的规则看世界。

### 4.4 末尾的点

Windows 还有一个怪癖：路径段末尾的点和空格会被**悄悄去掉**。`.git.\config` 打开的就是 `.git\config`。

好在 `Path.GetFullPath` 会做同样的规范化，我验证了：`jail\.git.\config` 经过 `GetFullPath` 变成了 `jail\.git\config`。所以只要**先规范化、再检查**，这个怪癖就不是问题。测试 `TrailingDotsDoNotHideGit` 守住这一点。

这引出一条通用原则：**检查的对象，必须和实际使用的对象是同一个东西。** 检查字面路径、使用规范化后的路径，中间的差异就是漏洞。

## 5. shell 命令的风险分类

### 5.1 为什么不能用正则

最直观的做法是用正则找 `rm`：

| 命令 | 正则 `\brm\b` | 实际 |
|------|--------------|------|
| `rm -rf build` | 找到 ✓ | 危险 |
| `echo "rm is dangerous"` | 找到 ✗ | 安全（只是字符串） |
| `ls \| xargs echo` | 没找到 ✓ | 安全 |
| `cat a \| rm b` | 找到 ✓ | 危险 |
| `echo $(rm x)` | 找到 ✓ | 危险（命令替换会执行） |
| `ls # rm -rf /` | 找到 ✗ | 安全（注释） |
| `cat <<EOF`（正文里有一行 rm） | 找到 ✗ | 安全（here-document 是数据） |

正则不懂"哪个词是命令"。要知道这一点，必须**理解 shell 语法**。pigo 用了第三方库 `mvdan.cc/sh`，一个完整的 bash 解析器。

### 5.2 .NET 没有这样的库

找了一圈，.NET 生态里没有成熟的 bash 解析库。所以 pi-net 自己写了一个：`ShellCommands.Parser`，大约 500 行。

它不建语法树，只做一件事：**一边读，一边记住"下一个词是不是在命令位置"**。

```text
ls -la | grep foo && rm x; echo $(cat y)
^命令  参数 ^命令 参数  ^命令 ^命令 参数   ^命令(在 $(...) 里)
```

规则：

| 遇到 | 之后 |
|------|------|
| 开头、`\|`、`\|\|`、`&&`、`;`、`&`、换行、`(` | 下一个词是命令 |
| 命令词本身 | 后面的词都是参数 |
| `FOO=bar` | 赋值，还在等命令（`FOO=1 rm x` 的命令是 `rm`） |
| `if` `then` `do` `while` `!` `time` … | 关键字，还在等命令 |
| `> file`、`2>&1` | 重定向，吃掉一个目标词 |
| `$(...)`、`` `...` ``、`<(...)` | **递归**解析里面的命令 |
| `<<EOF` | 下一个换行之后到 `EOF` 为止是数据，跳过 |
| `'...'`、`"..."` | 引号里的内容属于同一个词 |

测试 `ShellNames` 有 29 组用例，覆盖上表的每一种情况。

### 5.3 看不懂就当作危险

这是整个解析器最重要的设计：**任何看不懂的东西，都不要猜，直接报"解析失败"**。解析失败的命令被归为 `Risky`（需要人工批准），永远不会被当作安全。

哪些情况会解析失败：

| 输入 | 原因 |
|------|------|
| `echo 'x` | 引号没闭合 |
| `echo $(ls` | 命令替换没闭合 |
| `(ls` 或 `ls)` | 括号不配对 |
| `ls >` | 重定向没有目标 |
| `cat <<EOF`（没有结束行） | here-document 没结束 |
| `cat <<EOF` + 正文里有 `$(rm x)` | 不加引号的 here-document 里的 `$(...)` **会执行**；与其去解析，不如直接当作危险 |
| `case $x in a) rm;; esac` | `case` 的 `)` 用法太特殊，这个解析器没有实现 |

对比一下：一个"尽量猜"的解析器遇到 `case` 可能会漏掉里面的 `rm`，然后放行。一个"看不懂就拒绝"的解析器最多是让用户多点一次"批准"。**在安全代码里，误报（多拦了）的代价远小于漏报（放过了）。**

### 5.4 递归与栈溢出

`$(...)` 里可以再套 `$(...)`，解析器用递归处理。那如果有人构造 `$($($($(...` 套一万层呢？

我做了实验 5：去掉深度限制，测试 `DeepNestingFailsClosedWithoutCrashing` 构造一万层嵌套：

```
アクティブなテストの実行が中止されました。理由: テストのホスト プロセスがクラッシュしました : Stack overflow.
成功!   -失敗:     0、合格:    87、スキップ:     0、合計:    87
```

整个测试进程**崩溃**了。在 .NET 里，`StackOverflowException` **无法被 catch**，进程直接终止。放在 Agent 里，就是一条恶意命令让整个 Agent 崩溃。

更狡猾的是第二行：汇总写着"成功! 合格 87"。可这个测试类有 98 个测试，有 11 个根本没跑。**只看汇总行的"成功"，会被骗。**

修法很简单：

```csharp
private const int MaxDepth = 64;
...
if (depth > MaxDepth)
    throw new ShellSyntaxException("nesting too deep");
```

真实命令不会嵌套 64 层；超过了就当作解析失败。

### 5.5 Windows：`RM` 和 `rm.exe`

pigo 只取路径的最后一段（`/bin/rm` → `rm`），然后查表。在 Git Bash 里我验证了：

```bash
$ RM --version
rm (GNU coreutils) 8.32
$ rm.exe --version
rm (GNU coreutils) 8.32
```

两个都是 rm。Windows 的文件系统不区分大小写，`.exe` 后缀可以省略也可以写上。如果只按 pigo 的方式查表，`RM -rf x` 和 `rm.exe -rf x` 都被判为**安全**。

```csharp
internal static string NormalizeName(string word)
{
    var name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        name = name[..^4];
    return name.ToLowerInvariant();
}
```

实验 3 去掉 `.exe` 和小写处理，三个用例从 `Dangerous` 变成 `Safe`。

一个插曲：我最初写的测试用例是 `C:\msys64\usr\bin\rm.exe x`（不加引号），测试失败了，解析器说它是安全的。我以为是解析器的 bug，仔细一想，**解析器是对的**：bash 里不加引号的 `\` 是转义符，这条命令在 bash 看来是 `C:msys64usrbinrm.exe x`，根本不会执行 rm。正确的测试用例要加单引号：`'C:\msys64\usr\bin\rm.exe' x`。**测试失败时，先想清楚是代码错了还是测试错了。**

## 6. 密钥脱敏

### 6.1 两种检测方式

**已知的值**：启动时把环境变量、配置文件里的 key 注册进去，出现在输出里就替换。

```csharp
var secrets = new SecretRegistry();
secrets.Register("OPENAI_API_KEY", Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "");
```

短于 6 个字符的值会被忽略：如果某个环境变量的值是 `1`，把输出里所有的 `1` 都替换掉，结果就没法看了。

**已知的形状**：8 种常见 key 的格式，例如：

| 标签 | 形状 |
|------|------|
| `anthropic-key` | `sk-ant-` + 至少 20 个字符 |
| `openai-key` | `sk-` 或 `sk-proj-` + 至少 20 个字符 |
| `aws-access-key` | `AKIA` + 16 个大写字母或数字 |
| `github-token` | `ghp_`、`gho_` 等 + 至少 20 个字符 |
| `private-key-block` | `-----BEGIN ... PRIVATE KEY-----` |

每个模式都是"独特的前缀 + 限定的字符集 + 最小长度"，这叫**精度优先**：宁可漏掉一些不常见的格式，也不要把普通文字误当成 key。测试 `ProseIsLeftAlone` 验证 "The skeleton key opens AKIA doors" 这样的句子不会被改动。

替换后的标记只包含**标签**，绝不包含值：`[REDACTED:OPENAI_API_KEY]`。

### 6.2 最长的先替换，而且排序要稳定

两个匹配有包含关系时（`secretpart` 和 `secretpartlonger`），如果先替换短的，长的就只剩下 `[REDACTED:short]longer`，"longer" 漏了出来。所以按长度从长到短替换。

`sk-ant-...` 同时匹配 anthropic 和 openai 两个模式，长度相同。pigo 用 `sort.SliceStable`（**稳定**排序：相等的元素保持原来的顺序），而 anthropic 的模式排在前面，所以标签是更具体的 `anthropic-key`。

C# 里要注意：

```csharp
foreach (var (value, label) in found.OrderByDescending(f => f.Value.Length))
```

LINQ 的 `OrderBy`/`OrderByDescending` 保证稳定；而 `List<T>.Sort` **不保证**稳定。如果顺手写成 `found.Sort((a, b) => b.Value.Length - a.Value.Length)`，等长元素的顺序可能被打乱（对很短的列表，它内部碰巧用的是插入排序，结果可能是稳定的，所以这种 bug 往往要数据量大了才出现）。

### 6.3 错误结果也要脱敏

我确认了执行器的流程：工具抛异常时，错误消息变成一个 `IsError` 结果，**同样经过 `AfterToolCall`**。这很重要，因为 bash 退出码非 0 时，输出就放在异常消息里（第 15 篇）。

集成测试 `WiredIntoExecutorScrubsResultsAndErrors` 让一个工具抛出带密码的异常，验证模型看到的是：

```text
tool "echo" failed: connect failed for [REDACTED:DB_PASSWORD]
```

## 7. 接入执行器

```csharp
var gate = new SandboxGate
{
    Policy = new SandboxPolicy { Root = workspace },
    Secrets = secrets,
    Classify = call => call.Name switch
    {
        "bash" => new SandboxRequest { Kind = AccessKind.Exec, Command = call.Arguments.GetProperty("command").GetString() ?? "" },
        "write" or "edit" => new SandboxRequest { Kind = AccessKind.Write, Path = call.Arguments.GetProperty("path").GetString() ?? "" },
        _ => null,   // 不检查
    },
    PromptApprover = async (call, request, ct) => await AskUserAsync($"允许执行 {request.Command} 吗？", ct),
};
var config = new ToolExecutorConfig
{
    Registry = registry,
    BeforeToolCall = gate.BeforeToolCallAsync,
    AfterToolCall = gate.AfterToolCallAsync,
};
```

`gate.BeforeToolCallAsync` 不加括号，是**方法组转换**：把一个实例方法当作委托赋值，编译器检查签名是否和 `BeforeToolCallFunc` 匹配。

`Classify` 把工具调用翻译成沙箱请求。pigo 没有提供默认的翻译（笔记里列为 Open Question），因为沙箱层不应该知道具体有哪些工具。上面是一个示例。

### 7.1 询问用户

`Prompt` 的意思是"需要人来决定"。`PromptApprover` 是**异步**的（`ValueTask<bool>`），因为要等用户点按钮。Go 版本是同步函数，Go 里阻塞一个 goroutine 等待没有代价；C# 里同步等待会占住一个线程池线程。

两个 fail-closed 规则：

1. **没有设置 `PromptApprover`**：`Prompt` 当作拒绝。没人能批准，就不执行。
2. **`PromptApprover` 抛异常**：也当作拒绝。

第二条是 C# 版本特有的。我查看了执行器的代码：它**不捕获** `BeforeToolCall` 抛出的异常。如果审批界面出错（比如窗口被关掉），异常会一路传上去，让整个 Agent 循环崩溃。实验 4 去掉 `catch`，`FailingApproverBlocks` 失败。

## 8. 这个沙箱挡不住什么

### 8.1 设计上的局限

按命令名分类，只看每条简单命令的**第一个词**：

| 命令 | 结果 | 实际 |
|------|------|------|
| `bash -c 'rm -rf /'` | **Allow** | 删除一切 |
| `python -c "import shutil; shutil.rmtree('/')"` | Allow | 删除一切 |
| `find . -delete` | Allow | 删除当前目录 |
| `ls \| xargs rm` | Allow（`xargs` 是命令，`rm` 是参数） | 删除 |

这四条我都用 `Evaluate` 实际跑过，结果全是 `Allow`。名单式的分类永远补不完。这再次说明：**它防手滑，不防攻击。**

### 8.2 pigo 的逻辑 bug（下一篇 17.1 修复）

忠实移植 pigo 后，我写了一个临时测试，确认下面几个问题**在当前代码里真实存在**：

| 情况 | 结果 | 问题 |
|------|------|------|
| 允许清单 `["ls"]` + `ls "oops; rm -rf /`（引号没闭合） | **Allow** | 解析失败返回空列表，"列表里每个命令都在清单里"对空列表成立 |
| 允许清单 `["ls"]` + `$x -rf /` | **Allow** | 同上，动态命令名被跳过 |
| 默认策略 + `x=rm; $x -rf /` | **Allow** | 动态命令名被跳过，当作没有命令 |
| 注册 `abcdef123` 和 `123ghi456`，文本 `abcdef123ghi456` | `abcdef[REDACTED:B]` | **漏出了半个密钥** |

第一个是典型的 fail-open：pigo 的代码处处强调"绝不 fail-open"，却在允许清单这条路径上漏了。原因是 Go 里 `for` 循环遍历 `nil` 切片不报错、执行零次，代码就直接走到了 `return DecisionAllow`。

C# 里同样的陷阱是 LINQ 的 `All`：**空集合的 `All(...)` 永远返回 `true`**（数学上叫"空真"）。

```csharp
names.All(n => AllowCommands.Contains(n, ...))   // names 为空 → true → Allow
```

还有一个无法在这台机器上测试的问题：**悬空的文件符号链接**。链接的目标不存在时，`File.Exists` 返回 false，链接被当成"还不存在的普通文件"，判定在工作区内；可真正写入时，系统会跟随链接，在工作区外创建文件。这台机器没有创建符号链接的权限，17.1 会写好测试，在有权限的环境里运行。

### 8.3 还没覆盖的输出

- **流式的部分结果**：bash 的 `onUpdate` 快照（第 15 篇）经过 `ToolExecutionUpdateEvent` 直接发给 UI，**不经过** `AfterToolCall`，没有脱敏。
- **结果的 `Details`**：只脱敏 `Content`。edit 工具的 `Details` 里有完整的 diff，如果改的是 `.env` 文件，diff 里就有密钥。`Details` 不发给模型，但会到 UI 和日志里。

## 9. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 安全的默认值 | 枚举 `iota` 让 Deny = 0 | 枚举 `Deny = 0`，`default(T)` 就是 Deny |
| 结构体默认值 | 零值全是 false，需要 `NewPolicy()` | 属性初始值 `= true`；`record` + `with` |
| shell 解析 | `mvdan.cc/sh/v3` | 自己写的递归下降解析器 |
| 解析所有链接 | `filepath.EvalSymlinks` | 逐段 `LinkTarget` / `ResolveLinkTarget` |
| 路径比较 | 逐字节 | Windows/macOS 上 `OrdinalIgnoreCase` |
| 稳定排序 | `sort.SliceStable` | `OrderBy`（`List.Sort` 不稳定） |
| 返回值 + 是否存在 | `(Request, bool)` | 可空引用 `SandboxRequest?` |
| 遍历空集合 | `for` 遍历 nil 执行零次 | `All()` 对空集合返回 true（同一个陷阱） |
| 栈溢出 | goroutine 栈会自动增长，深递归通常不崩溃 | `StackOverflowException` 无法捕获，进程终止 |

最后一行值得多说一句：Go 的 goroutine 栈从很小开始、按需增长（默认上限 1 GB），一万层递归通常没事；.NET 线程的栈大小固定（通常 1 MB），超了直接崩溃。所以**同样的递归代码，在 C# 里需要深度限制**。

## 10. 测试

```bash
dotnet test
```

应该看到 331 个测试全部通过（第 16 篇的 233 个 + 本篇 98 个）。

移植自 pigo 的 31 个测试分布在 `SandboxTests` 和 `SandboxGateTests` 里，名字与 pigo 对应（去掉 `Test` 前缀）。主要的新增：

| 测试 | 验证什么 |
|------|---------|
| `ShellNames`（29 组） | 解析器在各种语法下找出的命令 |
| `ShellUnparseable`（10 组） | 应该解析失败的输入 |
| `DeepNestingFailsClosedWithoutCrashing` | 一万层嵌套不崩溃 |
| `CommandNameVariantsStillClassify` | `RM`、`rm.exe`、Windows 路径 |
| `PathRulesFollowFileSystemCase` | Windows 上换大小写绕不过规则 |
| `TrailingDotsDoNotHideGit` | `.git.` 也是 `.git` |
| `PrefixComparesWholeSegments` | `/a/bc` 不在 `/a/b` 下 |
| `DefaultsAreSafe` | 默认值就是安全的 |
| `FailingApproverBlocks` | 审批出错当作拒绝 |
| `ApproverSeesTheRequest` | 审批函数拿到请求内容 |
| `ScrubMorePatterns`（5 组） | 其余 5 种 key 格式 |
| `AnthropicLabelWinsTheTie` | 等长时标签更具体 |
| `ProseIsLeftAlone` | 普通文字不被误伤 |
| `WiredIntoExecutorBlocksWithoutRunning` | 接入执行器后，被拒绝的工具没有执行 |
| `WiredIntoExecutorScrubsResultsAndErrors` | 正常结果和错误结果都被脱敏 |

## 11. 动手实验

> 实验 5 会让测试进程崩溃，用 `timeout 150 dotnet test ...` 运行。

**实验 1：不解析链接。** 把 `ResolveLinksLenient` 改成直接返回原路径，看 `EvaluateWriteLinkEscape`。

**实验 2：大小写。** 把 `PathComparison` 改成 `StringComparison.Ordinal`，看 `PathRulesFollowFileSystemCase`。

**实验 3：命令名。** 让 `NormalizeName` 只取最后一段，不去 `.exe`、不转小写。

**实验 4：审批异常。** 去掉 `AskAsync` 里的 `catch`。

**实验 5：栈溢出。** 把深度上限改成 `int.MaxValue - 1`。注意看测试的汇总行。

**实验 6：亲手绕过。** 写一个临时测试，用默认策略评估 `bash -c 'rm -rf /'`、`find . -delete`、`x=rm; $x -rf /`。再试试你能想到的其他绕过方式。

**实验 7：junction。** 在 PowerShell 里运行 `cmd /c mklink /J test-link C:\Windows`，看看普通用户能不能创建，然后用 `(Get-Item test-link).Target` 查看目标。做完用 `cmd /c rmdir test-link` 删除（**不要**用 `Remove-Item -Recurse`，它可能会进到链接里面删东西）。

## 12. 自测题

**Q1.** 为什么 `SandboxDecision.Deny` 的值要是 0？

<details><summary>参考答案</summary>

枚举的默认值是 0。忘了赋值、字段没初始化时，得到的就是 Deny。用类型系统的默认值让错误往"拒绝"的方向发生（fail-closed），而不是往"允许"的方向（fail-open）。

</details>

**Q2.** 为什么判断写入边界之前要先解析链接？.NET 为什么要逐段解析？

<details><summary>参考答案</summary>

工作区里的链接可能指向外面，字面路径在工作区内，实际写入在工作区外。.NET 的 ResolveLinkTarget 只解析最后一段，而链接可能出现在路径中间（`escape/pwned.txt` 中的 `escape`），所以要逐段检查。写入目标可能还不存在，遇到不存在的部分就把剩下的原样拼回。

</details>

**Q3.** 一份在 Linux 上安全的路径检查，为什么搬到 Windows 上就不安全了？举两个例子。

<details><summary>参考答案</summary>

NTFS 不区分大小写，逐字节比较时 `SECRETS/key.pem` 能绕过 `DenyPaths = ["secrets"]`，`.GIT/config` 能绕过 .git 保护。Windows 还会去掉路径段末尾的点，`.git.` 就是 `.git`；需要先 GetFullPath 规范化再检查。命令名同理：`RM`、`rm.exe` 在 Git Bash 里都是 rm。

</details>

**Q4.** 为什么不能用正则判断命令里有没有 `rm`？解析器遇到看不懂的语法时怎么办，为什么？

<details><summary>参考答案</summary>

正则不知道哪个词是命令：`echo "rm"`、注释、here-document 正文会误报，命令替换、管道需要结构化理解。解析器遇到看不懂的语法直接报解析失败，命令被归为 Risky（需要批准），永远不会被当作安全。误报只是让用户多点一次批准，漏报可能删掉文件。

</details>

**Q5.** 为什么 C# 版的解析器需要深度限制，Go 版不需要？

<details><summary>参考答案</summary>

.NET 线程栈大小固定（通常 1 MB），深递归会栈溢出，而 StackOverflowException 无法捕获，进程直接终止，一条恶意命令就能让 Agent 崩溃。Go 的 goroutine 栈会按需增长，同样的深度通常没事。实验中一万层嵌套让测试进程崩溃。

</details>

**Q6.** 为什么脱敏要"最长的先替换"？为什么要用稳定排序？

<details><summary>参考答案</summary>

一个匹配包含另一个时，先替换短的会让长的剩下一部分没被替换，漏出密钥的一段。等长的匹配（`sk-ant-...` 同时匹配 anthropic 和 openai 两个模式）要按模式列表的顺序处理，才能得到更具体的标签，这需要稳定排序。LINQ 的 OrderBy 稳定，List.Sort 不保证。

</details>

**Q7.** 允许清单是 `["ls"]`，为什么 `ls "oops; rm -rf /` 会被放行？

<details><summary>参考答案</summary>

引号没闭合，解析失败，命令名列表为空。"列表里每个命令都在清单里"对空列表永远成立（Go 的 for 遍历 nil 执行零次；C# 的 All 对空集合返回 true），于是走到 Allow。这是 fail-open bug，17.1 修复。

</details>

**Q8.** 这个沙箱能防住提示注入攻击吗？

<details><summary>参考答案</summary>

不能完全防住。它是进程内的检查，按命令名分类，`bash -c 'rm -rf /'`、`python -c ...`、`find . -delete` 都会被判为安全。它能防住常见的手滑，但刻意构造的命令可以绕过。真正的隔离需要操作系统层面的机制（容器、虚拟机等）。

</details>

## 13. 掌握标准

- [ ] 能解释 fail-closed，并在本篇代码里找出至少 5 处体现
- [ ] 能解释读全部、写受限的规则，以及链接越狱和逐段解析
- [ ] 能说出 Windows 上的三种绕过（大小写、末尾的点、命令名）以及对应的修法
- [ ] 能解释 shell 解析器的"命令位置"思路，以及"看不懂就当作危险"
- [ ] 能解释脱敏的两种检测方式、最长优先和稳定排序
- [ ] 能说出这个沙箱挡不住什么
- [ ] 完成实验 1、2、5、6
- [ ] 自测题至少答对 6 道

## 14. 下一站预告

下一步是 **17.1**：修复第 8.2 节列出的 pigo 逻辑 bug：

- 解析失败和动态命令名不再被允许清单放行
- 动态命令名（`$x`）归为 Risky
- 脱敏改成在原文上找出所有匹配区间、合并重叠区间后一次替换
- 悬空的符号链接按链接处理
