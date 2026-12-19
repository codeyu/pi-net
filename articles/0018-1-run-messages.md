# 第 18.1 篇：运行结果不再靠下标

> 类型：.NET 专属修复（pigo 没有对应提交）
> 修复对象：第 18 篇第 9 节复现的问题：`PrepareNextTurn` 替换消息列表后，运行结果错误
> 预计学习时间：1 小时

## 1. 问题

第 18 篇的循环这样计算"这次运行产生了哪些消息"：

```csharp
var startIdx = agentContext.Messages.Count;   // 运行开始时
...
agentContext.Messages[startIdx..]              // 运行结束时
```

它暗含一个假设：**运行期间，消息列表只会在末尾追加。** 而 `PrepareNextTurn` 可以整个替换消息列表，这个假设就不成立了：

| `PrepareNextTurn` 做了什么 | 运行结果 | 应该是 |
|---------------------------|---------|--------|
| 6 条历史裁剪为最后 2 条 | **空** | 3 条 |
| 整个历史压缩为一条摘要 | **空** | 3 条 |
| 在最前面插入一条摘要 | `user:old2, assistant:call c1, toolResult:c1` | `assistant:call c1, toolResult:c1, assistant:final` |

第三种最隐蔽：结果不是空的，看起来很正常，实际上混进了一条旧的用户消息，还丢掉了最终的回复。

裁剪和压缩正是 `PrepareNextTurn` 最主要的用途，所以这不是边缘情况。上层用运行结果保存会话、统计用量、显示摘要时，都会出错。

## 2. 修法：边加边记

pi 原版在循环里维护一个单独的 `newMessages` 数组，每往上下文里加一条消息，同时往这个数组里也加一条。pi-net 照这个思路，把"追加到上下文"和"记录"合到一个小类里：

```csharp
private sealed class RunMessages(AgentContext context)
{
    private readonly List<AgentMessage> _produced = [];

    public void AddRange(IEnumerable<AgentMessage> messages)
    {
        foreach (var message in messages)
        {
            context.Messages.Add(message);
            _produced.Add(message);
        }
    }
    ...
}
```

循环里原来所有 `agentContext.Messages.AddRange(...)` 都改成 `run.AddRange(...)`：工具结果、截断时的错误结果、steering、follow-up。

这样无论 `PrepareNextTurn` 把 `agentContext.Messages` 换成什么，`_produced` 都不受影响。

**通用教训**：用下标记住"从哪里开始是新的"，前提是集合只追加、不重排、不删除。一旦有别的代码能替换集合，下标就没有意义了。需要的是**身份**（记下是哪些对象），而不是**位置**。

`RunMessages(AgentContext context)` 是第 15 篇用过的**主构造函数**：参数 `context` 在整个类里都能用，不用声明字段。

## 3. 流式回复的特殊情况

模型回复不经过 `run.AddRange`：`StreamAssistantResponseAsync`（第 7 篇）**自己**把半截回复加进上下文，然后随着流式输出不断替换它（"回填"）。所以要单独处理。

### 3.1 正常结束

流式结束后，回复已经在上下文里了，只需要记录：

```csharp
run.BeginStreaming();
var assistant = await StreamResponse.StreamAssistantResponseAsync(agentContext, loop, emit, ct);
run.EndStreaming(assistant);
```

### 3.2 流式输出到一半被取消

这时 `StreamAssistantResponseAsync` 抛出 `OperationCanceledException`，`EndStreaming` 不会执行，但上下文里已经有一条半截回复。旧的下标算法会把它包含在结果里，新算法也要做到：

```csharp
public void BeginStreaming() => _streamingFrom = context.Messages.Count;

public List<AgentMessage> Snapshot()
{
    List<AgentMessage> messages = [.. _produced];
    if (_streamingFrom >= 0 && context.Messages.Count > _streamingFrom)
        messages.Add(context.Messages[^1]);
    return messages;
}
```

**这里不是又用回下标了吗？** 是的，但这次是安全的：流式输出期间不会调用任何钩子，没有代码能替换消息列表，"只追加"的假设在这一小段时间里成立。注释里写明了这个前提。

测试 `CancelledStreamKeepsThePartialReply` 守住这一点：它在旧代码上就通过（下标算法碰巧是对的），修复后仍然要通过。实验 2 去掉这段处理，它失败。

### 3.3 请求一开始就失败

写完上面的代码，我回头检查第 7 篇的 `StreamAssistantResponseAsync`，发现有两条路径会返回一个错误消息，却**不加进上下文**：

```csharp
catch (Exception e) when (!cancellationToken.IsCancellationRequested)
{
    return NewErrorAssistantMessage(config, e);   // 没有 Backfill
}
```

比如网络不通、连流都建不起来的时候。如果 `EndStreaming` 无条件记录，运行结果里就有一条上下文里没有的消息，两者对不上。

所以 `EndStreaming` 只记录**确实在上下文末尾**的那个对象：

```csharp
if (context.Messages.Count > _streamingFrom && ReferenceEquals(context.Messages[^1], reply))
    _produced.Add(reply);
```

`ReferenceEquals` 比较的是"是不是同一个对象"。`AssistantMessage` 是 record，`==` 比较的是**值**，两条内容相同的错误消息会被认为相等，这里要的是身份。

