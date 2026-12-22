# 第 8 篇：共享传输层，SSE + 重试 + 双看门狗

> 对应 pigo 提交：`ddb5cc9` Add shared transport driver: SSE + retry + dual watchdogs (#26)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：4～5 小时（本篇最长，建议分两次学）

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat ddb5cc9
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/transport.go` | `src/PiNet.Agent/Transport.cs` | HTTP + SSE 解析 + 重试 + 看门狗 |
| `internal/agent/transport_test.go` | `tests/PiNet.Agent.Tests/TransportTests.cs` | 8 个测试移植 + 2 个新增 |
| `docs/issue#0026.html` | `docs/issue-0026.html` | 实现笔记 |

从这一篇开始，pi-net 第一次真正和网络打交道。前面七篇搭的都是"循环内部"的零件，这一篇是循环和大模型 API 之间的**传输层**。

## 2. 传输层在整体中的位置

```
StreamAssistantResponseAsync（第 4 篇）
        │  StreamFn / IProvider（第 6 篇）
        ▼
   具体 Provider（以后：Anthropic、OpenAI……）
        │  只需要写一个 IDecoder：把一段 JSON 翻译成事件
        ▼
   Transport.StreamRequestAsync（本篇）
        │  HTTP 连接、重试、SSE 解析、看门狗、双失败模型
        ▼
   大模型 API（HTTPS + SSE）
```

各家大模型 API 的**共同点**是：都用 HTTP POST 发请求，都用 SSE 流式返回。**不同点**只是每条 SSE 消息里 JSON 的格式。

所以 pigo 把共同的部分抽成一个共享的传输层，每家 Provider 只需要写一个**解码器**（`IDecoder`）：

```csharp
public interface IDecoder
{
    IReadOnlyList<AssistantMessageEvent> Decode(string payload);   // 一段 JSON → 若干事件
    IReadOnlyList<AssistantMessageEvent> Finish();                 // 流结束时收尾
}
```

解码器是**有状态**的：比如 Anthropic 的流里，一个文本块会分好几十条 SSE 消息发过来，解码器要自己记住"到目前为止的完整消息"，才能产出第 4 篇说的 `Partial`。

## 3. SSE 是什么

**SSE（Server-Sent Events）** 是一种很简单的服务端推送协议：一个 HTTP 响应，`Content-Type: text/event-stream`，响应体是一行一行的文本，**连接一直不关**，服务端有新内容就写几行。

测试里用的例子：

```
: keep-alive comment          ← 冒号开头：注释，常用作心跳
data: {"text":"hi"}           ← data 行：载荷
                              ← 空行：一个事件结束，把攒下的 data 交给解码器
data: [DONE]                  ← OpenAI 风格的结束标记，丢弃
                              
data: {"done":true}
                              
```

解析规则就四条：

| 行 | 处理 |
|----|------|
| `data: xxx` | 把 `xxx` 追加到缓冲区 |
| 空行 | 事件边界：把缓冲区交给解码器（flush） |
| `:` 开头 | 注释/心跳，忽略内容 |
| 其他（`event:`、`id:`……） | 我们的解码器用不到，忽略 |

对应的代码：

```csharp
if (line.Length == 0)                     { await FlushAsync(); ... }
else if (line.StartsWith(':'))            { /* 心跳 */ }
else if (line.StartsWith("data:", StringComparison.Ordinal))
                                          { dataBuf.Append(line.AsSpan("data:".Length).Trim()); }
```

`line.AsSpan("data:".Length).Trim()`：`AsSpan` 取字符串的一个**切片视图**，不会复制出新字符串；`Trim()` 也是在切片上做的。最后 `Append` 时才真正复制一次。处理高频的流数据时，少分配一些临时字符串很划算。

> 一个小细节：SSE 规范说多行 `data:` 要用换行符拼起来，冒号后只去掉一个空格。pigo 是直接拼接、去掉所有两端空白。对 JSON 载荷来说两者结果一样，我们按 1:1 规则先保持 pigo 的做法，已记在实现笔记里。

## 4. 双失败模型落地

第 6 篇讲了双失败模型，这一篇把边界划得非常具体：

```csharp
public static async Task<AssistantMessageEventStream> StreamRequestAsync(TransportConfig config, CancellationToken ct)
{
    // ...检查配置...
    var response = await ConnectAsync(...);          // 连接（含重试）：失败就抛异常
    var stream = ProviderStream.Create();
    _ = Task.Run(() => PumpAsync(stream, response, ...));   // 之后的一切失败都走流
    return stream;
}
```

**边界就是"收到成功的响应头"**：

| 在此之前 | 在此之后 |
|---------|---------|
| 请求构造失败、网络连不上、429 重试用完、401 没权限 | 读取中断、解码出错、看门狗超时、调用方取消 |
| 抛 `TransportException` | 发 `StreamErrorEvent`，然后关闭流 |

所有早期失败统一用一个 `TransportException`，HTTP 错误还带上 `StatusCode`。调用方可以按类型、按状态码判断，不用去解析错误文案：

```csharp
catch (TransportException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { /* 提示检查 API Key */ }
```

## 5. 最关键的一个参数：ResponseHeadersRead

```csharp
response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
```

这个参数是本篇**最容易踩的坑**。

`HttpClient.SendAsync` 默认是 `ResponseContentRead`：**把整个响应体读完、放进内存，才返回**。对普通 API 这很方便。但 SSE 流会持续几十秒甚至几分钟，有的根本不结束。用默认选项的话：

- 流式效果全没了：要等模型说完最后一个字，`SendAsync` 才返回；
- 如果服务端一直不关连接，`SendAsync` **永远不返回**。

`ResponseHeadersRead` 的意思是：**收到响应头就返回**，响应体留给你自己边读边处理。

我做了实验：去掉这个参数，`IdleWatchdog` 测试**卡住了**，40 秒内没有任何结果，`StreamRequestAsync` 一直没有返回，所以看门狗也根本没机会启动。

Go 的 `client.Do` 本来就是收到响应头就返回，没有这个选项，所以 Go 版没有这个坑。**从别的语言翻译网络代码时，要特别留意这类"默认行为"的差异。**

## 6. 重试：只在连接阶段

```csharp
var status = (int)response.StatusCode;
if (status is 429 or 503 or 529)
{
    var wait = RetryAfter(response);
    response.Dispose();
    // ...等待后重试，次数用完就抛异常
}
```

| 状态码 | 含义 |
|--------|------|
| 429 Too Many Requests | 限流：请求太频繁 |
| 503 Service Unavailable | 服务暂时不可用 |
| 529 | Anthropic 专用：服务过载 |

这三个都是"等一下再试可能就好了"。其他 4xx（比如 400 参数错误、401 没权限）重试也没用，直接抛异常，并带上响应体的前 4096 个字符方便排查。

**等多久？** 服务端在 `Retry-After` 头里告诉你，就听它的；没告诉，就按 1 秒、2 秒、4 秒……指数增长，叫**指数退避**。这是网络编程的标准做法，避免一大堆客户端同时疯狂重试、把服务端彻底压垮。

> 后来加了上限：要等 60 秒以上时，不再重试，直接报告。见[第 49.2 篇](0049-2-long-waits.md)。

.NET 已经帮我们把 `Retry-After` 解析好了，它可能是秒数，也可能是一个 HTTP 日期：

```csharp
var header = response.Headers.RetryAfter;
if (header?.Delta is { } delta) return delta;          // "Retry-After: 3"
if (header?.Date is { } date)   return date - now;      // "Retry-After: Wed, 21 Oct 2026 07:28:00 GMT"
```

Go 版要自己 `strconv.Atoi` 和 `http.ParseTime`。

### 为什么只在连接阶段重试？

流开始之后，模型可能已经输出了一半的回复，并且已经回填进了对话、显示在了屏幕上。这时候重连等于**重新发一遍请求**，模型会从头生成一个**不同的**回复，和已经显示的半截对不上。

所以规则是：**一旦开始读流，出错就终止，绝不重连。**

### 每次重试都新建请求

```csharp
public required Func<HttpRequestMessage> NewRequest { get; init; }
```

配置里给的不是一个请求对象，而是一个**创建请求的函数**，每次连接都调用一次。

我做了实验：改成只创建一次、重试时复用，`HttpClient` 直接抛了异常：

```
InvalidOperationException: The request message was already sent. Cannot send the same request message multiple times.
```

.NET 在框架层面就禁止了同一个请求发两次。请求体可能是一个只能读一次的流，第二次发的时候已经读空了。Go 的 `http.Request` 没有这个检查，pigo 是靠"约定每次新建"来保证的；C# 版同样的约定，还多了框架兜底。

## 7. 双看门狗

网络连接可能会**卡住**：TCP 连接还在，但服务端就是不发数据。没有超时机制的话，Agent 会永远等下去。

两个看门狗分别防两种情况：

| 看门狗 | 什么时候重置 | 防什么 | 默认 |
|--------|-------------|--------|------|
| **idle**（空闲） | 收到**任何一行**，包括心跳 | 连接彻底没动静 | 5 分钟 |
| **stall**（停滞） | 完成**一个事件**（flush） | 只有心跳、没有实质内容 | idle × 1.2 |

为什么需要第二个？有些服务端会定时发 `: ping` 心跳保持连接。如果服务端内部卡住了但心跳还在发，idle 看门狗每次都会被重置，永远不触发。stall 看门狗只认"真正的内容"，就能抓住这种情况。

为什么是 1.2 倍？给"慢但在推进"的流留点余量，不要误杀。

### Go 的写法

Go 版需要：一个读行 goroutine 把行送进 channel；主循环用 `select` 同时等待 5 个东西（新的一行、读错误、ctx 取消、idle 定时器、stall 定时器）；还要一个 `done` channel，防止主循环退出后读行 goroutine 卡在发送上泄漏。

### C# 的写法：CancellationTokenSource 当定时器

```csharp
using var idleCts  = new CancellationTokenSource(idle);    // idle 时间后自动取消
using var stallCts = new CancellationTokenSource(stall);
using var readCts  = CancellationTokenSource.CreateLinkedTokenSource(
    cancellationToken, idleCts.Token, stallCts.Token);      // 三个里任何一个取消，它就取消

while (true)
{
    line = await reader.ReadLineAsync(readCts.Token);       // 读一行，可被取消
    idleCts.CancelAfter(idle);                              // 收到一行：idle 重新计时
    if (line.Length == 0) { await FlushAsync(); stallCts.CancelAfter(stall); }   // 完成一个事件：stall 重新计时
    ...
}
```

三个关键 API：

| API | 作用 |
|-----|------|
| `new CancellationTokenSource(timeout)` | 一个到时间自动取消的"定时器" |
| `CancelAfter(timeout)` | **重新计时**：从现在起再等 timeout 才取消 |
| `CreateLinkedTokenSource(a, b, c)` | 合并：任何一个取消，合并后的 token 就取消 |

读被取消时，看看是谁触发的：

```csharp
catch (OperationCanceledException e)
{
    if (cancellationToken.IsCancellationRequested)   await FailAsync("stream aborted", e);
    else if (idleCts.IsCancellationRequested)        await FailAsync("idle timeout: no data received", StreamIdle);
    else                                             await FailAsync("content stall timeout", StreamStall);
}
```

不需要额外的读线程，也不需要 channel 和 done 信号，`ReadLineAsync` 自己就能被取消。这是 .NET 的 `CancellationToken` 体系最漂亮的用法之一：**超时、用户取消、看门狗，全部统一成"取消"**。

## 8. 测试：不起服务器

Go 版测试用 `httptest.NewServer` 起一个真的本地 HTTP 服务器。C# 版换了一种更轻的做法：**自定义 `HttpMessageHandler`**。

```csharp
private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(respond(request));
}

var client = new HttpClient(new StubHandler(_ => Sse("data: {\"done\":true}\n\n")));
```

`HttpClient` 真正发请求的工作是交给内部的 handler 做的。把 handler 换成自己的，请求就根本不会走网络，直接拿到我们构造的响应。快速、稳定、不占端口。

idle 和 stall 测试需要**控制数据什么时候到**，比如"一直不来"或"每 20 毫秒来一行心跳"。为此写了一个 `ChannelStream`：一个 `Stream` 子类，底下是一个 `Channel<byte[]>`，测试往里写，`ReadAsync` 就读到，不写就一直等（等待时可以被取消）：

```csharp
var body = new ChannelStream();           // 不写任何东西：模拟服务端卡住
// 或者
body.Write(": ping\n");                   // 每 20ms 写一行心跳
```

### 测试也有一个"去掉环境变量"的改动

Go 版用环境变量 `PIGO_STREAM_IDLE_TIMEOUT` 配置空闲超时，测试里用 `t.Setenv` 改它。环境变量是**整个进程共享**的，而 xUnit 会**并行**运行不同的测试类，一个测试改了环境变量，可能影响另一个正在运行的测试。

所以 C# 版在 `TransportConfig` 里加了一个 `IdleTimeout` 属性，优先于环境变量，测试直接设属性。环境变量仍然支持，改名为 `PINET_STREAM_IDLE_TIMEOUT`，接受 Go 的时长格式（`100ms`、`3m`、`1h30m`），解析函数单独用 8 组数据测试。

## 9. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 发请求，收到头就返回 | `client.Do(req)`（默认如此） | `SendAsync(req, ResponseHeadersRead, ct)`（**必须指定**） |
| 请求只能发一次 | 靠约定 | `HttpClient` 强制检查 |
| 解析 Retry-After | `strconv.Atoi` + `http.ParseTime` | `response.Headers.RetryAfter`（`Delta` / `Date`） |
| 按行读 | `bufio.Reader.ReadString('\n')` | `StreamReader.ReadLineAsync(ct)` |
| 定时器 | `time.Timer` + `Reset` | `CancellationTokenSource(timeout)` + `CancelAfter` |
| 等多个事件 | `select` + 读行 goroutine + done channel | linked token + 可取消的 `ReadLineAsync` |
| 类型化错误 | `fmt.Errorf("...: %w", err)` | `TransportException`（带 `StatusCode`） |
| 测试 HTTP | `httptest.NewServer` | 自定义 `HttpMessageHandler` |
| 测试里改环境变量 | `t.Setenv`（自动恢复，串行） | 避免；改成配置属性 |
| 不复制地截取字符串 | 切片 `s[5:]` | `s.AsSpan(5)` |

## 10. 测试

```bash
dotnet test
```

应该看到 68 个测试通过（原有 51 个 + 本篇 10 个测试方法，其中 `IdleTimeoutFromEnvironment` 有 8 组数据）。

| 测试 | 验证什么 |
|------|---------|
| `SseParsing` | 心跳、data 累积、空行 flush、丢弃 `[DONE]`、调用 `Finish` |
| `DecodeErrorRidesStream` | 解码出错 → 流里的错误事件，不抛异常 |
| `EarlyBuildFailure` | 构造请求失败 → 抛 `TransportException` |
| `MissingConfig` | 配置为 null → 抛 `ArgumentException` |
| `RetryOn503` | 第一次 503，第二次成功，共 2 次请求 |
| `RetryExhausted` | 一直 429，重试用完 → 抛异常，带状态码 429 |
| `IdleWatchdog` | 一直没数据 → idle 超时错误 |
| `StallWatchdog` | **新增**：只有心跳 → stall 超时错误 |
| `RetryAfterParsing` | 没有头 → 0；`3` → 3 秒 |
| `IdleTimeoutFromEnvironment` | **新增**：Go 时长格式解析 |

两个重试测试各要跑 1 秒左右：`Retry-After: 0` 被当成"没给"，退回到指数退避的第一档 1 秒。pigo 也是这样，已记在实现笔记里。

`MissingConfig` 的写法有点特别：`NewRequest = null!`。因为这两个属性标了 `required`，**不赋值根本编译不过**，只能故意赋一个 `null!` 来测试运行时检查。`required` 已经把大部分"忘了配置"的错误提前到了编译期。

## 11. 动手实验

**实验 1：去掉 ResponseHeadersRead。** 把 `SendAsync` 的第二个参数删掉，用下面的命令只跑 idle 测试，并加一个外部超时防止永远卡住：

```bash
timeout 40 dotnet test --filter "FullyQualifiedName~IdleWatchdog"
```

观察现象，并解释为什么连看门狗都救不了它。做完改回来。

**实验 2：复用请求。** 把 `ConnectAsync` 改成循环外只调用一次 `newRequest()`，循环里复用（还要删掉 `finally` 里的 `Dispose`），运行重试测试，看 `HttpClient` 报什么错。做完改回来。

**实验 3：看门狗的区别。** 在 `StallWatchdog` 测试里，把心跳 `": ping\n"` 改成一个完整的事件 `"data: {\"text\":\"x\"}\n\n"`（每 20ms 一个）。stall 看门狗还会触发吗？测试会怎样？想一想为什么。

**实验 4：真实的 SSE。** 如果你有任何一家大模型的 API Key，用 `curl -N` 调一次它的流式接口，看看原始的 SSE 文本长什么样，对照第 3 节的规则逐行解读。（只看，不用写代码。注意不要把 Key 贴到任何地方。）

## 12. 自测题

**Q1.** 为什么要把传输层抽出来共享？每家 Provider 还需要写什么？

<details><summary>参考答案</summary>

各家大模型 API 都是 HTTP POST + SSE 流式返回，连接、重试、SSE 行解析、超时这些逻辑完全一样，只有每条消息里 JSON 的格式不同。共享传输层后，每家 Provider 只需要写一个有状态的 `IDecoder`，把一段 JSON 翻译成 `AssistantMessageEvent`。

</details>

**Q2.** SSE 的四条解析规则是什么？

<details><summary>参考答案</summary>

`data:` 开头的行，把内容追加到缓冲区；空行表示一个事件结束，把缓冲区交给解码器；`:` 开头的是注释或心跳，忽略；其他字段（`event:`、`id:` 等）我们用不到，忽略。另外 `[DONE]` 载荷直接丢弃。

</details>

**Q3.** 不加 `HttpCompletionOption.ResponseHeadersRead` 会怎样？为什么 Go 没有这个问题？

<details><summary>参考答案</summary>

`SendAsync` 默认会把整个响应体读完才返回。SSE 流要等模型全部说完才返回，流式效果全无；服务端一直不关连接的话，`SendAsync` 永远不返回。Go 的 `client.Do` 收到响应头就返回，响应体由调用方自己读，所以没有这个问题。

</details>

**Q4.** 为什么只在连接阶段重试，流开始后出错就不重连了？

<details><summary>参考答案</summary>

流开始后，模型可能已经输出了部分内容并显示、回填进了对话。重连等于重新发请求，模型会从头生成一个不同的回复，和已经显示的内容对不上。所以一旦开始读流，出错就以错误事件终止。

</details>

**Q5.** idle 和 stall 两个看门狗各防什么？只有 idle 行不行？

<details><summary>参考答案</summary>

idle 在收到任何一行（包括心跳）时重置，防的是连接完全没动静；stall 只在完成一个事件时重置，防的是只有心跳、没有实质内容。如果服务端内部卡住但心跳照发，idle 每次都被重置，永远不会触发，只有 stall 能抓住这种情况。

</details>

**Q6.** C# 版是怎么用 `CancellationTokenSource` 实现看门狗的？触发后怎么知道是哪一个？

<details><summary>参考答案</summary>

为 idle 和 stall 各建一个带超时的 `CancellationTokenSource`，和调用方的 token 合并成一个 linked token 传给 `ReadLineAsync`。收到一行就 `idleCts.CancelAfter(idle)` 重新计时，完成一个事件就重置 stall。读被取消时，依次检查调用方的 token、`idleCts`、`stallCts` 哪个处于已取消状态，就知道是谁触发的。

</details>

**Q7.** 为什么 `TransportConfig.NewRequest` 是一个函数，而不是一个请求对象？

<details><summary>参考答案</summary>

每次连接（包括重试）都要一个全新的请求。请求体可能是只能读一次的流，同一个请求对象也不能发两次，`HttpClient` 会直接抛 `InvalidOperationException`。给一个创建函数，每次调用都得到新请求，重试就是安全的。

</details>

**Q8.**（思考）为什么 C# 版测试不用环境变量来设置超时？

<details><summary>参考答案</summary>

环境变量是整个进程共享的，xUnit 会并行运行不同的测试类，一个测试改了环境变量可能影响其他同时运行的测试，造成偶发失败。改成 `TransportConfig.IdleTimeout` 属性，每个测试各自配置，互不干扰。

</details>

## 13. 掌握标准

- [ ] 能画出"循环 → Provider → 解码器 → 传输层 → API"的分层图
- [ ] 能逐行解读一段 SSE 文本
- [ ] 能说出双失败模型在传输层的具体边界（收到成功的响应头）
- [ ] 能解释 `ResponseHeadersRead`，并说出不加它的后果
- [ ] 能说出两个看门狗的区别，并写出 `CancellationTokenSource` + `CancelAfter` + linked token 的组合
- [ ] 会用自定义 `HttpMessageHandler` 测试 HTTP 代码
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 6 道

## 14. 下一站预告

pigo 第 9 个提交 `7203bb1`：**思考（thinking）的三阶段归一化**。不同模型的"思考模式"参数五花八门：有的用 `low/medium/high`，有的用 token 预算，有的根本不支持。第 2 篇定义的 `ThinkingLevel` 和第 6 篇 `Model.ThinkingLevels` 映射表，会在下一篇派上用场：把统一的思考等级翻译成每个模型能接受的参数。
