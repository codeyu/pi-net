# 更新日志

## 0.1.0（未发布）

第一个公开版本。

### 功能

- **两个界面**：全屏 TUI，和逐行输出的 REPL（`--no-tui`）；也可以用 `-p` 单次执行，输出文字或 JSON。
- **工具**：读、写、编辑文件，按内容或文件名搜索，执行 shell 命令。
- **执行前询问**：显示完整的命令或改动，可以信任某个目录，也可以用名单限制工具。
- **长对话**：接近模型上限时自动压缩成摘要，也可以用 `/compact`。
- **会话**：自动保存，用 `--continue` 或 `--resume` 恢复。
- **模型**：29 家服务商，包括 OpenRouter、Anthropic、OpenAI、Google、DeepSeek 和本地 Ollama，也可以添加自己的；用 `/model`、`/models` 切换。
- **协议**：OpenAI Chat Completions、OpenAI Responses、Anthropic Messages（`--protocol`）。
- **配置文件**：`~/.pinet/config.toml` 保存常用的设置；`--provider` 和 `--api-key` 用于单次运行。
- **输入**：多行、历史、长粘贴折叠、鼠标选择和复制。
- 自定义斜杠命令、`~/.agents/skills` 里的 skill、`AGENTS.md`。

### 已知的限制

- 不能粘贴或发送图片。
- 不知道每个模型的上下文上限，默认按 128000 计算。
- 恢复会话时不恢复当时的模型。
- 会话文件是明文。
- 模型不会自己选用 skill；skill 的 `allowed-tools` 不起作用。
- 旧式的中日文 Windows 控制台里，部分符号的宽度不对。建议使用 Windows Terminal。
