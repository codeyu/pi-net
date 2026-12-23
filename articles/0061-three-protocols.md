# 第 61 篇：三种协议

> [路线图](roadmap.md)第 6 组，第 2 部分（下）
> 对应 pigo 提交：105、145（推理内容的部分）、199、342～344、345（推理的部分）、346（以最终代码为准）
> 预计学习时间：75 分钟

## 1. 这一篇做什么

| `--protocol` | 路径 | 谁在用 |
|--------------|------|--------|
| `openai` | `/chat/completions` | 几乎所有服务商 |
| `openai-responses` | `/responses` | OpenAI 的新接口 |
| `anthropic` | `/messages` | Anthropic，以及兼容它的服务商 |

前两种 OpenAI 协议是两回事，不只是路径不同。Anthropic 的代码第 22 篇就有了，但一直没有接上，而且对现在的模型来说不够用。

## 2. 同一段对话的三种写法

用户提问，模型调用工具，工具返回结果：

```text
Chat Completions        Responses                 Anthropic
────────────────        ─────────                 ─────────
user                    user                      user
assistant               reasoning                 assistant
  tool_calls: [...]     function_call               thinking, tool_use
tool                    function_call_output      user
                                                    tool_result
```

- Chat Completions 是消息的列表，工具结果是一种单独的角色。
- Responses 是**条目**的平铺列表，推理、文字、调用各是一条。
- Anthropic 的消息由**块**组成，工具结果算用户说的话。

内部始终只有一种 `Message`，每个驱动负责翻译。这就是第 4 篇把 `Content` 设计成几种块的好处。

三个驱动的发送部分完全一样，合并成了 `Providers.PostAsync`，各自只剩下编码和解码。

## 3. 推理内容要送回去

这是这一篇最重要的概念。

模型在调用工具之前会先思考。以前 pinet 收到这些内容，下次请求时丢掉。结果是每次工具返回后，模型只看到自己调用了什么，不知道为什么，要重新想一遍。

三种协议的做法不同：

| 协议 | 收到什么 | 送回什么 |
|------|---------|---------|
| Anthropic | `thinking` 块带 `signature`；`redacted_thinking` 带 `data` | 原样送回 |
| Responses | `reasoning` 条目，带 `encrypted_content` | 整个条目 |
| Chat Completions | 非标准的 `reasoning_content`（DeepSeek、Kimi 等） | 同名字段 |

注意 Anthropic 的 `thinking` 文字**可以是空的**：现在的模型默认不显示思考，内容加密在 `signature` 里。看见空的就丢掉，等于丢掉了全部推理。

> **后来发现的缺口**：OpenRouter 的 Chat Completions 用的是另一个字段 `reasoning_details`，这里没有处理，所以推理内容仍会丢掉。而它正是默认的服务商和协议。`--protocol openai-responses` 和 `anthropic` 不受影响。测第 63 篇时才发现：会话文件里没有思考的内容。

### 只送给原来的那一个

签名和加密的内容，别的模型不认识，会拒绝整个请求。而用户随时可以用 `/model` 换模型。所以每条回答都记下是谁给的，只有协议、服务商、模型都相同才送回：

```csharp
internal static bool IsFrom(AssistantMessage message, string protocol, string provider, string model) =>
    message.Api == protocol && message.Provider == provider && message.Model == model;
```

以前解码器把 `Provider` 固定写成 `"openai"`，不管实际是谁。

### 前面的内容不能变

较新的 Claude 模型还会检查：思考之前的系统提示、工具和消息有没有变过。变了就返回 400。pinet 有三处会改变它们：

| 情况 | 处理 |
|------|------|
| 压缩对话（第 54 篇） | 保留下来的旧回答不再送签名，它们前面的内容已经换成摘要 |
| 恢复会话 | 不送以前的签名：换了参数或升级之后，工具可能不同 |
| 回答被中断 | 不送签名：后半部分可能缺失 |

会话文件里仍保留思考的文字。代价是压缩或恢复之后，模型要重新想一次。

## 4. Anthropic 的其他修正

| 改动 | 原因 |
|------|------|
| `max_tokens` 从 4096 改为 32000 | 思考也算在里面，4096 可能还没开始回答就用完了 |
| 加上 `anthropic-version` | 必须有，以前没有发送 |
| 同一轮的多个工具结果合并成一条消息 | 分开发送，模型会从历史里学到“一次只调用一个” |
| 空白的文字块不发送 | 会被拒绝。以前遇到空消息时，会特意补一个空块 |
| ID 里的 `.` 和 `:` 换成 `_` | 从 Kimi 换过来时，历史里有 `functions.bash:0` 这样的 ID |
| `cache_control`（Anthropic、OpenRouter） | 每次请求都重复整段对话，不缓存就每次按全价付费 |
| 缓存的 token 计入输入 | `input_tokens` 不包含它们，否则会以为对话很短，不去压缩 |
| 拒绝回答（`refusal`）是错误 | 常常没有文字，看起来像什么都没发生 |

