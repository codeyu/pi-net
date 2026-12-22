# 第 29.1 篇：没有 index 的并行工具调用

> .NET 专属修复，没有对应的 pigo 提交
> 预计学习时间：30 分钟

## 1. 问题

第 29 篇用真实 Gemini 测试子 agent 时，模型想一次委托两个任务，父 agent 却只看到一个调用：

```text
calls=reader{"prompt":"Read the contents of a.txt"}{"prompt":"Read the contents of b.txt"}
results=Invalid arguments for tool "reader": ...
```

两段参数拼在一起，不是合法的 JSON，整个 run 随后以 400 结束。

这和子 agent 无关：通过 Gemini 的 OpenAI 兼容接口，**任何**并行工具调用都会这样，包括一次读两个文件。

## 2. 原因

流式响应会把一个工具调用拆成很多片段，解码器（第 20 篇）要知道每个片段属于哪个调用。OpenAI 用 `index` 标明：

```json
{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"read","arguments":"{\"path\":"}}]}
{"tool_calls":[{"index":1,"id":"call_b","function":{"name":"read","arguments":"{\"path\":"}}]}
{"tool_calls":[{"index":0,"function":{"arguments":"\"a.txt\"}"}}]}
```

注意第三个片段没有 `id`，只有 `index`，所以按 `index` 归并是对的。

Gemini 实际发的是这样（录制的真实数据，省略了无关字段）：

```json
{"tool_calls":[{"id":"call_...061","function":{"name":"read","arguments":"{\"path\":\"a.txt\"}"}}]}
{"tool_calls":[{"id":"call_...636","function":{"name":"read","arguments":"{\"path\":\"b.txt\"}"}}]}
```

没有 `index`。而代码里写的是：

```csharp
private sealed record WireToolDelta(int Index, ...);
```

JSON 里缺少这个字段时，`int` 得到默认值 0。两个片段都成了"0 号调用"，参数就接到了一起。

**"没有"和"等于 0"被混为一谈**，和第 26 篇的配置、第 29 篇的 `allowed-tools: []` 是同一类错误。

### pigo 呢？

一样。pigo 用的是 `Index int`，到最新版也没有改，所以用同样的接口并行调用工具时也会拼在一起。这是读代码得出的结论，没有拿 pigo 实际运行过。

### 为什么之前没发现

第 24.1 篇录过真实流量，但那次只有**一个**工具调用。只有一个时，缺 `index` 当成 0 正好是对的。

## 3. 修复

把字段改成 `int?`，有就用，没有就推断：

```csharp
var index = delta.Index ?? InferIndex(delta);
```

```csharp
private int InferIndex(WireToolDelta delta)
{
    if (_toolCalls.Count == 0)
    {
        return 0;
    }
    var (lastIndex, last) = _toolCalls.Last();
    var startsNewCall = delta.Id is { Length: > 0 } id
        ? id != last.Id
        : delta.Function?.Name is { Length: > 0 };
    return startsNewCall ? lastIndex + 1 : lastIndex;
}
```

| 片段里有什么 | 判断 |
|-------------|------|
| `id`，和上一个调用不同 | 新调用 |
| `id`，和上一个调用相同 | 接着上一个 |
| 没有 `id`，有 `name` | 新调用 |
| 都没有 | 接着上一个 |

第一行是真实见过的情况，其余三行是**推测**：如果别的网关不发 `index` 又拆开发送，这样处理最合理。

推断有一个做不到的地方：没有 `index` 的两个调用如果**交错**发送，后续片段又不带 `id`，就无法知道属于谁。数据里没有这个信息，谁也推断不出来。

### 为什么不干脆只看 id？

因为标准的 OpenAI 流里，后续片段没有 `id`，而且可以交错。有 `index` 时它最可靠，所以只在缺少时才推断，正常的流完全不受影响。实验 5 验证了这一点。

## 4. 测试

```bash
dotnet test --filter "FullyQualifiedName~OpenAIDecoder|FullyQualifiedName~GeminiLive"
```

| 测试 | 验证什么 |
|------|---------|
| `OpenAICompatParallelCallsWithoutAnIndexStaySeparate` | 真实录制：两个调用分开，签名跟着正确的那个 |
| `WithoutAnIndexAFragmentWithoutIdAndNameContinuesTheLastCall` | 拆开的参数能拼回去 |
| `WithoutAnIndexARepeatedIdContinuesTheLastCall` | 重复的 `id` 不算新调用 |
| `WithoutAnIndexOrIdsANameStartsANewCall` | 没有 `id` 时看 `name` |

4 个测试在修复前都失败。全部 744 个测试通过。

录制文件是 `Fixtures/gemini-live/openai-parallel.sse`，里面没有 key。

### 真实验证

修复后，让真实的 Gemini 算 a.txt（17）和 b.txt（25）的和：

```text
子 agent：reader("Read the contents of a.txt") + reader("Read the contents of b.txt") → 17 + 25 → 42
普通工具：read("a.txt") + read("b.txt")                                             → 17 + 25 → … → 42
```

两种都是一轮里发出两个独立的调用。

## 5. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 缺 `index` 当成 0（改回去） | 4 个失败 |
| 2 | 每个片段都算新调用 | 2 个失败 |
| 3 | 只要有 `id` 就算新调用 | `…ARepeatedIdContinuesTheLastCall` 失败 |
| 4 | 不看 `name` | `…OrIdsANameStartsANewCall` 失败 |
| 5 | 有 `index` 也不用，总是推断 | 原有的 `ParallelToolCallsInterleave` 失败 |

都做过，代码都已恢复。

## 6. 自测题

**Q1.** 为什么 `int Index` 会掩盖这个问题，`int?` 不会？

<details><summary>参考答案</summary>

字段缺失时 `int` 得到 0，和服务器真的发了 0 无法区分。`int?` 得到 null，代码就能对"没有"单独处理。

</details>

**Q2.** 为什么有 `index` 时不用 `id` 判断？

<details><summary>参考答案</summary>

标准的流里只有第一个片段带 `id`，后面的只有 `index`，而且多个调用的片段可以交错。

</details>

**Q3.** 第 24.1 篇已经有真实录制了，为什么还是漏了？

<details><summary>参考答案</summary>

那次只录了一个工具调用。真实数据只能证明录到的那种情况没问题，单个和多个是两种情况。

</details>

## 7. 掌握标准

- [ ] 能说出流式工具调用为什么需要 `index`
- [ ] 能解释两段参数是怎么拼到一起的
- [ ] 能说出推断规则，以及它推断不了的情况
- [ ] 自测题全部答对
