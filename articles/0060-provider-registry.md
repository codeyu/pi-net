# 第 60 篇：服务商注册表

> [路线图](roadmap.md)第 6 组，第 2 部分（上）
> 对应 pigo 提交：59（`--protocol` 的部分）、99～109、139、142～144、217、218、341、348、350、351、359、364（以最终代码为准）
> 预计学习时间：60 分钟

## 1. 这一篇做什么

以前 pinet 只认识三家：OpenRouter、NVIDIA、Ollama。现在有 29 家，也可以接入表里没有的：

```text
pinet --model claude-opus-5-6                       # 看名字就知道是 Anthropic
pinet --model groq:openai/gpt-oss-120b              # 说清楚是哪一家
pinet --model deepseek:deepseek-chat --protocol anthropic
```

三种协议怎么实现，见[下一篇](0061-three-protocols.md)。

## 2. 一张表

以前加一家服务商要改三处：地址在 `Providers.cs`，环境变量在 `Auth.cs`，名单在 `Cli.cs`。现在只有 `ProviderRegistry.cs` 里的一行：

```csharp
new("deepseek", ["DEEPSEEK_API_KEY"],
    (Chat, "https://api.deepseek.com"),
    (Responses, "https://api.deepseek.com"),
    (Messages, "https://api.deepseek.com/anthropic/v1")),
```

名字、放 key 的变量、每种协议的地址。第一个协议是默认的。这就是“单一事实来源”：`/models`、报错、密钥遮盖和 `--provider` 都从这张表得出。

### 地址要跟着协议走

pigo 每家只有一个地址。DeepSeek 的两种协议地址不同，所以在 pigo 里给它换协议，请求会发到不存在的路径。

这里没有地址的组合直接报错，而不是发出去碰运气：

```text
google is not known to speak anthropic, only openai; if it does, give the address too (…)
```

### 地址是试出来的

写进表里之前，每个地址都用**假的 key** 请求了一次。返回“key 不对”说明路径存在，返回 404 说明路径不对。这样发现 pigo 的 minimax 地址是错的，少了 `/v1`。

它只能证明路径存在，不能证明整个流程可用。真正收到过回答的只有 OpenRouter 和 Google。Ollama 在你自己的机器上，没有试。

## 3. 从模型 ID 到服务商

`ModelChoice.Resolve` 按顺序判断：

| 顺序 | 写法 | 例子 | 服务商 |
|------|------|------|--------|
| 1 | `服务商:模型` | `openai:gpt-6` | 冒号前面的那一家 |
| 2 | 以前的写法 | `ollama/llama3`、`nvidia/z-ai/glm` | Ollama、NVIDIA |
| 3 | 能看出作者的短名字 | `claude-…`、`gpt-…`、`gemini-…` | 作者自己的服务 |
| 4 | 其他 | `openai/gpt-4o` | OpenRouter |

为什么用冒号而不用斜杠？因为 `openai/gpt-4o` 已经有意思了：它是 OpenRouter 上那个模型的名字。

冒号也有陷阱。Ollama 用它表示大小：`mistral:7b`，而 `mistral` 正好是一家服务商。所以地址是 11434 端口时，整个名字都算 Ollama 的；其他时候写 `ollama:mistral:7b`。

### 有 `--base-url` 时不猜

`--base-url http://box/v1 --model gpt-oss`：名字以 `gpt-` 开头，按第 3 条会得到 OpenAI。那样 `OPENAI_API_KEY` 就会发到 `box`。所以有自己的地址时不看名字（pigo 也是这样），仍按 OpenRouter 处理，除非你写明服务商。

## 4. 两个参数，只属于开始的服务商

第 59 篇里，`ActiveModel` 要记住 `--base-url` 是给谁的，换模型时再比较。现在 `ModelChoice.For` 在启动时把 `--base-url` 和 `--protocol` 放进那一家的设置里，等于替你写了一段：

```toml
[providers.openrouter]
base_url = "…"
protocol = "…"
```

之后只查设置，不再需要特殊判断，那几个字段都删掉了。所有可能出错的组合也都在启动时检查，`/model` 不会半路失败。

## 5. 表里没有的服务商

```toml
model = "mygw:some/model"

[providers.mygw]
base_url = "https://gateway.example/v1"
protocol = "anthropic"          # 省略时是 openai
api_key_env = "MY_GATEWAY_KEY"  # 不需要 key 时省略
```

