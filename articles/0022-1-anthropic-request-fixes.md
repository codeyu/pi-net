# 第 22.1 篇：让 Anthropic 请求符合 API 规则

> 类型：.NET 专属修复（pigo 没有对应提交）
> 修复对象：第 22 篇的 `AnthropicCompatDriver`
> 预计学习时间：45 分钟

## 1. 要修什么

第 22 篇照搬 pigo，记下了几个问题。这一篇修其中三个，都在 Anthropic 格式的请求里：

| 问题 | 后果 |
|------|------|
| 请求体没有 `model` | 服务器不知道该用哪个模型 |
| 工具失败没有告诉模型 | 模型只能从结果文字里猜工具是不是失败了 |
| 没能解析的参数会变成字符串 `input` | 不符合 API 要求的格式 |

修之前先查了 Claude API 的文档，确认每一条规则都有依据，而不是凭印象改：

- **Create a Message** 参考页：`model` 和 `max_tokens` 是没有标 optional 的参数。
- **Handle tool calls** 页：`is_error` 在"工具失败或调用无效时"设为 true；`input` 是一个对象。

## 2. 先写失败的测试

这一篇的顺序是：**先写测试、确认它们失败，再改代码。** 6 个新测试，修复前全部失败：

```text
失敗 ProvidersTests.AnthropicBodyNamesTheModel
失敗 ProvidersTests.FailedToolResultIsMarkedAsAnError
失敗 ProvidersTests.ToolUseInputIsAlwaysAnObject(arguments: "\"{\\\"path\\\":\\\"a.t\"")
失敗 ProvidersTests.ToolUseInputIsAlwaysAnObject(arguments: "[1,2]")
失敗 ProvidersTests.ToolUseInputIsAlwaysAnObject(arguments: "null")
失敗 ProvidersTests.MissingArgumentsBecomeAnEmptyObjectInput
```

修复后全部通过。先看到测试失败很重要：**一个从来没失败过的测试，你不知道它到底有没有在检查东西。**

## 3. 三处修复

### 3.1 加上 model

```csharp
var body = new JsonObject
{
    ["model"] = request.Model,
    ["messages"] = messages,
    ["stream"] = true,
};
```

只有一行。但没有这一行，`CompletionRequest.Model` 选的模型根本发不出去。OpenAI 那边的编码器一直有这个字段，Anthropic 这边漏了。两个编码器各写一份，就容易出现这种"一边有一边没有"的遗漏。

### 3.2 工具失败要说出来

工具执行器（`ToolExecutor`）在工具失败时会把 `ToolResultMessage.IsError` 设为 true。但编码器没把它发出去，模型收到的只是一段文字，比如 "no such file"。这究竟是文件内容，还是一条错误？模型只能猜。

```csharp
if (result.IsError)
{
    entry["content"]![0]!["is_error"] = true;
}
```

成功时**不写**这个字段，而不是写 `false`。测试 `SuccessfulToolResultHasNoErrorFlag` 守住这一点。实验 2 改成总是写 `is_error: true`，这个测试失败。

文档还提醒：模型知道调用失败后可能会重试，所以 Agent 循环应该限制重试次数。这是以后的事，先记下来。

**OpenAI 格式没有这个字段**，工具失败只能靠结果文字表达。这是协议本身的限制，不是 bug。

### 3.3 input 必须是对象

第 20 篇说过：参数没能解析时，`ToolArgumentsBuffer` 会把原始文本存成 JSON **字符串**，让 schema 校验拒绝它，工具不会执行。

但这条消息还会留在历史里，下一轮请求要原样发回去。pigo 的写法会把这个字符串直接放进 `input`：

```json
{"type":"tool_use","id":"c","name":"read","input":"{\"path\":\"a.t"}
```

而 API 要求 `input` 是对象。改成：

```csharp
private static JsonObject InputObject(JsonElement arguments) =>
    arguments.ValueKind == JsonValueKind.Object
        ? JsonNode.Parse(arguments.GetRawText())!.AsObject()
        : new JsonObject();
```

只要不是对象（字符串、数组、null、缺失），一律发 `{}`。

