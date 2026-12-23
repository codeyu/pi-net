# 第 63 篇：思考等级

> [路线图](roadmap.md)第 6 组，第 3 部分（下）
> 对应 pigo 提交：146、273、299、345（等级的部分）、352（以最终代码为准）；重写第 9 篇
> 预计学习时间：45 分钟

## 1. 这一篇做什么

```text
/think high          从下一条消息开始多想一点
/think               看现在的等级，以及模型有哪些等级
/think default       交给模型决定
```

也可以用 `--thinking-level`、`thinking_level`（配置文件）或 `PINET_THINKING_LEVEL`。

等级越高，回答越慎重，也越慢、越贵：思考的内容按输出计费。

## 2. 七个等级，四种写法

等级是 `off`、`minimal`、`low`、`medium`、`high`、`xhigh`、`max`。每种协议放在不同的地方：

| 谁 | 字段 | 关掉 |
|----|------|------|
| Chat Completions | `"reasoning_effort": "high"` | `"none"` |
| OpenRouter（Chat） | `"reasoning": {"effort": "high"}` | `"none"` |
| Responses | `"reasoning": {"effort": "high"}` | `"none"` |
| Anthropic | `"output_config": {"effort": "high"}` | `"thinking": {"type": "disabled"}` |
| DeepSeek、智谱、Kimi | `"reasoning_effort": "high"` | `"thinking": {"type": "disabled"}` |

### 第 9 篇过时了

第 9 篇把等级换算成 token 预算：`high` 是 16384，等等。那是 pigo 的做法，也是当时 Anthropic 的接口。现在的模型都直接用等级的名字，较新的 Claude 收到预算会返回 400。

那部分代码从来没有接到命令行上，这次整个删掉，约 100 行换成 20 行。

## 3. 不说话，也是一种选择

pigo 默认是 `medium`。pinet 默认什么都不发送。

两者不一样。每个模型有自己的默认值：Claude Opus 5.6 是 `medium`，Claude Fable 5.2 是 `high`，OpenRouter 上的免费 GLM 是 `max`。统一写成 `medium`，等于悄悄让其中一些变弱。而不会思考的模型，收到这个字段可能报错。

所以类型从 `ThinkingLevel` 改成 `ThinkingLevel?`。`null` 是“没有要求”，`Off` 是“要求不思考”。

## 4. 模型没有这个等级

GLM 只有 `low`、`high`、`max`。写 `/think medium` 怎么办？

列表里有每个模型支持的等级（[上一篇](0062-model-directory.md)），所以可以换成最接近的：

1. 有这个等级，就用它；
2. 没有，用低一级的，不多花钱；
3. 没有更低的，用最低的；
4. 除非你写 `off`，否则不会关掉思考。

```text
> /think medium
thinking: low, the closest to medium; the model has: low, high, max, from your next message
```

换了什么，一定说出来。

不知道模型支持什么时（列表没有说，或者还没有取到），原样发送，由服务器决定。服务器的报错比 pinet 的猜测准确。

pigo 不看模型：`xhigh` 和 `max` 在 OpenAI 协议里一律变成 `high`，也不告诉你。

### 保存选择，不保存结果

`ActiveModel` 里存的是 `medium`，发送时才换算成 `low`。之后用 `/model` 换到有 `medium` 的模型，就会用回 `medium`。如果保存的是换算后的 `low`，经过一个等级少的模型，你的选择就丢了。

## 5. 给思考留地方

Anthropic 的 `max_tokens` 包括思考。等级是 `xhigh` 或 `max` 时，32000 可能还没开始回答就用完了，所以改成 64000，这是官方文档的建议。

## 6. 对话中途换等级

可以换，但要知道代价：Anthropic 的缓存把等级也算在内，换了之后，前面的对话可能要重新按全价计算。官方有一种把变化写进消息里的办法，能保住缓存，但只有部分模型支持，这里没有做。

它不会让第 61 篇的签名失效，官方文档说明检查时不看等级。

