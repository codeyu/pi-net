# 更新日志

## 0.1.0（未发布）

第一个公开版本。

### 功能

- **两个界面**：全屏 TUI，和逐行输出的 REPL（`--no-tui`）；也可以用 `-p` 单次执行，输出文字或 JSON。
- **工具**：读、写、编辑文件，按内容或文件名搜索，执行 shell 命令。
- **执行前询问**：显示完整的命令或改动，可以信任某个目录，也可以用名单限制工具。
- **长对话**：接近模型上限时自动压缩成摘要，也可以用 `/compact`。
- **会话**：自动保存，用 `--continue` 或 `--resume` 恢复。
- **会话分支**：`/tree` 回到之前的位置，换一种问法；`/fork`、`/clone` 新建会话；`/session`、`/copy`。
- **导出和分享**：`/export`、`--export` 写成 Markdown 或网页，自动替换密钥；`.jsonl` 可以用 `/import` 接着聊。
- **单次执行也保存会话**：`--continue` 和 `--resume` 可以和 `-p` 一起用；`--no-session` 不保存。
- **`/rewind`**：撤销 agent 对文件的改动，对话也回到之前；不会覆盖你后来的修改。
- **带颜色的 diff**：`edit` 之后只显示改动的部分，行式 REPL 也能看到。
- **后台命令**：`bash` 可以启动开发服务器而不用等待；用 `/jobs` 查看和停止，pinet 退出时全部停止。
- **任务列表**：步骤多的工作会列出步骤，显示做到了哪里。
- **提醒模型**：后台命令结束时，或者任务列表因为压缩而看不到时，自动告诉模型；界面上显示 `told the model: …`。
- **`/status`**：一个画面显示模型、地址、key 来自哪个变量、上下文、当前目录，以及用了多少 token。
- **自动重试**：网页暂时打不开、搜索服务繁忙、文件被其他程序占用时，自动再试两次；`bash` 的命令从不重复执行。
- **等限额恢复**：模型服务商的限额用完时，按它要求的时间等待（最多 60 秒），并显示还要等多久；Gemini 的免费额度也适用。
- **很长的工具结果**：只保留开头和结尾，并说明少了多少；一次回复的所有结果最多占上下文的一半。
- **网页和搜索**：`webfetch` 读取网页，`websearch` 搜索（DuckDuckGo，或者用 Tavily、Brave 的 key）。
- **图片**：`@image:<路径>`、`@image:clipboard`；在全屏界面里用 Alt+V 粘贴。
- **模型**：29 家服务商，包括 OpenRouter、Anthropic、OpenAI、Google、DeepSeek 和本地 Ollama，也可以添加自己的；用 `/model`、`/models` 切换。
- **在线列出模型**：`/models <服务商> [词]`；自动使用每个模型的上下文上限，最多 200000。
- **思考等级**：`/think`、`--thinking-level`。
- **协议**：OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Gemini Interactions（`--protocol`）。
- **配置文件**：`~/.pinet/config.toml` 保存常用的设置；`--provider` 和 `--api-key` 用于单次运行。
- **输入**：多行、历史、长粘贴折叠、鼠标选择和复制。
- **skill**：模型在需要时自己选用 `~/.agents/skills` 里的 skill，也可以用 `/<名字>` 调用。
- **子 agent**：模型可以把互相独立的部分交给几个子 agent 同时做，只收回报告；它们执行命令、修改文件之前同样会询问。
- **自定义斜杠命令**：参数可以用 `$1`、`${1:-默认值}`、`${@:2}`；项目可以在 `.pinet/commands` 里带自己的命令，信任目录后可用。
- 读取项目的 `AGENTS.md`。

### 已知的限制

- 图片粘贴只在 Windows 上测试过；太大的图片不会自动缩小。
- `webfetch` 不运行 JavaScript。
- 服务商没有说明上下文上限时按 128000 计算，本地的 Ollama 就是这样。
- 不显示模型思考的内容。
- 恢复会话时不恢复当时的模型。
- 会话文件是明文。
- `/tree` 和 `/fork` 只改变对话，不恢复 agent 改过的文件。
- 子 agent 的请求很多，免费额度的每分钟上限很容易用完；可以设置 `PINET_MAX_SUBAGENTS=1`。
- skill 的 `allowed-tools` 不起作用。
- 旧式的中日文 Windows 控制台里，部分符号的宽度不对。建议使用 Windows Terminal。
