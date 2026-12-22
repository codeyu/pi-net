# 第 38 篇：参数解析改用 pflag 的规则

> 对应 pigo 提交：`af597d0` Replace stdlib flag with spf13/pflag (#87) (#88)
> 对应 pi-net 提交：本篇
> 预计学习时间：45 分钟

## 1. 这次提交做了什么

pigo 把 Go 标准库的 `flag` 换成第三方库 `pflag`。代码只改了几行，**用户看到的规则却变了**。

```bash
git -C C:/github/pigo show af597d0 -- cmd go.mod
```

pi-net 的解析是手写的（第 24 篇），所以这一篇改的是规则本身：

| 写法 | 以前 | 现在 |
|------|------|------|
| `--model x`、`--model=x` | ✓ | ✓ |
| `-model x` | ✓ | 报错 |
| `-p x`、`-p=x` | ✓ | ✓ |
| `-px` | 报错 | 等于 `-p x` |
| `--p x` | ✓ | 报错 |
| `pinet "你好" --no-tools` | `--no-tools` 成了 prompt 的一部分 | 正常识别 |
| `--help`、`-h` | 报错 | 显示帮助 |

## 2. POSIX 风格

多数命令行工具都遵守同一个习惯：

- **一个横线 + 一个字母**：短参数，如 `-p`；
- **两个横线 + 单词**：长参数，如 `--print`。

Go 标准库不分这两种，`-print` 和 `--print` 一样。这在 Go 工具里很常见，但和 `git`、`docker` 等工具的习惯不同。

区分之后，一个横线后面的内容就有了新的含义：第一个字母是参数名，**剩下的是它的值**。

```text
-phi   →  -p 的值是 "hi"
```

## 3. 一个安静的陷阱

按这个规则，旧的写法 `-print hello` 会怎样？

```text
-print  →  -p，值是 "rint"
```

不会报错。它会拿 `rint` 去问模型，`hello` 则被忽略。我用真正的 pflag 确认过，pigo 会遇到同样的情况。

其他旧写法都会报错，例如 `-model` 得到 `unknown shorthand flag: 'm'`。只有 `-print` 恰好以有效的短参数开头。

pi-net 为它单独加了一条错误：

```text
pinet: -print is not a flag: write --print or -p
```

代价是不能用 `-print` 表示"值为 rint"，不会有人需要这个。

> 改变规则时，要问的不只是"旧写法还能用吗"，还有"旧写法会不会**悄悄变成别的意思**"。报错是好事，安静地做错才危险。

## 4. 参数可以写在后面

以前遇到第一个普通参数就停止解析：

```powershell
pinet "总结 README" --no-tools
```

`--no-tools` 会变成 prompt 的一部分，工具照样开着，而且没有任何提示。现在能正确识别。

反过来，不加引号的 prompt 里出现 `--` 开头的词，会被当成参数。两种避免的办法：

```powershell
pinet "解释 --no-tools 是什么"
pinet -- 解释 --no-tools 是什么
```

单独的 `--` 表示：后面全部是普通内容。

## 5. 为什么不用现成的库

pigo 用了库，.NET 也有 `System.CommandLine`。pi-net 仍然手写：

- 只有 9 个参数，解析代码约 100 行；
- `System.CommandLine` 有自己的规则，和 pflag 不完全一样，而这里的目标是和 pigo 一致；
- 少一个依赖，工具启动时也少加载一些东西。

如果以后有子命令、自动补全，再换成库更合适。

## 6. 怎么确认规则一致

自己读文档、自己写规则、自己写测试，三者可能错得一模一样。更可靠的是**找一个标准答案来对比**。

我写了一个小的 Go 程序，使用 pigo 同一版本的 pflag（v1.0.10）和同样的参数定义。然后随机生成参数，两边都解析，逐个比较：

```text
50168 组参数，其中 28592 组在 pflag 里是错误

差异：
  2301 组  -print 的专门报错（有意）
  3504 组  布尔值错误的措辞（有意，去掉了 Go 内部函数名）
     0 组  其他
```

这种做法叫**差分测试**（differential testing）。它特别适合"重新实现一个已有的东西"，也就是我们这个项目一直在做的事。

它也确认了一些想不到的细节：

| 输入 | 结果 |
|------|------|
| `-p=hi` | `hi` |
| `-p=` | `=`（不是空字符串） |
| `--no-tools false` | 打开，`false` 是 prompt。布尔参数的值必须用 `=` |
| `-p -x` | prompt 是 `-x`，下一个参数不管长什么样都是值 |

对比程序没有放进仓库，因为它需要 Go。有代表性的情况已写成普通的测试。没有对比的是非英文的短参数，例如 `-你`，pi-net 会报错，但文字可能和 pflag 不同。

## 7. 帮助信息

Go 的两个库都自带 `--help`，pi-net 手写时漏掉了：运行 `pinet --help` 会得到"未知参数"。这次补上。

| | pigo | pi-net |
|---|------|--------|
| 帮助显示在 | 标准错误 | 标准输出，可以接 `more` 等命令 |
| 参数错误时 | 显示完整的帮助，错误在最后一行 | 只显示错误，提示运行 `pinet --help` |
| 退出码 | 帮助 0，错误 2 | 相同 |

用户**主动要求**的内容是正常输出。出错时，错误本身最重要，不应该埋在一大段文字后面。

## 8. 测试

780 个测试全部通过（新增 16 个）。

| 测试 | 验证什么 |
|------|---------|
| `PromptFromFlagsOrPositionalArgs` | 11 种 prompt 写法 |
| `BadFlagsAreUsageErrors` | 9 种错误写法和提示 |
| `BooleanFlagsTakeAValueOnlyAfterEquals` | 布尔参数的值 |
| `HelpListsEveryFlagAndSucceeds` | 帮助里列出全部 9 个参数 |

另外用真实的 `openrouter/free` 运行 `pinet "Reply with the single word: pong" --no-tools`，得到 `pong`。

## 9. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 遇到第一个普通参数就停止 | `PromptFromFlags…` 和 `Help…` 失败 |
| 2 | 去掉 `-print` 的专门处理 | `BadFlags…` 失败，prompt 变成 `rint` |
| 3 | 让 `-model` 重新可用 | `BadFlags…` 失败 |
| 4 | 去掉 `--help` | `Help…` 失败 |

都做过，在临时副本里进行。

可以自己试一下，这条不会联网：

```powershell
pinet -model x hi
```

## 10. 自测题

**Q1.** `-phi` 和 `--phi` 有什么区别？

<details><summary>参考答案</summary>

`-phi` 是短参数 `-p`，值为 `hi`。`--phi` 是名为 `phi` 的长参数，不存在，所以报错。

</details>

**Q2.** 为什么只有 `-print` 需要专门处理，`-model` 不需要？

<details><summary>参考答案</summary>

没有短参数 `-m`，`-model` 会报错，用户知道要改。`-print` 会被当成 `-p rint`，不报错却做错了事。

</details>

**Q3.** `pinet --no-tools false` 会关闭还是保留工具？

<details><summary>参考答案</summary>

关闭工具，并把 `false` 当作 prompt。布尔参数的值必须写成 `--no-tools=false`。

</details>

**Q4.** 差分测试比自己写期望值好在哪？

<details><summary>参考答案</summary>

自己写的期望值来自自己的理解，理解错了，测试也跟着错。对比真正的实现，能发现没有想到的情况。

</details>

**Q5.** 为什么帮助输出到标准输出，错误输出到标准错误？

<details><summary>参考答案</summary>

帮助是用户要求的结果，应该能用管道继续处理。错误不是结果，要和正常输出分开。

</details>

## 11. 掌握标准

- [ ] 能说出长参数和短参数的规则
- [ ] 能解释 `-print hello` 为什么危险
- [ ] 能说出什么是差分测试，什么时候适用
- [ ] 完成实验 1、2
- [ ] 自测题至少答对 4 道

## 12. 下一站预告

第 39 篇对应 pigo `61a85b2`：给 TUI 加上主题层，支持深色和浅色两套颜色，并遵守 `NO_COLOR`。
