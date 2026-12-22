# 第 47 篇：换一个模型继续聊

> 对应 pigo 提交：`6c9cde9` Add action slash-commands (/model, /help) to the TUI (#103)
> 对应 pi-net 提交：本篇
> 预计学习时间：45 分钟

## 1. 这次提交做了什么

聊到一半可以换模型，对话内容保留：

```text
you> /model z-ai/glm-5.3:free
· model: z-ai/glm-5.3:free (provider: openrouter) from your next message
you> /help
· commands:
  /help — list the commands
  /model — show the model, or switch: /model <model-id>
```

```bash
git -C C:/github/pigo show 6c9cde9 -- internal/runtime/slashcommand.go cmd/pigo
```

第 29 篇的斜杠命令只会做一件事：把输入换成一段 prompt，发给模型。`/model` 不同，它自己把事情做完，不需要模型参与。

| | prompt 命令 | 动作命令 |
|---|------|------|
| 例子 | `/review a.cs` | `/model x`、`/help` |
| 返回的文字 | 发给模型 | 显示给用户 |
| 是否开始运行 | 是 | 否 |

## 2. 两种命令，一个函数

pigo 给命令加了第二个函数：

```go
type SlashCommand struct {
    Expand func(args string) string
    Action func(args string) string   // 两个都设置时，Action 优先
}
```

两个函数的形状一样，不同的只是返回的文字交给谁。所以 pi-net 用一个函数加一个标志：

```csharp
public sealed record SlashCommand(
    string Name, string Description, SlashCommandSource Source,
    Func<string, string> Run, bool IsAction = false);
```

这样"两个都设置"或"两个都没设置"的情况根本写不出来，也就不需要规定怎么处理。

> 让错误的状态无法表示，比写注释说明如何处理它更可靠。

## 3. 会变的状态放在一个对象里

以前模型在启动时确定，之后不变。现在它会变，而有三个地方要用它：`/model` 命令、下一次运行、会话文件。它们共用一个 `ActiveModel` 对象。

它没有锁，因为只在界面线程上使用：命令在按下 Enter 时执行，运行也在那里启动。

运行开始后就进入后台了，所以启动时先把值取出来：

```csharp
return (prompt, steering) =>
{
    var (model, providerName) = (setup.Active.Model, setup.Active.ProviderName);
    …
    return new StartedRun(…, () => setup.Session.Save(model, providerName));
};
```

## 4. 运行到一半时输入 /model

- **pigo**：运行中输入的内容不经过命令处理，`/model x` 这几个字会作为插话发给模型。
- **pi-net**：第 29 篇起，运行中也会处理命令。切换立即完成，但**从下一条消息开始**生效，所以提示里写了 `from your next message`。

当前的运行一直用原来的模型。会话文件里记下的也是真正回答的那个模型，而不是刚刚切换到的。这就是第 3 节要先取值的原因。

## 5. 切换之后，密钥发给谁

这是本篇最重要的一节。假设这样启动：

```bash
pinet --model ollama/llama3 --base-url http://box:8080/v1
```

`box` 是局域网里的一台 Ollama 服务器，不需要密钥。然后输入 `/model openrouter/free`。

pigo 切换时继续使用原来的 `--base-url`。于是下一条消息带着你的 **OpenRouter 密钥**，发给了 `box`。我用假密钥和本地服务器运行了 pigo 的代码，确认它会发生：

```text
the ollama host received: "Bearer FAKE-OPENROUTER-KEY"
```

地址和密钥是一对，只换其中一个就会出错。pi-net 的规则是：

> `--base-url` 只属于启动时的那个 provider。换到别的 provider，就用它自己的默认地址；换回来时再恢复。

| 启动 | 切换到 | 使用的地址 |
|------|------|------|
| `ollama/llama3` + `http://box:8080/v1` | `openrouter/free` | OpenRouter 默认地址 |
| `openrouter/free` + `https://gateway/v1` | `other/model` | `https://gateway/v1`，provider 没变 |

### bash 工具也要跟着改

第 33.1 篇让 bash 工具看不到当前 provider 的密钥。用 Ollama 启动时，隐藏的只有 `OLLAMA_API_KEY`。之后切换到 OpenRouter，模型写的命令就能读到 `OPENROUTER_API_KEY` 了。

现在一开始就隐藏所有可能用到的 provider 的密钥。

> 一个值从"不变"改成"会变"时，要找出所有依赖它不变的地方。编译器不会提醒你。

## 6. 模型不存在怎么办

`/model abc` 会成功，发下一条消息时才报错。pigo 也是这样，并把它列为待定问题。检查需要联网，而且各家的接口不同。

pi-net 只拦下明显的错误：中间有空格的不是模型名。

## 7. 内置命令优先

如果你有自己的 `~/.pinet/commands/model.md`，它不会代替内置的 `/model`，启动时会有一行提示。

`/model` 需要用到启动后才有的 `ActiveModel`，所以不能用静态的 `RegisterBuiltin`，而是用新的 `AddBuiltin` 加到这一个注册表里。

## 8. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 命令的函数 | `Expand` 和 `Action` 两个 | 一个，加 `IsAction` |
| 解析命令 | 旧的 `Resolve` 和新的 `ResolveOutcome` | 只有 `Resolve`，多一个 `Status` |
| 运行中输入 `/model` | 作为文字发给模型 | 切换，下一条消息生效 |
| 换 provider 后的地址 | 沿用 `--base-url` | 新 provider 的默认地址 |
| bash 隐藏的密钥 | 不隐藏 | 所有可能用到的 provider |

pigo 保留旧的 `Resolve` 时，注释说它不会执行动作。实际运行后发现会执行，只是丢掉了结果。两个入口并存时，很容易出现这种不一致。

## 9. 测试

890 个测试全部通过，新增 11 个。

| 测试 | 验证什么 |
|------|---------|
| `AnActionIsCarriedOutAndGivesAStatusInsteadOfAPrompt` | 执行一次，返回状态 |
| `ASessionBuiltinWinsWhicheverIsAddedFirst` | 第 7 节，两种顺序 |
| `ModelShowsAndSwitchesWithoutStartingARun` | 没有请求，也没有会话文件 |
| `ModelTypedDuringARunIsForTheNextOne` | 第 4 节 |
| `TheBaseUrlStaysWithItsProvider` | 第 5 节，包括换回来 |
| `CommandsNeverSeeTheKeyOfAModelSwitchedToLater` | bash 工具 |
| `HelpListsEveryCommandWithItsDescription` | 内置和用户命令都列出 |

另外用 OpenRouter 真实测试了一次：第一个模型用工具读了文件，切换后，第二个模型不用工具就答出了文件里的内容。这说明对话确实保留了下来。测试用的是同一个 provider 的两个模型，没有真实测试过切换到 Ollama。

## 10. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 切换后总是沿用 `--base-url` | 2 个测试失败 |
| 2 | bash 只隐藏启动时的 provider 的密钥 | 1 个测试失败 |
| 3 | 保存会话时才读取当前模型 | 1 个测试失败 |
| 4 | 不显示动作的状态，继续往下执行 | 3 个测试失败 |
| 5 | 用户命令被覆盖时不提示 | 1 个测试失败 |
| 6 | 运行中不处理命令（和 pigo 一样） | 2 个测试失败 |

都做过，在临时副本里进行。自己做实验 1 时请使用假密钥。

## 11. 自测题

**Q1.** 为什么 `/model` 不能写成一个 prompt 命令？

<details><summary>参考答案</summary>

prompt 命令只产生发给模型的文字。模型无法改变 pinet 使用哪个模型，这件事必须由程序自己做。

</details>

**Q2.** 换 provider 时沿用原来的 `--base-url`，会有什么后果？

<details><summary>参考答案</summary>

新 provider 的密钥会被发给旧 provider 的服务器，密钥泄露。

</details>

**Q3.** 运行到一半切换了模型，会话文件里应该记哪一个？

<details><summary>参考答案</summary>

真正回答的那个，也就是运行开始时取出的值。

</details>

**Q4.** `ActiveModel` 为什么不需要锁？

<details><summary>参考答案</summary>

读和写都在界面线程上。后台的运行只使用启动时取出的副本。

</details>

## 12. 掌握标准

- [ ] 能说出 prompt 命令和动作命令的区别
- [ ] 能解释地址和密钥为什么要一起换
- [ ] 完成实验 1 和 3
- [ ] 自测题全部答对

## 13. 下一站预告

第 48 篇对应 pigo `4b279fe`：预设的 provider 和模型目录，并支持 NVIDIA。到时 `/model` 可以选择的就不只是 OpenRouter 和 Ollama 了。
