# pi-net

[![NuGet](https://img.shields.io/nuget/v/PiNet.Cli.svg)](https://www.nuget.org/packages/PiNet.Cli)
[![CI](https://github.com/codeyu/pi-net/actions/workflows/ci.yml/badge.svg)](https://github.com/codeyu/pi-net/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/codeyu/pi-net/blob/main/LICENSE)

`pinet` 是一个运行在终端里的 AI 编程助手（coding agent），用 C# / .NET 编写。它能读写你项目里的文件、搜索代码、执行 shell 命令，并把过程流式显示出来。

本项目用 C# 重新实现 [pigo](https://github.com/smallnest/pigo)（pi agent 的 Go 实现），每一步都配有中文学习文章，见 [articles/](https://github.com/codeyu/pi-net/tree/main/articles)。

> 当前版本 0.1.0-beta.1，是预览版，接口和行为都可能变化。各版本的变化见 [CHANGELOG.md](https://github.com/codeyu/pi-net/blob/main/CHANGELOG.md)。

## 安装

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download) 或更高版本。

```powershell
dotnet tool install --global PiNet.Cli --prerelease
```

现在只有预览版，所以要写 `--prerelease`。安装后在任意目录运行 `pinet`。

更新与卸载：

```powershell
dotnet tool update --global PiNet.Cli --prerelease
```

```powershell
dotnet tool uninstall --global PiNet.Cli
```

## 快速开始

1. 设置 API key（默认走 [OpenRouter](https://openrouter.ai)）：

   ```powershell
   $env:OPENROUTER_API_KEY = "<你的 key>"
   ```

   ```bash
   export OPENROUTER_API_KEY="<你的 key>"
   ```

2. 进入你的项目目录，直接运行，进入交互界面：

   ```powershell
   pinet
   ```

3. 或者一次性执行一个任务，打印结果后退出：

   ```powershell
   pinet -p "读一下 README，总结这个项目是做什么的"
   ```

## 运行方式

### 交互式 TUI

不带 prompt、且输出是终端时，`pinet` 进入全屏界面：

| 操作 | 效果 |
|------|------|
| 输入后按 Enter | 发送给 agent |
| agent 运行中输入并按 Enter | 插话（steering）：在下一轮工具调用后交给模型 |
| agent 运行中按 Ctrl+C | 打断当前任务 |
| 空闲时连按两次 Ctrl+C，或输入 `/exit` | 退出 |
| `\` 然后 Enter | 换行；终端支持时也可以用 Shift+Enter 或 Alt+Enter |
| ↑ / ↓ | 在输入框里移动；到了第一行或最后一行，取出以前的输入 |
| 滚轮、PgUp / PgDn、Ctrl+↑ / Ctrl+↓ | 滚动对话；发送消息后回到最新内容 |
| 用鼠标拖动，然后按 Ctrl+C | 选择并复制；这时 Ctrl+C 不会打断任务 |
| Ctrl+O | 展开或收起所有工具的参数和结果，以及你发送的长消息 |
| 粘贴 | 保留换行。超过 5 行或 1000 个字符时显示成 `[Pasted text #1 +30 lines]`，发送时换回全文 |
| 右键、Ctrl+V | 在 Windows 本机上粘贴；其他情况请用终端自己的粘贴键 |
| Alt+V、Ctrl+V、右键 | 粘贴图片，显示成 `[Image #1]`。Windows Terminal 自己占用 Ctrl+V，请用 Alt+V |

启动时显示 logo、版本和会话编号；窗口太窄，或者终端是旧的中日韩控制台时，只显示一行文字。

想用终端自己的选择功能时，多数终端可以按住 Shift 再拖动。

#### 发送图片

在消息里写图片的路径，三种方式（全屏界面、`--no-tui`、`-p`）都可以：

```text
@image:shot.png 这个界面哪里不对？
比较 @image:"my photo.png" 和 ![旧的](old.png)
@image:clipboard 这个报错是什么意思？
```

- 支持 PNG、JPEG、GIF、WebP，每张最多 7.5 MB。
- `![…](路径)` 只在文件存在时才发送图片；`@image:` 找不到文件时会报错，整条消息都不发送。
- 粘贴图片在 Windows 上可用；macOS 用系统自带的 `osascript`，Linux 需要 `wl-paste` 或 `xclip`，这两个系统还没有测试过。通过 SSH 时不能粘贴。
- 模型必须能看图片。已知不能看时，pinet 会直接说明。
- 图片保存在会话文件里，之后每次请求都会再发送，直到对话被压缩。

工具调用前面的标记：`⚙` 运行中，`✓` 成功，`!` 失败或被中断。

最下面一行显示模型、上下文用了多少、git 分支和当前目录。改动的文件数只在你信任的目录里显示（见 `/trust`）：`git status` 会运行仓库配置里指定的程序，所以在其他目录里 pinet 只读取分支名。

输入框支持中文等多字节字符。

不想要颜色时，设置环境变量 `NO_COLOR=1`。

同一个界面里的问题共用一段对话，可以直接追问。对话会自动保存，下次可以接着聊：

```powershell
pinet --continue
```

```powershell
pinet --list-sessions
```

```powershell
pinet --resume <会话 ID>
```

会话保存在 `~/.pinet/sessions/`（设置了 `PINET_HOME` 时是 `$PINET_HOME/sessions/`）。文件是**明文**，包含 agent 读过的文件内容，不会自动清理；不需要时直接删除对应的 `.jsonl` 文件。

分享会话，或者带到另一台电脑：

```powershell
pinet --export <会话 ID> --output chat.html
```

| 文件 | 用途 |
|------|------|
| `.md`、`.html` | 给人看。只有当前的对话；密钥、密码和你的用户目录会被替换 |
| `.jsonl` | 用 `/import` 接着聊。包含所有内容，**密钥也在里面**，不要分享 |

> 替换只认识常见的写法，不认识人名和内部信息。分享之前请自己看一遍。也不要导入不信任的人给的文件：里面的对话会发给模型。

> 注意：恢复会话时不会恢复当时的模型。之前用了 `--model` 或 `--base-url`，恢复时要再写一次。

#### 斜杠命令

把常用的 prompt 存成 `~/.pinet/commands/<名字>.md`，在界面里用 `/<名字> 参数` 调用。例如 `~/.pinet/commands/review.md`：

```markdown
---
description: 审查一个文件
argument-hint: <文件> [重点]
---
审查 $1，重点看${2:-会导致错误的问题}。
```

输入 `/review src/a.cs`，`$1` 会换成 `src/a.cs`；没有第二个参数，所以使用默认的文字。

| 写法 | 意思 |
|------|------|
| `$1`、`$2` | 第几个参数；有空格的参数用引号括起来 |
| `$ARGUMENTS`、`$@` | 输入的全部内容 |
| `${1:-文字}` | 没有这个参数时用这段文字 |
| `${@:2}` | 从第 2 个参数开始的全部内容 |
| `\$1` | 就是 `$1` 这两个字符 |

模板没有用到的参数会加在最后。`argument-hint` 只是显示给你看的提示。

项目可以有自己的命令，放在项目的 `.pinet/commands/` 里。**信任这个目录之后才能执行**（见 `/trust`），因为命令的内容会作为你的话发给模型。

以 `/` 开头但不认识的命令会报错，不会发给模型。斜杠命令只在交互界面里有效。

`~/.agents/skills/` 里的 skill（`<名字>/SKILL.md` 或 `<名字>.md`）会由模型在需要时自己选用，也可以用 `/<名字> 参数` 调用。这个目录由多个 agent 工具共用；设置 `PINET_SKILLS_DIR` 可以换成别的目录。请注意：

- 用命令调用时，正文会作为你的下一条消息发出。**`allowed-tools` 在这里不起限制作用**，只使用你信任的 skill。
- 所有 skill 的名字和描述会发给模型，正文在用到时才发送。不想让模型自己选用某个 skill，在它的开头写 `disable-model-invocation: true`；完全不用 skill，用 `--no-skills`。
- `read` 可以读 skill 文件夹里的文件，`write` 和 `edit` 不能修改它们。`bash` 不受这个限制，但执行前会询问。
- skill 在启动时读入，修改以后要重新启动。
- 重名时，内置命令优先，其次是你自己的命令，然后是 skill，最后是项目的命令。
- 写错的文件会被跳过，启动时说明原因，不影响其他命令。

输入 `/` 会列出匹配的命令：`↑` / `↓` 选择，`Tab` 补全，`Esc` 关闭。

内置的命令：

| 命令 | 作用 |
|------|------|
| `/model` | 显示当前模型 |
| `/model <模型>` | 从下一条消息开始换用另一个模型，对话保留 |
| `/models` | 打开列表选择模型，打字可以搜索，Enter 切换，Esc 取消 |
| `/models <服务商> [词]` | 向服务商询问它现在有哪些模型，例如 `/models openrouter claude` |
| `/think <等级>` | 让模型多想或少想：`off`、`minimal`、`low`、`medium`、`high`、`xhigh`、`max`，或 `default`（由模型决定） |
| `/help` | 列出所有命令和 skill |
| `/tree` | 列出整个会话，回到之前的位置；从那里继续问，就是一条新的分支，原来的内容还在 |
| `/rewind` | 撤销某个问题之后 `write` 和 `edit` 的改动，对话也回到那里 |
| `/fork` | 从你之前的某个问题之前开始，新建一个会话 |
| `/clone` | 把当前对话复制成一个新会话 |
| `/status` | 显示模型、key 来自哪个变量、上下文、当前目录，以及用了多少 token；不能正常工作时先看这里 |
| `/session` | 显示会话的 ID、文件和大小 |
| `/copy` | 复制最后一条回复 |
| `/jobs` | 列出后台命令；`/jobs stop <编号>` 停止一个 |
| `/hooks` | 列出在工具执行前后等时刻运行的[脚本](#hooks) |
| `/goal <目标>` | 一直工作到[目标](#一直工作到完成)完成；`/goal resume` 继续，`/goal clear` 取消 |
| `/btw <问题>` | [在旁边问一句](#旁边问一句)，agent 工作时也可以；不进入对话 |
| `/reminders` | 列出 agent 给自己定的[提醒](#提醒)；`/reminders stop <编号>` 删除一个 |
| `/memory` | 列出 agent 的[长期记忆](#长期记忆)；`/memory show <名字>`、`/memory delete <名字>` |
| `/history [词]` | 列出或搜索这个项目[以前的对话](#以前的对话) |
| `/mcp` | 列出 [MCP 服务器](#mcp-服务器)和它们的工具 |
| `/export [文件]` | 把对话写成文件，`.md`、`.html` 或 `.jsonl`；不会覆盖已有的文件 |
| `/import <文件>` | 从 `.jsonl` 文件新建一个会话，接着聊 |
| `/trust` | 显示执行前是否会询问；`/trust on`、`once`、`off` 可以改变 |
| `/compact` | 把较早的对话写成摘要，腾出空间 |
| `/exit`、`/quit` | 退出 |

> 注意：`/tree` 和 `/fork` 只改变对话，不恢复文件。`/rewind` 两样都恢复，但只限这次启动之后 `write` 和 `edit` 的改动：命令的改动不能撤销，你后来改过的文件也不会动。重要的内容请用 git。

#### 一直工作到完成

```text
/goal dotnet test 全部通过，不要修改测试
/goal --tokens 200k 把 README 翻译成日语，保存为 README.ja.md
```

模型每次停下，pinet 都会让它继续，直到它说完成了，或者说没有你就不能继续。目标最好可以检查，模型才知道什么时候完成。

它会自己暂停：连续 3 次什么都没做，一共停下 25 次，或者用完了 `--tokens`（输入和输出都算，包括子 agent；会超过一点，因为请求结束后才知道用了多少）。Ctrl+C 和出错也会暂停。之后用 `/goal resume` 继续。没有 `--tokens` 就没有用量的上限。

执行前的确认照常进行，所以离开之前请先想好要不要 `/trust on`。模型说“完成了”不是证据：可以用 `Stop` [hook](#hooks) 运行测试，没有通过就会继续。目标不会保存，退出后要重新输入。

#### 旁边问一句

```text
/btw 这个项目用哪个端口？
```

模型知道现在的对话，但问题和回答不会进入对话，也不保存。全屏界面里，agent 正在工作时也可以问，两边互不影响：旁边的问题只能查看文件和搜索，不能修改，也不会询问你。可以接着问；只输入 `/btw` 会显示之前的问答。没有别的运行时，Ctrl+C 停止它。

每次提问都会带上整个对话，和普通的一次请求花费差不多。

#### 提醒

用自己的话说就可以，例如“10 分钟以后看看构建有没有通过”，或者“每 30 分钟检查一次日志”。到时间了，而且没有别的运行，agent 就自己开始工作。执行前的确认照常进行。

重复的提醒最少间隔 5 分钟。你没有输入，它们连续来了 10 次以后会等着，直到你再输入。提醒只在 pinet 打开时有效，退出后就没有了。

#### 长期记忆

```text
请记住：这个项目的测试要先启动 Docker
以后都用中文回答我
```

以后的对话里，agent 会知道这些。一条记忆只属于当前项目，或者属于所有项目。同一个 Git 仓库的子目录和 worktree 是同一个项目。

保存之前会显示全文并询问你，信任的目录除外。`/memory` 列出所有记忆，`/memory delete <名字>` 删除一条。每条是 `~/.pinet/memory/` 里的一个 Markdown 文件，也可以自己修改。

- 每次对话都会把所有记忆的描述发给模型，不要让它记住密码；看起来像密钥的内容会被拒绝。
- 用 `-p` 时只读取，不保存。
- 移动了项目文件夹，记忆就不在了：在 `~/.pinet/memory/projects/` 里改文件夹的名字，`/memory` 会显示新的位置。

#### 以前的对话

```text
上次关于日志我们决定了什么？
```

模型会搜索这个项目以前的对话，也包括当前对话里已经被压缩的部分。你自己可以用 `/history` 列出它们，用 `/history <词>` 搜索，再用 `pinet --resume <编号>` 接着聊。

搜到的内容会发给现在使用的模型。如果以前用的是本地模型，不想让云端的模型看到，请用 `--no-memory`。

#### 很长的对话

对话接近模型的上限时，pinet 会先让模型把较早的内容写成摘要，之后只发送摘要和最近的消息。这会多用一次请求。你看到的对话和会话文件都保持完整，但模型只知道摘要里的内容，细节可能丢失。

pinet 会向服务商询问模型的上限，最多使用 200000 个 token；问不到时按 128000 计算。想用更多，或者服务商没有说明时，请用 `--context-window` 指定，尤其是本地的 Ollama：它的上限由 Ollama 自己的设置决定，常常小得多。`/model` 会显示当前的数字。

#### 执行前的确认

在交互界面里，执行命令、修改文件或打开网页之前，pinet 会显示完整的命令、改动或网址（写文件和编辑时，较长的内容只显示开头，并说明还有多少行），等你回答：不允许（默认）、只允许这一次、这次会话都允许。`read`、`grep`、`find`、`todo`、`websearch`、`skill`、`task` 不会询问；读取和停止后台命令也不会。子 agent 执行命令、修改文件之前同样会询问，并说明是哪个子 agent。

不想在某个目录里被询问时，可以信任它：

| 命令 | 效果 |
|------|------|
| `/trust on` | 信任当前目录和它的子目录，保存到 `~/.pinet/trust.json` |
| `/trust off` | 不再信任，重新开始询问；也可以用来排除受信任目录里的一个子目录 |
| `/trust once` | 只在这次会话里信任；与启动时加 `--approve` 相同 |

只信任内容可靠的目录：模型读到的文件里，可能有别人写的指令。

### 行式 REPL

终端不支持全屏，或者想用终端自己的滚动和复制时，使用逐行输出的界面：

```powershell
pinet --no-tui
```

会话和斜杠命令与 TUI 相同，`--resume` 和 `--continue` 也可以一起使用。不同之处：

- 回复边生成边显示，保持 Markdown 原文。
- 运行中按 Ctrl+C 停止当前任务；在提示符处按 Ctrl+C 直接退出。
- 执行前的确认用 `y`、`a`、`n` 回答，直接按 Enter 表示不允许。
- 没有插话：运行中输入的内容会成为下一条消息。
- `/models`、`/tree`、`/fork` 以文字列出，用 `/model <模型>`、`/tree <数字>`、`/fork <数字>` 选择。

### 单次执行（headless）

用 `-p`，或直接把 prompt 写在参数后面：

```powershell
pinet -p "给 Program.cs 加上注释"
pinet 列出所有 TODO 注释
```

每次运行都会保存成会话，可以接着问：

```powershell
pinet --continue -p "刚才说的第二点，展开讲讲"
```

不想保存时，加 `--no-session`。

`--output-format stream-json` 会把每个事件输出成一行 JSON，方便脚本或其他程序处理；第一行里有 `sessionId`，可以交给 `--resume`；最后一行里有 `stats`，是请求次数、token 和每个工具的时间：

```powershell
pinet -p "跑一下测试" --output-format stream-json
```

单次执行**不会询问**，因为没有人可以回答。请用工具名单限制它能做的事，例如只读：

```powershell
pinet -p "总结这个项目" --allowed-tools read,grep,find
```

## 命令行参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `-p`, `--print <prompt>` | — | 单次执行的 prompt；也可以写成位置参数 |
| `--model <id>` | `openrouter/free` | 模型 ID；`<服务商>:<模型>` 指定服务商，见[模型与服务商](#模型与服务商) |
| `--provider <名字>` | 由模型 ID 决定 | 与写在模型 ID 前面相同，例如 `--provider groq --model openai/gpt-oss-120b` |
| `--base-url <url>` | 服务商自己的 | 换一个地址 |
| `--protocol <名字>` | 服务商默认的 | `openai`（Chat Completions）、`openai-responses`、`anthropic` 或 `gemini-interactions` |
| `--api-key <key>` | 环境变量 | 只用于这一次运行。shell 会把它写进历史记录，平时请用环境变量 |
| `--output-format <fmt>` | `text` | `text` 或 `stream-json`（仅单次执行） |
| `--no-tui` | 关 | 使用行式 REPL，而不是全屏界面 |
| `--no-tools` | 关 | 不提供任何工具，只聊天 |
| `--allowed-tools <名单>` | 全部 | 只提供这些工具，用逗号分隔，可以重复写 |
| `--disallowed-tools <名单>` | — | 去掉这些工具，优先于 `--allowed-tools` |
| `-a`, `--approve` | 关 | 这次会话里执行前不询问 |
| `--no-skills` | 关 | 不加载 skill |
| `--no-memory` | 关 | 不使用[长期记忆](#长期记忆)和以前的对话，也不保存记忆 |
| `--context-window <n>` | 模型的上限，最多 200000 | 模型能接受多少 token，接近时压缩较早的对话；`0` 表示从不自动压缩 |
| `--thinking-level <等级>` | 由模型决定 | 与 `/think` 相同。模型没有这个等级时，用低一级的；等级越高越慢、越贵 |
| `--list-sessions` | — | 列出保存的会话和它们的第一个问题，然后退出 |
| `--export <id>` | — | 把会话写成 Markdown，然后退出；密钥会被替换 |
| `--output <文件>` | 标准输出 | `--export` 的文件；扩展名决定格式 |
| `--no-session` | 关 | 不保存这次运行（仅单次执行） |
| `--resume <id>` | — | 恢复指定的会话；可以和 `-p` 一起用 |
| `--continue` | — | 恢复最近的会话；可以和 `-p` 一起用 |
| `--version` | — | 显示版本，然后退出 |
| `-h`, `--help` | — | 显示帮助，然后退出 |

长参数用两个横线，值可以写成 `--model x` 或 `--model=x`；`-p` 是 `--print` 的短写。参数写在 prompt 前后都可以。prompt 里有 `--` 开头的词时，请加引号，或者在前面写一个单独的 `--`。

退出码：`0` 成功，`1` 运行失败（如缺少 API key、模型返回错误），`2` 参数或配置文件错误。

## 配置文件

常用的设置可以写进 `~/.pinet/config.toml`（设置了 `PINET_HOME` 时是 `$PINET_HOME/config.toml`）。所有设置都可以省略：

```toml
model = "openrouter/free"
# provider = "nvidia"          # 与 --provider 相同
# context_window = 32000
# thinking_level = "high"
# no_tui = true
# no_skills = true
# no_memory = true
# no_tools = true
# allowed_tools = ["read", "grep", "find"]
# disallowed_tools = ["bash"]

# 每个服务商可以有自己的地址和环境变量
# [providers.openrouter]
# base_url = "https://gateway.example/v1"
# api_key_env = "WORK_OPENROUTER_KEY"   # 变量的名字，不是 key 本身
# protocol = "anthropic"                # 与 --protocol 相同

# 也可以加上 pinet 不认识的服务商，之后写 mygw:<模型>
# [providers.mygw]
# base_url = "http://localhost:8080/v1"
```

- 优先级：命令行参数 > 环境变量 `PINET_MODEL`、`PINET_PROVIDER`、`PINET_THINKING_LEVEL` > 配置文件 > 默认值。
- 在命令行上换了模型时，文件里的 `provider` 不再起作用。
- 文字要加引号。写错的设置会报错，pinet 不会启动。
- key 不能写在这个文件里。
- 设置了 `api_key_env` 时只读这个变量，不会改用平时的变量。
- 不读取项目目录里的配置文件：别人的仓库不应该决定你的 key 发到哪里。

## Hooks

在工具执行前后、agent 准备停下等时刻，运行你自己的脚本。写在 `config.toml` 里：

```toml
# 禁止 rm -r。退出码 2 表示不可以，stderr 是给模型的原因
[[hooks.PreToolUse]]
matcher = "bash"
command = '''
if grep -Eq 'rm +-[a-zA-Z]*r'; then
  echo "rm -r is not allowed here; move the folder to ./trash instead" >&2
  exit 2
fi
'''

# 修改 C# 文件后自动编译，失败时告诉模型
[[hooks.PostToolUse]]
matcher = "write|edit"
timeout = 120    # 秒，默认 60
command = 'case "$PINET_FILE" in *.cs) dotnet build -v q >&2 || exit 2 ;; esac'
```

| 设置 | 说明 |
|------|------|
| `matcher` | 对哪些工具有效：`bash`、`write\|edit`，或正则表达式；不写表示全部 |
| `command` | 用 bash 执行的命令 |
| `timeout` | 最多等多少秒 |

命令从标准输入得到一行 JSON：`event_type`、`session_id`、`project_dir`、`tool_name`、`tool_input`，之后的 hook 还有 `tool_response` 和 `is_error`。常用的内容也在环境变量里：`PINET_EVENT`、`PINET_TOOL`、`PINET_FILE`、`PINET_PROJECT_DIR`。

| 退出码 | `PreToolUse` | `PostToolUse` |
|--------|-------------|---------------|
| 0 | 可以执行 | 没有话说 |
| 2 | 禁止，stderr 是原因 | 把 stderr 告诉模型 |
| 其他，或超时 | **不执行**，并说明 hook 出错 | 只告诉你 |

退出码为 0 时，可以打印 JSON：`{"decision":"block","reason":"…"}`、`{"updatedInput":{…}}`（修改参数，只用于 `PreToolUse`）、`{"additionalContext":"…"}`（告诉模型，用于 `PostToolUse`、`UserPromptSubmit` 和 `SessionStart`）。

其他时刻（没有 `matcher`）：

| 时刻 | 什么时候 | 退出码 2 | 输入里还有 |
|------|---------|---------|-----------|
| `UserPromptSubmit` | 发送一条消息 | 不发送 | `prompt` |
| `Stop` | agent 准备停下 | 让它继续，最多连续 5 次 | `answer`、`sent_on`（已经继续了几次） |
| `SubagentStop` | 子 agent 准备停下 | 同上 | 同上 |
| `SessionStart` | 会话的第一条消息之前 | — | `source`：`startup` 或 `resume` |
| `SessionEnd` | 离开 pinet（默认最多等 10 秒） | — | |
| `Notification` | pinet 在等你回答 | — | `message` |

`UserPromptSubmit` 和 `SessionStart` 打印的普通文字会交给模型。`UserPromptSubmit` 出错时不发送消息；`Stop` 出错时 agent 照常停下。

```toml
# 让模型知道现在的分支和修改
[[hooks.SessionStart]]
command = 'git status --short --branch'

# 改过 C# 文件时，测试通过才能停下
[[hooks.Stop]]
timeout = 300
command = '''
if ! git diff --quiet -- '*.cs' && ! dotnet test -v q > /tmp/out.txt 2>&1; then
  tail -n 20 /tmp/out.txt >&2
  exit 2
fi
'''
```

项目可以有自己的 hook，写在项目的 `.pinet/hooks.toml`，格式相同，**信任目录之后才运行**。`/hooks` 列出所有 hook。修改后要重新启动 pinet。

Hook 能防止常见的错误，但它不是沙箱：同样的事可以用别的命令做到。它以你的身份运行，请只使用你看过的脚本。

## MCP 服务器

[MCP](https://modelcontextprotocol.io) 服务器是给 agent 提供工具的程序。写在 `config.toml` 里，重新启动 pinet 后生效：

```toml
[mcp_servers.chrome]
command = "npx"
args = ["-y", "chrome-devtools-mcp"]
# tools = ["navigate_page", "take_snapshot"]   # 只要这几个工具；省略时是全部
# free_tools = ["take_snapshot"]               # 这几个不用询问
# env = { LOG_LEVEL = "debug" }
# env_vars = ["GITHUB_TOKEN"]                  # 要交给它的密钥：变量的名字，不是值
# cwd = "."                                    # 在当前项目里运行；省略时是 ~/.pinet
# timeout = 300                                # 一次调用最多几秒
# start_timeout = 30                           # 启动最多等几秒
```

工具的名字是 `mcp__服务器__工具`，例如 `mcp__chrome__click`。`--allowed-tools`、`--disallowed-tools` 和 hooks 都可以用这个名字；前两个也可以用 `mcp__chrome` 表示它的全部工具。

- `/mcp` 列出服务器和工具，以及每次请求大约多用多少 token。工具很多时，请用 `tools` 只选需要的。
- 执行前会询问，信任的目录和单次执行（`-p`）除外。服务器以你的身份运行，请只使用你信任的。
- 只支持本机的程序，不支持用网址连接的服务器。模型只能看到文字结果，看不到图片。

## 模型与服务商

| 写法 | 例子 | 服务商 |
|------|------|--------|
| 不写 | `openrouter/free` | OpenRouter |
| `<服务商>:<模型>` | `anthropic:claude-opus-5-6`、`groq:openai/gpt-oss-120b` | 冒号前面的那一家 |
| 能看出作者的名字 | `claude-…`、`gpt-…`、`gemini-…`、`deepseek-…`、`grok-…`、`glm-…`、`kimi-…` | 作者自己的服务 |
| `ollama/<模型>` | `ollama/llama3.3` | 本机的 Ollama，不需要 key |
| `nvidia/<作者>/<模型>` | `nvidia/z-ai/glm-5.3-flash` | NVIDIA |
| 其他 | `openai/gpt-4o`、`qwen/qwen4-max` | OpenRouter |

每家的 key 放在它自己的环境变量里：

| 服务商 | API key 环境变量 | 协议（第一个是默认） |
|--------|------------------|----------------------|
| `openrouter` | `OPENROUTER_API_KEY` | `openai`、`openai-responses`、`anthropic` |
| `anthropic` | `ANTHROPIC_API_KEY` 或 `CLAUDE_API_KEY` | `anthropic` |
| `openai` | `OPENAI_API_KEY` | `openai-responses`、`openai` |
| `google` | `GOOGLE_API_KEY` 或 `GEMINI_API_KEY` | `openai`、`gemini-interactions` |
| `deepseek` | `DEEPSEEK_API_KEY` | `openai`、`openai-responses`、`anthropic` |
| `xai` | `XAI_API_KEY` | `openai`、`openai-responses` |
| `mistral` | `MISTRAL_API_KEY` | `openai` |
| `groq` | `GROQ_API_KEY` | `openai`、`openai-responses` |
| `cerebras` | `CEREBRAS_API_KEY` | `openai` |
| `nvidia` | `NVIDIA_API_KEY` 或 `NVIDIA_NIM_API_KEY` | `openai` |
| `huggingface` | `HF_TOKEN` | `openai` |
| `fireworks` | `FIREWORKS_API_KEY` | `openai` |
| `together` | `TOGETHER_API_KEY` | `openai` |
| `novita` | `NOVITA_API_KEY` | `openai` |
| `vercel-ai-gateway` | `AI_GATEWAY_API_KEY` | `openai` |
| `zai` | `ZAI_API_KEY` | `openai`、`anthropic` |
| `zai-coding` | `ZAI_API_KEY` | `openai`、`anthropic` |
| `bigmodel` | `ZHIPUAI_API_KEY` | `openai` |
| `bigmodel-coding` | `ZHIPUAI_API_KEY` | `openai` |
| `moonshotai` | `MOONSHOT_API_KEY` | `openai` |
| `moonshotai-cn` | `MOONSHOT_API_KEY` | `openai` |
| `kimi-coding` | `KIMI_API_KEY` | `openai`、`anthropic` |
| `minimax` | `MINIMAX_API_KEY` | `anthropic`、`openai` |
| `minimax-cn` | `MINIMAX_CN_API_KEY` | `anthropic` |
| `dashscope` | `DASHSCOPE_API_KEY` | `openai` |
| `volcengine` | `ARK_API_KEY` 或 `VOLCENGINE_API_KEY` | `openai` |
| `qianfan` | `QIANFAN_API_KEY` | `openai` |
| `hunyuan` | `HUNYUAN_API_KEY` | `openai` |
| `ollama` | 不需要 | `openai`、`openai-responses`、`anthropic` |

地址都已确认存在，但只有 `openrouter` 和 `google` 真正对话过。用其他服务商遇到问题时，请告诉我们。`/models` 会列出全部服务商。

默认的 `openrouter/free` 不收费，但仍需要 OpenRouter 的 key。使用前请了解：

- **每次请求随机选一个免费模型**，质量会有波动。想固定用一个，可以指定以 `:free` 结尾的模型，例如 `--model nvidia/nemotron-3-ultra-550b-a55b:free`；去掉 `:free` 就是收费的版本。
- **免费模型常常繁忙**，会返回 `429`，并说明原因。pinet 会自动再试两次，并按服务器要求的时间等待，等 5 秒以上时会显示 `trying again in … seconds`；服务器要求等 60 秒以上时，直接报告，不再等待。过一会儿再试，或者用 `/model` 换一个。`/models` 会列出一些。
- **有次数限制**：每分钟 20 次；累计充值不到 10 美元额度时，每天 50 次。一个任务会请求多次。以 [OpenRouter 的说明](https://openrouter.ai/docs/api/reference/limits)为准。
- **部分服务商可能用请求内容训练模型**。处理私有代码前，先检查 [OpenRouter 的隐私设置](https://openrouter.ai/settings/privacy)。

接入其他服务器时，在配置文件里加一个服务商（见上一节），或者临时写：

```powershell
pinet --provider box --base-url http://localhost:8080/v1 --model my-model
```

> 只写 `--base-url` 而不写服务商时，按 OpenRouter 处理，会把 `OPENROUTER_API_KEY` 发到这个地址；地址是 11434 端口时按 Ollama 处理。

API key 只从环境变量或 `--api-key` 读取，pinet 自己不会把它写入会话文件或日志：

- `bash` 执行的命令拿不到正在使用的服务商的 key，也拿不到配置文件里写了的那些服务商的 key；其他环境变量照常可用。
- 工具结果里出现已知 provider 的 key 或常见格式的密钥时，会替换成 `[REDACTED:名称]`，再发给模型和写入会话文件。

这能防止无意的泄漏，但不是安全边界：命令仍以你的权限运行。不要在不信任的内容上使用。

## 内置工具

| 工具 | 作用 |
|------|------|
| `read` | 读取文件 |
| `write` | 写入文件 |
| `edit` | 按片段替换修改文件 |
| `grep` | 按内容搜索 |
| `find` | 按文件名查找 |
| `bash` | 执行 shell 命令，也可以放在后台 |
| `bash_output`、`kill_bash` | 读取后台命令的输出，停止后台命令 |
| `webfetch` | 读取网页，转成 Markdown；不运行 JavaScript，也没有登录 |
| `websearch` | 搜索网页，返回标题、网址和摘要 |
| `skill` | 加载一个 skill 的正文；没有 skill 时没有这个工具 |
| `todo` | 列出步骤，显示进度 |
| `task` | 把一部分工作交给子 agent，只收回报告 |

工作可以分成互相独立的几部分时，模型会用 `task` 启动几个子 agent 同时做，也可以直接要求它这样做。子 agent 使用相同的模型和工具，知道当前目录和 `AGENTS.md`，但是看不到你们的对话，也不能再启动子 agent。它们的请求和 token 计入 `/status`。

同时最多有 4 个子 agent，用环境变量 `PINET_MAX_SUBAGENTS` 可以改成 1 到 16。子 agent 会很快用完免费额度的每分钟次数，这时请设置成 1；不想使用时，用 `--disallowed-tools task`。

文件类工具以当前目录为根，不能访问当前目录以外的路径；`bash` 在当前目录下执行，不受这个限制。

很长的结果只保留开头和结尾，并告诉模型少了多少：`bash` 最多 30000 个字符，其他工具最多 100000 个；一次回复的所有结果加起来，最多占上下文的一半。

网页暂时打不开、搜索服务繁忙，或者文件被其他程序占用时，pinet 会自动再试两次。`bash` 的命令从不自动重复执行。

后台命令结束时，或者任务列表因为压缩而看不到时，pinet 会自动告诉模型，并在界面上显示 `told the model: …`。

后台命令（例如开发服务器）在 pinet 退出时会停止。它们的工具跟随 `bash`：禁用 `bash`，它们也会去掉。

`websearch` 不需要 key 就能用，这时通过 DuckDuckGo 搜索。但是连续搜索几次以后，DuckDuckGo 会把 pinet 当成机器人，拒绝回答。经常使用时，请设置 `TAVILY_API_KEY` 或 `BRAVE_API_KEY`（两个都有时用 Tavily）。搜索的内容会发给这些公司。

> **Windows 用户**：`bash` 工具需要 [Git for Windows](https://git-scm.com/download/win)（Git Bash）。找不到时只有这个工具会报错，其他工具不受影响。

> **安全提示**：交互界面会在执行命令、修改文件、打开网页之前询问，单次执行（`-p`）、`--approve` 和受信任的目录不会。确认不是隔离：你同意的命令以你的权限运行，可以做任何事。请在有版本控制的目录里使用，并检查它做的改动；网页里可能有别人写给模型的指令；不想让模型上网时，用 `--disallowed-tools webfetch,websearch`。处理不信任的内容时，请在容器或虚拟机里运行。

## 项目说明：AGENTS.md

如果当前目录里有 `AGENTS.md`，它的内容会加入系统提示，可以在里面写项目约定，比如"用 xUnit 写测试"、"注释用中文"。只读当前目录的这一个文件，不会读上级目录。

## 从源码构建

```powershell
git clone https://github.com/codeyu/pi-net.git
cd pi-net
dotnet test
dotnet run --project src/PiNet.Cli -- -p "hello"
```

打包并从本地安装：

```powershell
dotnet pack src/PiNet.Cli -c Release
dotnet tool install --global --prerelease --add-source ./src/PiNet.Cli/bin/Release PiNet.Cli
```

## 在自己的程序里使用

NuGet 包 [`PiNet`](https://www.nuget.org/packages/PiNet) 让别的 .NET 程序也能使用这个 agent，并且可以调用你的 C# 函数：

```powershell
dotnet add package PiNet --prerelease
```

```csharp
using PiNet;

var agent = new Agent(new() { Model = "anthropic:claude-opus-5-6" });
Console.WriteLine(await agent.AskAsync("这个文件夹里的项目是做什么的？"));
```

默认只能读取当前文件夹。预览版的方法和设置还可能变化。说明见 [PiNet.Sdk](https://github.com/codeyu/pi-net/blob/main/src/PiNet.Sdk/README.md)，完整的例子见 [samples/Quickstart](https://github.com/codeyu/pi-net/tree/main/samples/Quickstart)。

## 学习资料

- [学习计划与进度](https://github.com/codeyu/pi-net/blob/main/articles/learning-plan.md)
- [文章索引](https://github.com/codeyu/pi-net/blob/main/articles/README.md)
- 对照的 Go 实现：[smallnest/pigo](https://github.com/smallnest/pigo)

## 致谢

- [pigo](https://github.com/smallnest/pigo)（MIT，© smallnest）
- 终端界面基于 [Tuinet](https://github.com/lmaslanka/tuinet)（Apache-2.0）
- 用到的所有库和它们的许可证：[THIRD-PARTY-NOTICES.txt](https://github.com/codeyu/pi-net/blob/main/THIRD-PARTY-NOTICES.txt)

## 许可证

[MIT](https://github.com/codeyu/pi-net/blob/main/LICENSE)
