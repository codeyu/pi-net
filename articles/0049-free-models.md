# 第 49 篇：免费模型

> 对应 pigo 提交：`7868410` Add free-tier OpenRouter and NVIDIA models to preset catalog (#105)
> 对应 pi-net 提交：本篇
> 预计学习时间：20 分钟

## 1. 这次提交做了什么

pigo 只改了一个文件：在模型目录里加了 14 行免费模型。没有新的逻辑，也没有新的测试。

```bash
git -C C:/github/pigo show 7868410
```

pi-net 的 `/models` 现在是这样：

```text
openrouter (API key: OPENROUTER_API_KEY)
  openrouter/free — free, a model picked by OpenRouter (default)
  ~z-ai/glm-latest:free — free, GLM
  nvidia/nemotron-3-ultra-550b-a55b:free — free, Nemotron 3 Ultra
  nvidia/nemotron-3.5-lightning:free — free, Nemotron 3.5 Lightning
  ~anthropic/claude-opus-latest — Claude Opus
  …
```

代码很少，这一篇的重点是：**怎样决定哪些模型可以放进去**。

## 2. `:free` 是名字的一部分

在 OpenRouter 上，同一个模型可以有两个名字：

| 名字 | 费用 |
|------|------|
| `nvidia/nemotron-3-ultra-550b-a55b:free` | 免费，有次数限制 |
| `nvidia/nemotron-3-ultra-550b-a55b` | 收费 |

只差几个字符。如果目录里写着"免费"，名字却漏了 `:free`，用户就会在不知情时花钱。所以有一个测试检查：写着 free 的条目必须是免费的名字，反过来也一样。

> 会让用户花钱的数据，值得用测试保护，哪怕它只是一张表。

## 3. 存在，不等于能用

pigo 加入的 14 个模型，到 2026 年 12 月已经全部不存在了，所以需要重新挑选。

OpenRouter 现在有 15 个 `:free` 模型，而且都标明支持工具。看起来可以全部放进来，但我让其中 6 个真正做了一件小事：用 `read` 工具读一个文件，再说出里面的词。

| 模型 | 结果 |
|------|------|
| `nvidia/nemotron-3-ultra-550b-a55b:free` | 3 秒完成 |
| `nvidia/nemotron-3.5-lightning:free` | 5 秒完成 |
| `~z-ai/glm-latest:free` | 两次都是 429 |
| `google/gemma-4-31b-it:free` | 两次都是 429 |
| `prime-intellect/intellect-4:free` | 两次都是 429 |
| `particle-ai/particle-1:free` | 第一次 429，第二次返回乱码 |

返回乱码的那个最值得注意：它没有报错，HTTP 状态也正常，只有看内容才知道不能用。

还有一个没有测试的例子：`scaledown/toolcall:free` 的说明写着它**只会调用工具，从不输出文字**。它确实支持工具，但永远不会给你一个回答。

最后放进目录的是前三个。GLM 这次虽然繁忙，但在第 47 篇的真实测试里回答过。

> 接口说明告诉你它声称能做什么，试一次才知道它实际能做什么。

## 4. 429 是什么意思

429 表示"请求太多"。但对免费模型来说，可能有两种原因：

| 原因 | 怎么办 |
|------|------|
| 你自己的次数用完了（每天 50 次） | 等到明天，或者充值 |
| 大家共用的额度用完了 | 过一会儿再试，或者换一个模型 |

这次遇到的是第二种。OpenRouter 的响应里写得很清楚：

```text
z-ai/glm-5.3:free is temporarily rate-limited upstream. Please retry shortly…
"limit_source": "upstream_provider_shared_pool"
```

可是 pinet 只显示了这些：

```text
pinet: agent run failed: transport: upstream 429
```

其他错误（如 400、401）会显示服务器的说明，唯独 429、503 和 529 没有。原因在重试的代码里：它只看状态码，然后丢掉响应。pigo 也是这样。用免费模型时 429 很常见，所以这个问题值得单独修，本篇先不动它（已在[第 49.1 篇](0049-1-say-why.md)修复）。

另外，pinet 遇到 429 会自动再试两次。这些请求可能也计入每天的 50 次。

## 5. NVIDIA

pigo 的注释说，NVIDIA 的服务用 build.nvidia.com 的密钥可以免费调用。我没有 NVIDIA 的密钥，无法确认现在的规则，所以没有把它的模型标为免费。只多加了一个 `nvidia/nvidia/nemotron-3.5-lightning-30b-a3b`。

## 6. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 加入的 OpenRouter 免费模型 | 8 个，现在都不存在 | 3 个，都真正使用过 |
| 加入的 NVIDIA 模型 | 6 个，现在都不存在 | 1 个 |
| 免费模型的位置 | 在收费模型后面 | 在最前面，和默认模型一起 |
| 测试 | 没有 | 名字和"免费"字样必须一致 |

## 7. 测试

905 个测试全部通过，新增 1 个：`FreePresetsAndOnlyThoseSayFree`。

测试不会检查模型是否还存在，因为那需要联网，而且会因为别人的改动而失败。想自己检查时，可以运行：

```bash
curl -s https://openrouter.ai/api/v1/models | grep -o '"id":"[^"]*:free"'
```

这个接口不需要密钥。

## 8. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 免费条目的名字漏掉 `:free` | `FreePresetsAndOnlyThoseSayFree` 失败 |
| 2 | 免费条目的说明里不写 free | `FreePresetsAndOnlyThoseSayFree` 失败 |
| 3 | 把 `nvidia/…:free` 放到 NVIDIA 分组 | 2 个测试失败 |

都做过，在临时副本里进行。实验 3 就是第 48 篇说的 `nvidia/` 有两个意思。

## 9. 自测题

**Q1.** 为什么目录里的免费条目需要测试？

<details><summary>参考答案</summary>

漏写 `:free` 就变成了收费的模型，程序照样能运行，用户却在花钱。

</details>

**Q2.** 模型列表说支持工具，为什么还要实际试一次？

<details><summary>参考答案</summary>

列表只说明它接受工具参数。它可能返回乱码，也可能只会调用工具而从不回答。

</details>

**Q3.** 看到 429，是不是说明今天的次数用完了？

<details><summary>参考答案</summary>

不一定。也可能是大家共用的上游额度暂时用完了，过一会儿或换个模型就行。

</details>

## 10. 掌握标准

- [ ] 能说出 `:free` 有什么作用
- [ ] 能区分两种 429
- [ ] 完成实验 1
- [ ] 自测题全部答对

## 11. 下一站预告

第 50 篇对应 pigo `4e41e3f`：修复 skill 的加载，一个写错的文件不应该影响其他 skill。