这样会丢掉信息吗？会丢一点：模型看不到自己当时写坏的参数。但这次调用在执行前就被拒绝了，紧接着的工具结果里写着拒绝的原因，模型知道发生了什么。**在"请求合法"和"保留原样"之间，这里选前者**：请求被拒，整个对话就停了。

OpenAI 那边不用改：它的 `arguments` 本来就是字符串，原样发回即可（第 22 篇的 `UnparsedArgumentsGoBackAsTheirOwnText`）。

## 4. 查过但没改的

**每个工具结果单独一条 user 消息。** 并行调用三个工具，编码出来是三条连续的 user 消息。这样可以吗？文档说：连续的同角色消息会被合并成一轮。合并后，三个 `tool_result` 都在同一轮里，而且排在最前面，符合"tool_result 必须排在内容最前"的规则。所以不用改。

**空文本块。** 助手消息没有文字也没有工具调用时，编码器会补一个空文本块。我原本怀疑 API 会拒绝空文本块，但文档里没找到这条规则，**没有依据就不改**。

## 5. 仍未解决

- **Bedrock 仍然连不上真正的 Bedrock**：缺 invoke 路径、`anthropic_version`、SigV4 签名、AWS 事件流解码。而且请求体现在带了 `model`，Bedrock 的 invoke 接口接不接受这个字段，也没有验证。
- 图片和 `ThinkingLevel` 仍然被忽略。

这些都记在[实现笔记](../docs/issue-0033.html)里。

## 6. 测试

```bash
dotnet test
```

514 个测试全部通过（第 22 篇的 507 个 + 本篇 7 个）。

| 测试 | 验证什么 |
|------|---------|
| `AnthropicBodyNamesTheModel` | 请求体有 model |
| `FailedToolResultIsMarkedAsAnError` | 失败的工具结果带 is_error |
| `SuccessfulToolResultHasNoErrorFlag` | 成功时不写 is_error |
| `ToolUseInputIsAlwaysAnObject`（3 组） | 字符串、数组、null 都变成 `{}` |
| `MissingArgumentsBecomeAnEmptyObjectInput` | 缺失的参数变成 `{}` |

## 7. 动手实验

**实验 1：去掉 model。** 删掉 `["model"] = request.Model,`。

**实验 2：总是标记错误。** 把 `if (result.IsError)` 改成 `if (true)`。

**实验 3：把非对象包一层。** 让 `InputObject` 在参数不是对象时返回 `{"value": 原值}`。

实验 1～3 我都做过：实验 1、2 各让 1 个测试失败，实验 3 让 3 组失败。代码都已恢复。

## 8. 自测题

**Q1.** 修复之前为什么要先查文档？

<details><summary>参考答案</summary>

确认每一条规则都有依据。凭印象改可能改错，也可能改了不需要改的地方（比如这次的空文本块，文档里就没有找到对应的规则）。

</details>

**Q2.** 为什么要先看到测试失败，再改代码？

<details><summary>参考答案</summary>

一个从来没失败过的测试，可能根本没在检查目标行为（比如断言写错了、测错了对象）。先失败、修复后通过，才能证明测试确实覆盖了这个 bug。

</details>

**Q3.** 没能解析的参数发回时为什么用 `{}`，而不是保留原样？

<details><summary>参考答案</summary>

API 要求 tool_use.input 是对象，保留字符串会让整个请求被拒绝、对话中断。这次调用执行前已被拒绝，工具结果里有原因，丢掉坏参数的代价很小。

</details>

**Q4.** 三个并行工具结果编码成三条连续的 user 消息，为什么不用合并？

<details><summary>参考答案</summary>

API 会把连续的同角色消息合并成一轮；每条里只有 tool_result，合并后 tool_result 仍在内容最前，符合规则。

</details>

## 9. 掌握标准

- [ ] 能说出三处修复和各自的文档依据
- [ ] 能解释"先看到测试失败"的意义
- [ ] 能说出 OpenAI 和 Anthropic 在工具失败、参数格式上的不同
- [ ] 知道哪些问题查过但没改，以及原因
- [ ] 完成实验 3
- [ ] 自测题至少答对 3 道

## 10. 下一站预告

第 23 篇对应 pigo `58a0b05`：faux provider + 循环集成测试。