没有 `api_key_env` 时，看有没有 `MYGW_API_KEY`；也没有就不发送 key。名字里的 `-` 换成 `_`，因为 shell 不能设置带 `-` 的变量。

## 6. 哪些 key 不给命令看

以前交互界面对 `bash` 隐藏全部三家的变量，因为 `/model` 随时可能换过去。现在有 29 家，照做的话 `OPENAI_API_KEY` 也没有了，而你自己的程序可能要用它跑测试。

所以只隐藏**正在使用**的：开始的那家、`config.toml` 里写了的，以及后来换过去的。工具在启动时就创建好了，怎么知道后来的？名单是活的：

```csharp
public IReadOnlyCollection<string> VariablesInUse => new LiveVariables(this);
```

`bash` 每次执行命令时才读它。每次请求模型之前都要取 key，取 key 时就把那一家记进名单，所以一定早于模型发起的命令。

代价：没有用到的那些 key，命令能看见。它们出现在工具结果里时仍会被遮盖，因为遮盖用的是整张表。

## 7. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 地址 | 每家一个 | 每种协议一个，都试过 |
| 指明服务商 | `--provider` | 也可以写 `服务商:模型` |
| `--model zai`，只写服务商的名字 | 用预设名单里那家的第一个模型 | 报错，请写明模型（名单里的模型很快会过时） |
| `zai` | 编程套餐的地址 | 按量付费的地址；套餐是 `zai-coding` |

没有做的：

- **Azure、Bedrock、Vertex、Cloudflare**：地址里有账号、区域或部署名，有的还要签名。没有账号，没法验证。
- **ant-ling、opencode、xiaomi**：没有试过地址。可以自己写进 `config.toml`。
- **`<服务商>_BASE_URL` 环境变量**：项目的脚本能悄悄设置它，把 key 引到别处。已经有 `base_url` 和 `--base-url`。
- **把 key 保存在单独的文件里**（pigo 的 371）：那是一个明文的密钥文件。环境变量加 `api_key_env` 已经能管理多个账号。

## 8. 测试

| 测试 | 检查什么 |
|------|---------|
| `EveryRowIsUsable` | 每一行都能创建服务商；地址都是 https；名字不重复 |
| `ResolveProvider` | 每种写法得到哪一家，包括 `mistral:7b` 和有 `--base-url` 的情况 |
| `TheBaseUrlStaysWithItsProvider` | 用 `/model` 来回切换，地址不会跟错 |
| `AnyServerCanBeAProvider` | 自己的服务器：三种协议的路径、key、隐藏和遮盖 |
| `CommandsNeverSeeTheKeyOfAModelSwitchedToLater` | 换过去之后，名单里就有那一家 |

## 9. 动手实验

1. 运行 `pinet --model gemini-3.5-flash-lite -p hi`，不设置 key，看它要哪个变量。再写成 `openrouter:gemini-3.5-flash-lite`。
2. 给表里加一家你在用的服务商，运行 `EveryRowIsUsable`。
3. 把 `ModelChoice.Qualify` 的最后一行改成直接返回 `model`，运行 `ResolveProvider`。失败的那一条，现实中会发生什么？

## 10. 自测题

**Q1.** 为什么地址要按协议分开放？

<details><summary>参考答案</summary>

同一家的不同协议常常不在同一个地址。只有一个地址时，换协议就会请求不存在的路径。

</details>

**Q2.** `mistral:7b` 有哪两种意思？pinet 怎么区分？

<details><summary>参考答案</summary>

Mistral 的模型 `7b`，或者 Ollama 上 7B 大小的 `mistral`。地址是 11434 端口或写了 `--provider ollama` 时是后者，否则是前者。

</details>

**Q3.** 有 `--base-url` 时为什么不按名字猜服务商？

<details><summary>参考答案</summary>

猜到哪一家，就会用哪一家的 key，而请求发往的是另一台服务器。

</details>

**Q4.** 隐藏变量的名单为什么要在执行命令时才读？

<details><summary>参考答案</summary>

工具在启动时创建一次，之后 `/model` 可能换到另一家。启动时复制一份名单，就不会包含它。

</details>

## 11. 掌握标准

- [ ] 能说出四条判断规则和它们的顺序
- [ ] 能举出两种会把 key 发到错误服务器的情况，以及怎样避免
- [ ] 能解释“用假 key 试地址”证明了什么、没有证明什么
- [ ] 完成实验 2、3

## 12. 下一站预告

[第 61 篇](0061-three-protocols.md)：三种协议，以及推理内容为什么要送回去。
