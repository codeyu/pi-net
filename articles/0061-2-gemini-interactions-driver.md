# 第 61.2 篇：用 Gemini 的新接口发请求

> .NET 专属，pigo 没有对应的提交
> 预计学习时间：40 分钟

## 1. 这一篇做什么

[第 21.1 篇](0021-1-gemini-interactions.md)写了解码器，能读懂 Interactions API 的回复，但一直没有人用它发请求。现在接上了：

```bash
pinet --model gemini-3.5-flash-lite --protocol gemini-interactions
```

或者写进 `config.toml`：

```toml
[providers.google]
protocol = "gemini-interactions"
```

不写时，Google 仍使用原来的 OpenAI 兼容接口。

## 2. 对话变成步骤

新接口的对话是**步骤**的平铺列表，和第 61 篇的 Responses 很像：

| pinet | Interactions |
|-------|--------------|
| 用户消息 | `user_input` |
| `ThinkingContent` | `thought`，带 `signature` 和 `summary` |
| `TextContent` | `model_output` |
| `ToolCallContent` | `function_call` |
| 工具结果 | `function_result`，失败时加 `is_error` |

第四种协议只需要一个约 150 行的文件和注册表里的一个地址。传输、重试、超时、保存会话都不用改，这就是前面分层的回报。

`store: false` 也和 Responses 一样：不让 Google 保存对话，历史只在你的会话文件里。

## 3. 规范没有写的事

写代码之前，先用真实的 key 试了二十几个请求。下面这些规范里都没有说：

| 试了什么 | 结果 |
|---------|------|
| key 放在 `Authorization: Bearer` | 401，只能用 `x-goog-api-key` |
| 函数调用前面没有签名的 `thought` | 400 |
| 同上，但后面已经有新的用户消息 | 可以 |
| 等级 `none`、`max` | 400，只有 `minimal` 到 `xhigh` |
| `model_output` 里是空文字 | 400 |
| 工具结果是空文字 | 可以 |

### 签名只检查当前这一轮

第二行看起来很严重：先用别的模型调用过工具，再换到 Gemini，历史里没有签名，不就一直报错了吗？

第三行说明不会。Gemini 只检查**最后一条用户消息之后**的函数调用。`/model` 从下一条消息开始生效，所以旧历史后面一定有新的用户消息。

真实试过：先用 Nemotron 读文件，换到 Gemini 继续提问，成功。

如果只看到第二行就动手，会写出一段假造签名的代码。确实有这样的办法，也试出来能用，但根本不需要。**多试一个请求，少写一段代码。**

## 4. 解码器的三处修正

解码器以前没有真正用在对话里，接上之后有三处要改：

- **记下是谁回答的**。第 61 篇的规则需要服务商和模型都相同，才把思考送回去。以前没有记模型，思考就永远不会送回，工具调用的下一次请求会得到 400。
- **流中断是错误**。以前当作正常结束。这个协议总会发送 `interaction.completed`，没有等到就是断了，可能只收到半个工具调用。
- **思考的 token 算作输出**。Google 把它单独放在 `total_thought_tokens` 里，其他协议都算在输出里。

## 5. 顺便修的一个问题

使用兼容接口时，Gemini 把签名放在工具调用的 `extra_content` 里。代码的注释说“别的服务商看不到这个字段”，其实不对：从 Gemini 换到 Groq 之后，历史里的签名也会一起发给 Groq。

现在只发给原来的服务商。

## 6. 为什么不改默认值

两种接口都能完成工作：

| | 兼容接口（默认） | Interactions |
|---|----------------|--------------|
| 工具调用和签名 | 有 | 有 |
| 思考的摘要 | 没有 | 有，保存在会话文件里 |
| 并行调用的编号 | 没有，要自己分辨 | 有 |
| 结束原因 | 不准，要修正 | 准确 |
| 使用时间 | 一直是默认值 | 刚接上 |

新接口更干净，但只在一个免费模型上试过。先用一段时间，没有问题再改默认值。

## 7. 测试

| 测试 | 检查什么 |
|------|---------|
| `AGeminiConversationGoesBackAsSteps` | 整轮对话变成步骤，以及请求的其他部分 |
| `GeminisThoughtsGoToNobodyElse` | 换了模型或服务商就不送思考 |
| `ACallThatNeverParsedStillHasAnObjectForArguments` | 参数坏了也要是对象 |
| `AStreamThatStopsHalfwayIsAnErrorNotAnAnswer` | 流中断 |
| `ACallsSignatureGoesOnlyToWhoeverSignedIt` | 第 5 节的问题 |

破坏实验：故意改坏 18 处，第一轮抓到 17 处。漏掉的是没有发送输出上限，已补上 `GeminiIsToldTheLimitOfTheAnswer`，并确认能抓到。

真实验证（`gemini-3.5-flash-lite`，免费）：

| 试了什么 | 结果 |
|---------|------|
| 一次并行读两个文件 | 成功 |
| 读不存在的文件，等级 `high` | 成功，说明了原因 |
| 等级 `off`，问之前的内容 | 记得 |
| 先用 Nemotron 调用工具，再换到 Gemini | 成功，同一轮里先后调用了八次工具，请求都被接受 |

**没有验证的**：收费的模型和 `xhigh`。Gemma 当时太忙，没有得到回答。

## 8. 动手实验

1. 用两种 `--protocol` 问同一个需要读文件的问题，比较会话文件里的 `thinking`。
2. 让 `AddSteps` 跳过 `thought`，用真实的 key 运行实验 1。错误信息是什么？
3. 去掉解码器里的 `Model = Model`，哪个测试失败？

## 9. 自测题

**Q1.** 换到 Gemini 之后，历史里没有签名的函数调用为什么没有问题？

<details><summary>参考答案</summary>

Gemini 只检查最后一条用户消息之后的调用。换模型从下一条消息生效，所以旧的调用都在它前面。

</details>

**Q2.** 解码器不记录模型的名字，会导致什么？

<details><summary>参考答案</summary>

`IsFrom` 永远不成立，思考和签名不会送回。模型调用工具后，下一次请求缺少签名，返回 400。

</details>

**Q3.** 为什么把思考的 token 加进输出？

<details><summary>参考答案</summary>

它们按输出计费，其他协议也算在输出里。不加的话，显示的用量会偏小。

</details>

## 10. 掌握标准

- [ ] 能说出五种步骤分别对应 pinet 的什么
- [ ] 能解释签名检查的范围
- [ ] 能说出新接口比兼容接口好在哪里，为什么还没有改默认值
- [ ] 完成实验 1、3