## 7. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 默认 | `medium` | 不发送 |
| `off` | 不发送，也就是模型的默认值 | 真的要求关掉 |
| 模型没有的等级 | 固定换算，不说明 | 按模型支持的换算，并说明 |
| Anthropic | token 预算 | 等级的名字 |
| 命令 | `/think`、`/effect` | `/think`。`/effect` 应该是 effort 的笔误，没有加 |
| 状态栏 | 总是显示 | 你选择了才显示 |

**没有做的**：不显示思考的内容，只能选等级。

## 8. 测试

| 测试 | 检查什么 |
|------|---------|
| `AModelGetsTheClosestLevelItHas` | 换算的四条规则 |
| `EachProtocolHasItsFieldForTheLevel` | 每种协议的字段 |
| `WithoutALevelNothingIsAskedFor` | 没有选择时，请求里没有任何相关字段 |
| `ThinkSetsTheLevelAndSaysWhatTheModelGets` | 换模型之后，用回原来的选择 |
| `APromptWithALevelAsksWhichLevelsTheModelHas` | `-p` 也会换算：从参数一直到请求 |

破坏实验（和第 62 篇一起）：故意改坏 36 处，第一轮抓到 33 处。漏掉的 3 处补强了测试，都已确认能抓到：

- 问到了上限，却没有交给压缩：测试只数了“压缩结束”的事件，而什么都没压缩时也有这个事件。
- 选择器里同一个模型出现两次：测试的列表里没有重复的模型。
- 列表取到后，打开着的选择器没有更新：测试直接修改了同一个列表对象，不更新也能看到。

真实验证：

| 试了什么 | 结果 |
|---------|------|
| 免费的 Nemotron，同一道算术题 | `off` 输出 4 个 token，`low`（换成 `medium`）65 个，不指定 51 个 |
| 同一个模型，Anthropic 协议，`off` | 输出 4 个 token |
| Responses 协议加 `high`，Gemini 加 `high`，都要调用工具 | 成功 |
| `/models openrouter opus`、`/models google flash-lite` | 列出 12 个和 7 个，都有上限 |
| `/model gemini-9` | 提醒名字不在列表里 |

Claude 和 GPT 需要付费，没有试。检查会话文件时还发现了第 61 篇的一个缺口，见[第 61.1 篇](0061-1-openrouter-reasoning.md)。

## 9. 动手实验

1. 用 `--output-format stream-json` 各运行一次 `--thinking-level off` 和 `high`，比较事件。没有 `text` 的 `message_update` 是模型在思考（或者在写工具的参数）。
2. 在 `Fit` 里去掉排除 `Off` 的条件，运行测试。用户写 `minimal` 时会得到什么？
3. 让 `Think` 保存换算后的等级，看哪个测试失败。

## 10. 自测题

**Q1.** `null` 和 `Off` 有什么不同？

<details><summary>参考答案</summary>

`null` 不发送任何字段，模型用自己的默认值，多数会思考。`Off` 明确要求不思考。

</details>

**Q2.** 模型没有你要的等级时，为什么选低一级，而不是高一级？

<details><summary>参考答案</summary>

高一级更慢、更贵，而你没有同意。想要更多，可以自己再选。

</details>

**Q3.** 用户写 `minimal`，模型有 `off` 和 `high`。结果是什么？为什么？

<details><summary>参考答案</summary>

`high`。用户要求的是少想一点，不是不想。没有更低的等级时用最低的，`off` 不算。

</details>

**Q4.** 为什么不把换算后的等级存起来？

<details><summary>参考答案</summary>

换算的结果只对当前模型有意义。换模型后要从用户的选择重新换算。

</details>

## 11. 掌握标准

- [ ] 能说出四种写法中的两种，以及怎样关掉思考
- [ ] 能解释为什么默认不发送等级
- [ ] 能说出换算的四条规则
- [ ] 完成实验 1、2

## 12. 下一站预告

第 6 组全部完成。第 7 组：会话树与导出。
