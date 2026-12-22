# 第 49.2 篇：要等太久，就直接说

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：25 分钟

## 1. 问题

服务器繁忙时，可以用 `Retry-After` 响应头告诉你多久以后再试。第 8 篇的原则是"它说多久，就听它的"。

写第 49.1 篇时，我用本地假服务器要求等 3600 秒。pinet 没有任何输出，直到 20 秒后被我中止。不中止的话，它会安静地等一小时，再试一次，可能再等一小时。

用户看到的只是"卡住了"。

还有一种更极端的情况：`Task.Delay` 能等的时间有上限，约 49 天。服务器给出更大的数字时，它会抛出 `ArgumentOutOfRangeException`，和真正的原因毫无关系。

读 pigo 的源码，它同样没有上限，也没有提示。Go 的计时器能接受更长的时间，所以不会抛出这个异常，只会一直等。

## 2. 怎么修

等待超过 60 秒，就不再重试，马上报告：

```csharp
var wait = RetryAfter(response);
var tooLong = wait > MaxRetryWait;
if (attempt == maxRetries || tooLong)
```

这和"次数用完"走同一段代码，所以第 49.1 篇的原因也会一起显示。同一个假服务器，修复后 1.5 秒得到结果：

```text
pinet: agent run failed: transport: upstream 429: Rate limit exceeded: free-models-per-day
(the server asks to wait 1h; not retrying)
```

### 为什么是 60 秒？

很多限额按分钟计算，例如 OpenRouter 的免费模型每分钟 20 次。这种限额一分钟内就会恢复，等一下是值得的。更长的等待通常是按小时或按天的限额，用户更可能想换一个模型，或者晚点再来。

### 为什么不改成"等 60 秒再试"？

服务器已经说了一小时内不行。提前再试多半还是失败，还可能多消耗一次次数。

> 自动重试适合很快就会好的问题。要等很久时，应该让人来决定。

### 时间怎么写

`3600 seconds` 要心算，所以写成 `1h`、`23h 5m`、`3d 1h`。不足一分钟的部分**向上取整**：告诉用户 1 分钟，而实际要 61 秒，他准时回来还是会失败。

## 3. 还没有解决的

60 秒以内的等待仍然没有提示。最坏的情况是等两次，将近两分钟。想提前停下来，可以按 Ctrl+C。

要显示"正在等待"，传输层得有办法在开始输出之前通知界面，现在没有这条通道。

## 4. 测试

933 个测试通过（之前 924 个，新增 9 个）。

| 测试 | 验证什么 |
|------|---------|
| `LongRetryAfterIsReportedNotAwaited` | 61 秒、1 小时、约 3 年：立刻报告，只请求一次 |
| `ShortRetryAfterIsStillAwaited` | 正好 60 秒：仍然等待 |
| `WaitIsWrittenForPeople` | 时间的写法和取整 |

第二个测试没有真的等 60 秒：它在 0.3 秒后取消，看到取消异常，就说明当时还在等。

## 5. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 不设上限（回到原来的状态） | `LongRetryAfterIsReportedNotAwaited` 3 个都失败：两个超时，最大的那个是 `ArgumentOutOfRangeException` |
| 2 | `>` 改成 `>=` | `ShortRetryAfterIsStillAwaited` 失败 |
| 3 | 向下取整 | `WaitIsWrittenForPeople` 失败 2 个，`LongRetryAfterIsReportedNotAwaited` 失败 1 个 |

都在临时副本里做过。

## 6. 自测题

**Q1.** 有了第 49.1 篇的修复，为什么用户仍然看不到原因？

<details><summary>参考答案</summary>

原因在最后一次尝试时才显示，而程序还在等第二次尝试。

</details>

**Q2.** 为什么不把等待时间缩短到 60 秒，然后照常重试？

<details><summary>参考答案</summary>

服务器已经说明那时还不行。提前重试多半会失败，还可能消耗次数。

</details>

**Q3.** 怎样测试"会等 60 秒"，而不用真的等 60 秒？

<details><summary>参考答案</summary>

过一小会儿就取消。如果抛出的是取消异常，说明当时它在等待；如果已经放弃重试，抛出的会是 `TransportException`。

</details>

**Q4.** 显示等待时间时，为什么要向上取整？

<details><summary>参考答案</summary>

说得比实际短，用户按时回来会再次失败。说长一点没有坏处。

</details>

## 7. 掌握标准

- [ ] 能说出什么情况适合自动重试，什么情况应该交给用户
- [ ] 能解释 60 秒这个界线的理由
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 3 道

## 8. 下一站预告

第 50 篇对应 pigo `4e41e3f`：一个写错的 skill 文件，不应该影响其他 skill。
