# 第 75.1 篇：限额用完了，等到它恢复

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：25 分钟

## 1. 问题

第 74 篇真实验证时，三个子 agent 同时工作，全部失败：

```text
upstream 429: You exceeded your current quota …
```

Gemini 的免费额度是每分钟 15 次。这种限额一分钟内就会恢复，第 49.2 篇说过值得等。但是 pi-net 只等了 1 秒和 2 秒，然后就放弃了。

原因是：服务器说要等多久，我们只看 `Retry-After` 响应头，而 Gemini **没有发送这个头**。

## 2. 先看真实的回答

我们没有猜，而是真的用完额度，看它回答什么。没有 `Retry-After`，但是正文里写了两次：

```json
[{ "error": {
     "code": 429,
     "message": "You exceeded your current quota … Please retry in 36.433476718s.",
     "details": [
       { "@type": "type.googleapis.com/google.rpc.RetryInfo", "retryDelay": "36s" }
     ] } }]
```

注意这两个数字：`36s` 是去掉小数的结果。如果正好等 36 秒，还差 0.4 秒，又会失败。所以有几个数字时，用**最长的**。

> 不清楚别人的接口怎样回答时，真的调用一次，把回答保存下来放进测试。

## 3. 怎么修

### 从正文里找时间

```csharp
var wait = RetryAfter(response) is var asked && asked > TimeSpan.Zero ? asked : WaitInBody(body);
```

有响应头就听响应头的，没有才看正文。`WaitInBody` 用一个正则表达式找三种写法：

- `"retryDelay": "36s"`
- `Please retry in 36.4s`
- `Please try again in 1m26.4s`（OpenAI 等服务商的写法）

为什么不解析 JSON？因为各家的结构不同，OpenRouter 还会把原来的错误作为一段文字放在自己的错误里。时间的写法比结构更固定。

超过 60 秒的规则没有变：直接报告，不等待。

### 每个请求多等一点

三个子 agent 同时得到“等 36 秒”，就会在同一时刻再次发送。所以每个请求再随机多等 0～1 秒。这叫 **jitter**（抖动）。

### 说出来

现在可能要等将近一分钟，没有提示就像卡住了。第 49.2 篇留下了这个问题：传输层没有办法通知界面。

这一次加上了这条通道：

```
Transport → StreamConfig.OnWait → WaitEvent → 界面
```

`Transport` 不知道有界面，它只调用一个函数。`StreamResponse` 把它变成事件，和其他事件走同一条路，所以两个界面、子 agent 和 JSON 输出都能得到它。

等 5 秒以上才显示。更短的等待，显示出来只是打扰。

## 4. 真实验证

先发 14 个请求用掉额度，然后让 pinet 启动三个子 agent：

```text
[Read f1.txt number] trying again in 31 seconds: upstream 429: You exceeded your current quota …
[Read f2.txt number] trying again in 31 seconds: upstream 429: …
[Read f3.txt number] trying again in 30 seconds: upstream 429: …
…
← task [Read f1.txt number]: … the number contained within it is **111**.
```

它们中途又一次用完额度，又等了 59 秒。最后三个数字都正确，一共 1 分 39 秒。修复之前，这时已经全部失败了。

## 5. 还没有解决的

- 一个请求最多重试两次。子 agent 很多时，仍然可能用完次数。可以设置 `PINET_MAX_SUBAGENTS=1`。
- 每天的限额用完时，如果服务器仍然说“等 30 秒”，pinet 会白等两次才报告。我们没有见过真实的回答，所以没有猜。

## 6. 测试

1860 个测试通过（之前 1841 个，新增 19 个）。

| 测试 | 验证什么 |
|------|---------|
| `TheBodyMaySayHowLongToWait` | 真实的 Gemini 回答、其他写法、不是时间的文字 |
| `AWaitIsToldBeforeItBegins` | 先通知再等，响应头优先，等待时不重复发送 |
| `ALongWaitInTheBodyIsReportedNotAwaited` | 正文说两小时：马上报告 |
| `AShortWaitIsNotWorthALine` | 很短的等待不显示 |
| `ASummaryThatHasToWaitSaysSoToo` | 压缩对话时的请求也会通知 |
| `AWaitSaysHowLongAndWhoWaits` | 界面上的文字，和是哪个子 agent |

**破坏实验**：改坏 10 处，10 处都被发现。

测试不会真的等 36 秒：收到通知以后马上取消，然后检查通知里的时间。

## 7. 动手实验

**实验 1**：把 `WaitInBody` 里的 `Max()` 改成 `Min()`。哪个测试失败？失败的数字说明什么？

**实验 2**：把通知移到等待之后。用户会看到什么？

## 8. 自测题

**Q1.** 为什么有几个时间时，要用最长的？

<details><summary>参考答案</summary>

等得太短会再失败一次，并用掉一次重试。等得稍长，只损失不到一秒。

</details>

**Q2.** jitter 解决什么问题？

<details><summary>参考答案</summary>

很多客户端同时失败，得到同样的等待时间，就会同时再试，可能又一起失败。随机多等一点，请求就分散开了。

</details>

**Q3.** 为什么 `Transport` 不直接输出文字？

<details><summary>参考答案</summary>

它不知道谁在使用它。全屏界面里直接输出会破坏画面，JSON 模式里会破坏格式。它只负责通知，由界面决定怎样显示。

</details>

## 9. 掌握标准

- [ ] 能说出 pinet 怎样决定等多久
- [ ] 能解释 jitter
- [ ] 能画出从 `Transport` 到界面的通道

## 10. 下一站预告

第 12 组：**Hooks**，在工具执行之前和之后运行你自己的脚本。
