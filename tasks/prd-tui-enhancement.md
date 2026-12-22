# PRD: TUI 增强与中文支持（验收版）

> 改编自 [pigo](https://github.com/smallnest/pigo) 的 `tasks/prd-tui-enhancement.md`（MIT, © smallnest）。
> pigo 在功能全部做完之后才提交这份文档，所以 pi-net 把它当作**验收单**：目标和要求保持不变，每一条写明现在的状态和证据。

## Introduction

第 25 篇的 TUI 能完成对话，但缺少滚动、排版、动画和主题。pigo 还有两个硬缺陷：输入框丢掉中文，换行不考虑中文占两列。pi-net 使用 Tuinet，这两个缺陷从未出现，但仍需要用测试确认。

## Goals

- 正常输入中文和 emoji，按"看起来的一个字符"编辑。
- 换行、截断、光标和对齐按显示宽度计算。
- 长对话可以滚动。
- 五种内容能清楚区分，没有颜色时也可以。
- 运行时有动画，回答按 Markdown 显示。
- 原有的交互语义不变：过期事件的保护、运行中插话、两次 Ctrl+C、恢复会话。

## 用户故事

| pigo | 内容 | 文章 | 状态 |
|------|------|------|------|
| US-001 | 主题层 | [39](../articles/0039-tui-theme.md) | 部分完成：浅色配色没有办法选用 |
| US-002 | 中文输入和编辑 | [40](../articles/0040-text-input.md) | 完成 |
| US-003 | 按宽度排版 | [41](../articles/0041-text-layout.md) | 完成 |
| US-004 | 滚动 | [42](../articles/0042-transcript-scroll.md) | 完成 |
| US-005 | 动画和工具卡片 | [43](../articles/0043-spinner.md) | 完成 |
| US-006 | Markdown | [44](../articles/0044-markdown.md) | 部分完成：没有代码高亮 |
| US-007 | 角色样式 | [45](../articles/0045-role-prefix.md) | 完成 |

## 功能要求

"终端"列表示是否在真实程序里验证过（见下一节）。

| 要求 | 内容 | 状态 | 测试 | 终端 |
|------|------|:--:|------|:--:|
| FR-1 | 输入中文和 emoji | ✅ | `TuiInputTests` | ✅ |
| FR-2 | 按字符移动和删除 | ✅ 字形簇，比要求更细 | `OneBackspaceDeletes…` | ✅ |
| FR-3 | 按显示宽度计算 | ✅ | `TextLayoutTests` | ✅ |
| FR-4 | 不切开宽字符 | ✅ | `WrapKeepsEveryLine…` | ✅ |
| FR-5 | 深色和浅色两套配色 | ⚠️ 浅色存在，但无法选用 | `TuiThemeTests` | 只有深色 |
| FR-6 | 遵守 `NO_COLOR` | ✅ | `WithoutColor…`、`RolesShowWithoutColor` | ✅ |
| FR-7 | 键盘滚动 | ✅ | `TuiScrollTests` | ✅ |
| FR-8 | 在底部时跟随，翻上去后不打断 | ✅ | `NewContent…` 两个 | 只有测试 |
| FR-9 | 改变窗口大小 | ✅ | `ATallerWindow…`、`TheReadersPlace…` | ✅ |
| FR-10 | 运行动画 | ✅ | `TuiSpinnerTests` | ✅ |
| FR-11 | 工具卡片 | ✅ 颜色和标记，没有边框 | `TuiThemeTests` | ✅ |
| FR-12 | Markdown | ⚠️ 没有代码高亮 | `MarkdownViewTests` | ✅ |
| FR-13 | 原有的交互语义 | ✅ | `TuiStateTests`、`TuiAppTests` | ✅ Ctrl+C、恢复会话 |
| FR-14 | 状态机不依赖终端 | ✅ | `TuiStateTests` | 不适用 |

## 在真实程序里的验证

测试使用 `TestTerminal`，没有启动真正的程序。验收时用 Windows 的伪终端（ConPTY）启动编译好的 `pinet.exe`，像终端一样发送按键，再把输出还原成屏幕：

| 步骤 | 结果 |
|------|------|
| 输入 `你好世界`，退格两次 | `你好`，光标在第 6 列 |
| 粘贴带制表符的两行文字 | 合并成一行，没有提前发送 |
| 错误的 API key | 显示 401 错误，可以继续输入 |
| 真实模型：读文件、写文件、说明结果 | 工具卡片、列表、对齐都正确，动画 10 帧都出现 |
| 恢复会话，窗口 10 行，`PgUp`、`↑`、`PgDn` | 滚动正确，提示行出现和消失 |
| 向上翻之后，宽度从 80 改为 50 | 第一行仍是同一条内容 |
| `NO_COLOR=1` | 没有任何颜色，只有粗体 |
| 两次 Ctrl+C | 程序退出，终端恢复原状 |

没有验证：输入法的候选框、鼠标滚轮、字体效果。这些由终端程序决定，需要人来看。

## 不做的事

和 pigo 相同：鼠标选择、模型选择面板、图片输入、会话分支、输入法组合状态、界面翻译。

## 未解决的问题

- **浅色配色怎样选用？** 深色配色里的亮黄色、亮青色在白色背景上不清楚。可以加配置项，或检测终端的背景色。pigo 一直没有解决。
- **代码高亮**：.NET 常用的库不支持 Go 和 bash，或需要原生组件。
- **滚轮**：Tuinet 没有请求终端把滚轮转换成方向键，能不能用取决于终端的默认行为。
