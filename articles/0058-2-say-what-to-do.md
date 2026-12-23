# 第 58.2 篇：报错要说怎么办

> .NET 专属，没有对应的 pigo 提交
> 预计学习时间：15 分钟

自己试用 0.1 时发现的两个小问题。

## 1. 缺少 key 的报错

以前：

```text
openrouter: missing API key
```

我明明设置了环境变量，还是看到这一行。变量其实保存成功了，但终端是在保存之前打开的。**进程启动时会复制一份环境变量**，之后系统里的改动它看不到，从它启动的 `pinet` 也看不到。

现在：

```text
openrouter: missing API key: set the environment variable OPENROUTER_API_KEY. If you have set it already, open a new terminal: one that was open before does not see it.
```

这一句由 `Providers.MissingApiKey` 生成，两种协议共用。变量的名字来自 `CredentialStore`，和真正读取 key 时用的是同一张表。

只说“缺少什么”的报错，要求用户先知道程序的规则。好的报错回答两个问题：**哪里不对，接下来做什么**。

> Windows Terminal 的新标签页有时也看不到新变量，因为它继承自已经打开的 Windows Terminal。关掉所有窗口再打开。

## 2. 回答里混入别的语言

免费模型用中文回答时，突然冒出一个 “typically”。系统提示是英文的，也没有说用什么语言回答。现在加了一句：

```text
Answer in the language the user writes in, without mixing in words of another one,
except code, names and technical terms.
```

- 例外是必要的，否则模型可能把 `Task`、文件名也翻译掉。
- 这是**请求，不是保证**。小模型仍然可能混用。
- 用真实模型各试了一次中文和日文，没有混用。两次不能说明概率变成了多少。

## 3. 测试

| 测试 | 检查什么 |
|------|---------|
| `ProvidersTests` 里的两个 | 报错写出 `NVIDIA_API_KEY`、`OPENROUTER_API_KEY`，并提醒重新打开终端 |

系统提示的效果取决于模型，单元测试测不了。

## 4. 自测题

**Q1.** 在系统设置里改了环境变量，为什么已经打开的终端看不到？

<details><summary>参考答案</summary>

环境变量在进程启动时复制给它，之后各自独立。

</details>

**Q2.** 为什么报错里不能写出 key 的值，哪怕只写一部分？

<details><summary>参考答案</summary>

报错会进入日志、截图和问题报告。变量的名字已经够用。

</details>

## 5. 掌握标准

- [ ] 能解释环境变量怎样从父进程传给子进程
- [ ] 能把一条“哪里不对”的报错改成“接下来做什么”

## 6. 下一站预告

第 59 篇：配置文件。
