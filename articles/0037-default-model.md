# 第 37 篇：默认模型换成 openrouter/free

> 对应 pigo 提交：`4d90a5b` Change default model to openrouter/free (#86)
> 对应 pi-net 提交：本篇
> 预计学习时间：25 分钟

## 1. 这次提交做了什么

默认模型从 `openai/gpt-4o` 换成 `openrouter/free`。

```bash
git -C C:/github/pigo show 4d90a5b
```

pigo 只改了两行。这两行其实在上一个提交时就写好了，但和验证分层无关，作者特意先放到一边，再单独提交。**一个提交只做一件事**，哪怕另一件事只有两行。

## 2. openrouter/free 是什么

它不是一个模型，而是一个**路由**：每次请求从当前的免费模型里随机选一个，并且只选支持所需功能的（例如工具调用）。

| | `openai/gpt-4o` | `openrouter/free` |
|---|------|------|
| 输入价格 | 2.5 美元 / 百万 token | 0 |
| 输出价格 | 10 美元 / 百万 token | 0 |
| 账户余额为 0 时 | 不能用 | 能用 |
| 回答来自 | 固定的模型 | 每次可能不同 |

（2026 年 12 月从 OpenRouter 的公开模型列表查到。）

仍然需要 API key，只是不用充值。

## 3. 默认值该怎么选

默认值是给**还没有做选择的人**用的。他们刚装好，想看看能不能跑起来。这时最重要的是：

1. 能运行，不会因为没有余额而失败；
2. 不会在不知情时花钱。

`openrouter/free` 都满足，代价是质量和稳定性。熟悉之后，用户自己会用 `--model` 选择。

但使用者需要知道这些代价，所以写进了 README：

### 次数限制

| 累计充值 | 每分钟 | 每天 |
|------|------|------|
| 不到 10 美元额度 | 20 次 | 50 次 |
| 10 美元额度以上 | 20 次 | 1000 次 |

限制的是**请求**次数，不是提问次数。agent 每调用一轮工具就要再请求一次：读文件、修改、运行测试，一个任务可能就是 5～10 次。每天 50 次，可能只够做几个任务。

### 每次请求可能换一个模型

一个任务的多次请求，可能由不同的模型接力完成。它们能力不同，风格也不同。连续发 3 次同样的请求，实际选到的是：

```text
liquid/lfm-3-1.7b:free
nvidia/nemotron-3.5-super-vl:free
nvidia/nemotron-3-ultra-550b-a55b:free
```

从名字看，参数量从 17 亿到 5500 亿都有，差了 300 倍。结果不好时，换一个固定的模型再试，才能判断问题在哪。

### 数据的使用方式

有些服务商会用请求内容训练模型，免费模型在 OpenRouter 的账户设置里有单独的开关。agent 会把你的代码发出去，所以处理私有代码之前，先检查这个设置，或者改用信任的模型。

## 4. 与 pigo 的差异

pigo 在两个文件里各写了一遍默认模型：命令行参数和配置层。必须记得两处一起改。

pi-net 改成只写一处：

```csharp
public const string DefaultModel = "openrouter/free";
```

命令行和 `Configuration.DefaultLayer()` 都用它。

> 同一个事实只写一处。两处现在一致，不代表以后也一致。

测试里则**照旧写出字面值** `"openrouter/free"`，不引用这个常量。如果测试写成 `Assert.Equal(Configuration.DefaultModel, …)`，常量被误改成什么，测试都会通过。

## 5. 一个容易出错的地方

pi-net 会去掉 `ollama/` 前缀：

```text
ollama/llama3     → 发送 llama3
openrouter/free   → 发送 openrouter/free
```

两者看起来是同一种写法，但 `ollama/` 是 pinet 自己规定的前缀，而 `openrouter/` 是模型 ID 的一部分。如果"统一"处理，把它也去掉，请求就会变成不存在的模型 `free`。新增的测试固定了这一点。

> **更正（第 48 篇）**：写这篇时，`ollama/` 前缀只在 provider 的模型列表里去掉了，发出的请求里仍然是 `ollama/llama3`，Ollama 不认识。第 48 篇已修复，现在的行为和上面写的一致。

## 6. 验证

763 → 764 个测试，全部通过。新增 `ResolveProvider("openrouter/free")`，并更新了两处默认值。

另外检查了实际发出的请求：

```text
不写 --model，指向本地的假服务器   → model 是 openrouter/free，带 6 个工具
不写 --model，指向真实的 OpenRouter，用假 key → 401，退出码 1
```

再用真实的 key（没有充值的免费账户）运行，不写 `--model`：

```text
任务：读 a.txt → 把 old 改成 new → 执行 wc -l → 报告行数
结果：read、edit、bash 各调用一次，文件正确，报告 2 行，退出码 0
```

这一个任务用了 **4 次请求**：3 次调用工具，1 次给出最后的回答。按每天 50 次算，这样的小任务大约能做 12 个。

假 key 的 401 信息有点误导：key 格式不对时，OpenRouter 说的是 `Missing Authentication header`，好像没有发送 key。用 `curl` 发送同样的假 key，得到同样的回答，说明 pinet 确实发送了。看到这条信息时，先检查 key 有没有写错。

## 7. 开放问题

**看不到是哪个模型回答的。** 服务器会返回实际的模型名，pi-net 也保存在消息的 `responseModel` 字段里，但界面和 `stream-json` 都没有显示。以前模型是固定的，不显示没关系；现在每次可能不同，就值得显示了。pigo 在这个提交里也没有。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 只把命令行的默认值写回 `openai/gpt-4o` | `FlagsAndDefaults` 失败 |
| 2 | 像 `ollama/` 一样去掉 `openrouter/` | `ResolveProvider` 失败，发送的是 `free` |
| 3 | 把常量改成别的模型 | `FlagsAndDefaults` 和 `ResolveDefaultsAlone` 都失败 |

都做过，在临时副本里进行。

想亲自试一下的话，用自己的 OpenRouter key 运行：

```powershell
pinet -p "用一句话介绍你自己"
```

## 9. 自测题

**Q1.** `openrouter/free` 和 `openai/gpt-4o` 有什么本质区别？

<details><summary>参考答案</summary>

前者是路由，每次请求随机选择一个免费模型。后者是一个固定的模型。

</details>

**Q2.** 每天 50 次请求，为什么不等于能问 50 个问题？

<details><summary>参考答案</summary>

agent 每调用一轮工具都要再请求一次模型，一个任务会用掉多次。

</details>

**Q3.** 为什么测试里写字面值，而不引用常量？

<details><summary>参考答案</summary>

引用常量的话，常量改成什么测试都会通过，起不到检查的作用。

</details>

**Q4.** 为什么不能像 `ollama/` 那样去掉 `openrouter/`？

<details><summary>参考答案</summary>

`ollama/` 是 pinet 自己用来选择服务商的前缀，`openrouter/` 是模型 ID 的一部分。

</details>

## 10. 掌握标准

- [ ] 能说出这个默认值的好处和三个代价
- [ ] 能解释为什么常量只写一处，测试却写字面值
- [ ] 完成实验 2、3
- [ ] 自测题至少答对 3 道

## 11. 下一站预告

第 38 篇对应 pigo `af597d0`：把标准库 `flag` 换成 `pflag`，长参数必须写两个横线。pi-net 的参数解析是手写的，要做相应的改变。
