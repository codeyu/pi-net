# 第 21.2 篇：别丢掉 thoughtSignature

> 类型：.NET 专属修复（pigo 没有对应提交）
> 修复对象：第 21 篇的 `GeminiDecoder`
> 预计学习时间：45 分钟

## 1. 问题

第 21 篇结尾提到 pigo 的一处遗漏：Gemini 回复里的 `thoughtSignature` 被解码器丢掉了。

```json
{"functionCall":{"name":"get_weather","args":{"city":"SF"}},"thoughtSignature":"c2lnLTE="}
```

它是什么？Gemini 3 及以后的模型会先"思考"再调用工具。思考内容不返回给客户端，但服务器把思考状态加密成一段签名附在回复上。客户端下一轮请求时把签名原样传回，模型就能接着上一轮的思路继续。

不传回会怎样？[Gemini 文档](https://ai.google.dev/gemini-api/docs/generate-content/thought-signatures)写明：Gemini 3 和 4 的函数调用缺了签名，**请求直接返回 400**。也就是说，Agent 调用一次工具、把结果发回去的那一刻，整个对话就失败了。工具调用是 Agent 的核心，这不是小问题。

修复。

## 2. 签名会出现在哪里

文档的规则（[Thought signatures](https://ai.google.dev/gemini-api/docs/generate-content/thought-signatures)）：

| 位置 | 规则 | 不传回的后果 |
|------|------|------------|
| functionCall part | 并行调用时**只有第一个**带签名 | 400 |
| 文本回复的最后一个 part | 流式时可能出现在 **text 为空**的 part 里 | 不报错，但模型效果变差 |

还有一条总原则：签名必须**原样、在收到它的那个 part 上**传回。

## 3. 修复

线协议 record 加一个字段：

```csharp
private sealed record WirePart(string? Text, bool Thought, WireFunctionCall? FunctionCall, string? ThoughtSignature);
```

### 3.1 函数调用

```csharp
_calls.Add(new ToolCallContent("call_" + _calls.Count, call.Name ?? "", args)
{
    ThoughtSignature = NonEmpty(part.ThoughtSignature),
});
```

`ToolCallContent.ThoughtSignature` 这个属性在第 2 篇定义消息类型时就有了，只是一直没人填。它序列化为 `thoughtSignature`，所以会话存到磁盘再读回来，签名还在（测试 `SignatureSurvivesASessionRoundTrip`）。

**每个调用只拿自己那个 part 上的签名。** 并行调用时第二个调用没有签名，它的 `ThoughtSignature` 就是 null，不能从第一个那里"借"一个过来。签名要在收到它的那个 part 上传回，放错位置可能同样会被拒绝。实验 4 让后面的调用借用前一个的签名，`OnlyTheFirstParallelCallCarriesTheSignature` 失败。

### 3.2 空文本 part

原来的代码：

```csharp
else if (part.Text is { Length: > 0 } text)
```

text 为空的 part 直接跳过。平时这没问题，空字符串本来就没有内容。但文档说，流式文本回复的签名可能就装在这样一个 part 里：

```json
{"candidates":[{"content":{"parts":[{"text":"","thoughtSignature":"sig-t"}]}}]}
```

跳过它，签名就丢了。改成：

```csharp
else if (part.Text is { Length: > 0 } || NonEmpty(part.ThoughtSignature) is not null)
{
    _text.Append(part.Text);
    _textSignature = NonEmpty(part.ThoughtSignature) ?? _textSignature;
    events.Add(new StreamTextEvent(Partial()));
}
```

签名存到 `TextContent.TextSignature`（同样是第 2 篇就有的属性）。

这是一个很典型的 bug 模式：**"空的就跳过"这个优化，默认了空的东西不带任何信息。** 一个对象里只要还有别的字段，这个假设就可能是错的。

### 3.3 签名不能被后来的文本清掉

`?? _textSignature` 这一点是破坏性实验发现的。一开始我写的测试没覆盖到：把它改成直接赋值，测试全部通过。

问题在于解码器把所有文本 part **合并**成一个 `TextContent`。如果签名在前面的 part 上，后面又来了一段没带签名的文字，直接赋值会把签名清成 null。补了测试 `LaterTextWithoutSignatureKeepsTheSignature` 之后，这个实验就被抓到了。

第 19 篇已经说过：破坏性实验不只是验证代码，也是在**验证测试本身**。改坏了代码测试却还全过，说明测试有缺口。

## 4. 还没做完的部分

**文本合并的代价。** 原始回复可能有好几个文本 part，签名在最后一个上；pi-net 合并成一个 part，签名跟着合并后的 part 走，和原始的 part 边界不完全一致。文本签名不校验，最坏的结果是模型效果略差，不会 400。函数调用不受影响：每个调用本来就是一个独立的 part。

**请求构造。** 现在只是把签名保存下来了。等实现 Gemini 请求构造时，还要：

1. 把签名写回对应的 part
2. 并行调用的结果放在所有调用**之后**：文档要求顺序是"调用1+签名、调用2、结果1、结果2"，交错排列会返回 400

这两点记在了[实现笔记](../docs/issue-0030.html)里。

**thought part 上的签名。** 文档没提到，暂不处理。

## 5. 测试

```bash
dotnet test
```

481 个测试全部通过（加上 21.1 的 474 个 + 本篇 7 个）。

| 测试 | 验证什么 |
|------|---------|
| `FunctionCallKeepsItsThoughtSignature` | 函数调用保留签名 |
| `OnlyTheFirstParallelCallCarriesTheSignature` | 并行调用各拿各的 |
| `SignatureInAnEmptyTextPartIsKept` | 空文本 part 里的签名 |
| `LaterTextWithoutSignatureKeepsTheSignature` | 后来的文本不清掉签名 |
| `EmptyTextWithoutSignatureStillEmitsNothing` | 真正空的 part 仍然跳过 |
| `NoSignatureMeansNull` | 没有签名时是 null |
| `SignatureSurvivesASessionRoundTrip` | 序列化后签名还在 |

## 6. 动手实验

**实验 1：丢掉调用签名。** 删掉 `ThoughtSignature = NonEmpty(part.ThoughtSignature),`。

**实验 2：恢复旧条件。** 把条件改回 `part.Text is { Length: > 0 }`。

**实验 3：直接赋值。** 把 `_textSignature = NonEmpty(part.ThoughtSignature) ?? _textSignature;` 改成 `_textSignature = NonEmpty(part.ThoughtSignature);`。

**实验 4：借签名。** 改成 `NonEmpty(part.ThoughtSignature) ?? _calls.LastOrDefault()?.ThoughtSignature`。

实验 1～4 我都做过：实验 1 有 3 个测试失败，实验 2、4 各 1 个；实验 3 一开始没被抓到，补了测试后被抓到。代码都已恢复。

## 7. 自测题

**Q1.** thoughtSignature 是什么？为什么必须传回？

<details><summary>参考答案</summary>

服务器把模型的思考状态加密成的一段不透明签名。下一轮请求原样传回，模型才能延续上一轮的推理；Gemini 3 和 4 的函数调用缺签名会返回 400。

</details>

**Q2.** 为什么不能把第一个并行调用的签名复制给第二个？

<details><summary>参考答案</summary>

签名必须在收到它的那个 part 上原样传回。Gemini 只给第一个 functionCall part 签名，复制到别的 part 上就和原始回复不一致了。

</details>

**Q3.** "空的就跳过"为什么在这里是 bug？

<details><summary>参考答案</summary>

text 为空的 part 可能带着签名。跳过它就默认了"text 为空就没有信息"，而这个对象的其他字段（thoughtSignature）是有信息的。

</details>

**Q4.** 实验 3 一开始没被测试抓到，说明了什么？

<details><summary>参考答案</summary>

测试有缺口：没有覆盖"签名之后又来了没有签名的文本"的情况。破坏性实验能发现测试的缺口，发现后要补测试，直到实验被抓到。

</details>

## 8. 掌握标准

- [ ] 能说出 thoughtSignature 的作用、出现位置和不传回的后果
- [ ] 能解释"签名留在收到它的 part 上"对解码器的要求
- [ ] 能识别"空的就跳过"这一类 bug
- [ ] 知道请求构造时还要做的两件事
- [ ] 完成实验 2、3
- [ ] 自测题至少答对 3 道

## 9. 下一站预告

回到 pigo 主线：第 22 篇对应 `41bf758`，第一批具体的 provider（Bedrock、OpenRouter、Ollama）。