这样运行结果始终等于"这次运行加进上下文的消息"。测试 `ResultMatchesWhatTheContextGained` 断言这一点；实验 3 改成无条件记录，它失败。

（要不要把这条错误消息加进上下文，是第 7 篇的问题：pigo 就是这样做的，这里不改。）

## 4. 测试

```bash
dotnet test
```

375 个测试全部通过（第 18 篇的 369 个 + 本篇 6 个）。

| 测试 | 修复前 | 验证什么 |
|------|--------|---------|
| `TrimmedContextKeepsTheRunsMessages` | 失败（空） | 裁剪后的结果和 agent_end |
| `ReplacedContextKeepsTheRunsMessages` | 失败（空） | 压缩为摘要后的结果 |
| `GrownContextDoesNotShiftTheResult` | 失败（错位） | 前面插入消息后的结果 |
| `InjectedMessagesBelongToTheRun` | 通过 | steering 和 follow-up 都算这次运行的 |
| `CancelledStreamKeepsThePartialReply` | 通过 | 取消时保留半截回复 |
| `ResultMatchesWhatTheContextGained` | 通过 | 结果与上下文的变化一致 |

后三个在旧代码上就通过，它们是**守护测试**：保证修复没有破坏旧代码碰巧做对的事。修 bug 时，除了写"修复前失败"的测试，也要想想新写法可能弄坏什么。

测试里用了一个 `Shape` 函数把消息列表压成一行字符串，比如 `assistant:call c1,toolResult:c1,assistant:final`。失败时 xUnit 会直接显示两个字符串的差异，一眼就能看出错在哪里：

```text
Expected: "assistant:call c1,toolResult:c1,assistant"···
Actual:   "user:old2,assistant:call c1,toolResult:c1"···
```

## 5. 动手实验

**实验 1：绕过记录。** 把 steering 那行改回 `agentContext.Messages.AddRange(steering)`：`InjectedMessagesBelongToTheRun` 失败。这说明为什么要把"追加"和"记录"放在同一个方法里：只要有一处直接改上下文，就会漏记。

**实验 2：不处理取消。** 把 `Snapshot` 里的条件改成 `false`：`CancelledStreamKeepsThePartialReply` 失败。

**实验 3：无条件记录回复。** 把 `EndStreaming` 里的条件改成 `true`：`ResultMatchesWhatTheContextGained` 失败。

**实验 4：回到旧算法。** 用 `git show HEAD~1:src/PiNet.Agent/AgentLoop.cs` 取出第 18 篇的版本替换进去，看哪 3 个测试失败、输出是什么。

以上实验我都做过，结果和描述一致，代码都已恢复。

## 6. 自测题

**Q1.** 为什么 `Messages[startIdx..]` 在 `PrepareNextTurn` 替换列表后会出错？举出结果为空和结果错位两种情况。

<details><summary>参考答案</summary>

下标只在"只追加"时有意义。裁剪或压缩后列表比 startIdx 短，切出来是空的；在前面插入消息后所有下标后移，切出来的起点早了，混进旧消息，结尾又丢了最新的消息。

</details>

**Q2.** 为什么不把模型回复也交给 `run.AddRange`？

<details><summary>参考答案</summary>

回复是 StreamAssistantResponseAsync 自己加进上下文的（先加半截，再不断替换），循环拿到回复时它已经在上下文里了，再加一次就重复了。所以只记录，不追加。

</details>

**Q3.** `Snapshot` 里也用了下标，为什么这次是安全的？

<details><summary>参考答案</summary>

_streamingFrom 只在流式输出期间有效，这段时间不调用任何钩子，没有代码能替换消息列表，只追加的前提成立。流式结束后它被重置为 -1。

</details>

**Q4.** 为什么 `EndStreaming` 用 `ReferenceEquals` 而不是 `==`？

<details><summary>参考答案</summary>

AssistantMessage 是 record，== 比较的是值；要判断的是上下文末尾是不是这一个对象（回复是否真的被加进了上下文），所以要比较引用。

</details>

**Q5.** 什么是守护测试？这次有哪几个？

<details><summary>参考答案</summary>

在旧代码上就通过、用来保证修复没有破坏原有正确行为的测试。这次是 InjectedMessagesBelongToTheRun、CancelledStreamKeepsThePartialReply、ResultMatchesWhatTheContextGained，分别守住注入消息、取消时的半截回复、结果与上下文一致。

</details>

## 7. 掌握标准

- [ ] 能解释"用位置记住"和"用身份记住"的区别，以及各自的前提
- [ ] 能说出流式回复的三种结局（正常、取消、一开始就失败）分别怎么处理
- [ ] 知道 record 的 `==` 和 `ReferenceEquals` 的区别
- [ ] 能区分"修复前失败的测试"和"守护测试"
- [ ] 完成实验 1、4

## 8. 下一站预告

下一篇（第 19 篇）回到 pigo 主线，对应 `16af03b`：**Anthropic Messages API 的流式解码器**。到目前为止，模型一直是测试里写好剧本的假模型；从这一篇开始，我们解析真实的 Anthropic 服务器推送的 SSE 事件。
