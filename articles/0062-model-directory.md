# 第 62 篇：问服务商有哪些模型

> [路线图](roadmap.md)第 6 组，第 3 部分（上）
> 对应 pigo 提交：369（以最终代码为准）；每个模型的上下文上限是 pi-net 自己加的
> 预计学习时间：60 分钟

## 1. 这一篇做什么

```text
/models groq                 列出 Groq 现在的模型
/models openrouter claude    在 OpenRouter 的几百个模型里找 claude
/model                       看当前模型的上下文上限和思考等级
```

全屏界面里，`/models` 打开的列表现在包括当前服务商的全部模型，直接打字就能搜索。

更重要的是看不见的部分：pinet 终于知道模型能接受多少 token。以前一律按 128000 计算，8000 的小模型会先报错，20 万的模型会过早压缩。

## 2. 没有标准的标准

几乎所有服务商都有 `GET /models`，返回 `{"data":[{"id":"…"}]}`。pigo 只读 `id`。但同一个回答里往往还有上下文上限，只是名字各不相同：

| 名字 | 谁在用 |
|------|--------|
| `context_length` | OpenRouter、Moonshot、Together |
| `context_window` | Groq、Vercel |
| `context_size` | Novita |
| `max_input_tokens` | Anthropic |
| `inputTokenLimit` | Google |
| `max_context_length` | Mistral |
| `max_model_len` | vLLM |

`ModelCatalog` 挨个找。没有、是 `null`、是文字，都当作“不知道”，不猜。

两个特例：

- **Google** 的 OpenAI 兼容列表只有名字，所以改用它自己的列表。那里的 key 要放在 `x-goog-api-key` 里，用 `Authorization` 会得到 401。
- **Hugging Face** 的一个模型由几家公司运行，上限各不相同。请求可能分到任何一家，所以取最小的。

## 3. 什么时候问

列表要一次网络请求，不应该让用户等：

| 情况 | 做法 |
|------|------|
| 交互界面启动、`/model` 换到另一家 | 在后台取，取到之前按 128000 计算 |
| `-p` 单次执行 | 对话不到 4000 token 时不问，没有模型那么小 |
| 对话变长，要决定是否压缩 | 等列表，最多 10 秒 |
| 取不到 | 按 128000 计算，这次运行不再自动重试 |

`LoopConfig` 为此多了一个函数，和 `GetApiKey` 是同样的做法：

```csharp
public Func<CancellationToken, ValueTask<int>>? GetContextWindow { get; set; }
```

循环只知道“需要时可以问”，不知道网络和列表。

### 一个请求，很多人等

启动时、状态栏、`/models` 可能同时要同一份列表。`ModelDirectory` 保存的不是结果，而是 `Task`：

```csharp
_lists[provider] = list = Task.Run(() => FetchAsync(provider));
```

第二个人拿到同一个 `Task`，一起等。锁只保护字典，不会在等待网络时拿着。

## 4. 为什么不直接用一百万

很多模型现在能接受一百万 token。但每次请求都会重发整段对话，工具调用一次就是一次请求。有的模型超过某个长度后还要加价：OpenRouter 的列表里，GPT-6.2 Cyber 超过 27.2 万 token 后，输入价格翻倍。

所以没有特别设置时最多用 200000。想用更多，就写 `context_window = 1000000`。`/model` 会提醒你模型还能接受更多。

这是花钱的事，不应该悄悄改变。

## 5. 界面不能停下来等

pigo 的 `/models fetch` 在界面线程上等，最多 10 秒，屏幕完全不动。

命令是一个返回文字的函数，没有地方可以等。所以 `ActiveModel` 多了 `Later`：全屏界面把它设成“投递一条消息”，命令先返回“asking groq for its models…”，结果到了再显示。REPL 没有设置它，直接等，因为命令行程序本来就是这样。

### 选择器改成打字搜索

以前 `j`、`k` 是上下移动，`q` 是退出，和 pigo 一样。列表只有二十几行时很方便；有四百行时，更需要搜索。所以现在字母都用来搜索，移动用 `↑` `↓`，退出用 `Esc`。

## 6. 名字写错了，早点说

以前 `/model claud-opus` 会显示成功，下一次提问才报错。现在列表已经取到时，会加一句“openrouter does not list this model, check the name”。

只是提醒，不阻止：有的模型能用，但不在列表里。

## 7. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 读取的内容 | 只有 ID | ID、名字、上限、思考等级、能否调用工具 |
| 上下文上限 | 固定 128000 | 模型自己的，默认最多 200000 |
| 命令 | `/models fetch`，问当前服务商 | `/models <服务商> [搜索的词]` |
| 等待时 | 界面停住 | 界面照常 |
| 不能调用工具的模型 | 照样列出 | 不列出 |
| Google | 只有名字 | 用它自己的列表，有上限 |

**没有做的**：Ollama 的列表里没有上限，而且实际上限由它自己的设置决定，常常比模型支持的小得多。本地模型仍需要自己写 `context_window`。

## 8. 测试

| 测试 | 检查什么 |
|------|---------|
| `TheWindowHasManyNames` | 每一种名字，以及写得不对的值 |
| `TheListIsNextToTheProtocol` | 每家的地址，key 放在哪里 |
| `TheWindowIsAskedForOnceItMatters` | 短对话不问 |
| `ARunKeepsItsModelWhenTheUserSwitches` | 运行中换模型，这次运行仍用原来的上限 |
| `ThoseWhoAskTogetherShareOneRequest` | 20 个人同时问，只有一个请求 |
| `TheScreenDoesNotWaitForAList` | 命令马上返回，结果后来才到 |

破坏实验的结果见[下一篇](0063-thinking-levels.md)，两篇一起做。

## 9. 动手实验

1. 运行 `pinet --no-tui`，输入 `/model`，再输入 `/models openrouter free`。
2. 断开网络后启动 pinet，看 `/model` 和 `/models openrouter` 怎么说。
3. 把 `ModelDirectory.ListAsync` 里的 `retry &&` 去掉，运行测试。哪个失败？没有网络时，这会让每次请求慢多少？

## 10. 自测题

**Q1.** 字典里为什么放 `Task`，而不是列表本身？

<details><summary>参考答案</summary>

请求进行中，列表还不存在。放 `Task` 能表示“正在取”，后来的人等同一个请求，不会重复发送。

</details>

**Q2.** 为什么 `GetContextWindow` 是一个函数，而不是在运行开始时取好的数字？

<details><summary>参考答案</summary>

取数字可能要等网络，而大多数短对话根本用不到。函数可以等到真正需要时才问。

</details>

**Q3.** Hugging Face 的上限为什么取最小的？

<details><summary>参考答案</summary>

不知道请求会分到哪家公司。取大的，分到上限小的那家时就会报错；取小的，最多是早一点压缩。

</details>

**Q4.** 模型不在列表里，为什么只提醒？

<details><summary>参考答案</summary>

列表可能不全。阻止的话，能用的模型也用不了了。

</details>

## 11. 掌握标准

- [ ] 能说出 `Task` 作为缓存的两个好处
- [ ] 能解释为什么默认不用满一百万 token
- [ ] 能画出 `/models groq` 从输入到显示的过程，包括两个线程
- [ ] 完成实验 2、3

## 12. 下一站预告

[第 63 篇](0063-thinking-levels.md)：让模型多想一点，或者少想一点。
