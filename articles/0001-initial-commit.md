# 第 1 篇：Initial commit —— 一行代码都没有的起点

> 对应 pigo 提交：`ddc802e` Initial commit（2026-07-09）
> 对应 pi-net 提交：本篇
> 预计学习时间：30～45 分钟

## 1. 这次提交做了什么

先用 git 看看 pigo 的第一次提交：

```bash
git -C C:/github/pigo show --stat ddc802e
```

输出只有三个文件、55 行：

| 文件 | 行数 | 作用 |
|------|------|------|
| `.gitignore` | 32 | 告诉 git 哪些文件不要提交 |
| `LICENSE` | 21 | MIT 开源许可证 |
| `README.md` | 2 | 项目名 + 一句话介绍"使用 Go 复刻 pi Agent" |

没有 `go.mod`，也没有任何 `.go` 文件。这是 GitHub 在网页上"新建仓库"时勾选 *Add README / .gitignore (Go) / License (MIT)* 自动生成的提交，提交信息就是默认的 `Initial commit`。

我们按"一比一复刻"的规则来做，所以这一篇**也不写任何 C# 代码**。把起点搭对，比急着写代码更重要。

## 2. 逐文件对照：Go 版 vs .NET 版

### 2.1 README.md

| pigo | pi-net |
|------|--------|
| `# pigo`<br>`使用Go复刻pi Agent,` | `# pi-net`<br>`使用 C#（.NET）复刻 pi Agent，逐提交对照 pigo。` |

pi-net 多了一个指向 `articles/` 的链接，方便你找到这一系列文章。这是唯一一处"超纲"，原因是这个仓库同时也是你的学习笔记本。

### 2.2 .gitignore：两种生态，两种"垃圾"

`.gitignore` 是最能体现语言生态差异的文件。pi-net 用的是 GitHub 官方的 `Dotnet.gitignore` 模板，和 pigo 的 `Go.gitignore` 对比如下：

| 关注点 | Go（pigo） | .NET（pi-net） | 为什么不同 |
|--------|-----------|----------------|-----------|
| 编译产物 | `*.exe` `*.dll` `*.so` `*.dylib` | `[Bb]in/` `[Oo]bj/` | `go build` 默认把二进制放在当前目录，只能按扩展名忽略；`dotnet build` 总把产物放进 `bin/` 和 `obj/`，忽略整个目录就够了 |
| 测试产物 | `*.test` `*.out` `coverage.*` | 由 `bin/` `obj/` 覆盖 | `go test -c` 会生成 `xxx.test` 二进制 |
| 依赖 | `# vendor/`（注释掉） | `*.nupkg` `project.lock.json` | Go 可以把依赖 vendor 进仓库；NuGet 包缓存在用户目录，仓库里只需忽略打出来的包 |
| 工作区 | `go.work` `go.work.sum` | `artifacts/` | 本地多模块开发的个人配置不该提交 |
| 密钥 | `.env` | `.env` | 两边都有，以后接入大模型 API Key 时它很关键 |

> 小知识：`[Bb]in/` 是 glob 字符类，同时匹配 `bin/` 和 `Bin/`。Windows 文件系统不区分大小写，但 git 区分，所以 .NET 模板写得这么啰嗦。

你会发现 .NET 模板**没有**忽略 `*.dll`。如果哪天你需要把某个第三方 `.dll` 放进仓库（比如 `lib/` 下的私有依赖），这样写就不会误伤它。

### 2.3 LICENSE：MIT

pigo 用的是 MIT，pi-net 也用 MIT，只把版权人改成自己。MIT 的要点只有两条：

1. 任何人都可以随意使用、修改、分发、商用；
2. 条件是保留版权声明和许可声明，并且作者不提供任何担保。

为什么第一天就要定许可证？因为**没有 LICENSE 的公开仓库，默认是"保留所有权利"**。别人能看你的代码，但在法律上不能用。

## 3. pi-net 本次改动

```
 LICENSE   | 21 +++++++  (新增，MIT，Copyright (c) 2026 codeyu)
 README.md |  4 ++-     (补一句项目介绍)
```

`.gitignore` 在建仓时已经存在（Dotnet 模板），不需要改。

## 4. 动手实验：验证 .gitignore 真的生效

建议你自己敲一遍，不要只看。

```bash
dotnet --list-sdks
```

确认至少有一个 8.x 的 SDK（本机是 `8.0.403`）。后续代码都以 `net8.0` 为目标框架。

