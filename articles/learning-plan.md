# pi-net 学习计划

目标：跟着 pigo 的 376 个提交，用 C#（.NET 10 LTS）一比一复刻 pi Agent。复刻完成后，你能从零讲清楚一个编码 Agent 的每一层：Agent 循环、工具、Provider、会话、上下文压缩，以及扩展机制。

## 一、每个提交的学习流程

> **第 52 篇起改变做法**：不再一个提交一篇，而是把相关的功能集中移植。分组和顺序见[移植路线图](roadmap.md)。下面的阶段表里，第 52 个提交以后的部分以路线图为准。

每个 pigo 提交对应 pi-net 的一个提交和一篇文章。按下面 6 步走：

| 步骤 | 做什么 | 产出 |
|------|--------|------|
| 1. 看原版 | `git -C C:/github/pigo show <hash>`，先读提交信息，再读 diff | 用自己的话写一句"这个提交解决了什么问题" |
| 2. 读文章 | 读 `articles/NNNN-*.md` | 标出不懂的地方 |
| 3. 读 C# 代码 | 对照文章读 pi-net 的改动：`git show` 当前提交 | 能指出 Go 和 C# 实现不同的地方 |
| 4. 动手 | 完成文章里的实验或练习；最好合上文章，自己重写一遍核心类 | 能跑通的代码 |
| 5. 自测 | 先做文章末尾的自测题，再让 Claude 提问 | 回答记录 |
| 6. 对照掌握标准 | 逐条打勾，没打勾的回到第 3 步 | 进入下一个提交 |

和 Claude 的配合方式：

- **"开始第 N 篇"**：Claude 复刻 pigo 第 N 个提交、写文章。
- **"考我第 N 篇"**：Claude 出 3～5 道题（概念题 + 读代码题 + 改代码题），逐题批改。
- **"我卡在 X"**：Claude 只给提示，不直接给答案，除非你要求。
- 答错的知识点记进下面的"薄弱点清单"，后面的提考查会回头复习。

## 二、阶段划分

提交编号就是 pigo `git log --reverse` 的序号。"建议节奏"按每天 1～1.5 小时估算，可以按自己的时间调整。

| 阶段 | 提交 | 主题 | 核心 .NET 知识 | 建议节奏 |
|------|------|------|----------------|----------|
| 0 起步 | 1 | 仓库骨架 | git、.gitignore、SDK | 0.5 天 |
| 1 Agent 核心抽象 | 2～5, 7 | EventStream、工具注册表与 JSON Schema、流式回填、工具三阶段执行、并行/串行批处理 | `record`、`System.Text.Json` 多态、`Channel<T>`、`IAsyncEnumerable`、`CancellationToken`、`Task.WhenAll`、xUnit | 每个提交 2 天 |
| 2 Provider 层 | 6, 8～11, 19～22 | 统一 Provider 接口、SSE 传输与重试、thinking 归一化、模型注册表、API Key/OAuth、Anthropic/OpenAI/Gemini 解码器 | `HttpClient`、`IHttpClientFactory`、SSE 流解析、Polly 式重试、超时看门狗 | 每个提交 2 天 |
| 3 内置工具 | 12～17 | read / write / edit / bash / grep·find·ls / 沙箱与密钥脱敏 | `System.IO`、`Process`、diff 算法、`.gitignore` 匹配、正则 | 每个提交 1.5 天 |
| 4 跑起来 | 18, 23～29 | 两层 Agent 循环、faux provider 集成测试、CLI 无头模式、系统提示词、分层配置、TUI、会话持久化、子 Agent | `System.CommandLine`、`Microsoft.Extensions.Configuration`、Spectre.Console、JSONL | 每个提交 2 天 |
| **里程碑 A** | — | **pi-net 能在命令行里读写文件、调用大模型完成一个小任务** | — | 复盘 1 天 |
| 5 分层重构 | 30～36 | 拆包、消除循环依赖 | 多项目解决方案、`internal`/`InternalsVisibleTo`、依赖方向 | 每个提交 1 天 |
| 6 交互体验 | 37～60 | 主题、CJK 输入、滚动、Markdown 渲染、斜杠命令、REPL | 终端渲染、宽字符 | 每个提交 0.5～1 天 |
| 7 高级能力 | 61～92 | JSON-RPC、上下文压缩、会话树、图像输入、todo/webfetch、插件、项目信任、包管理 | `StreamJsonRpc` 思路、token 估算、子进程通信 | 每个提交 1～2 天 |
| **里程碑 B** | — | **会话可续跑、可压缩、可扩展** | — | 复盘 1 天 |
| 8 工程化 | 93～300 | Provider 注册表、harness 工程、Hooks、prompt 模板、CLI 重构、全屏 TUI、远程控制、子 Agent 编排、自更新 | 按提交展开 | 按提交展开 |
| 9 记忆与扩展 | 301～376 | 持久记忆（SQLite FTS5）、dream 整理、Responses API、SDK 包、各种新 provider | `Microsoft.Data.Sqlite`、BM25 | 按提交展开 |

### 两类提交

- **复刻提交**：严格对应 pigo 的某一个提交，pigo 做了什么就做什么，不提前实现后面的功能。文章编号与 pigo 的提交序号一致（第 N 篇）。
- **.NET 专属提交**：修 bug、优化代码、升级 .NET 版本等，不需要和 pigo 一致，按 pi-net 自己的节奏做。文章编号挂在最近一篇复刻文章后面（如第 2.1 篇），同样有实验和自测题。

### 关于纯文档 / 网站 / 电子书提交

pigo 有不少提交只改文档（如 112～135 写电子书，314～329 建网站）。为保持一比一：

- 纯文档提交：pi-net 做对应的文档改动，文章写成"短篇"，只讲它为什么重要；
- 发布、CI 类提交（94～96：goreleaser、GitHub Action、安装脚本）：换成 .NET 的等价物（`dotnet publish`、GitHub Actions、安装脚本）。

## 三、Go → C# 概念速查（随学习持续补充）

