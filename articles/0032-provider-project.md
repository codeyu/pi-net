# 第 32 篇：抽出 Provider 层

> 对应 pigo 提交：`4798241` Extract provider package from internal/agent (#75) (#81)
> 对应 pi-net 提交：本篇
> 预计学习时间：45 分钟

## 1. 这次提交做了什么

拆分的第二步：把"怎么和模型说话"的代码搬到 `PiNet.Provider`。

```bash
git -C C:/github/pigo show --stat -M 4798241
```

| pigo（Go） | pi-net（C#） |
|-----------|--------------|
| `internal/provider/`（10 个文件） | `src/PiNet.Provider/`（12 个文件） |
| `internal/agent/provider_shim.go`（123 行别名） | 每个 csproj 一行 `<Using Include="PiNet.Provider" />` |
| 测试随代码一起搬 | `tests/PiNet.Provider.Tests/`，包括真实录制的流 |

```text
PiNet.Cli ──► PiNet.Agent ──► PiNet.Provider ──► PiNet.AgentCore
```

`PiNet.Agent` 里还剩 26 个文件，下一篇继续。

12 个源文件都只改了命名空间那一行。能搬得这么干净，靠的是第 30 篇的试拆和第 31 篇先处理好了共用的部分。

## 2. 哪些算 Provider 层？

| 文件 | 为什么在这里 |
|------|-------------|
| 四个解码器、`ToolArgumentsBuffer` | 把服务器的数据变成统一的消息 |
| `Provider`、`ProviderInterface`、`Providers` | 接口和具体的 provider |
| `Transport` | HTTP、重试、超时 |
| `Auth`、`ModelRegistry`、`Thinking` | 凭证、模型、思考强度 |

`StreamResponse.cs` **不在**其中，虽然名字很像。它的工作是"在循环里请求一次回复，并发出事件"，属于循环。判断归属看它**服务于谁**，不看名字。

## 3. 真正花功夫的是测试

源代码一次就搬好了，编译错误全在测试里。这很常见：测试为了方便，会随手用任何层的东西。

### 情况一：测试放错了地方

`AuthTests` 里有一个测试检查"凭证的方法可以直接赋给 `LoopConfig.GetApiKey`"。`LoopConfig` 是循环层的，Provider 层不认识它。这个测试问的是循环能不能接上凭证，所以搬到循环那边的 `StreamResponseTests`。

### 情况二：一个测试其实在测两层

三个解码器各有一个这样的测试（第 19～21 篇）：

```csharp
Assert.Equal(JsonValueKind.String, call.Arguments.ValueKind);     // 解码器：参数残缺时保留原文
var registry = new ToolRegistry();                                 // 工具层
Assert.NotEmpty(registry.Validate("write", call.Arguments));       // 工具层：拒绝执行
```

模型的回复中途断掉时，参数是半截 JSON，绝不能让 `write` 工具拿着它去执行。这件事由两层**合作**保证。

最省事的办法是删掉后两行，编译就过了。但这样就没有测试证明两半真的能合上。所以拆成：

| 测试 | 在哪 | 验证什么 |
|------|------|---------|
| `CutShortToolInputStaysRawText` 等 3 个 | Provider | 解码器保留原文，不编造对象 |
| `TruncatedToolInputTests`（3 种协议） | 上层 | 残缺的调用最终被拒绝 |

实验 4 证明了第二个不多余：只改坏工具层时，解码器的测试和已有的 `RegistryTests` 全部通过，**只有它**失败。

### 共用的测试辅助代码

`SseFixtures` 两边的测试都要用。让一个测试项目引用另一个测试项目不合适，所以用文件链接：

```xml
<Compile Include="..\PiNet.Provider.Tests\SseFixtures.cs" Link="SseFixtures.cs" />
```

源文件只有一份，两个项目各自编译。

## 4. 一个 C# 特有的小坑

全局 `using` 让 `CredentialStore` 继续能用，但 `Program.cs` 里写的是全名：

```csharp
new PiNet.Agent.CredentialStore()   // CS0234：这个命名空间里没有它了
```

`using` 只帮助**短名字**，写了全名的地方要手动改。

## 5. 检查

| 检查 | 结果 |
|------|------|
| 测试数量 | 13 + 208 + 526 = 747，等于之前的 744 加上新增的 3 个 |
| 完整构建 | 0 警告 |
| 工具包 | 包含 `PiNet.Provider.dll` |
| 真实运行 | 用打包出来的程序连 Gemini，读两个文件并求和，答案正确，退出码 0 |

搬的是网络相关的代码，所以这次用真实的模型跑了一遍，而且跑的是**打包后**的程序，不是开发目录里的。

## 6. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | 在 Provider 里使用 `ToolRegistry` | `CS0234`，编译不过 |
| 2 | 让 Provider 引用 `PiNet.Agent` | `MSB4006`，循环依赖 |
| 3 | 残缺的参数当成一个合法对象 | Provider 3 个失败，上层 3 个失败 |
| 4 | 工具层不再拒绝字符串参数 | Provider 全部通过，只有 `TruncatedToolInputTests` 的 3 个失败 |

都做过，代码都已恢复。

## 7. 自测题

**Q1.** `StreamResponse.cs` 为什么不放进 Provider？

<details><summary>参考答案</summary>

它负责循环里的一次请求：准备上下文、调用 provider、发出循环事件。它使用 provider，而不是 provider 的一部分。放进去的话，Provider 就得认识循环的配置和事件。

</details>

**Q2.** 解码器测试里用到 `ToolRegistry` 的两行，为什么不能直接删？

<details><summary>参考答案</summary>

"残缺的调用不会执行"需要两层配合。删掉之后，两层各自的测试都可能通过，合在一起却不安全，而且没有测试会发现。

</details>

**Q3.** 为什么不让 `PiNet.Agent.Tests` 直接引用 `PiNet.Provider.Tests`？

<details><summary>参考答案</summary>

测试项目是用来运行的，不是给别人用的库。引用它会带来不需要的依赖和文件。只共用一个辅助文件，链接源文件就够了。

</details>

**Q4.** 全局 `using` 为什么没能解决 `Program.cs` 的错误？

<details><summary>参考答案</summary>

那里写的是带命名空间的全名，不经过 `using` 查找。类型换了命名空间，全名就失效了。

</details>

## 8. 掌握标准

- [ ] 能说出 Provider 层包含哪几类代码
- [ ] 能判断一个文件属于哪一层，并说出理由
- [ ] 能解释跨层测试为什么要单独保留
- [ ] 自测题至少答对 3 道

## 9. 下一站预告

第 33 篇对应 pigo `95556ee`：抽出 `PiNet.AgentTool`，工具和沙箱。