在仓库里临时建一个控制台项目并编译：

```bash
dotnet new console -n Hello -o _scratch/Hello
```

```bash
dotnet build _scratch/Hello
```

看看哪些文件被忽略、是被哪一条规则忽略的：

```bash
git check-ignore -v _scratch/Hello/bin/Debug/net8.0/Hello.dll _scratch/Hello/obj/project.assets.json
```

预期输出：

```
.gitignore:21:[Bb]in/	_scratch/Hello/bin/Debug/net8.0/Hello.dll
.gitignore:22:[Oo]bj/	_scratch/Hello/obj/project.assets.json
```

再运行 `git status --short`，你只会看到 `?? _scratch/`。展开它会发现只有 `Hello.csproj` 和 `Program.cs` 是"源码"，`bin/` 和 `obj/` 都不见了。

实验做完记得删掉：

```bash
rm -rf _scratch
```

## 5. 下一站预告：EventStream 与核心类型

pigo 的第 2 个提交 `484a774` 一口气做了两件事：

1. **核心类型基座**：`Content` / `Message` / `Event` / `Tool` 四组"密封接口"，加上自定义 JSON 反序列化；
2. **EventStream[T, R]**：一个"边产出事件、最后给出结果"的流。

到时候我们会遇到第一批 Go → C# 的概念映射，可以先有个印象：

| Go | C# / .NET |
|----|-----------|
| `go.mod` | `.sln` + `.csproj` |
| sealed interface（私有方法的接口） | `abstract record` + 派生 `sealed record` |
| 自定义 `UnmarshalJSON` 按 `type` 字段分派 | `System.Text.Json` 的 `[JsonPolymorphic]` / `[JsonDerivedType]` |
| `chan T` | `System.Threading.Channels.Channel<T>` |
| `for ev := range ch` | `await foreach (var ev in stream)`（`IAsyncEnumerable<T>`） |
| `context.Context` | `CancellationToken` |
| `sync.Once` | `Interlocked.CompareExchange` / `Lazy<T>` |
| `go test` | xUnit + `dotnet test` |

## 6. 自测题

先自己作答，再展开参考答案。

**Q1.** pigo 的第一次提交为什么没有 `go.mod`？对应地，pi-net 这一步为什么不建 `.sln`？

<details><summary>参考答案</summary>

这个提交是 GitHub 建仓时自动生成的，作者还没开始写 Go 代码，所以没有 `go.mod`。pi-net 坚持一比一复刻，pigo 在第 2 个提交才加 `go.mod`，所以我们在第 2 篇才建 `.sln` / `.csproj`。

</details>

**Q2.** Go 的 `.gitignore` 忽略 `*.exe`、`*.dll`，.NET 的却忽略 `bin/`、`obj/`。原因是什么？

<details><summary>参考答案</summary>

`go build` 默认把可执行文件输出到当前目录，位置不固定，只能按扩展名忽略。`dotnet build` 的产物总在项目下的 `bin/`（最终输出）和 `obj/`（中间文件、`project.assets.json`），按目录忽略更精确，也不会误伤需要提交的 `.dll`。

</details>

**Q3.** 公开仓库如果没有 LICENSE 文件，别人可以合法地拿你的代码去商用吗？

<details><summary>参考答案</summary>

不可以。没有许可证意味着默认"保留所有权利"，别人只能浏览，无权复制、修改或分发。

</details>

**Q4.** 想知道某个文件为什么被忽略，用哪条命令？

<details><summary>参考答案</summary>

`git check-ignore -v <path>`，它会输出命中的 `.gitignore` 文件、行号和规则。

</details>

**Q5.**（思考题）为什么 `.env` 在两个模板里都出现？它和"AI Agent"有什么关系？

<details><summary>参考答案</summary>

`.env` 通常存放本地环境变量，比如 `OPENAI_API_KEY`、`ANTHROPIC_API_KEY`。Agent 要调用大模型就离不开这些密钥，一旦提交到公开仓库就会泄露。pigo 后来（第 200 个提交）还专门把 pigo 的配置文件也加进了 `.gitignore`，原因相同。

</details>

## 7. 掌握标准

- [ ] 能说出这次提交的三个文件及各自作用
- [ ] 能解释 Go 和 .NET `.gitignore` 的差异及原因
- [ ] 亲手完成第 4 节实验，看到 `check-ignore` 的输出
- [ ] 对第 5 节的映射表有印象（不要求掌握）
