# 第 49.1 篇：429 要说明原因

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：35 分钟

## 1. 问题

第 49 篇试用免费模型时，pinet 只显示：

```text
pinet: agent run failed: transport: upstream 429
```

服务器其实说明了原因：是大家共用的额度暂时用完，稍后重试即可，而不是你今天的次数用完了。这两种情况的应对办法完全不同，用户却分不出来。

400、401 等错误一直会显示服务器的说明，只有 429、503、529 不会。这三个状态码会触发重试，走的是另一段代码，那段代码只看状态码，丢掉了响应内容。读 pigo 的源码，它也是这样。

修复后，同一个模型的真实输出：

```text
pinet: agent run failed: transport: upstream 429: z-ai/glm-5.3:free is temporarily
rate-limited upstream. Please retry shortly, or add your own provider key …
```

## 2. 什么时候读响应

pinet 遇到 429 会再试两次，一共三次。只有最后一次的原因会显示给用户，所以**只读最后一次的响应内容**。前两次读了也没人看，还会推迟重试。

### 读取要限时

`HttpClient` 收到响应头就返回（第 8 篇为了流式输出这样设置），内容要另外读。如果服务器发了响应头，却一直不结束内容，读取就会一直等下去。

所以最多等 5 秒，读不到就只显示状态码：

```csharp
using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
timeout.CancelAfter(maxWait);
```

链接的 token 有两种取消原因，要分开处理：

| 谁取消的 | 怎么办 |
|------|------|
| 时间到了 | 当作没有说明，继续报告状态码 |
| 用户按了 Ctrl+C | 照常抛出取消异常 |

判断的办法是看原来的 `cancellationToken` 有没有被取消。

400 等错误也用这个读取函数，以前同样可能卡住，现在一起解决了。

## 3. 显示哪一句

OpenRouter 的响应是一段 JSON（有删减）：

```json
{"error": {
   "message": "Provider returned error",
   "metadata": { "raw": "z-ai/glm-5.3:free is temporarily rate-limited upstream. …" }
 },
 "user_id": "…"}
```

直接显示整段有两个问题：难读，而且带着账号的 `user_id`。用户常把错误信息贴到 issue 里，不该顺带贴出账号信息。

所以只取写给人看的那一句。`ErrorReason` 认识这些格式：

| 格式 | 取哪里 |
|------|------|
| `{"error":{"metadata":{"raw":"…"}}}` | `raw`，因为外层的 `message` 只是一句套话 |
| `{"error":{"message":"…"}}` | `message` |
| `[{"error":{…}}]` | 第一项里的 `message` |
| `{"error":"…"}`、`{"message":"…"}` | 这个字符串 |
| `raw` 里又是一段 JSON | 再拆一层 |
| HTML 页面 | 不显示 |
| 其他内容 | 原样显示 |

最后一行很重要：**不认识的格式也要显示**，不能悄悄丢掉，否则又回到了原来的问题。

显示前会合并成一行，去掉控制字符，最多保留 500 个字符。响应内容来自外部，控制字符可能改变终端的颜色，甚至清屏。

### 400 没有改

400 仍然显示完整的响应。400 通常表示请求本身有错，排查时需要出错的字段等细节。代价是它仍可能带上 `user_id`，贴出来之前看一眼。

## 4. 还没有解决的

服务器可以用 `Retry-After` 响应头指定等多久。pinet 会照做，**没有上限，也没有提示**。用本地假服务器要求等 3600 秒，pinet 就没有任何输出，直到 20 秒后被我中止。

这时本篇的修复帮不上忙：原因要到最后一次尝试才显示，而它还在等第二次。pigo 的等待代码同样按这个响应头来。这是另一个问题，在[第 49.2 篇](0049-2-long-waits.md)修复。

## 5. 测试

924 个测试通过（之前 905 个，新增 19 个）。

| 测试 | 验证什么 |
|------|---------|
| `RetryExhaustedSaysWhy` | 三个状态码都显示原因，而且是最后一次的；没有 `user_id` |
| `EndlessErrorBodyIsAbandoned` | 响应内容不结束，也能按时报错 |
| `CancellingWhileReadingAnErrorBody` | 读取时用户取消，抛出的是取消异常 |
| `ErrorReasonPicksTheSentence` | 12 种内容，包括被截断的 JSON 和控制字符 |
| `ErrorReasonIsCutShort` | 太长时截断 |

另外真实请求了一次 OpenRouter，结果见第 1 节。

## 6. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不把原因加进错误信息（回到原来的状态） | `RetryExhaustedSaysWhy` 3 个都失败 |
| 2 | 不用 `metadata.raw` | `ErrorReasonPicksTheSentence` 失败 2 个 |
| 3 | 去掉 `CancelAfter` | `EndlessErrorBodyIsAbandoned` 2 个都失败 |
| 4 | 不截断 | `ErrorReasonIsCutShort` 失败 |
| 5 | 不特别处理 HTML | `ErrorReasonPicksTheSentence` 失败 1 个 |
| 6 | 捕获时不检查 `cancellationToken` | `CancellingWhileReadingAnErrorBody` 失败 |

都在临时副本里做过。

## 7. 自测题

**Q1.** 为什么偏偏是 429、503、529 没有说明？

<details><summary>参考答案</summary>

只有它们会触发重试，走单独的代码。那段代码只关心"要不要再试"，没有保留响应内容，次数用完时就没有原因可以报告。

</details>

**Q2.** 为什么前两次的响应内容不读？

<details><summary>参考答案</summary>

不会显示给用户，读取还要花时间，会推迟重试。

</details>

**Q3.** 读取错误说明为什么要限时？

<details><summary>参考答案</summary>

程序在收到响应头时就返回了，内容可能一直不结束。为了一句说明卡住整个程序，不值得。

</details>

**Q4.** 捕获 `OperationCanceledException` 时，为什么还要检查 `cancellationToken`？

<details><summary>参考答案</summary>

超时和用户取消抛出同一种异常。超时应该忽略，用户取消必须继续往外抛，否则按了 Ctrl+C 却看到一条 429 错误。

</details>

**Q5.** 遇到不认识的格式，为什么不干脆不显示？

<details><summary>参考答案</summary>

难读的说明也比没有说明好。悄悄丢掉信息，正是这次要修的问题。

</details>

## 8. 掌握标准

- [ ] 能说出原因是在哪里丢掉的
- [ ] 能解释链接的 token 怎样区分超时和用户取消
- [ ] 能说出为什么不直接显示整段 JSON
- [ ] 完成实验 1、3、6
- [ ] 自测题至少答对 4 道

## 9. 下一站预告

第 49.2 篇：服务器要求等很久时，不再默默等待。
