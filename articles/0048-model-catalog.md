# 第 48 篇：模型菜单

> 对应 pigo 提交：`4b279fe` Add preset provider/model catalog with NVIDIA support (#104)
> 对应 pi-net 提交：本篇
> 预计学习时间：45 分钟

## 1. 这次提交做了什么

第 47 篇可以换模型了，但你得先知道模型的名字。现在有一份菜单：

```text
you> /models nvidia
· some models; /model <model-id> switches, other ids work too
  nvidia (API key: NVIDIA_API_KEY)
    nvidia/nvidia/nemotron-3-ultra-550b-a55b — Nemotron 3 Ultra
    nvidia/moonshotai/kimi-k3.1-pro — Kimi K3.1 Pro
    …
```

```bash
git -C C:/github/pigo show 4b279fe -- internal/provider/presets.go cmd/pigo/main.go
```

三项内容：

1. 新的 provider：NVIDIA（托管的模型服务）
2. 预设的模型目录，用 `/models` 查看
3. 由模型名决定 provider 的新规则

`/models` 只显示密钥的**环境变量名**，从不显示值。

## 2. 新 provider 只要十行

NVIDIA 使用 OpenAI 的格式，所以直接使用第 24 篇的 `OpenAICompatDriver`，只是名字和地址不同：

```csharp
public static IProvider Nvidia(string? baseUrl, IReadOnlyList<Model>? models, HttpClient? client = null) =>
    new OpenAICompatDriver("nvidia", …NvidiaBaseUrl…, models ?? [], requiresAuth: true, extraHeaders: null, client);
```

当初把"格式"和"服务商"分开，现在得到了回报。

## 3. 模型会消失

pigo 的目录里有 18 个云端模型。我在 2026 年 12 月用两家的模型列表接口检查了一遍：

| 服务商 | 目录里 | 已经没有了 |
|------|------|------|
| OpenRouter | 12 | 7 |
| NVIDIA | 6 | 6 |

照抄的话，NVIDIA 的菜单没有一项能用。所以这里没有 1:1 复刻，而是换了内容：

- OpenRouter 尽量使用它的"最新版"别名，如 `~anthropic/claude-sonnet-latest`，它总是指向这个系列最新的模型。
- NVIDIA 没有别名，选了现在能用的 4 个，以后仍然会过时。

别名也有代价：同一个名字，下个月可能是另一个模型，价格也可能不同。需要稳定的结果时，请写具体的模型名。

> 写进代码的外部数据，从写下的那天起就在过期。

## 4. 目录只是菜单

pigo 先查目录，再看前缀：

```text
meta/llama-3.3-70b-instruct       在目录里 → NVIDIA
meta/llama-3.2-90b-instruct       不在目录里 → OpenRouter
```

同样的写法，去了不同的服务商，用了不同的密钥。以后有人从目录里删掉一项，这个名字的含义也跟着变了。

pi-net 里，**名字自己决定 provider**，目录只用来显示：

| 名字 | 去哪里 | 发送的名字 |
|------|------|------|
| `ollama/llama3` | Ollama | `llama3` |
| `nvidia/z-ai/glm-5.3-flash` | NVIDIA | `z-ai/glm-5.3-flash` |
| `nvidia/nemotron-3.5-lightning:free` | OpenRouter | 不变 |
| 其他 | OpenRouter | 不变 |

有一个测试检查：目录里的每一项，按名字解析的结果都和它所在的分组一致。

### `nvidia/` 有两个意思

第三行是个陷阱。NVIDIA 既**托管**模型，也**制作**模型。OpenRouter 上就有 NVIDIA 制作的模型，名字以 `nvidia/` 开头，有些还是免费的。

pigo 把所有 `nvidia/` 开头的名字都发给 NVIDIA，于是在 OpenRouter 上用不了它们。

pi-net 数斜杠：NVIDIA 平台上的名字总是 `作者/模型`，加上前缀就有两个斜杠。只有一个斜杠时，`nvidia` 是作者。所以 NVIDIA 平台上由 NVIDIA 制作的模型，要写两次：`nvidia/nvidia/nemotron-…`。

## 5. 一个从第 24 篇就有的 bug

写第 4 节的表格时，我用一个本地服务器检查了真正发出的内容：

```text
pinet --model ollama/llama3   →  "model": "ollama/llama3"
```

前缀没有去掉！Ollama 只认识 `llama3`，所以 `--model ollama/…` 这种写法一直不能用。pigo 在这个提交里也一样。

奇怪的是，第 24 篇就有测试检查"去掉前缀"，而且一直通过：

```csharp
Assert.Equal("llama3", Assert.Single(provider.Models).Id);
```

它检查的是 provider 的**模型列表**。发送请求时用的却是另一个变量，也就是用户输入的原文。第 37 篇还写了"pi-net 会去掉 `ollama/` 前缀"，那是错的，现在已经更正。

修复的办法是让 `ResolveProvider` 同时返回要发送的名字：

```csharp
(IProvider Provider, string Name, string WireId) ResolveProvider(string model, string baseUrl)
```

于是一个模型有两个名字：`Model` 是用户的叫法，用来显示和保存；`WireId` 是服务器的叫法，只用来发送。

新测试启动一个真正的本地服务器，检查请求里的 `model`。

> 测试要检查最终的结果，而不是通往结果的路上某个看起来正确的值。

## 6. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 目录的内容 | 18 个云端模型，13 个已消失 | 重新挑选，优先使用别名 |
| 目录影响解析 | 是 | 否，只用来显示 |
| `nvidia/x` | NVIDIA | OpenRouter |
| `nvidia/a/x` | NVIDIA | NVIDIA |
| 发送的名字 | 保留 `ollama/`、`nvidia/` | 去掉 |
| 密钥变量名 | 目录里再写一份 | 从 `CredentialStore` 取得 |

## 7. 测试

904 个测试全部通过，新增 14 个。

| 测试 | 验证什么 |
|------|---------|
| `NvidiaProviderStreamsChatCompletions` | 地址、密钥，没有 OpenRouter 专用的请求头 |
| `NvidiaMissingKeyIsEarlyError` | 没有密钥时不发请求 |
| `ResolveProvider` | 第 4 节的表格 |
| `EveryPresetResolvesToTheProviderItIsListedUnder` | 目录和解析规则一致 |
| `TheServerGetsTheIdItKnows` | 第 5 节，单次执行 |
| `TheUiSendsTheIdTheServerKnowsToo` | 第 5 节，交互界面 |
| `ModelsListsTheCatalogByProvider` | `/models` 的内容和筛选 |

真实验证：

| 做了什么 | 结果 |
|------|------|
| 用模型列表接口检查 17 个云端条目 | 都存在 |
| 在 OpenRouter 上运行 `nvidia/nemotron-3.5-lightning:free` | 正常回答 |
| 用假密钥访问 NVIDIA | 401，说明地址正确 |

**没有验证的**：我没有 NVIDIA 的密钥，也没有运行中的 Ollama，所以没有得到过它们的真实回答。NVIDIA 的 4 个模型在 OpenRouter 上支持工具，在 NVIDIA 平台上是否也支持，还不确定。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 单次执行时发送用户输入的原名 | 2 个测试失败 |
| 2 | 交互界面里发送原名 | 1 个测试失败 |
| 3 | 所有 `nvidia/` 都发给 NVIDIA | 1 个测试失败 |
| 4 | 可选 provider 里漏掉 `nvidia` | 2 个测试失败 |
| 5 | 目录里的 NVIDIA 模型忘记写前缀 | 1 个测试失败 |

都做过，在临时副本里进行。做实验 1 时留意：旧的 `ResolveProvider` 测试仍然通过，这就是它没能发现 bug 的原因。

## 9. 自测题

**Q1.** 为什么目录不应该参与解析？

<details><summary>参考答案</summary>

否则同一个名字的含义取决于它在不在目录里。增删一项，就会改变请求发给谁、用哪个密钥。

</details>

**Q2.** `nvidia/nemotron-3.5-lightning:free` 为什么发给 OpenRouter？

<details><summary>参考答案</summary>

只有一个斜杠，`nvidia` 是模型的作者。NVIDIA 平台上的名字是 `作者/模型`，加上前缀会有两个斜杠。

</details>

**Q3.** 去掉前缀的测试一直通过，为什么 bug 还在？

<details><summary>参考答案</summary>

测试检查的是 provider 的模型列表，请求里用的是另一个值。要检查真正发出的请求。

</details>

**Q4.** 使用"最新版"别名有什么代价？

<details><summary>参考答案</summary>

背后的模型和价格会在你不知道的时候改变，结果不容易重现。

</details>

## 10. 掌握标准

- [ ] 能说出四种名字分别发给谁
- [ ] 能解释 `Model` 和 `WireId` 的区别
- [ ] 完成实验 1 和 3
- [ ] 自测题全部答对

## 11. 下一站预告

第 49 篇对应 pigo `7868410`：在目录里加入 OpenRouter 和 NVIDIA 的免费模型。
