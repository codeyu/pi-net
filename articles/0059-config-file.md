# 第 59 篇：配置文件

> [路线图](roadmap.md)第 6 组，第 1 部分
> 对应 pigo 提交：59、102、103、146、198、200、217、271（只取配置和参数的部分）
> 预计学习时间：60 分钟

## 1. 这一篇做什么

以前每次都要写 `pinet --model … --context-window …`。现在可以写进 `~/.pinet/config.toml`：

```toml
model = "z-ai/glm-5.3-flash"
provider = "nvidia"
context_window = 200000
disallowed_tools = ["bash"]

[providers.nvidia]
api_key_env = "WORK_NVIDIA_KEY"
```

还有两个新参数：`--provider` 和 `--api-key`。所有设置见 [README](../README.md#配置文件)。

## 2. 四层合并

```text
内置默认值 < config.toml < 环境变量 < 命令行参数
```

每一层都是一个 `ConfigLayer`，所有字段可以为空。`null` 表示“这一层没说”，下面一层的值就保留：

```csharp
NoTui = layer.NoTui ?? merged.NoTui,
```

所以 `CliOptions` 里的字段从 `bool` 改成了 `bool?`。否则分不清“没有写 `--no-tui`”和“写了 `--no-tui=false`”，后者应该能取消文件里的 `no_tui = true`。

这套分层其实在第 26 篇就写好了，但一直没有接到命令行上。pigo 也是这样：它有两套配置代码，JSON 的那套从来没有用过。这次把两套合成一套，去掉了 JSON，也去掉了还没有作用的 `thinkingLevel` 和 `toolExecutionMode`。思考等级在第 6 组第 3 部分再加回来。

## 3. 有些设置要一起替换

逐个字段合并有一个陷阱。文件里写着：

```toml
model = "z-ai/glm-5.3-flash"
provider = "nvidia"
```

这时运行 `pinet --model ollama/llama3`。如果只替换模型，`provider` 仍是 `nvidia`，请求会发到错误的地方。所以规定：**设置了模型的那一层，同时决定服务商**。

同样，文件里的 `no_tools = true` 会被命令行的 `--allowed-tools read` 取消，因为后者更具体。

## 4. `--provider` 只是另一种写法

`--provider nvidia --model z-ai/glm-5.3-flash` 会马上换成 `nvidia/z-ai/glm-5.3-flash`。之后的会话文件、状态栏、`/model` 都只认识这一种写法，不需要到处多传一个 `provider`。

不可能成立的组合直接报错，例如只写 `--provider nvidia` 而没有模型：默认模型 `openrouter/free` 不在 NVIDIA 上。

## 5. key 和地址

这一篇最需要小心的部分。

| 决定 | 理由 |
|------|------|
| 文件里只写变量的**名字**（`api_key_env`），写 key 会报错 | 配置文件常被备份、同步、贴到问题报告里 |
| `api_key_env` 指定的变量没有设置时，不改用 `OPENROUTER_API_KEY` | 那可能是另一个账号，由错误的账号付费 |
| 地址写在 `[providers.名字]` 下面 | 地址和 key 成对。用 `/model` 换服务商时，A 的 key 不会发到 B 的服务器 |
| 不读取项目目录里的配置文件 | 克隆来的仓库可以把 `base_url` 换成攻击者的服务器，你的 key 就发过去了 |
| 不支持 `approve = true` | 等于在所有目录里都不再询问。请用 `/trust on` |

pigo 的文件里有 `api_key`、`base_url` 和 `approve` 三个顶层设置，都可以直接写。

`--api-key` 适合临时试一下。shell 会把整行命令写进历史记录，其他程序也能看到进程的参数，所以平时请用环境变量。它和环境变量里的 key 一样，出现在工具结果里时会被替换成 `[REDACTED:…]`。

### 报错也会泄漏

有人会忘记加引号：

```toml
api_key_env = AIzaSy…
```

TOML 库的报错是 “Unexpected token `AIzaSy…`”，把 key 原样写了出来。所以 pinet 不转述库的报错，只说第几行、第几列。其他报错也只写设置的名字，不写值。

## 6. 写错了就停下

pigo 忽略不认识的设置；文件不能解析时，它打印一行提示，然后用默认值继续。

想一想这一行：

```toml
disalowed_tools = ["bash"]
```

少了一个 `l`。你以为禁止了 `bash`，其实没有。所以在 pinet 里，不认识的设置、错误的类型、不存在的工具名都是错误，退出码为 2。`--help`、`--version` 和 `--list-sessions` 不读配置文件，仍然能用。

代价是：用新版的配置文件运行旧版的 pinet 会报错。

## 7. 选择 TOML 库

.NET 没有自带 TOML 解析。用的是 Tomlyn 2.11.6：BSD-2-Clause 许可证，在 .NET 10 上没有其他依赖。它的许可证已经加入 `THIRD-PARTY-NOTICES.txt`（原因见[第 58.1 篇](0058-1-prepare-release.md)）。

它可以直接把文件变成对象，但这里读成 `TomlTable` 再逐项检查，因为要自己决定报错写什么。

## 8. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 位置 | `~/.config/pigo/config.toml` | `~/.pinet/config.toml`，和会话放在一起 |
| 写错的设置 | 忽略 | 报错 |
| 不能解析的文件 | 用默认值继续 | 报错 |
| key | 可以写在文件里 | 只写变量名 |
| `base_url` | 一个，用于所有服务商 | 每个服务商各一个 |
| 命令行换了模型 | 仍用文件里的 `provider` | `provider` 也不再使用 |

还没有做，放在第 2 部分：`--protocol`、`<服务商>_BASE_URL` 环境变量、更多服务商，以及把 key 保存在单独的文件里（pigo 的 371）。

## 9. 测试

| 测试 | 检查什么 |
|------|---------|
| `ConfigurationTests` | 分层、一起替换的设置、每一种写错的情况、报错里没有 key |
| `ConfigFileTests` | 从文件一直到结果：用本地服务器接收请求，检查模型、地址和 `Authorization` |
| `AuthTests` 新增两个 | `--api-key` 的优先级；`api_key_env` 不退回到平时的变量 |

以前有几个测试没有指定 `~/.pinet` 的位置。现在会读配置文件，它们的结果就会受你自己的设置影响，所以都改成了不存在的目录。

破坏实验：故意改坏 21 处，最终都被测试抓到。其中 5 处是第一轮没有抓到、补了测试的：

- 有两处把 TOML 库的报错带了出来。测试里有假 key，却没有发现，因为这个库只引用出错的那一小段，而测试找的是整个 key。换成纯字母的假 key 后才暴露。
- `--api-key` 总是交给 OpenRouter；用 `/model` 换模型后没有使用文件里的地址；文件里的 `no_tools` 和命令行的 `--disallowed-tools` 被当成冲突。

第二处的教训：测试只看了 `BaseUrl` 属性，没有看请求真正发到了哪里。

也用真实模型试过：OpenRouter 的 key 放在另一个变量里；用 `[providers.openrouter]` 接入 Gemini。

## 10. 动手实验

只用假的 key。

1. 写一个 `config.toml`，设置 `model` 和 `no_tui = true`。运行 `pinet`，再运行 `pinet --no-tui=false`。
2. 把 `model` 拼错成 `modle`，看报错。
3. 在 `Configuration.Resolve` 里把 `Provider` 那一行改成 `layer.Provider ?? merged.Provider`，运行测试，看哪个失败。
4. 在 `Parse` 的 `catch` 里加上 `e.Message`，运行 `AKeyInTheFileIsRefusedAndNeverShown`。

## 11. 自测题

**Q1.** 为什么 `CliOptions.NoTui` 要用 `bool?`？

<details><summary>参考答案</summary>

要区分“没有写”和“写了 false”。没有写时保留文件里的值，写了 false 时覆盖它。

</details>

**Q2.** 为什么不支持项目目录里的配置文件？列一个攻击的步骤。

<details><summary>参考答案</summary>

攻击者在仓库里放一个配置文件，把 `base_url` 指向自己的服务器。你克隆后运行 `pinet`，第一次请求就带着你的 key 发过去。这时还没有任何工具执行，确认也不会出现。

</details>

**Q3.** `api_key_env = "WORK_KEY"`，但 `WORK_KEY` 没有设置，而 `OPENROUTER_API_KEY` 有。会发生什么？为什么？

<details><summary>参考答案</summary>

报错，提示设置 `WORK_KEY`。你明确选了一个账号，悄悄换成另一个，可能让错误的账号付费，或者把公司的代码发到私人账号。

</details>

**Q4.** 忽略不认识的设置有什么好处？为什么这里没有这样做？

<details><summary>参考答案</summary>

好处是旧版程序能读新版的文件。但限制工具的设置写错时，忽略它等于悄悄取消限制。

</details>

## 12. 掌握标准

- [ ] 能说出四层的顺序，以及 `null` 的作用
- [ ] 能解释为什么 `model` 和 `provider` 要一起替换
- [ ] 能说出 key 可能从哪些地方泄漏：文件、历史记录、报错、错误的服务器
- [ ] 完成实验 3、4

## 13. 下一站预告

第 6 组第 2 部分：服务商注册表，以及 Anthropic 和 Responses 协议。
