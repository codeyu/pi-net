# 第 61.1 篇：OpenRouter 的推理内容

> .NET 专属修复，pigo 没有对应的提交
> 预计学习时间：30 分钟

## 1. 问题

[第 61 篇](0061-three-protocols.md)说推理内容要送回给模型。但 pinet 的默认设置是 OpenRouter 加 Chat Completions，而在这个组合下，推理内容一直被丢掉。

原因是字段的名字：

| 谁 | 收到的字段 |
|----|-----------|
| DeepSeek、Kimi、智谱 | `reasoning_content` |
| OpenRouter | `reasoning` 和 `reasoning_details` |

解码器只认识第一种。没有报错，对话也正常，所以第 61 篇的真实测试没有发现。测第 63 篇时去看会话文件，里面没有 `thinking`，才知道。

**教训**：“请求成功”不等于“做到了”。测试时要检查你想要的效果，而不只是没有错误。

## 2. 真的有影响吗

做一个小实验。历史里模型调用过一次工具，要它说出之前“心里想的数字”：

| 送回的内容 | 回答 |
|-----------|------|
| 没有推理 | 7392，随便编的 |
| 推理里写着 7351 | 7351 |

不送回，模型不但会忘记，还会编一个答案，自己不知道忘了。

## 3. 拼回去

`reasoning_details` 是一个数组，每个元素是一块：文字、摘要，或者加密的内容。官方要求原样送回，顺序不变。但流式传输时，一块会分成很多片：

```json
[{"type":"reasoning.text","index":0,"text":"The user"}]
[{"type":"reasoning.text","index":0,"text":" wants"}]
[{"type":"reasoning.text","index":0,"signature":"…"}]
```

`ReasoningDetails` 把它们拼成一块。一片接在上一块后面的条件是：

1. 类型相同，`index` 和 `id` 不冲突；
2. 上一块还没有签名。签名表示这一块结束了；
3. 不是加密的内容，它总是完整到达。

其他字段（例如 `format`）原样保留，不需要认识它们。

拼好的 JSON 存在 `ThinkingSignature` 里，和 Responses 的做法一样：它不是给人看的，只是要送回去的东西。

## 4. 什么时候不送

### 路由不是模型

默认模型 `openrouter/free` 其实是一个路由，每次请求可能由不同的模型回答。实测连续几次，就换了三个模型。

第 61 篇的规则是“只送给原来的那一个”，但路由的名字没有变，判断不出来。于是分两种：

| 内容 | 送给路由吗 |
|------|-----------|
| 普通文字 | 送。实测换了模型也能看懂，并且用上了 |
| 有签名或加密的 | 不送。它只对原来的模型有意义 |

### OpenRouter 后面的 Claude

第 61 篇还有一条规则：压缩或恢复会话之后，去掉 Claude 的签名，因为它会检查前面的内容有没有变。以前判断的是协议：

```csharp
assistant.Api == Protocols.Anthropic
```

经过 OpenRouter 时，协议是 `openai`，模型却还是 Claude。检查签名的是模型，不是协议。所以现在也看模型的名字，以及实际回答的模型：

```csharp
Api == "anthropic" || $"{Model} {ResponseModel}".Contains("claude", …)
```

这个漏洞以前就在：用 Responses 协议通过 OpenRouter 使用 Claude 时也会遇到。

按名字判断不漂亮。但如果对所有模型都去掉，另一些模型就白白丢了推理。猜错的代价也不大：多去掉一次，只是重新想一遍。

### 只有 `reasoning` 的服务商

Groq 和 Ollama 也用 `reasoning`，但没有 `reasoning_details`。它们和以前一样被忽略：没有验证过它们是否接受送回来的内容，不能为了这个让原来能用的请求失败。

## 5. 测试

| 测试 | 检查什么 |
|------|---------|
| `OpenRoutersReasoningIsPutTogetherAndGoesBack` | 拼接、签名、顺序；换了模型或服务商就不送 |
| `EncryptedReasoningHasNoWordsButGoesBack` | 只有加密内容时也保留 |
| `ARouterGetsOnlyWhatAnyModelCanRead` | 送给路由的四种情况 |
| `TheReasoningOfOthersIsLeftOutAsBefore` | 只有 `reasoning` 的服务商不受影响 |
| `ThinkingThatWouldBeRefusedIsNotSentSigned` | 增加了 OpenRouter 后面的 Claude |

破坏实验：故意改坏 17 处，第一轮抓到 15 处。漏掉的是“不同类型的块被接在一起”和“两个加密的块被接在一起”：测试数据里它们的 `index` 或 `id` 本来就不同，靠别的条件也能分开。改了数据，已确认都能抓到。

真实验证（免费模型）：

| 试了什么 | 结果 |
|---------|------|
| `openrouter/free`，要读文件再回答 | 三轮由三个不同的模型回答，推理每次都送回，都被接受 |
| 免费的 Nemotron Nano，连续两个问题 | 成功，两轮的推理都在会话文件里 |

**没有验证的**：带签名和加密的内容只有收费的模型才返回，这里只按官方文档实现，用假数据测试。

## 6. 动手实验

1. 用默认模型问一个需要读文件的问题，打开会话文件，找到 `thinkingSignature`。和 Responses 协议的比较一下。
2. 去掉 `Continues` 里检查签名的那一行，哪个测试失败？真实的 Claude 会怎样？

## 7. 自测题

**Q1.** 为什么拼接时，看到签名就要开始新的一块？

<details><summary>参考答案</summary>

签名只对它前面的那段文字有效。把后来的文字接上去，内容和签名就对不上了，会被拒绝。

</details>

**Q2.** 为什么普通文字可以送给别的模型，签名的不行？

<details><summary>参考答案</summary>

普通文字谁都能读。签名和加密的内容要由原来的模型验证或解密，别的模型可能拒绝整个请求。

</details>

**Q3.** 第 61 篇的测试为什么没有发现这个问题？

<details><summary>参考答案</summary>

单元测试用的是 `reasoning_content` 的假数据；真实测试只看了请求是否成功。丢掉推理不会产生错误。

</details>

## 8. 掌握标准

- [ ] 能说出三种情况下推理内容不送回，以及原因
- [ ] 能解释为什么检查签名要看模型，而不是协议
- [ ] 完成实验 1、2