版本号用的是 `2023-06-01`，不是最新的 `2026-10-21`。新版改动的字段这里都没有用到，而兼容 Anthropic 的服务商认识的是旧版本。

## 5. Responses 的几个决定

- **`store: false`**：服务器可以保存对话，之后只发一个 ID。pinet 不用：历史在你的会话文件里，不放在别处。
- **`strict: false`**：省略时，服务器会尽量把工具的参数改成严格格式，可选参数也变成必填。
- **以 `output_item.done` 为准**：前面的增量用来显示进度，最后这一条有完整内容。
- **没有加密内容的推理不送回**：那只是一个 ID，而服务器没有保存它。
- **没有等到 `response.completed` 就是错误**：这个协议总会说明结束。流断开时可能只收到半个工具调用。

pigo 用 OpenAI 的官方 SDK。这里没有用：传输、重试、超时在第 7 篇已经写好，只需要一个约 200 行的解码器，三种协议的行为也因此一致。

## 6. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| Responses 的推理 | 只显示，不送回 | 送回 |
| Responses 的服务器端保存 | 没有说明，默认会保存 | `store: false` |
| 流中断 | 当作正常结束 | 错误 |
| 压缩、恢复后的签名 | 照样送回 | 去掉 |
| Anthropic 的 key | `x-api-key` | `Authorization: Bearer`，Anthropic 两种都接受，各家统一 |
| 图片 | 支持 | 第 8 组 |

## 7. 测试

| 测试 | 检查什么 |
|------|---------|
| `SignedThinkingGoesBackUnchanged` | 空的思考、隐藏的思考都原样送回，顺序不变 |
| `ThinkingGoesToNobodyElse` | 换服务商、换模型、换协议时都不送 |
| `ThinkingThatWouldBeRefusedIsNotSentSigned` | 压缩前的、中断的回答去掉签名 |
| `AResumedSessionKeepsTheThinkingButNotItsSignature` | 恢复会话 |
| `AResponsesTurnGoesBackAsItems` | 整轮对话变成条目 |
| `AStreamThatStopsHalfwayIsAnErrorNotAnAnswer` | 流中断 |

破坏实验（两篇一起）：故意改坏 48 处，第一轮抓到 47 处。漏掉的是“写在 `config.toml` 里、但还没有用到的服务商，它的 key 没有隐藏”，已经补了测试并确认能抓到。

真实验证（免费模型）：

| 试了什么 | 结果 |
|---------|------|
| OpenRouter，三种协议各一次，都要读文件再回答 | 成功 |
| Responses，连续三个问题，推理条目送回去 | 被接受 |
| Anthropic 协议，连续两个问题 | 成功 |
| `--model gemini-3.5-flash-lite`，用 `GEMINI_API_KEY` | 成功 |

**没有验证的**：免费模型不返回签名和加密内容，所以 Claude 的签名、GPT 的加密推理只按官方文档实现，用假数据测试。有这两家的 key 时，请先试一次带工具调用的对话。

## 8. 动手实验

1. 用 `--protocol` 的三个值各运行一次同样的 `-p`，都加上 `--output-format stream-json`，比较事件。
2. 用 Responses 聊一次，打开会话文件，找到 `thinkingSignature`。里面是什么？
3. 让 `IsFrom` 总是返回 `true`，看哪些测试失败。
4. 在 `ResponsesDecoder.Finish` 里改成返回正常结束，运行测试。如果模型正在写文件，会发生什么？

## 9. 自测题

**Q1.** `thinking` 块的文字是空的，为什么还要送回去？

<details><summary>参考答案</summary>

推理的内容加密在 `signature` 里，文字只是给人看的。丢掉它，模型就不知道自己为什么调用了这个工具。

</details>

**Q2.** 为什么换了模型之后不送以前的推理？换回来时呢？

<details><summary>参考答案</summary>

别的模型不能验证或解密，可能拒绝整个请求。换回来时，原来那个模型的推理又会送回去，因为判断是按每条回答做的。

</details>

**Q3.** 压缩对话后，为什么要去掉保留下来的签名？

<details><summary>参考答案</summary>

签名绑定了它前面的全部内容，而前面已经换成了摘要，检查会失败，返回 400。

</details>

**Q4.** 不把缓存的 token 算进输入，会出什么问题？

<details><summary>参考答案</summary>

自动压缩靠上次的用量判断对话有多长。大部分内容来自缓存时，`input_tokens` 只有很小的数，就不会压缩，直到超出模型的上限。

</details>

## 10. 掌握标准

- [ ] 能画出一次工具调用在三种协议里的样子
- [ ] 能说出推理内容在什么情况下送回、什么情况下不送
- [ ] 能解释 `store: false` 和 `strict: false`
- [ ] 完成实验 2、3

## 11. 下一站预告

第 6 组第 3 部分：在线列出模型、每个模型的上下文上限，以及思考等级。
