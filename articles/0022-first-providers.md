# 第 22 篇：第一批 Provider（OpenRouter、Ollama、Bedrock）

> 对应 pigo 提交：`41bf758` Add first concrete providers: Bedrock/OpenRouter/Ollama (#33) (#66)
> 对应 pi-net 提交：本篇
> 预计学习时间：1.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 41bf758
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/providers.go` | `src/PiNet.Agent/Providers.cs` | 两个共享 driver + 三个 provider |
| `internal/agent/providers_test.go` | `tests/PiNet.Agent.Tests/ProvidersTests.cs` | 6 个移植 + 20 个新增 |
| `docs/issue#0033.html` | `docs/issue-0033.html` | 实现笔记 |

到第 21 篇为止，pi-net 已经有了：

- **第 13 篇**：`IProvider` 接口
- **第 14 篇**：`ModelRegistry`
- **第 16 篇**：transport（HTTP + SSE + 重试 + 看门狗）
- **第 19～21 篇**：三家的解码器

但一直没有一个**真正能发请求**的 provider，测试里用的都是假的。这一篇把它们组装起来：

```text
CompletionRequest ──编码──▶ HTTP 请求 ──transport──▶ SSE ──解码器──▶ 事件流
```

## 2. 按线协议划分，而不是按厂商

三个 provider，只写了两个 driver：

| driver | 线协议 | 解码器 | 用它的 provider |
|--------|-------|--------|----------------|
| `OpenAICompatDriver` | OpenAI Chat Completions | `OpenAIDecoder` | OpenRouter、Ollama |
| `AnthropicCompatDriver` | Anthropic Messages | `AnthropicDecoder` | Bedrock |

OpenRouter 和 Ollama 是两家不同的公司，但它们都说"OpenAI 方言"，区别只有地址和要不要认证：

```csharp
public static IProvider OpenRouter(...) =>
    new OpenAICompatDriver("openrouter", baseUrl ?? OpenRouterBaseUrl, models, requiresAuth: true, extraHeaders: ..., client);

public static IProvider Ollama(...) =>
    new OpenAICompatDriver("ollama", baseUrl ?? OllamaBaseUrl, models, requiresAuth: false, extraHeaders: null, client);
```

这样，以后加 Groq、Together、DeepSeek、本地的 vLLM……只要它们兼容 OpenAI 格式，**就是多一个工厂方法，一行配置**。

这是一个值得记住的设计思路：**找到真正变化的维度。** 厂商有几十家，线协议只有几种。按协议抽象，代码量随协议增长；按厂商抽象，代码量随厂商增长。

## 3. 编码请求

解码器把 SSE 变成消息，编码器做反方向的事：把 pi-net 的消息变成各家的 JSON。同一段对话，两种格式：

```text
pi-net 的消息                  OpenAI                           Anthropic
───────────────────────────────────────────────────────────────────────────────
系统提示                       messages[0] = {role: system}      顶层 "system" 字段
UserMessage                   {role: user, content: "..."}      {role: user, content: "..."}
AssistantMessage + 工具调用     {role: assistant, content,         {role: assistant, content: [
                                tool_calls: [{function:          {type: text}, {type: tool_use,
                                  {arguments: "字符串"}}]}          input: {对象}}]}
ToolResultMessage             {role: tool, tool_call_id}        {role: user, content: [
                                                                  {type: tool_result}]}
```

几处容易写错的地方：

- **参数格式**：OpenAI 要的工具参数是 JSON **字符串**，Anthropic 要的是 JSON **对象**。这和第 19、20 篇解码时看到的一样，只是方向反过来。
- **工具结果的角色**：Anthropic 没有 `tool` 角色，工具结果是一条 **user** 消息，里面放 `tool_result` 块。
- **max_tokens**：Anthropic 要求必填，OpenAI 可以不填。没给的时候用默认值 4096。

C# 里用 `System.Text.Json.Nodes` 构造，对应 Go 的 `map[string]any`：

```csharp
var body = new JsonObject
{
    ["model"] = request.Model,
    ["messages"] = messages,
    ["stream"] = true,
    ["stream_options"] = new JsonObject { ["include_usage"] = true },
};
if (EncodeTools(request.Context.Tools) is { } tools)
{
    body["tools"] = tools;
}
```

`stream_options.include_usage` 是 OpenAI 的开关：不加的话，流式响应里没有 token 用量。第 20 篇解码器里"只有 usage 没有 choices 的那个 chunk"，就是它打开后才会出现。

## 4. 一个 C# 特有的坑：HttpContent 只能用一次

第 16 篇的 transport 在连接失败（503、429）时会重试，每次重试调用 `NewRequest` 重新构造请求。pigo 的写法：

```go
body, err := encodeOpenAIRequest(req)       // 编码一次
newReq := func(ctx) (*http.Request, error) {
    http.NewRequestWithContext(ctx, "POST", url, bytes.NewReader(body))   // 每次新建 reader
}
```

C# 照着做：

```csharp
byte[] body = EncodeRequest(request);       // 编码一次
NewRequest = () => Providers.NewPost(url, body),   // 每次新建 ByteArrayContent
```

为什么不能编码一次 `HttpContent`、每次都用它？因为 **`HttpClient` 发送完请求后会释放请求的 content**。第二次发送同一个 `HttpContent`，会抛 `ObjectDisposedException`。

实验 1 把 content 改成共享的，一大片测试失败。测试 `RetryRebuildsTheRequestBody` 让第一次请求返回 503，确认重试时请求体完整、内容相同、认证 header 也还在。

**byte[] 可以共享，HttpContent 不行。** 数据是不可变的，可以复用；包着数据的"一次性发送对象"不行。

## 5. 失败模型

和第 13 篇定的规则一致：

| 失败 | 怎么报告 |
|------|---------|
| 缺 API key、请求体编不出来 | **抛异常**（`ProviderConfigException`） |
| 连不上、服务器返回错误状态 | 抛异常（transport 的 `TransportException`） |
| 流开始之后的任何错误 | 流里的终止 `StreamErrorEvent` |

缺 key 的错误信息只提 provider 名：`openrouter: missing API key`。**永远不要把 key 的值放进错误信息**：错误信息会进日志、进终端、进 bug 报告。

key 判空用的是 `IsNullOrWhiteSpace`（对应 Go 的 `strings.TrimSpace(...) == ""`）：从配置文件或环境变量读到的只有空格的 key，也算没有。实验 5 改成 `IsNullOrEmpty`，测试 `BlankKeyIsMissing("   ")` 失败。

Ollama 跑在本地，不需要 key（`requiresAuth: false`），也不发 `Authorization` header。

## 6. 测试：断言请求，而不是只断言响应

pigo 的测试有一个关键思路：**这一层新增的职责是"构造请求"，测试就要落在请求上。** 解码器在第 19、20 篇已经测过了，这里再只检查解码结果，几乎没有新的覆盖。

所以测试用一个 `CaptureHandler`，记录下 provider 实际发出的请求，再回放一段 SSE：

```csharp
private sealed class CaptureHandler(string sseBody, int failFirst = 0) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, ...)
    {
        // 记下 URI、header、请求体
        ...
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sseBody, ...) };
    }
}
```

pigo 用 `httptest.Server` 起了一个真的本地 HTTP 服务器。pi-net 和之前几篇一样，换成一个假的 `HttpMessageHandler`，不开端口。为此三个工厂方法多了一个可选参数 `HttpClient? client`。这也正是第 16 篇 `TransportConfig.Client` 存在的意义：**能注入的依赖，才是能测试的依赖。**

## 7. 照搬下来的问题

这一篇照搬 pigo，下面这些问题都没有修，记在[实现笔记](../docs/issue-0033.html)里。

**最严重的一个：Anthropic 请求体里没有 model。** 我写了个临时测试打印 Bedrock 的请求体：

```json
{"messages":[{"role":"user","content":"hi"}],"stream":true,"max_tokens":4096}
```

模型 id 哪里都没有：不在请求体里，路径也只是 `/messages`。也就是说，**用 Bedrock 的时候根本选不了模型**。pigo 预留了 `pathFor` 钩子，打算以后把模型放进 Bedrock 的路径里（`/model/{id}/invoke-with-response-stream`），但现在没人用它。

而且真正的 Bedrock 还有更多差异：需要 `anthropic_version` 字段，通常要 AWS SigV4 签名，响应是 AWS 自己的二进制事件流格式而不是 SSE。pigo 的笔记承认了这些，说留到接入真实 Bedrock 时再做。**所以这一篇的 Bedrock provider 实际上连不上真正的 Bedrock。** 它证明了"用 Anthropic 格式发请求、用 Anthropic 解码器解析响应"这条路能走通。

**编码时丢掉的信息：**

- 工具结果的 `IsError` 没有告诉模型。Anthropic 有 `is_error` 字段；不传的话，模型只能从结果文字里猜工具是不是失败了。
- 图片被丢弃（`ContentToText` 只取文字）。pigo 的笔记把它列为有意的取舍：先保证所有兼容网关都能用。
- `ThinkingLevel` 被忽略，不会打开思考功能。
- 没能解析的工具参数（第 20 篇说过它们以字符串形式保存），在 Anthropic 侧会变成字符串 `input`，而 API 要求它是对象。

这些问题有大有小。按照我们的规则，pigo 的功能一比一照搬，.NET 这边的修复按自己的节奏另起一篇。

## 8. 测试

```bash
dotnet test
```

507 个测试全部通过（第 21.2 篇的 481 个 + 本篇 26 个）。

| 新增的测试 | 验证什么 |
|-----------|---------|
| `OpenAIBodyCarriesToolCallsAndResults` | OpenAI 格式的完整往返：工具调用、工具结果、include_usage |
| `UnparsedArgumentsGoBackAsTheirOwnText` | 没能解析的参数原样发回，不多套一层引号 |
| `OpenAIToolsUseTheFunctionSchema` / `AnthropicToolsUseInputSchema` | 两种工具定义格式 |
| `NoToolsMeansNoToolsField` | 没有工具时不发 tools 字段 |
| `OpenRouterSendsAttributionHeaders` | 归因 header、Accept、Content-Type |
| `EmptyBaseUrlUsesTheDefault`（3 组） | 默认地址 |
| `BlankKeyIsMissing`（2 组） | 空字符串和只有空格的 key |
| `RetryRebuildsTheRequestBody` | 重试时请求体重新构造 |
| `AnthropicBodyCarriesToolUseAndToolResult` | Anthropic 格式的完整往返 |
| `EmptyAssistantMessageGetsAnEmptyTextBlock` | 空的助手消息 |
| `MaxTokensComesFromExtra`（5 组） | max_tokens 的来源和默认值 |
| `BedrockSendsBearerToMessages` | Bedrock 的路径和认证 |

## 9. 动手实验

**实验 1：共享 HttpContent。** 让 `NewPost` 每次返回同一个 `ByteArrayContent`。

**实验 2：参数套引号。** 删掉 `ArgumentsText` 里的 `JsonValueKind.String => arguments.GetString()!,`。

**实验 3：不给默认 max_tokens。** 只在 Extra 里有值时才写 `max_tokens`。

**实验 4：Ollama 要认证。** 把 Ollama 的 `requiresAuth` 改成 `true`。

**实验 5：不去空格。** 把 key 判空从 `IsNullOrWhiteSpace` 改成 `IsNullOrEmpty`。

**实验 6（思考）：** 用 Bedrock provider 分别请求两个不同的模型 id，CaptureHandler 收到的两个请求有什么区别？

实验 1～5 我都做过，每个都让对应的测试失败，代码都已恢复。

## 10. 自测题

**Q1.** 为什么三个 provider 只需要两个 driver？

<details><summary>参考答案</summary>

driver 按线协议划分，而不是按厂商划分。OpenRouter 和 Ollama 都用 OpenAI Chat Completions 协议，只是地址和认证不同，所以共用一个 driver；Bedrock 用 Anthropic Messages 协议，用另一个。

</details>

**Q2.** 同一个工具调用的参数，发给 OpenAI 和 Anthropic 时格式有什么不同？

<details><summary>参考答案</summary>

OpenAI 要 JSON 字符串（`"arguments": "{\"path\":\"a.txt\"}"`），Anthropic 要 JSON 对象（`"input": {"path":"a.txt"}`）。

</details>

**Q3.** 为什么请求体编码成 `byte[]`，而不是直接编码成一个 `HttpContent` 重复使用？

<details><summary>参考答案</summary>

HttpClient 发送完请求后会释放它的 content，重试时再发送同一个 HttpContent 会抛 ObjectDisposedException。byte[] 不可变，可以共享；每次连接新建一个 ByteArrayContent 包装它即可。

</details>

**Q4.** 这一层的测试为什么要断言"发出去的请求"，而不只是"解析出的事件"？

<details><summary>参考答案</summary>

这一层新增的职责是构造请求（地址、认证、请求体格式）。解码器已经单独测过，只检查事件几乎没有新的覆盖；请求构造错了（比如漏了 max_tokens、key 放错 header），只检查事件是发现不了的。

</details>

**Q5.** 这一篇的 Bedrock provider 能连上真正的 Bedrock 吗？为什么？

<details><summary>参考答案</summary>

不能。请求体里没有模型 id，路径也不是 Bedrock 的 invoke 路径；真正的 Bedrock 还要 anthropic_version 字段、通常要 SigV4 签名，响应是 AWS 二进制事件流而不是 SSE。

</details>

## 11. 掌握标准

- [ ] 能画出 CompletionRequest → 事件流的完整路径，说出每一步是哪一篇实现的
- [ ] 能对比 OpenAI 和 Anthropic 的请求格式
- [ ] 能解释"按协议而不是按厂商抽象"的好处
- [ ] 知道 HttpContent 不能复用，以及正确的重试写法
- [ ] 能说出这一篇照搬下来的问题
- [ ] 完成实验 1、6
- [ ] 自测题至少答对 4 道

## 12. 下一站预告

第 23 篇对应 pigo `58a0b05`：**faux provider + 循环集成测试**。有了真正的 provider，就可以用一个可编排的假 provider，把第 18 篇的 Agent 循环从头到尾测一遍。
