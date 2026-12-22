# PRD: 把 PiNet.Agent 拆成多个项目

> 改编自 [pigo](https://github.com/smallnest/pigo) 的 `tasks/prd-agent-package-split.md`（MIT, © smallnest）。目标和分层保持不变；依赖分析在 pi-net 的代码上重新做过，结论和 Go 版不同。

## Introduction

`src/PiNet.Agent` 目前是一个项目：45 个 `.cs` 文件、9232 行，从消息类型、provider、工具、沙箱到循环和子 agent 全在里面。问题：

- **看不出分层**：45 个文件平铺，新读者不知道从哪里看起。
- **分层靠自觉**：`internal` 在整个程序集内可见，工具代码引用循环代码，编译器不会反对。
- **编译粒度粗**：改一个文件，整个程序集重编译。

目标是按职责拆成 4 个项目，让**项目引用**强制表达分层，功能不变。

**为什么是项目，不是命名空间？** Go 的 package 同时是命名空间和编译单元。C# 把两者分开了：命名空间只是名字，同一程序集里可以互相引用，不能阻止任何事；能划边界的是程序集，也就是项目。

**关键约束**：这是纯结构重构。每个 US 完成后，`dotnet build --no-incremental` 0 警告，`dotnet test` 全绿。

## Goals

- 拆成 4 个项目：AgentCore / Provider / AgentTool / Runtime。
- 依赖图无环，且每层只引用允许的层。
- 行为不变，测试不丢：拆分前是 744 个测试用例，拆分过程中不能减少。
- 外部引用方（`PiNet.Cli`）直接改，不保留 `PiNet.Agent` 转发层。

## 目标结构

| 项目 | 内容 | 文件 | 行数 | 引用 | NuGet 依赖 |
|------|------|-----:|-----:|------|-----------|
| **PiNet.AgentCore** | 消息、内容、事件、事件流、工具接口、钩子 | 7 | 635 | 无 | 无 |
| **PiNet.Provider** | provider、解码器、传输、凭证、thinking、模型表 | 12 | 3044 | AgentCore | 无 |
| **PiNet.AgentTool** | 内置工具、执行器、注册表、沙箱 | 16 | 3617 | AgentCore | JsonSchema.Net |
| **PiNet.Runtime** | 循环、提示词、配置、headless、会话、子 agent、skills、斜杠命令 | 10 | 1936 | 上面三个 | YamlDotNet |

```text
PiNet.Cli ──► Runtime ──► Provider  ──► AgentCore
                 │                          ▲
                 └──────► AgentTool ────────┘
```

文件归属：

| 项目 | 文件（省略 `.cs`） |
|------|------|
| AgentCore | AgentJson、Content、Event、EventStream、Hooks、Message、Tool |
| Provider | AnthropicDecoder、Auth、GeminiDecoder、GeminiInteractionsDecoder、ModelRegistry、OpenAIDecoder、Provider、ProviderInterface、Providers、Thinking、ToolArgumentsBuffer、Transport |
| AgentTool | BashTool、BatchExecutor、EditTool、Gitignore、Glob、LineDiff、ProcessJob、ReadTool、Registry、Sandbox、SandboxGate、SearchTools、ShellCommands、ToolExecutor、WorkspacePaths、WriteTool |
| Runtime | AgentLoop、Configuration、ContextRepair、Headless、Session、Skills、SlashCommand、StreamResponse、SubAgent、SystemPrompt |

命名空间跟随项目名（`PiNet.AgentCore` 等），这是 .NET 的惯例。项目名沿用 pigo 的包名，方便对照。

## 依赖分析

方法：在临时目录里按上表真的拆成 4 个项目（命名空间先不改），让编译器报告跨层问题。

| 试验 | 结果 |
|------|------|
| 原样拆开 | AgentCore、Provider 通过；AgentTool 有 4 个错误，全是找不到 `EmitFunc` |
| `EmitFunc` 移到 AgentCore，项目之间互开 `InternalsVisibleTo` | 全部通过 |
| 同上，但 `EmitFunc` 改为 public，不开 `InternalsVisibleTo` | 只有 Runtime 报错，需要两个 internal 成员：`BatchExecutor` 和 `Providers.ContentToText` |

也就是说，除了 `EmitFunc`，没有放错层的代码。

### 必须处理的问题

1. **`EmitFunc` 在 Runtime 层，工具执行器却要用它。** 移到 AgentCore。（和 pigo 的陷阱 2 相同）
2. **`internal` 不再跨层可见。** Runtime 需要 `BatchExecutor.ExecuteToolCallsAsync` 和 `Providers.ContentToText`。前者改为 public，后者移到 AgentCore 并改为 public。
   不用 `InternalsVisibleTo` 解决：它会把**整个**程序集的内部细节打开，等于拆了墙又开个洞。它只给测试项目用。
3. **全局别名要分层。** `AssistantMessageEventStream` 引用了 Provider 层的类型，AgentCore 和 AgentTool 不能有这个别名，否则编译不过。
4. **三个解码器测试用了工具层的 `ToolRegistry`**（`AnthropicDecoderTests`、`OpenAIDecoderTests`、`GeminiInteractionsDecoderTests`）。迁移时需要改写，或者把这几个用例放到 Runtime 的测试里。
5. **`FauxProvider` 是测试共用的**，Runtime 和 TUI 的测试都用它，现在嵌套在 `FauxProviderTests.cs` 里。先提取成单独的文件，再让需要的测试项目用 `<Compile Include="..." Link="..." />` 共享。

pigo 的陷阱 1（`stream_response.go` 归属）按上表直接解决；陷阱 3（钩子类型跨层）在 pi-net 里不存在，编译没有报错。

## User Stories

自底向上，每一步都能编译通过。

### US-001: 建立 PiNet.AgentCore
- [x] 新建项目，迁入上表的 7 个文件和对应测试（`TypesTests`、`EventStreamTests`）
- [x] `EmitFunc`、`ContentToText` 移入并改为 public
- [x] 没有任何项目引用和 NuGet 依赖
- [x] `PiNet.Agent` 引用它；过渡期用项目级 `<Using Include="PiNet.AgentCore" />`，避免一次改动所有文件
- [x] 构建 0 警告，测试全绿

### US-002: 抽出 PiNet.Provider
- [x] 迁入 12 个文件、对应测试、`SseFixtures` 和 `Fixtures/gemini-live`
- [x] 只引用 AgentCore；处理问题 4
- [x] 构建 0 警告，测试全绿

### US-003: 抽出 PiNet.AgentTool
- [x] 迁入 16 个文件和对应测试，`JsonSchema.Net` 和 `AllowUnsafeBlocks` 随之迁移
- [x] 只引用 AgentCore；`BatchExecutor` 改为 public
- [x] 沙箱和密钥脱敏的行为不变
- [x] 构建 0 警告，测试全绿

### US-004: 抽出 PiNet.Runtime
- [ ] 迁入剩下的 10 个文件和对应测试，`YamlDotNet` 随之迁移；处理问题 5
- [ ] `PiNet.Agent` 里不再有代码
- [ ] 构建 0 警告，测试全绿

### US-005: 更新 PiNet.Cli，删除 PiNet.Agent
- [ ] `PiNet.Cli` 改为引用新项目，CLI 和 TUI 的测试移到 `PiNet.Cli.Tests`
- [ ] 删除 `PiNet.Agent` 和 `PiNet.Agent.Tests`，更新 `PiNet.sln`
- [ ] `dotnet pack` 出来的工具包包含 4 个新程序集，安装后能运行
- [ ] 构建 0 警告，测试全绿

### US-006: 用测试守住分层
- [ ] 加一个测试，检查每个项目只引用允许的项目
- [ ] 测试用例数不少于拆分前

## Functional Requirements

- FR-1: AgentCore 不引用任何 pi-net 项目。
- FR-2: Provider 和 AgentTool 只引用 AgentCore，彼此不引用。
- FR-3: Runtime 可以引用以上三个，它们不能反过来引用 Runtime。
- FR-4: 生产项目之间不使用 `InternalsVisibleTo`。
- FR-5: 会话文件格式、CLI 参数和输出不变。

## Non-Goals

- 不改行为、不修 bug、不加功能。
- 不做更细的拆分（沙箱、会话、配置不单独成项目）。
- 不发布到 NuGet。
- 除了跨项目必须改为 public 的成员，不改名。

## Technical Considerations

- **编译器只拦环，不拦越层。** 循环的项目引用会报 `MSB4006`（已验证）。但有人给 Provider 加上对 AgentTool 的引用时，没有形成环，照样能编译。所以 FR-2 要靠 US-006 的测试守住。
- **项目引用会传递。** `PiNet.Cli` 只引用 Runtime，也能直接使用 AgentCore 的类型。这是 SDK 风格项目的默认行为，和 Go 必须写明每个 import 不同。
- **序列化不受影响。** 消息的 JSON 用显式的判别字段，不含类型名或程序集名，换命名空间不影响已保存的会话。

## 与 pigo 的不同

| | pigo | pi-net |
|-|------|--------|
| 边界 | package | 项目（程序集） |
| 会话 | 本来就是独立的 `internal/session` | 放进 Runtime。只有一个 246 行的文件，不值得单独成项目 |
| `lastAssistantOf` | 移到 agentcore | 没有对应物，pi-net 从 `turn_end` 取结果 |
| 过渡期 | 类型别名 `type X = agentcore.X` | 项目级 `<Using Include="..." />` |

## Open Questions

- 将来如果要让别人引用这个库，4 个项目就是 4 个 NuGet 包。到时再决定是分别发布，还是合成一个。
- 配置（`Configuration.cs`）是否该独立？先按 pigo 放在 Runtime。
