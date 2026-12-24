# 第 71 篇：失败重试、统计和 /status

> [路线图](roadmap.md)第 9 组，第 2 部分（完）
> 对应 pigo 提交：152～154、174、176～179、224、349、372、375、376（以最终代码为准）
> 预计学习时间：50 分钟

## 1. 做什么

| 做什么 | 例子 |
|------|------|
| 暂时的失败，自动再试 | 网站回答 503，等一下再试就好了 |
| 统计用了多少 | 3 次请求，发送 5,628 个 token |
| `/status` | 一个画面，显示设置、上下文和统计 |

## 2. 失败重试

### 为什么需要

工具失败时，错误会交给模型，模型可以自己再试。但是每一次都要多一次请求，花时间也花 token。模型还可能误会，以为这个网站不存在，改用别的方法。

如果失败只是暂时的，程序自己再试更好。

### 先问：再试一次安全吗？

这是这一篇最重要的问题。读取网页，读两次没有关系。但是 `git push`、发布、付款呢？

> **幂等**：做一次和做很多次，结果一样。只有这样的操作才能放心地自动重试。

pigo 对所有工具用同一个规则：看错误的类型，也看错误的**文字**。文字里有 `connection refused`，就再试。

但是 `bash` 失败时，命令的输出也在错误文字里。我们在 pigo 的副本里运行这个命令：

```bash
echo ran >> count.txt; echo connection refused; exit 1
```

`count.txt` 里有三行 `ran`：命令执行了 **3 次**。如果 `echo ran` 换成“创建一个订单”，就会有 3 个订单。

### 由工具自己声明

pi-net 反过来：外面的代码不猜，只有工具自己知道有没有改变什么。

```csharp
/// 工具抛出它，就是保证：这次调用什么都没有改变，可以再做一次。
public sealed class TransientException(…) : IOException(…)
```

执行器只认这一种异常。没有声明的工具就不会重试，**默认是安全的**。以后加入新的工具，忘记考虑重试，也不会出问题。

| 工具 | 什么时候声明 |
|------|------------|
| `webfetch`、`websearch` | 连接被拒绝或中断；HTTP 429、502、503、504 |
| `read`、`edit`、`write` | 文件被其他程序占用（Windows 上常见，例如杀毒软件） |
| `bash` | 从不 |

`write` 为什么也可以？因为打开文件时就失败了，还没有写入任何内容。

### 什么不重试

- **找不到主机**：多数是网址写错了，再试也一样。
- **超时**：已经等了 30 秒，再试两次就是 90 秒。
- **HTTP 404、500**：再试通常没有用。
- **DuckDuckGo 把我们当成机器人**：再试只会更糟。

### 等多久

pigo 等 20 毫秒和 40 毫秒，服务器很难在这么短的时间里恢复。pi-net 等 0.5 秒和 2 秒。

服务器用 `Retry-After` 说明了要等多久时，听它的。超过 10 秒就不等，把这个时间告诉模型，让它决定。

三次都失败时，错误里写明 `failed 3 times`，这样模型不会马上再做同样的事。等待时按 Esc，会立刻停下。

## 3. 统计

pigo 把它叫作 telemetry（遥测）。这个词常常表示“把数据发给开发者”，所以 pi-net 叫它 `RunStats`。**这些数字不会发到任何地方。**

### 只看事件

循环已经为每件事发出事件，统计只要听着：

```csharp
case TurnStartEvent or CompactionStartEvent: Requests++; break;
case TurnEndEvent turn: Add(turn.Message.Usage); break;
```

循环不知道有人在统计。交互界面和 `-p` 用的是同一个类。

写摘要也是一次请求，也要花 token，所以也算在内。

### 时间在哪里量

pigo 记下“开始”事件和“结束”事件的时间，再相减。pi-net 如果这样做就会出错：事件要等界面处理完，而界面可能正在问用户另一个问题。用户想了一分钟，工具的时间就多了一分钟。

所以在真正执行的地方量，把结果放进事件：

```csharp
var started = Stopwatch.GetTimestamp();
…
var elapsed = Stopwatch.GetElapsedTime(started);
```

为什么不用 `DateTime.Now`？电脑会自动校正时钟，时间可能倒退。`Stopwatch` 只会往前走。

### 不知道就说不知道

有的服务商不说用了多少 token。这时如果加 0，用户会以为没有花费。所以另外数“有几次请求说明了 token”，差几次就显示 `(2 without a count)`。

## 4. /status

```text
model: google:gemini-3.5-flash-lite (provider: google)
  address: https://generativelanguage.googleapis.com/v1beta/openai (protocol: openai)
  API key: from GEMINI_API_KEY
  thinking: up to the model

context: about 1940 of 200000 tokens (0%)
  older messages are summarized above 183616

folder: trusted for this session: C:\work
  skills and your own commands: /review

used since pinet started: 3 requests, 5,628 tokens sent, 56 received
  bash: 1 call, 1 failed, 269 ms
  webfetch: 1 call, 2.5 s
used for your last message: 3 requests, 5,628 tokens sent, 56 received
```

它主要回答一个问题：“为什么不能用？”

