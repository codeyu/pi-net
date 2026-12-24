# 用 C# 复刻 pi Agent：逐提交笔记

前 51 篇，每个 pigo 提交对应一篇文章；从第 52 篇起按功能移植，见[路线图](roadmap.md)。pi-net 自己的 .NET 专属提交（升级、优化、修 bug）编号为 N.1、N.2……学习方法和整体安排见 [学习计划](learning-plan.md)。

| # | pigo 提交 | 主题 | 文章 |
|---|-----------|------|------|
| 1 | `ddc802e` | Initial commit：仓库骨架 | [0001-initial-commit.md](0001-initial-commit.md) |
| 2 | `484a774` | 核心类型基座与 EventStream | [0002-core-types-and-event-stream.md](0002-core-types-and-event-stream.md) |
| 2.1 | .NET 专属 | 升级 .NET 10，改用内置 JSON 多态 | [0002-1-dotnet10-json-polymorphism.md](0002-1-dotnet10-json-polymorphism.md) |
| 3 | `b099e4e` | 工具注册表与 JSON Schema 校验 | [0003-tool-registry-and-schema-validation.md](0003-tool-registry-and-schema-validation.md) |
| 4 | `249f88e` | 流式回填 streamAssistantResponse | [0004-stream-assistant-response.md](0004-stream-assistant-response.md) |
| 5 | `2044c54` | 三阶段工具执行 prepare/execute/finalize | [0005-three-phase-tool-execution.md](0005-three-phase-tool-execution.md) |
| 6 | `56177ab` | 统一的 Provider 接口与双失败模型 | [0006-provider-interface.md](0006-provider-interface.md) |
| 7 | `a7d5b8c` | 批量工具执行：并行与串行 | [0007-batch-tool-execution.md](0007-batch-tool-execution.md) |
| 8 | `ddb5cc9` | 共享传输层：SSE + 重试 + 双看门狗 | [0008-sse-transport.md](0008-sse-transport.md) |
| 9 | `7203bb1` | 思考等级的三阶段归一化 | [0009-thinking-normalization.md](0009-thinking-normalization.md) |
| 10 | `3aad93e` | 模型注册表与 Provider 目录 | [0010-model-registry.md](0010-model-registry.md) |
| 10.1 | .NET 专属 | 修复：先有目录再登记 provider 会失败 | [0010-1-catalog-override-fix.md](0010-1-catalog-override-fix.md) |
| 11 | `5dec471` | OAuth 与 API Key 解析 | [0011-credentials.md](0011-credentials.md) |
| 12 | `f26301a` | 第一个内置工具 read | [0012-read-tool.md](0012-read-tool.md) |
| 12.1 | .NET 专属 | 修复：read 失败时标记为错误 | [0012-1-read-error-flag.md](0012-1-read-error-flag.md) |
| 13 | `8cc630b` | write 工具 | [0013-write-tool.md](0013-write-tool.md) |
| 14 | `91e1939` | 带 diff 的 edit 工具 | [0014-edit-tool.md](0014-edit-tool.md) |
| 14.1 | .NET 专属 | 优化：diff 先裁掉首尾相同的行 | [0014-1-diff-trim.md](0014-1-diff-trim.md) |
| 15 | `9c182a4` | bash 工具：流式输出、超时与取消 | [0015-bash-tool.md](0015-bash-tool.md) |
| 15.1 | .NET 专属 | 修复：bash 进程清理（Job Object、宽限期、找不到 bash 报错） | [0015-1-process-cleanup.md](0015-1-process-cleanup.md) |
| 16 | `ef6b8eb` | 搜索工具 grep / find / ls，遵守 .gitignore | [0016-search-tools.md](0016-search-tools.md) |
| 17 | `95f8f97` | 进程内沙箱与密钥脱敏 | [0017-sandbox.md](0017-sandbox.md) |
| 17.1 | .NET 专属 | 修复：沙箱的 fail-open（允许清单、动态命令名、重叠脱敏、悬空链接） | [0017-1-sandbox-fail-open.md](0017-1-sandbox-fail-open.md) |
| 18 | `d879f9b` | 两层的 Agent 循环 runLoop | [0018-agent-loop.md](0018-agent-loop.md) |
| 18.1 | .NET 专属 | 修复：运行结果单独记录，不再靠下标 | [0018-1-run-messages.md](0018-1-run-messages.md) |
| 19 | `16af03b` | Anthropic 流式解码器 | [0019-anthropic-decoder.md](0019-anthropic-decoder.md) |
| 20 | `0d7bf81` | OpenAI 兼容解码器 | [0020-openai-decoder.md](0020-openai-decoder.md) |
| 21 | `5f374f4` | Gemini 解码器（generateContent） | [0021-gemini-decoder.md](0021-gemini-decoder.md) |
| 21.1 | .NET 专属 | Gemini 的新接口 Interactions API | [0021-1-gemini-interactions.md](0021-1-gemini-interactions.md) |
| 21.2 | .NET 专属 | 别丢掉 thoughtSignature | [0021-2-thought-signature.md](0021-2-thought-signature.md) |
| 22 | `41bf758` | 第一批 Provider（OpenRouter、Ollama、Bedrock） | [0022-first-providers.md](0022-first-providers.md) |
| 22.1 | .NET 专属 | 让 Anthropic 请求符合 API 规则 | [0022-1-anthropic-request-fixes.md](0022-1-anthropic-request-fixes.md) |
| 23 | `58a0b05` | faux provider 与循环集成测试 | [0023-faux-provider.md](0023-faux-provider.md) |
| 24 | `59957c5` | headless 运行模式与 pinet 命令 | [0024-headless-cli.md](0024-headless-cli.md) |
| 24.1 | .NET 专属 | 用真实 Gemini 流量验证与修复 | [0024-1-gemini-live.md](0024-1-gemini-live.md) |
| 25 | `b9548ff` | 系统提示组装与 AGENTS.md 注入 | [0025-system-prompt.md](0025-system-prompt.md) |
| 26 | `2e50015` | 分层配置系统 | [0026-layered-config.md](0026-layered-config.md) |
| 27 | `a2f2573` | 交互式 TUI | [0027-interactive-tui.md](0027-interactive-tui.md) |
| 28 | `858c18f` | 会话持久化与恢复 | [0028-session-persistence.md](0028-session-persistence.md) |
| 28.1 | .NET 专属 | 打断之后，对话还能继续 | [0028-1-context-repair.md](0028-1-context-repair.md) |
| 29 | `1644cc6` | 子 agent、skills 和斜杠命令 | [0029-subagents-skills-slash.md](0029-subagents-skills-slash.md) |
| 29.1 | .NET 专属 | 没有 index 的并行工具调用 | [0029-1-parallel-calls-without-index.md](0029-1-parallel-calls-without-index.md) |
| 30 | `5c285b2` | 动手拆分之前，先写计划 | [0030-split-plan.md](0030-split-plan.md) |
| 31 | `5541593` | 抽出最底层 AgentCore | [0031-agentcore.md](0031-agentcore.md) |
| 32 | `4798241` | 抽出 Provider 层 | [0032-provider-project.md](0032-provider-project.md) |
| 33 | `95556ee` | 抽出工具层 AgentTool | [0033-agenttool-project.md](0033-agenttool-project.md) |
| 33.1 | .NET 专属 | 不让模型拿到你的 API key | [0033-1-keep-the-key.md](0033-1-keep-the-key.md) |
| 34 | `ad12e0f` | 抽出运行时 Runtime | [0034-runtime-project.md](0034-runtime-project.md) |
| 35 | `db5b978` | 删除 PiNet.Agent | [0035-delete-agent-project.md](0035-delete-agent-project.md) |
| 36 | `6f5e549` | 用测试守住分层 | [0036-layering-tests.md](0036-layering-tests.md) |
| 37 | `4d90a5b` | 默认模型换成 openrouter/free | [0037-default-model.md](0037-default-model.md) |
| 38 | `af597d0` | 参数解析改用 pflag 的规则 | [0038-posix-flags.md](0038-posix-flags.md) |
| 39 | `61a85b2` | TUI 的主题层 | [0039-tui-theme.md](0039-tui-theme.md) |
| 40 | `313a710` | 中文输入和行内编辑 | [0040-text-input.md](0040-text-input.md) |
| 41 | `ee52264` | 按宽度排版 | [0041-text-layout.md](0041-text-layout.md) |
| 42 | `efc2dad` | 滚动查看历史 | [0042-transcript-scroll.md](0042-transcript-scroll.md) |
| 43 | `3e917b5` | 运行动画和工具卡片 | [0043-spinner.md](0043-spinner.md) |
| 44 | `246fd94` | 显示 Markdown | [0044-markdown.md](0044-markdown.md) |
| 45 | `5bef487` | 谁在说话：角色标记 | [0045-role-prefix.md](0045-role-prefix.md) |
| 46 | `c2960ff` | 验收：TUI 需求文档 | [0046-tui-acceptance.md](0046-tui-acceptance.md) |
| 47 | `6c9cde9` | 换一个模型继续聊：动作命令 | [0047-action-commands.md](0047-action-commands.md) |
| 48 | `4b279fe` | 模型菜单：预设目录和 NVIDIA | [0048-model-catalog.md](0048-model-catalog.md) |
| 49 | `7868410` | 免费模型 | [0049-free-models.md](0049-free-models.md) |
| 49.1 | .NET 专属 | 429 要说明原因 | [0049-1-say-why.md](0049-1-say-why.md) |
| 49.2 | .NET 专属 | 要等太久，就直接说 | [0049-2-long-waits.md](0049-2-long-waits.md) |
| 50 | `4e41e3f` | 一个坏文件，不该影响其他文件 | [0050-tolerant-skills.md](0050-tolerant-skills.md) |
| 51 | `4b9af6c` | 命令菜单和模型选择器 | [0051-menu-and-picker.md](0051-menu-and-picker.md) |
| 52 | [路线图](roadmap.md)第 1 组 | 一个核心，两个界面：行式 REPL | [0052-one-core-two-front-ends.md](0052-one-core-two-front-ends.md) |
| 53 | [路线图](roadmap.md)第 2 组 | 先问，再动手：信任目录、执行前确认、工具名单 | [0053-ask-before-acting.md](0053-ask-before-acting.md) |
| 54 | [路线图](roadmap.md)第 3 组 | 对话太长时，先写摘要：上下文压缩 | [0054-compaction.md](0054-compaction.md) |
| 55 | [路线图](roadmap.md)第 4 组 | 看清每一次工具调用：状态、展开、差异 | [0055-tool-cards.md](0055-tool-cards.md) |
| 56 | [路线图](roadmap.md)第 4 组 | 状态栏，以及 git status 的陷阱 | [0056-status-bar.md](0056-status-bar.md) |
| 57 | [路线图](roadmap.md)第 5 组 | 多行输入、历史和长粘贴 | [0057-input-box.md](0057-input-box.md) |
| 58 | [路线图](roadmap.md)第 5 组 | 鼠标、选择和剪贴板 | [0058-mouse-and-clipboard.md](0058-mouse-and-clipboard.md) |
| 58.1 | .NET 专属 | 准备发布 0.1 | [0058-1-prepare-release.md](0058-1-prepare-release.md) |
| 58.2 | .NET 专属 | 报错要说怎么办 | [0058-2-say-what-to-do.md](0058-2-say-what-to-do.md) |
| 59 | [路线图](roadmap.md)第 6 组 | 配置文件：分层合并，key 只写名字 | [0059-config-file.md](0059-config-file.md) |
| 60 | [路线图](roadmap.md)第 6 组 | 服务商注册表：从模型 ID 到服务商 | [0060-provider-registry.md](0060-provider-registry.md) |
| 61 | [路线图](roadmap.md)第 6 组 | 三种协议：推理内容要送回去 | [0061-three-protocols.md](0061-three-protocols.md) |
| 61.1 | .NET 专属 | OpenRouter 的推理内容也要送回去 | [0061-1-openrouter-reasoning.md](0061-1-openrouter-reasoning.md) |
| 61.2 | .NET 专属 | 用 Gemini 的新接口发请求 | [0061-2-gemini-interactions-driver.md](0061-2-gemini-interactions-driver.md) |
| 62 | [路线图](roadmap.md)第 6 组 | 在线列出模型，每个模型的上下文上限 | [0062-model-directory.md](0062-model-directory.md) |
| 63 | [路线图](roadmap.md)第 6 组 | 思考等级：`/think` | [0063-thinking-levels.md](0063-thinking-levels.md) |
| 64 | [路线图](roadmap.md)第 7 组 | 会话树：`/tree`、`/fork`、`/clone` | [0064-session-tree.md](0064-session-tree.md) |
| 65 | [路线图](roadmap.md)第 7 组 | 导出、分享，和 `-p` 的会话 | [0065-export-and-share.md](0065-export-and-share.md) |
| 66 | [路线图](roadmap.md)第 8 组 | 看清改动，撤销改动 | [0066-diff-and-rewind.md](0066-diff-and-rewind.md) |
| 67 | [路线图](roadmap.md)第 8 组 | 任务列表和后台命令 | [0067-todo-and-background.md](0067-todo-and-background.md) |
| 68 | [路线图](roadmap.md)第 8 组 | 读取网页和搜索 | [0068-web-fetch-and-search.md](0068-web-fetch-and-search.md) |
| 69 | [路线图](roadmap.md)第 8 组 | 把图片发给模型 | [0069-images.md](0069-images.md) |
| 70 | [路线图](roadmap.md)第 9 组 | 提醒模型，限制工具结果 | [0070-reminders-and-limits.md](0070-reminders-and-limits.md) |
| 71 | [路线图](roadmap.md)第 9 组 | 失败重试、统计和 `/status` | [0071-retry-and-status.md](0071-retry-and-status.md) |
| 72 | [路线图](roadmap.md)第 10 组 | 让模型自己选用 skill | [0072-skills-by-the-model.md](0072-skills-by-the-model.md) |
| 73 | [路线图](roadmap.md)第 10 组 | 命令模板的参数和项目命令 | [0073-command-templates.md](0073-command-templates.md) |
| 74 | [路线图](roadmap.md)第 11 组 | 把工作交给子 agent：`task` 工具 | [0074-task-tool.md](0074-task-tool.md) |
| 75 | [路线图](roadmap.md)第 11 组 | 两个进程怎样对话：JSON-RPC | [0075-json-rpc.md](0075-json-rpc.md) |
| 75.1 | .NET 专属 | 限额用完了，等到它恢复 | [0075-1-wait-for-the-limit.md](0075-1-wait-for-the-limit.md) |
| 76 | [路线图](roadmap.md)第 12 组 | 工具执行前后，运行你的脚本：hooks | [0076-tool-hooks.md](0076-tool-hooks.md) |
| 77 | [路线图](roadmap.md)第 12 组 | 测试没有通过，就不能停：其他时刻的 hooks | [0077-lifecycle-hooks.md](0077-lifecycle-hooks.md) |
| 78 | [路线图](roadmap.md)第 13 组 | 给它一个目标，然后离开：`/goal` | [0078-goal.md](0078-goal.md) |
| 78.1 | .NET 专属 | 偶尔失败的测试，说的是真话：结束每一个进程 | [0078-1-hold-every-process.md](0078-1-hold-every-process.md) |
| 79 | [路线图](roadmap.md)第 13 组 | 旁边问一句，过一会儿再看：`/btw` 和提醒 | [0079-asides-and-reminders.md](0079-asides-and-reminders.md) |
| 80 | [路线图](roadmap.md)第 14 组 | 关闭以后，仍然记得：长期记忆 | [0080-memory.md](0080-memory.md) |
| 81 | [路线图](roadmap.md)第 14 组 | 上周我们说过什么？搜索以前的对话 | [0081-session-search.md](0081-session-search.md) |
| 82 | [路线图](roadmap.md)第 16 组 | 使用别人写的工具，MCP 插件 | [0082-mcp.md](0082-mcp.md) |
| 83 | [路线图](roadmap.md)第 17 组 | 让别的程序也能使用 agent，SDK | [0083-sdk.md](0083-sdk.md) |
| 83.1 | `48e3a37`，设计不同 | 启动时的 logo | [0083-1-logo.md](0083-1-logo.md) |