| Go | C# / .NET | 首次出现 |
|----|-----------|---------|
| `go.mod` | `.sln` + `.csproj` | 第 2 篇 |
| sealed interface | `abstract record` + `sealed record` | 第 2 篇 |
| `UnmarshalJSON` 判别式分派 | 自定义 `JsonConverter`（第 2 篇）→ `[JsonPolymorphic]` + `AgentJson.Options`（第 2.1 篇） | 第 2 篇 |
| `chan T` / `range ch` | `Channel<T>` / `await foreach` | 第 2 篇 |
| `context.Context` | `CancellationToken` | 第 2 篇 |
| `sync.Once` | `Interlocked` / `Lazy<T>` | 第 2 篇 |
| goroutine + `sync.WaitGroup` | `Task.Run` + `Task.WhenAll` | 第 7 篇 |
| `error` 返回值 | 异常 或 `Result<T>` 风格 | 第 6 篇 |
| `os/exec` | `System.Diagnostics.Process` | 第 15 篇 |
| `go test` + table-driven | xUnit `[Theory]` + `[InlineData]` | 第 2 篇 |
| `go.mod` 的 `require` | csproj 的 `<PackageReference>` | 第 3 篇 |
| 返回 `(T, bool)` | `TryXxx(..., out T)` + `[NotNullWhen(true)]` | 第 3 篇 |
| `sync.RWMutex` | `System.Threading.Lock` + `lock`（临界区很短时） | 第 3 篇 |
| 切片（值类型的切片头） | `List<T>`（引用类型），交出去前用 `[.. list]` 复制 | 第 4 篇 |
| 小写函数 + 同包测试 | `internal` + `InternalsVisibleTo` | 第 4 篇 |
| 闭包 `f := func(){}` | 本地函数 | 第 4 篇 |
| `error` 返回值 + `panic`/`recover` | 异常（失败的 Task 与同步抛出都要在 `try` 内 `await`） | 第 5 篇 |
| 多返回值 `a, b := f()` | 命名元组 + 解构 `var (a, b) = f()` | 第 5 篇 |
| 测试里 `t.Fatal` | 无等价物；被测代码吞异常时改用计数器断言 | 第 5 篇 |
| 结构体零值（无必填） | `required` + `init` | 第 6 篇 |
| tag `omitempty` / `json:"-"` | `JsonIgnore(Condition = WhenWritingDefault)` / `[JsonIgnore]` | 第 6 篇 |
| 包级辅助函数 | C# 14 扩展块 `extension(T x) { ... }` | 第 6 篇 |
| `go func(){}()` | `Task.Run(() => ...)`（async 方法在首个 await 前是同步执行的） | 第 7 篇 |
| `sync.WaitGroup` + 按下标回填 | `Task.WhenAll`（返回数组自带顺序） | 第 7 篇 |
| 结构体内嵌 | 组合（持有属性） | 第 7 篇 |
| `client.Do`（收到头即返回） | `SendAsync(req, ResponseHeadersRead, ct)`（必须显式指定） | 第 8 篇 |
| `select` + `time.Timer` 看门狗 | `CancellationTokenSource(timeout)` + `CancelAfter` + linked token | 第 8 篇 |
| `httptest.NewServer` | 自定义 `HttpMessageHandler` | 第 8 篇 |
| 字符串枚举 + 排序表 | `enum`（声明顺序即大小，属于隐含约定） | 第 9 篇 |
| 包级只读 map | `FrozenDictionary` | 第 9 篇 |
| `sync.RWMutex` | `System.Threading.Lock`（临界区很短时不需要读写分离） | 第 10 篇 |
| `fmt.Errorf("...: %w", err)` | `new XxxException("...", inner)` 保留 InnerException | 第 10 篇 |
| 字符串 `<` 比较（按字节） | `StringComparer.Ordinal` | 第 10 篇 |
| `Now func() time.Time`（可注入时间） | `TimeProvider` | 第 11 篇 |
| 持锁期间做阻塞调用的 `sync.Mutex` | `SemaphoreSlim` + `WaitAsync`（`lock` 里不能 await） | 第 11 篇 |
| `t.Setenv` | 注入 `Func<string, string?>`，不碰真实环境 | 第 11 篇 |
| `os.IsNotExist(err)` | `FileNotFoundException` 和 `DirectoryNotFoundException` | 第 11 篇 |
| `filepath.Rel`（不同盘符返回错误） | `Path.GetRelativePath`（不同盘符原样返回，要加 `IsPathRooted`） | 第 12 篇 |
| `os.Open`（不加锁） | `FileStream` + `FileShare.ReadWrite \| FileShare.Delete` | 第 12 篇 |
| 字符串按字节切（可能切开多字节字符） | 按 UTF-16 `char` 切（可能切开代理对） | 第 12 篇 |
| `t.TempDir()` | 测试类构造函数创建、`Dispose` 删除 | 第 12 篇 |
| `os.MkdirAll` | `Directory.CreateDirectory` | 第 13 篇 |
| `len(s)`（UTF-8 字节数） | `Encoding.GetBytes(s).Length`（`s.Length` 是 char 数） | 第 13 篇 |
| 写文件默认无 BOM | `new UTF8Encoding(false)`；`Encoding.UTF8` 带 BOM | 第 13 篇 |
| `map[string]any` 作为 Details | 强类型 record + `JsonPropertyName` | 第 13 篇 |
| `string(data)`（字节直接当字符串） | 严格 UTF-8 解码（`throwOnInvalidBytes: true`）+ 自己处理 BOM | 第 14 篇 |
| `strings.Count` | 手写 `IndexOf` 循环（`Ordinal`，不重叠） | 第 14 篇 |
| `[][]int` | `int[,]` 矩形数组 | 第 14 篇 |
| 切片 `a[i:j]`（不复制） | `a.AsSpan(i, j - i)`（`a[i..j]` 会复制） | 第 14.1 篇 |
| `exec.CommandContext(ctx, sh, "-c", cmd)` | `Process` + `ProcessStartInfo.ArgumentList` | 第 15 篇 |
| `CommandContext` 杀直接子进程 | `Kill(entireProcessTree: true)`（MSYS 孤儿会漏掉，见 15.1） | 第 15 篇 |
| `cmd.Stdout = io.Writer` | 读 `BaseStream` + 每个流一个 `Decoder` | 第 15 篇 |
| `(result, error)` 带额外数据 | 自定义异常（如 `BashCommandException.ExitCode`） | 第 15 篇 |
| `SysProcAttr{Setpgid}` + 杀进程组 | Windows Job Object（`CreateJobObjectW` / `TerminateJobObject`） | 第 15.1 篇 |
| `copy(msgs, main.Messages)`（复制切片） | `[.. context.Messages]`（消息是 `record`，不会改变） | 第 79 篇 |
| `time.ParseInLocation` 和 `time.LoadLocation` | `DateTime.TryParseExact` + `TimeZoneInfo.IsInvalidTime` / `IsAmbiguousTime` | 第 79 篇 |
| `for _, r := range s`（按字符遍历） | `text.EnumerateRunes()`（`char` 只有半个 emoji） | 第 80 篇 |
| `os.WriteFile` + `os.Rename` | `File.WriteAllText` + `File.Move(…, overwrite: true)` | 第 80 篇 |
| `go func()` + channel，界面以后再显示 | `Task.Run` + `Wait(100 毫秒)` + `ContinueWith` | 第 81 篇 |
| `exec.LookPath` | 自己在 `PATH` 里找（`Process.Start` 也找当前文件夹） | 第 82 篇 |
| `select` 等两个 channel，先到先用 | `Task.WhenAny` | 第 82 篇 |
| `WithModel(…)` 一类的 option 函数 | 一个有 `init` 属性的对象 | 第 83 篇 |
| `internal/` 文件夹，外面不能引用 | NuGet 包的 `ref/` 只放公开的 dll | 第 83 篇 |
| 手写 `json.RawMessage` 的 schema | `JsonSchemaExporter` 从函数的参数生成 | 第 83 篇 |
| 回调 `func(Event)` | `IAsyncEnumerable<T>`，`break` 会运行 `finally` | 第 83 篇 |
| cgo / `syscall` 调系统 API | P/Invoke：`[LibraryImport]` + `SafeHandle` | 第 15.1 篇 |
| `exec.Cmd.WaitDelay` | `Task.WhenAny(pumps, Task.Delay(WaitDelay))` | 第 15.1 篇 |
| `regexp`（RE2，线性时间） | `Regex` + `RegexOptions.NonBacktracking`（默认引擎会回溯，有 ReDoS 风险） | 第 16 篇 |
| `filepath.Match` | 自己写的 `Glob.TryCompile`（编译成锚定的 Regex） | 第 16 篇 |
| `filepath.WalkDir`（有序） | 递归迭代器 + `Array.Sort(..., CompareOrdinal)` | 第 16 篇 |
| `filepath.Rel`（Windows 上是 `\`） | `Path.GetRelativePath(...).Replace('\\', '/')` | 第 16 篇 |
| `mvdan.cc/sh/v3` 解析 shell | 自己写的递归下降解析器（`ShellCommands`），看不懂就当作危险 | 第 17 篇 |
| `filepath.EvalSymlinks` | 逐段 `LinkTarget` / `ResolveLinkTarget`（.NET 只解析最后一段） | 第 17 篇 |
| `sort.SliceStable` | `OrderBy`（`List.Sort` 不稳定） | 第 17 篇 |
| goroutine 栈自动增长 | 线程栈固定，深递归要加深度限制（`StackOverflowException` 无法捕获） | 第 17 篇 |
| `for` 遍历 nil 切片执行零次 | `All()` 对空集合为 true（空真）：安全判断要区分"没有"和"不知道" | 第 17.1 篇 |
| 指针共享一个 bool | `StrongBox<bool>`（引用类型的盒子） | 第 17.1 篇 |
| 结构体按值传参（隐式复制） | class 按引用共享，需要时 `MemberwiseClone` 浅拷贝 | 第 18 篇 |
| goroutine 里 panic 让进程崩溃 | `Task.Run` 里的异常没人 await 就消失，fire-and-forget 必须自己 catch | 第 18 篇 |
| 哨兵错误 `err == ErrX` | 异常类型 `catch (XException)` | 第 18 篇 |
| 每次 emit 后 `if err != nil { finish() }` | `OperationCanceledException` + 外层统一捕获 | 第 18 篇 |
| 切片 `msgs[start:]` 记录新增 | 单独列表记录（位置 vs 身份）；`ReferenceEquals` 比较身份，record 的 `==` 比较值 | 第 18.1 篇 |
| `json.RawMessage` 可装不完整 JSON | `JsonElement` 只能装合法 JSON：未完成时用 JSON 字符串，完成后解析一次；`JsonDocument` 要 `Clone()` | 第 19 篇 |
| `map` + 首见顺序 + `sort.Ints` | `SortedDictionary<int, T>` | 第 19 篇 |
| 结构体 tag `json:"stop_reason"` | `JsonNamingPolicy.SnakeCaseLower` | 第 19 篇 |
| JSON null → 零值，`range nil` 不出错 | 字段声明可空，遍历用 `?? []`；`!` 只压警告不做检查 | 第 20 篇 |
| 同一个包内的测试共享辅助函数 | internal 静态类（`SseFixtures`） | 第 20 篇 |
| `json.RawMessage` 字段透传 | `JsonElement` 属性（序列化器自动克隆）；camelCase 用 `JsonSerializerOptions.Web` | 第 21 篇 |
| 一个 struct 承载所有变体（字段形状冲突会 Unmarshal 失败） | 变体多时用 `JsonDocument` 按类型读取；`switch` 的 case guard（`_ when 条件`） | 第 21.1 篇 |
| `map[string]any` 拼 JSON；`bytes.NewReader(body)` 每次重建 | `JsonObject`/`JsonArray`；`byte[]` 共享、每次新建 `ByteArrayContent`（HttpContent 发送后被释放） | 第 22 篇 |
| `httptest.Server` capture server | 注入 `HttpClient` + 自定义 `HttpMessageHandler` 记录请求 | 第 22 篇 |
| 在 struct 副本上直接改钩子字段 | 非 record 的 class 不能用 `with`（CS8858），改为构造参数；`TaskCompletionSource` 观察后台工作是否收到取消 | 第 23 篇 |
| `os.Exit` 只在 `main` 里；库返回 `error` | 库抛异常，`Main` 返回 `int` 退出码；逻辑放进可注入 writer/环境的 `CliApp` | 第 24 篇 |
| `flag` 包 | 按 flag 规则手写解析；类名不要与命名空间同名（CS0234） | 第 24 篇 |
| `json.Marshal`（只转义 HTML 字符，map 按 key 排序） | `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`；`JsonObject` 按插入顺序 | 第 24 篇 |
| 录制真实响应做 golden 文件（`testdata/`） | `Fixtures/**/*.sse` + `CopyToOutputDirectory`；`.gitattributes` 里 `*.sse -text` 防止换行被改 | 第 24.1 篇 |
| `os.IsNotExist(err)` 区分"没有"和"读不了" | `catch (FileNotFoundException or DirectoryNotFoundException)` 跳过，其余包装重抛 | 第 25 篇 |
| `filepath.Clean` / `filepath.Dir` / `cur == root` | `Path.GetFullPath` + `TrimEndingDirectorySeparator` / `Path.GetDirectoryName`（根返回 null）/ 按平台忽略大小写 | 第 25 篇 |
| 指针字段 `*string` 表示"未设置" | 可空引用 `string?`；合并用 `layer.Model ?? model` | 第 26 篇 |
| `switch` 精确匹配字符串枚举 | 不用 `Enum.TryParse`（接受大小写变体和数字）；按 `ToWire()` 反查 | 第 26 篇 |
| `encoding/json`：key 不区分大小写 | `JsonSerializerOptions { PropertyNameCaseInsensitive = true }` | 第 26 篇 |
| bubbletea `Model.Update` / `View` | Tuinet `IApp.Handle` / `Render`（立即模式） | 第 27 篇 |
| bubbletea `Program.Send(msg)` | `Terminal.Post(object)`（线程安全，作为 Message 事件到达） | 第 27 篇 |
| `teatest` | `Tuinet.Testing.TestTerminal` | 第 27 篇 |
| 无锁共享 slice（数据竞争） | `Lock` + `lock (...) { }`（C# 13） | 第 27 篇 |
| `os.Rename`（覆盖目标） | `File.Move(tmp, path, overwrite: true)` | 第 28 篇 |
| `json.NewEncoder(w).Encode(m)`（按实际类型） | `JsonSerializer.Serialize<Message>(m)`（按基类，才有 `role`） | 第 28 篇 |
| `bufio.Scanner`（有单行上限） | `StreamReader.ReadLine()`（无上限） | 第 28 篇 |
| `yaml.v3` + `yaml:"allowed-tools"` | YamlDotNet + `[YamlMember(Alias = "allowed-tools")]` | 第 29 篇 |
| `init()`（`main` 之前，单线程） | 没有对应；全局注册表要加锁 | 第 29 篇 |
| 测试"真的并行" | `Barrier(2)`：不同时到达就等不到 | 第 29 篇 |
| package（命名空间 + 编译边界） | 项目 / 程序集；命名空间不是边界 | 第 30 篇 |
| 别名文件 `type X = agentcore.X` | 项目级 `<Using Include="..." />` | 第 31 篇 |
| 结构体里两个可选的 `func` 字段 | 一个 `Func` 加 `bool`，无效组合写不出来 | 第 47 篇 |
| `httptest.NewServer` | `TcpListener`（端口 0），检查真正发出的请求 | 第 48 篇 |
| 返回 `[]T` 和 `errors.Join(errs...)` | `record LoadedFiles<T>(Items, Errors)`，不抛出异常 | 第 50 篇 |
| `UnmarshalYAML(node)` | YamlDotNet 的 `IYamlTypeConverter` | 第 50 篇 |
| `slashMenu` 和 `picker` 两个结构体 | 一个泛型 `SelectList<T>` | 第 51 篇 |
| `StreamHandler{OnText, OnTurnEnd}` 回调结构体 | 接口 `IRunView`，两个界面各自实现 | 第 52 篇 |
| `signal.Notify(ch, os.Interrupt)` | `Console.CancelKeyPress`，`e.Cancel` 决定是否拦下 | 第 52 篇 |
| 消息里带一个应答用的 `chan bool` | 事件里带一个 `TaskCompletionSource<T>`，用 `WaitAsync(ct)` 等待 | 第 53 篇 |
| `sync.Mutex` 保护一段会等待的代码 | `SemaphoreSlim(1, 1)`，因为 `lock` 里不能 `await` | 第 53 篇 |
| `len(s)` 是字节数 | `s.Length` 是 UTF-16 字符数；要字节数用 `Encoding.UTF8.GetByteCount` | 第 54 篇 |
| `map[string]any` 里的元数据 | `object?`：实时是具体类型，从 JSON 读回来是 `JsonElement`，两种都要认 | 第 55 篇 |
| 比较指针，判断是不是同一个对象 | `ReferenceEquals`；`record` 的 `==` 会比较每个字段 | 第 55 篇 |
| `exec.Command("git", …)` | `ProcessStartInfo`；Windows 上先在 `PATH` 里找到完整路径 | 第 56 篇 |
| `regexp.ReplaceAllStringFunc` | `Regex.Replace` 加 `MatchEvaluator`；`[GeneratedRegex]` 在编译时生成代码 | 第 57 篇 |
| 自己写 `Less` 比较位置 | `IComparable<T>`，用元组的 `CompareTo` 按顺序比较 | 第 58 篇 |
| `syscall.NewLazyDLL("user32.dll")` | `[DllImport("user32.dll")]` | 第 58 篇 |
| `flag.Changed("model")`：用户写了这个参数吗 | 可空类型：`null` 表示没有写，用 `??` 合并 | 第 59 篇 |
| `toml:"base_url"` 标签，`toml.Unmarshal` | Tomlyn 的 `TomlTable`，用 `switch` 逐项检查 | 第 59 篇 |
| `[]ProviderSpec` 加 `map` 索引 | `record` 的列表；`params (string, string)[]` 让一行放下几个地址 | 第 60 篇 |
| 传函数 `func() []string`，用时再取 | 自己实现 `IReadOnlyCollection<string>`，每次枚举时读最新内容 | 第 60 篇 |
| `openai-go` 的类型化事件，`AsAny()` 加类型 `switch` | `switch` 事件名；条目用 `JsonElement` 保留原样 | 第 61 篇 |
| `sync.Once` 或 `singleflight`：同时来的请求只做一次 | 字典里放 `Task<T>`，后来的人等同一个 | 第 62 篇 |
| 空字符串 `""` 表示没有选择 | 可空的枚举 `ThinkingLevel?` | 第 63 篇 |
| `map[*T]` 按指针查找；接口值按内容比较 | `ReferenceEqualityComparer.Instance`：让 `record` 按引用比较 | 第 64 篇 |
| 递归很深也没关系，栈会增长 | 栈溢出不能捕获，用 `Stack<T>` 代替递归 | 第 64 篇 |
| `os.Create` 覆盖；`O_EXCL` 不覆盖 | `FileMode.Create`；`FileMode.CreateNew` | 第 65 篇 |
| RE2 没有 `(?!…)`，速度有保证 | `Regex` 有前后查看，但要小心回溯过多 | 第 65 篇 |
| 指针比较 `a == b` | `ReferenceEquals(a, b)`；record 的 `==` 比较内容 | 第 66 篇 |
| `sha256.Sum256(data)` | `SHA256.HashData(data)` | 第 66 篇 |
| `defer jobs.KillAll()` | `using var jobs = new BashJobs()`（`IDisposable`） | 第 67 篇 |
| `context.Background()` 启动不受这一轮影响的工作 | 不传入这一轮的 `CancellationToken` | 第 67 篇 |
| `http.Client.CheckRedirect` | `AllowAutoRedirect = false`，自己写循环 | 第 68 篇 |
| `io.LimitReader(resp.Body, n)` | 没有现成的，循环读取并计数 | 第 68 篇 |
| `golang.org/x/net/html`、`html-to-markdown` | `AngleSharp` 解析，`HtmlMarkdown` 转换 | 第 68 篇 |
| 栈会自动增长，上限 1 GB | 栈固定大小，溢出不能捕获，要限制递归 | 第 68 篇 |
| `http.DetectContentType(data)` | 没有，自己比较开头的字节 | 第 69 篇 |
| `*bool` 表示“不知道” | `bool?` | 第 69 篇 |
| 只有一个方法的接口，加上 `XxxFunc` 适配器 | 委托 `delegate ReminderMessage? ReminderSource(…)` | 第 70 篇 |
| `utf8.RuneStart` 找字符的边界 | `char.IsHighSurrogate`、`IsLowSurrogate` | 第 70 篇 |
| `errors.As(err, &e)` 查找被包装的错误 | `catch (T e) when (…)`，或沿着 `InnerException` 查找 | 第 71 篇 |
| `time.Now()`、`time.Since(t)` | `Stopwatch.GetTimestamp()`、`Stopwatch.GetElapsedTime(t)` | 第 71 篇 |
| `select` 同时等计时器和 `ctx.Done()` | `Task.Delay(d, ct)` 加 `ConfigureAwaitOptions.SuppressThrowing` | 第 71 篇 |
| `sort.Slice(s, less)` | `OrderBy(x => x.Name, StringComparer.Ordinal)`；写明 `Ordinal`，否则按当前语言排序 | 第 72 篇 |
| `filepath.WalkDir` 列出所有文件 | `Directory.EnumerateFiles(dir, "*", EnumerationOptions)`，可以限制深度 | 第 72 篇 |
| 手写扫描循环，`strings.Builder` | `[GeneratedRegex]` 加 `Regex.Replace(text, m => …)`，编译时生成代码 | 第 73 篇 |
| `s[a:b]` 是字节的切片 | `s[a..b]` 是字符的范围，会复制成新的字符串 | 第 73 篇 |
| `chan struct{}` 当作信号量：发送是占位，接收是归还 | `SemaphoreSlim`：`WaitAsync` 占位，`Release` 归还 | 第 74 篇 |
| `context.WithValue` 把发送函数带给工具 | 用工具已有的进度回调，事件放在 `Details` 里 | 第 74 篇 |
| `map[string]chan res`，每个调用等自己的 channel | `Dictionary<long, TaskCompletionSource<JsonElement>>` | 第 75 篇 |
| 写的时候加 `sync.Mutex` | `Channel<byte[]>` 和一个负责写的任务，调用者可以马上取消 | 第 75 篇 |
| `TestMain` 让测试程序同时是子进程 | 测试项目自己的 `Main`（`GenerateProgramFile` 为 `false`） | 第 75 篇 |
| `json.Unmarshal` 忽略不认识的字段 | `JsonUnmappedMemberHandling.Disallow`：不认识就是错误 | 第 76 篇 |
| `regexp` 总是线性时间 | `RegexOptions.NonBacktracking`，不支持反向引用 | 第 76 篇 |
| 装饰 `OnStop func(...)` 字段 | `RunConfig.OnStop` 委托，返回要加入的消息或 `null` | 第 77 篇 |
| 带 `sync.RWMutex` 的状态对象 | 只在运行之间改变的状态不加锁，跨线程的计数用 `Interlocked` | 第 78 篇 |
| `glamour`（内部用 `goldmark`） | `Markdig` 解析，`MarkdownView` 显示 | 第 44 篇 |
| `spinner.Tick` 消息循环 | `IApp.NextDueMs` 加 `Spinner.Frame(…, nowMs, …)` | 第 43 篇 |
| `bool` 加位置两个字段 | 可空元组 `(int, int)?`，`null` 表示跟随 | 第 42 篇 |
| `runewidth.StringWidth` | `Tuinet.TextWidth.Of`，按字形簇计算 | 第 41 篇 |
| `rune`（码点）、`len` 数字节 | `char` 是 UTF-16 单元；`StringInfo` 按字形簇 | 第 40 篇 |
| `lipgloss.Style` | Tuinet 的 `Style`；`NO_COLOR` 由 Tuinet 在输出时处理 | 第 39 篇 |
| `spf13/pflag` | 手写解析，用真正的 pflag 做差分测试 | 第 38 篇 |
| `go list -deps` 检查分层 | 测试读取 `.csproj` 的 `ProjectReference` | 第 36 篇 |
| `go test ./...` 找到所有包 | `dotnet test` 只跑解决方案里列出的项目 | 第 36 篇 |
| 每个文件必须 import 用到的包 | 项目引用默认传递；`DisableTransitiveProjectReferences` 可关闭 | 第 35 篇 |
| 改包名后用 AST 重写限定名 | 只改 `namespace`，调用处靠 `using` | 第 34 篇 |
| `cmd.Env = 过滤后的 os.Environ()` | `ProcessStartInfo.Environment.Remove(name)` | 第 33.1 篇 |
| 跨包共用测试辅助代码 | `<Compile Include="..." Link="..." />` 链接源文件 | 第 32 篇 |

## 四、进度与薄弱点

### 进度

| # | pigo 提交 | 文章 | 读代码 | 实验 | 自测 | 掌握 |
|---|-----------|------|--------|------|------|------|
| 1 | `ddc802e` Initial commit | [0001](0001-initial-commit.md) | — | [ ] | [ ] | [ ] |
| 2 | `484a774` 核心类型 + EventStream | [0002](0002-core-types-and-event-stream.md) | [ ] | [ ] | [ ] | [ ] |
| 2.1 | .NET 专属：升级 .NET 10 + 内置多态 | [0002-1](0002-1-dotnet10-json-polymorphism.md) | [ ] | [ ] | [ ] | [ ] |
| 3 | `b099e4e` 工具注册表 + Schema 校验 | [0003](0003-tool-registry-and-schema-validation.md) | [ ] | [ ] | [ ] | [ ] |
| 4 | `249f88e` 流式回填 streamAssistantResponse | [0004](0004-stream-assistant-response.md) | [ ] | [ ] | [ ] | [ ] |
| 5 | `2044c54` 三阶段工具执行 | [0005](0005-three-phase-tool-execution.md) | [ ] | [ ] | [ ] | [ ] |
| 6 | `56177ab` Provider 接口 + 双失败模型 | [0006](0006-provider-interface.md) | [ ] | [ ] | [ ] | [ ] |
| 7 | `a7d5b8c` 批量工具执行：并行与串行 | [0007](0007-batch-tool-execution.md) | [ ] | [ ] | [ ] | [ ] |
| 8 | `ddb5cc9` 共享传输层：SSE + 重试 + 双看门狗 | [0008](0008-sse-transport.md) | [ ] | [ ] | [ ] | [ ] |
| 9 | `7203bb1` 思考等级的三阶段归一化 | [0009](0009-thinking-normalization.md) | [ ] | [ ] | [ ] | [ ] |
| 10 | `3aad93e` 模型注册表与 Provider 目录 | [0010](0010-model-registry.md) | [ ] | [ ] | [ ] | [ ] |
| 10.1 | .NET 专属：修复目录与 provider 登记冲突 | [0010-1](0010-1-catalog-override-fix.md) | [ ] | [ ] | [ ] | [ ] |
| 11 | `5dec471` OAuth 与 API Key 解析 | [0011](0011-credentials.md) | [ ] | [ ] | [ ] | [ ] |
| 12 | `f26301a` 第一个内置工具 read | [0012](0012-read-tool.md) | [ ] | [ ] | [ ] | [ ] |
| 12.1 | .NET 专属：read 失败时标记为错误 | [0012-1](0012-1-read-error-flag.md) | [ ] | [ ] | [ ] | [ ] |
| 13 | `8cc630b` write 工具 | [0013](0013-write-tool.md) | [ ] | [ ] | [ ] | [ ] |
| 14 | `91e1939` 带 diff 的 edit 工具 | [0014](0014-edit-tool.md) | [ ] | [ ] | [ ] | [ ] |
| 14.1 | .NET 专属：diff 首尾裁剪 | [0014-1](0014-1-diff-trim.md) | [ ] | [ ] | [ ] | [ ] |
| 15 | `9c182a4` bash 工具：流式输出、超时与取消 | [0015](0015-bash-tool.md) | [ ] | [ ] | [ ] | [ ] |
| 15.1 | .NET 专属：bash 进程清理 | [0015-1](0015-1-process-cleanup.md) | [ ] | [ ] | [ ] | [ ] |
| 16 | `ef6b8eb` 搜索工具 grep / find / ls | [0016](0016-search-tools.md) | [ ] | [ ] | [ ] | [ ] |
| 17 | `95f8f97` 进程内沙箱与密钥脱敏 | [0017](0017-sandbox.md) | [ ] | [ ] | [ ] | [ ] |
| 17.1 | .NET 专属：沙箱 fail-open 修复 | [0017-1](0017-1-sandbox-fail-open.md) | [ ] | [ ] | [ ] | [ ] |
| 18 | `d879f9b` 两层的 Agent 循环 runLoop | [0018](0018-agent-loop.md) | [ ] | [ ] | [ ] | [ ] |
| 18.1 | .NET 专属：运行结果单独记录 | [0018-1](0018-1-run-messages.md) | [ ] | [ ] | [ ] | [ ] |
| 19 | `16af03b` Anthropic 流式解码器 | [0019](0019-anthropic-decoder.md) | [ ] | [ ] | [ ] | [ ] |
| 20 | `0d7bf81` OpenAI 兼容解码器 | [0020](0020-openai-decoder.md) | [ ] | [ ] | [ ] | [ ] |
| 21 | `5f374f4` Gemini 解码器（generateContent） | [0021](0021-gemini-decoder.md) | [ ] | [ ] | [ ] | [ ] |
| 21.1 | .NET 专属：Gemini Interactions API | [0021-1](0021-1-gemini-interactions.md) | [ ] | [ ] | [ ] | [ ] |
| 21.2 | .NET 专属：保留 Gemini thoughtSignature | [0021-2](0021-2-thought-signature.md) | [ ] | [ ] | [ ] | [ ] |
| 22 | `41bf758` 第一批 Provider | [0022](0022-first-providers.md) | [ ] | [ ] | [ ] | [ ] |
| 22.1 | .NET 专属：Anthropic 请求修正（model、is_error、input） | [0022-1](0022-1-anthropic-request-fixes.md) | [ ] | [ ] | [ ] | [ ] |
| 23 | `58a0b05` faux provider 与循环集成测试 | [0023](0023-faux-provider.md) | [ ] | [ ] | [ ] | [ ] |
| 24 | `59957c5` headless 运行模式与 pinet 命令 | [0024](0024-headless-cli.md) | [ ] | [ ] | [ ] | [ ] |
| 24.1 | .NET 专属：真实 Gemini 流量验证（thought_signature、退出码、真 id） | [0024-1](0024-1-gemini-live.md) | [ ] | [ ] | [ ] | [ ] |
| 25 | `b9548ff` 系统提示组装与 AGENTS.md 注入 | [0025](0025-system-prompt.md) | [ ] | [ ] | [ ] | [ ] |
| 26 | `2e50015` 分层配置系统 | [0026](0026-layered-config.md) | [ ] | [ ] | [ ] | [ ] |
| 27 | `a2f2573` 交互式 TUI | [0027](0027-interactive-tui.md) | [ ] | [ ] | [ ] | [ ] |
| 28 | `858c18f` 会话持久化与恢复 | [0028](0028-session-persistence.md) | [ ] | [ ] | [ ] | [ ] |
| 28.1 | .NET 专属：修复打断后残缺的上下文 | [0028-1](0028-1-context-repair.md) | [ ] | [ ] | [ ] | [ ] |
| 29 | `1644cc6` 子 agent、skills 和斜杠命令 | [0029](0029-subagents-skills-slash.md) | [ ] | [ ] | [ ] | [ ] |
| 29.1 | .NET 专属：没有 index 的并行工具调用 | [0029-1](0029-1-parallel-calls-without-index.md) | [ ] | [ ] | [ ] | [ ] |
| 30 | `5c285b2` 拆分 PiNet.Agent 的计划 | [0030](0030-split-plan.md) | [ ] | [ ] | [ ] | [ ] |
| 31 | `5541593` 抽出 PiNet.AgentCore | [0031](0031-agentcore.md) | [ ] | [ ] | [ ] | [ ] |
| 32 | `4798241` 抽出 PiNet.Provider | [0032](0032-provider-project.md) | [ ] | [ ] | [ ] | [ ] |
| 33 | `95556ee` 抽出 PiNet.AgentTool | [0033](0033-agenttool-project.md) | [ ] | [ ] | [ ] | [ ] |
| 33.1 | .NET 专属：不让模型拿到 API key | [0033-1](0033-1-keep-the-key.md) | [ ] | [ ] | [ ] | [ ] |
| 34 | `ad12e0f` 抽出 PiNet.Runtime | [0034](0034-runtime-project.md) | [ ] | [ ] | [ ] | [ ] |
| 35 | `db5b978` 删除 PiNet.Agent | [0035](0035-delete-agent-project.md) | [ ] | [ ] | [ ] | [ ] |
| 36 | `6f5e549` 验证分层 | [0036](0036-layering-tests.md) | [ ] | [ ] | [ ] | [ ] |
| 37 | `4d90a5b` 默认模型换成 openrouter/free | [0037](0037-default-model.md) | [ ] | [ ] | [ ] | [ ] |
| 38 | `af597d0` 参数解析改用 pflag 的规则 | [0038](0038-posix-flags.md) | [ ] | [ ] | [ ] | [ ] |
| 39 | `61a85b2` TUI 的主题层 | [0039](0039-tui-theme.md) | [ ] | [ ] | [ ] | [ ] |
| 40 | `313a710` 中文输入和行内编辑 | [0040](0040-text-input.md) | [ ] | [ ] | [ ] | [ ] |
| 41 | `ee52264` 按宽度排版 | [0041](0041-text-layout.md) | [ ] | [ ] | [ ] | [ ] |
| 42 | `efc2dad` 滚动查看历史 | [0042](0042-transcript-scroll.md) | [ ] | [ ] | [ ] | [ ] |
| 43 | `3e917b5` 运行动画和工具卡片 | [0043](0043-spinner.md) | [ ] | [ ] | [ ] | [ ] |
| 44 | `246fd94` 显示 Markdown | [0044](0044-markdown.md) | [ ] | [ ] | [ ] | [ ] |
| 45 | `5bef487` 谁在说话：角色标记 | [0045](0045-role-prefix.md) | [ ] | [ ] | [ ] | [ ] |
| 46 | `c2960ff` 验收：TUI 需求文档 | [0046](0046-tui-acceptance.md) | [ ] | [ ] | [ ] | [ ] |
| 47 | `6c9cde9` 换一个模型继续聊：动作命令 | [0047](0047-action-commands.md) | [ ] | [ ] | [ ] | [ ] |
| 48 | `4b279fe` 模型菜单：预设目录和 NVIDIA | [0048](0048-model-catalog.md) | [ ] | [ ] | [ ] | [ ] |
| 49 | `7868410` 免费模型 | [0049](0049-free-models.md) | [ ] | [ ] | [ ] | [ ] |
| 49.1 | .NET 专属：429 要说明原因 | [0049-1](0049-1-say-why.md) | [ ] | [ ] | [ ] | [ ] |
| 49.2 | .NET 专属：要等太久，就直接说 | [0049-2](0049-2-long-waits.md) | [ ] | [ ] | [ ] | [ ] |
| 50 | `4e41e3f` 一个坏文件，不该影响其他文件 | [0050](0050-tolerant-skills.md) | [ ] | [ ] | [ ] | [ ] |
| 51 | `4b9af6c` 命令菜单和模型选择器 | [0051](0051-menu-and-picker.md) | [ ] | [ ] | [ ] | [ ] |
| 52 | 第 1 组：一个核心，两个界面 | [0052](0052-one-core-two-front-ends.md) | [ ] | [ ] | [ ] | [ ] |
| 53 | 第 2 组：先问，再动手 | [0053](0053-ask-before-acting.md) | [ ] | [ ] | [ ] | [ ] |
| 54 | 第 3 组：对话太长时，先写摘要 | [0054](0054-compaction.md) | [ ] | [ ] | [ ] | [ ] |
| 55 | 第 4 组：看清每一次工具调用 | [0055](0055-tool-cards.md) | [ ] | [ ] | [ ] | [ ] |
| 56 | 第 4 组：状态栏，以及 git status 的陷阱 | [0056](0056-status-bar.md) | [ ] | [ ] | [ ] | [ ] |
| 57 | 第 5 组：多行输入、历史和长粘贴 | [0057](0057-input-box.md) | [ ] | [ ] | [ ] | [ ] |
| 58 | 第 5 组：鼠标、选择和剪贴板 | [0058](0058-mouse-and-clipboard.md) | [ ] | [ ] | [ ] | [ ] |
| 58.1 | .NET 专属：准备发布 0.1 | [0058-1](0058-1-prepare-release.md) | [ ] | [ ] | [ ] | [ ] |
| 58.2 | .NET 专属：报错要说怎么办 | [0058-2](0058-2-say-what-to-do.md) | [ ] | [ ] | [ ] | [ ] |
| 59 | 第 6 组：配置文件 | [0059](0059-config-file.md) | [ ] | [ ] | [ ] | [ ] |
| 60 | 第 6 组：服务商注册表 | [0060](0060-provider-registry.md) | [ ] | [ ] | [ ] | [ ] |
| 61 | 第 6 组：三种协议 | [0061](0061-three-protocols.md) | [ ] | [ ] | [ ] | [ ] |
| 61.1 | .NET 专属：OpenRouter 的推理内容 | [0061-1](0061-1-openrouter-reasoning.md) | [ ] | [ ] | [ ] | [ ] |
| 61.2 | .NET 专属：用 Gemini 的新接口发请求 | [0061-2](0061-2-gemini-interactions-driver.md) | [ ] | [ ] | [ ] | [ ] |
| 62 | 第 6 组：问服务商有哪些模型 | [0062](0062-model-directory.md) | [ ] | [ ] | [ ] | [ ] |
| 63 | 第 6 组：思考等级 | [0063](0063-thinking-levels.md) | [ ] | [ ] | [ ] | [ ] |
| 64 | 第 7 组：会话树 | [0064](0064-session-tree.md) | [ ] | [ ] | [ ] | [ ] |
| 65 | 第 7 组：导出与分享 | [0065](0065-export-and-share.md) | [ ] | [ ] | [ ] | [ ] |
| 66 | 第 8 组：diff 与 `/rewind` | [0066](0066-diff-and-rewind.md) | [ ] | [ ] | [ ] | [ ] |
| 67 | 第 8 组：todo 与后台命令 | [0067](0067-todo-and-background.md) | [ ] | [ ] | [ ] | [ ] |
| 68 | 第 8 组：读取网页和搜索 | [0068](0068-web-fetch-and-search.md) | [ ] | [ ] | [ ] | [ ] |
| 69 | 第 8 组：图片 | [0069](0069-images.md) | [ ] | [ ] | [ ] | [ ] |
| 70 | 第 9 组：提醒与结果上限 | [0070](0070-reminders-and-limits.md) | [ ] | [ ] | [ ] | [ ] |
| 71 | 第 9 组：重试、统计、/status | [0071](0071-retry-and-status.md) | [ ] | [ ] | [ ] | [ ] |
| 72 | 第 10 组：让模型自己选用 skill | [0072](0072-skills-by-the-model.md) | [ ] | [ ] | [ ] | [ ] |
| 73 | 第 10 组：模板参数和项目命令 | [0073](0073-command-templates.md) | [ ] | [ ] | [ ] | [ ] |
| 74 | 第 11 组：把工作交给子 agent | [0074](0074-task-tool.md) | [ ] | [ ] | [ ] | [ ] |
| 75 | 第 11 组：两个进程怎样对话 | [0075](0075-json-rpc.md) | [ ] | [ ] | [ ] | [ ] |
| 75.1 | .NET 专属：限额用完了，等到它恢复 | [0075-1](0075-1-wait-for-the-limit.md) | [ ] | [ ] | [ ] | [ ] |
| 76 | 第 12 组：工具执行前后，运行你的脚本 | [0076](0076-tool-hooks.md) | [ ] | [ ] | [ ] | [ ] |
| 77 | 第 12 组：测试没有通过，就不能停 | [0077](0077-lifecycle-hooks.md) | [ ] | [ ] | [ ] | [ ] |
| 78 | 第 13 组：给它一个目标，然后离开 | [0078](0078-goal.md) | [ ] | [ ] | [ ] | [ ] |
| 78.1 | .NET 专属：结束每一个进程 | [0078-1](0078-1-hold-every-process.md) | [ ] | [ ] | [ ] | [ ] |
| 79 | 第 13 组：旁边问一句，过一会儿再看 | [0079](0079-asides-and-reminders.md) | [ ] | [ ] | [ ] | [ ] |
| 80 | 第 14 组：关闭以后，仍然记得 | [0080](0080-memory.md) | [ ] | [ ] | [ ] | [ ] |
| 81 | 第 14 组：搜索以前的对话 | [0081](0081-session-search.md) | [ ] | [ ] | [ ] | [ ] |
| 82 | 第 16 组：MCP 插件 | [0082](0082-mcp.md) | [ ] | [ ] | [ ] | [ ] |
| 83 | 第 17 组：SDK | [0083](0083-sdk.md) | [ ] | [ ] | [ ] | [ ] |
| 83.1 | 启动时的 logo | [0083-1](0083-1-logo.md) | [ ] | [ ] | [ ] | [ ] |

### 薄弱点清单

（答错或卡住的知识点记在这里，复习时优先考查）

- 答题习惯：倾向于照抄文章原文。第 4 篇第 1 题照抄了文章的图，漏掉了题目多出的一个 text 事件。要求用自己的话作答
- 第 4 篇：Go 切片为何不受后续 append 影响（切片头复制、长度固定），只答出了现象
- 第 5 篇：工具里抛异常做"不该执行"断言为何会被吞掉（执行器 catch → IsError=true → 断言反而成立）。改法答对，原因没说透
- 答题习惯有进步：第 6～9 篇测验全部用自己的话作答，没有照抄
- 第 7 篇（重点）：去掉 `Task.Run` 后，同步阻塞的工具会一个接一个执行（3 个 1 秒的工具约 3 秒）。答成了 1 秒。async 方法在第一个真正的 await 之前同步执行（第 16 篇实测：两个 grep 同时调用，有 Task.Run 537 ms，去掉后 993 ms）
- 第 7 篇：一个串行，整批串行（工具有副作用，比如先改后读）。答成了"WhenAll 保序"，把"执行方式"和"结果顺序"混在了一起
- 第 6 篇：双失败模型的分界是"流对象有没有交给调用方"，不是"配置前/后"；以及为什么建流后只能通过终止事件报错
- 第 9 篇：降级找不到时（只支持 XHigh、请求 Low），结果是关闭思考，不报错。提出了"更贵就报错"的设计思路，值得思考
- （已掌握）第 3 篇 `Details` 用途；曾与"叶子错误"混淆，复习时可顺带抽查