**不显示 key 的任何部分。** pigo 显示最后 4 个字符。但用户想知道的是“改哪个变量”，后 4 个字符没有回答。所以 pi-net 显示变量的名字；没有 key 时，说明应该设置哪一个。截图发给别人时，也不会泄漏。

**地址里也可能有密码**，例如 `https://me:secret@host/v1?key=…`。显示时去掉用户名、密码和问号后面的部分。

## 5. 与 pigo 的不同

| | pigo | pi-net |
|---|------|--------|
| 谁决定重试 | 执行器，看错误类型和文字 | 工具自己声明 |
| `bash` 重复执行 | 可能，最多 3 次 | 从不 |
| 等待 | 20、40 毫秒 | 0.5、2 秒，或者按 `Retry-After` |
| token 数量 | 没有统计 | 有，包括写摘要的请求 |
| 工具的时间 | 两个事件相减 | 执行的地方量 |
| `/fork` 之后 | 统计归零 | 继续，因为已经用掉了 |
| stream-json | 单独的 `telemetry` 事件 | 最后一行 `agent_end` 里的 `stats` |
| key | 显示最后 4 个字符 | 显示来自哪个变量 |

**没有做的**：

- 费用。价格经常变化，每家也不一样，显示错的数字比不显示更糟。
- 统计的版本号。pigo 有一份带版本号的导出格式，但是没有地方用它。
- 保存统计。`--resume` 之后从零开始，所以写明“since pinet started”。
- 行式界面等待重试时，看不到“trying again”；只有全屏界面能看到。
- 一边运行一边看 `/status`。这时对话正在变化，所以要等运行结束。

## 6. 测试

| 测试 | 检查什么 |
|------|---------|
| `ACommandIsNeverRunAgain` | 上面的那个命令只执行一次 |
| `OtherFailuresAreFinal` | 错误文字像是暂时的，也不重试 |
| `TheOtherSideCanSayHowLongToWait` | 听从服务器说的时间 |
| `EscEndsTheWait` | 等待时可以停下 |
| `AFileInUseIsTriedAgain` | 真的占用一个文件，放开之后成功 |
| `EventsAreAddedUp` | 请求、token、失败次数、时间 |
| `TheSourceIsWhereTheKeyIsFrom` | 显示的来源和实际使用的 key 一致 |
| `AnAddressIsShownWithoutItsSecrets` | 地址里的密码不显示 |

`TheSourceIsWhereTheKeyIsFrom` 值得看一下：“从哪里找 key”现在有两份代码，一份返回 key，一份返回名字。两份必须一致，所以测试让每个来源的 key **就是它自己的名字**，然后比较两边。

破坏实验：故意改坏 58 处，第一轮抓到 51 处，有 1 处不能编译，改写后也抓到了。剩下的 6 处：

- 4 处补强了测试。其中 2 处是**接线**：把“运行”和“统计”之间的连接去掉，`/status` 永远显示 `nothing yet`，却没有测试发现。每个零件都测试过，不等于它们连在一起了。
- 2 处说明代码多余，所以删掉了。

真实验证（`gemini-3.5-flash-lite`，免费）：本机的服务器前两次回答 503，第三次才给出网页。模型只看到成功的结果，正确说出网页里的词；`/status` 显示 `webfetch: 1 call, 2.5 s`，正好是两次等待的时间。没有真实验证 Claude 和 OpenAI 的 token 统计。

## 7. 动手实验

1. 启动 pinet，输入 `/status`。不设置 key 再启动一次，比较有什么不同。
2. 用 `-p "…" --output-format stream-json` 运行一次，看最后一行的 `stats`。
3. 把执行器里的 `catch (TransientException e)` 改成 `catch (IOException e)`，去掉下面的 `e.Wait ??`，运行测试。哪个测试失败？为什么这个改动很危险？

## 8. 自测题

**Q1.** 什么样的操作可以自动重试？

<details><summary>参考答案</summary>

幂等的操作，或者确定还没有改变任何东西的失败。

</details>

**Q2.** 为什么不能从错误文字判断？

<details><summary>参考答案</summary>

文字里可能有命令的输出，内容由别的程序决定。输出里有 `connection refused`，不说明这个命令没有做过任何事。

</details>

**Q3.** 新加一个工具，什么都不写，会重试吗？为什么这样更好？

<details><summary>参考答案</summary>

不会。忘记考虑时，最多是少试一次；如果默认重试，忘记考虑就可能重复付款。

</details>

**Q4.** 为什么不用两个事件的时间相减？

<details><summary>参考答案</summary>

事件要等界面处理。界面可能正在等用户回答，这段时间会被算进工具的时间。

</details>

**Q5.** `/status` 为什么显示变量名，而不是 key 的后几位？

<details><summary>参考答案</summary>

用户要知道的是改哪里。变量名能回答，而且完全不会泄漏 key。

</details>

## 9. 掌握标准

- [ ] 能解释什么是幂等，并举出一个不幂等的例子
- [ ] 能说明“由工具声明”为什么比“从外面判断”安全
- [ ] 能说出哪些失败不重试，各是为什么
- [ ] 能说明时间为什么要在执行的地方量
- [ ] 完成实验 1、3

## 10. 下一站预告

第 9 组完成。第 10 组是 **Skills 与模板**：让模型自己选用 skill，命令模板支持参数，项目可以有自己的模板。
