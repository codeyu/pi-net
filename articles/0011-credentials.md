# 第 11 篇：OAuth 与 API Key 解析

> 对应 pigo 提交：`5dec471` Add OAuth and API key resolution (#32)（2026-07-10）
> 对应 pi-net 提交：本篇
> 预计学习时间：2.5 小时

## 1. 这次提交做了什么

```bash
git -C C:/github/pigo show --stat 5dec471
```

| pigo（Go） | pi-net（C#） | 说明 |
|-----------|--------------|------|
| `internal/agent/auth.go` | `src/PiNet.Agent/Auth.cs` | 配置文件、环境变量、OAuth 令牌、凭证存储 |
| `internal/agent/auth_test.go` | `tests/PiNet.Agent.Tests/AuthTests.cs` | 8 个测试移植 + 5 个新增 |
| `docs/issue#0032.html` | `docs/issue-0032.html` | 实现笔记 |
| — | `StreamResponse.cs` | `LoopConfig.GetApiKey` 改成异步，见第 5 节 |

## 2. 问题：API Key 从哪里来？

第 10 篇解决了"该找哪家服务商"，这一篇解决"拿什么身份去找"。调用大模型的 API 需要凭证，凭证可能来自三个地方：

| 来源 | 例子 | 适合谁 |
|------|------|--------|
| OAuth 令牌 | 用户用浏览器登录账号后拿到的令牌 | 用订阅账号登录的用户 |
| 环境变量 | `ANTHROPIC_API_KEY=sk-...` | CI、容器、临时切换 |
| 配置文件 | `{"keys": {"anthropic": "sk-..."}}` | 长期保存的默认值 |

三个地方都有时听谁的？pigo 的规则是 **OAuth → 环境变量 → 配置文件**，取第一个非空的。

越"显式、临时"的越优先：OAuth 是用户专门登录拿到的；环境变量是这次运行临时注入的；配置文件是长期默认值。这和第 2 篇以来很多"覆盖"规则一个思路：**离这次运行越近的设置，优先级越高**。

> 安全提醒：API Key 是密码级别的秘密。做本篇实验时用假值（比如 `sk-test`），不要把真实的 key 写进代码、测试或者提交里。

## 3. 三层解析：CredentialStore

```csharp
public async ValueTask<string> GetApiKeyAsync(string provider, CancellationToken cancellationToken)
{
    // 1. OAuth
    if (source is not null)
    {
        try
        {
            if (await source.TokenAsync(cancellationToken) is { Length: > 0 } token) return token;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 刷新失败 → 往下走
        }
    }
    // 2. 环境变量
    if (EnvApiKey(provider, getEnv) is { Length: > 0 } envKey) return envKey;
    // 3. 配置文件
    return configKey;
}
```

### 3.1 环境变量：已知名字 + 通用兜底

```csharp
["anthropic"] = ["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"],
["google"]    = ["GOOGLE_API_KEY", "GEMINI_API_KEY"],
...
```

每家可以有多个候选变量名，按顺序找。不在表里的服务商，查通用的 `<大写名字>_API_KEY`，比如 `foobar` → `FOOBAR_API_KEY`。

转大写用的是 `ToUpperInvariant()`，不是 `ToUpper()`。我做了实验：

```csharp
"openai".ToUpper(new CultureInfo("tr-TR"))   // "OPENAİ"   ← 土耳其语里 i 的大写是带点的 İ
"openai".ToUpperInvariant()                  // "OPENAI"
```

如果用户的系统语言是土耳其语，`ToUpper()` 会去找 `OPENAİ_API_KEY`，永远找不到。这和第 10 篇的 `Ordinal` 是同一个教训：**程序内部用的字符串，不要受用户的语言设置影响。**

### 3.2 刷新失败时回退

OAuth 刷新失败（比如网络抖了一下），`GetApiKeyAsync` 不报错，而是继续找环境变量和配置文件。pigo 的理由是：`GetApiKey` 的约定是"尽力返回一个能用的 key"，一次 OAuth 抖动不应该让本来能用的静态 key 也用不了。

代价是 OAuth 故障被掩盖了。想看到故障，可以直接调用 `TokenSource.TokenAsync`，它会抛异常。

### 3.3 但取消不能回退

注意 `catch` 上的条件 `when (!cancellationToken.IsCancellationRequested)`，这是 pi-net 加的。

如果用户按了 Ctrl+C，请求被取消，刷新过程中抛出 `OperationCanceledException`。没有这个条件的话，它会被当成"刷新失败"吞掉，然后悄悄返回配置文件里的 key，好像什么都没发生，循环还会继续往下走。

我做了实验：去掉 `when` 条件，测试 `CancellationIsNotSwallowed` 失败（"No exception was thrown"）。

第 4 篇用过一模一样的写法：`catch ... when (!ct.IsCancellationRequested)`。**取消是用户的意图，不是故障，不能被"容错"逻辑吃掉。**

## 4. OAuth 令牌：TokenSource

OAuth 的访问令牌（access token）通常**有效期很短**（比如 1 小时），过期后用刷新令牌（refresh token）去换一个新的。`TokenSource` 封装了这个过程：

```csharp
public sealed class TokenSource(
    OAuthToken initial,
    Func<string, CancellationToken, Task<OAuthToken>>? refresh)
```

- `initial`：初始令牌
- `refresh`：怎么用刷新令牌换新令牌。由调用方提供，比如发一个 HTTP 请求给 Anthropic 的授权服务器。为 null 表示静态令牌，永不刷新

`TokenSource` 不关心具体怎么换（那是 CLI 层的事，涉及浏览器登录和回调），它只负责**什么时候该换**。这样不绑定任何一家服务商，也方便测试：测试里传一个假的 `refresh` 就行。

### 4.1 提前刷新：Leeway

```csharp
return TimeProvider.GetUtcNow() >= at - leeway;   // 默认提前 30 秒
```

为什么不等真过期了再刷新？假设令牌 12:00:00 过期，11:59:59 检查时还"有效"，于是拿它去发请求。请求在网络上走了 2 秒，到服务器时已经过期了，被拒绝。

提前 30 秒刷新，就留出了余量。新增测试 `LeewayRefreshesBeforeExpiry` 验证：还剩 20 秒 → 刷新；还剩 40 秒 → 不刷新；自定义 Leeway 为 1 分钟时，还剩 40 秒也会刷新。

### 4.2 "永不过期"：null，而不是零值

Go 用 `time.Time` 的零值（0001-01-01）表示"永不过期"，判断时要写 `t.expiry.IsZero()`。

C# 用 `DateTimeOffset? Expiry = null`。**可空类型本身就能表达"没有"**，不需要拿一个特殊值来约定。第 2 篇的 `Optional<T>`、第 9 篇的 `string?` 都是这个思路。

### 4.3 可测试的时间：TimeProvider

刷新逻辑依赖"现在几点"。测试里不能真等一个小时，所以时间必须**可注入**。

Go 的做法是一个字段 `Now func() time.Time`。.NET 8 有现成的抽象 **`TimeProvider`**：

```csharp
public TimeProvider TimeProvider { get; init; } = TimeProvider.System;   // 默认用真实时间
```

测试里写一个固定在某一刻的子类：

```csharp
private sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
```

`TimeProvider` 是 .NET 官方的标准做法，`Task.Delay`、`CancellationTokenSource` 等也能接受它。微软还提供了一个功能更全的 `FakeTimeProvider`（`Microsoft.Extensions.TimeProvider.Testing` 包），能手动"拨快"时间。这里只需要固定时间，自己写一个子类就够了。

### 4.4 并发：一次只刷新一次

5 个请求同时发现令牌过期，会刷新 5 次吗？

Go 版在刷新期间一直持有互斥锁 `mu`：第一个调用者去刷新，其他人排队等；等到锁时令牌已经是新的了，就不用再刷新。

C# 不能照搬：**`lock` 语句里不能 `await`**，写了直接编译错误（CS1996）。原因是 `lock` 绑定在线程上，而 `await` 之后可能换了一个线程继续执行，这时再去释放锁，释放的线程和加锁的线程就对不上了。

异步代码里的锁用 **`SemaphoreSlim`**：

```csharp
private readonly SemaphoreSlim gate = new(1, 1);   // 最多 1 个人同时进入

await gate.WaitAsync(cancellationToken);
try
{
    if (!Expired()) return accessToken;    // 排队期间别人已经刷新过了 → 直接用
    token = await refresh(refreshToken, cancellationToken);
    ...
}
finally
{
    gate.Release();                         // 一定要在 finally 里释放
}
```

注意排到之后**再检查一次** `Expired()`。正是这次检查，让后面排队的 4 个人直接拿到新令牌，不再刷新。

新增测试 `ConcurrentCallersShareOneRefresh`：5 个并发调用，刷新函数要花 100 毫秒，最终只刷新 1 次。我做了实验：去掉信号量，刷新次数变成 5：

```
Assert.Equal() Failure: Values differ
Expected: 1
Actual:   5
```

为什么一定要只刷新一次？除了浪费请求，很多 OAuth 服务器会**轮换刷新令牌**：每次刷新都返回一个新的刷新令牌，旧的立刻作废。5 个请求同时用同一个旧刷新令牌去换，只有第一个成功，其余 4 个会失败，有的服务器甚至会因此把整个登录状态作废。

| 锁 | 能跨 await 吗 | 用在哪 |
|----|-------------|--------|
| `lock` / `Lock`（第 10 篇） | 不能 | 同步代码，临界区很短 |
| `SemaphoreSlim` + `WaitAsync` | 能 | 异步代码，临界区里有 await |

## 5. 同步改异步：GetApiKey 的签名变了

Go 的 `Refresh` 是同步函数，因为 Go 里阻塞一个 goroutine 几乎没有代价。C# 里刷新要发网络请求，应该写成异步。

但第 4 篇的钩子是同步的：

```csharp
public Func<string, CancellationToken, string?>? GetApiKey { get; set; }        // 第 4 篇
```

一个同步函数里调用异步的刷新，只能写 `.Result` 或 `.GetAwaiter().GetResult()`，这叫**同步包异步**（sync over async）：线程被白白阻塞，在某些环境下（比如有 UI 线程的程序）还会**死锁**。

所以这一篇把钩子改成了异步：

```csharp
public Func<string, CancellationToken, ValueTask<string>>? GetApiKey { get; set; }   // 本篇
```

`StreamAssistantResponseAsync` 本来就是 async 方法，调用处加一个 `await` 就行。返回值也从 `string?` 改成了 `string`，空字符串表示"没有"，和 Go 保持一致。

改完以后，凭证存储的方法可以**直接赋值**给钩子（pigo 笔记里的设计目标），新增测试 `StoreAssignsToLoopConfig` 验证这一点：

```csharp
var config = new LoopConfig { GetApiKey = store.GetApiKeyAsync };
```

### 为什么是 ValueTask 而不是 Task？

大多数时候根本没有 OAuth，`GetApiKeyAsync` 查一下环境变量和配置文件就返回了，**同步完成**。`Task<string>` 是引用类型，每次调用都要在堆上分配一个对象；`ValueTask<string>` 是结构体，同步完成时不分配。每次请求都会调用这个方法，所以值得用 `ValueTask`。

（第 5 篇的钩子用 `ValueTask` 也是同样的理由。）

## 6. 秘密不能进日志

pigo 的笔记里有一个 Open Question：现在防止秘密泄露全靠约定，"错误信息里只写变量名，不写值"。要不要做一个类型，打印时自动打码？

在 C# 里，这个问题**更紧迫**。看这个 record：

```csharp
public sealed record OAuthToken(string AccessToken, string RefreshToken = "", DateTimeOffset? Expiry = null);
```

第 2 篇说过，record 会自动生成 `ToString()`，**打印所有属性**：

```
OAuthToken { AccessToken = sk-live-access, RefreshToken = sk-live-refresh, Expiry = ... }
```

只要有人写一句 `logger.LogDebug("got token {Token}", token)`，令牌就进日志了。Go 的结构体也有这个问题（`fmt.Printf("%v", tok)`），但 C# 的 record 更容易让人放松警惕："它是个数据类型，打印一下看看嘛。"

解决办法是重写 record 的 `PrintMembers` 方法，它决定 `ToString()` 的花括号里打印什么：

```csharp
private bool PrintMembers(StringBuilder builder)
{
    builder.Append("AccessToken = ").Append(Redact(AccessToken));
    builder.Append(", RefreshToken = ").Append(Redact(RefreshToken));
    builder.Append(", Expiry = ").Append(Expiry?.ToString("O") ?? "never");
    return true;
}
```

现在打印出来是 `OAuthToken { AccessToken = ***, RefreshToken = ***, Expiry = 2026-07-10T12:00:00.0000000+00:00 }`。

`ApiKeyConfig` 干脆用普通 class，不用 record，就没有自动生成的 `ToString()`（默认只打印类名）。

我做了实验：删掉 `PrintMembers`，测试 `SecretsAreRedacted` 失败（"Sub-string found"，令牌出现在了输出里）。

另外，异常信息里也不能有秘密：`TokenSourceRefreshError` 测试检查了刷新失败的异常信息不包含旧令牌。

## 7. 配置文件：文件不存在不算错误

```csharp
public static ApiKeyConfig LoadFile(string path)
{
    try { json = File.ReadAllText(path); }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
    {
        return new ApiKeyConfig();            // 没有配置文件很正常：用环境变量或 OAuth
    }
    ...
}
```

很多用户根本不会建配置文件，所以文件不存在时返回空配置，而不是报错。

注意要接住**两种**异常。Go 的 `os.IsNotExist(err)` 一个判断就覆盖了"文件不存在"和"目录不存在"，.NET 把它们分成了两个类型。我做了实验：只接 `FileNotFoundException`，测试用的路径 `/no/such/path/keys.json` 连目录都不存在，抛出的是 `DirectoryNotFoundException`，测试失败：

```
System.IO.IOException : auth: read api key config "/no/such/path/keys.json": Could not find a part of the path 'C:\no\such\path\keys.json'.
---- System.IO.DirectoryNotFoundException : ...
```

所以 C# 版的测试把两种情况都测了。

`catch (Exception e) when (e is A or B)` 是 C# 9 的**模式组合**写法，等价于写两个 `catch` 块。

## 8. 测试不碰真实环境变量

pigo 的测试用 `t.Setenv` 修改进程的环境变量，测试结束后自动恢复。但有个坑，pigo 的测试里专门写了一段：

```go
// Neutralize any ambient keys so config-only resolution is deterministic.
t.Setenv("OPENAI_API_KEY", "")
t.Setenv("ANTHROPIC_API_KEY", "")
```

因为**开发者自己的机器上很可能设置了真实的 `ANTHROPIC_API_KEY`**，不清掉的话，"配置文件生效"的测试会拿到环境变量里的值，测试就失败了。

C# 版换了个思路：让 `CredentialStore` 的环境变量读取**可注入**：

```csharp
public sealed class CredentialStore(
    ApiKeyConfig? config = null,
    Func<string, string?>? getEnvironmentVariable = null)   // 默认 Environment.GetEnvironmentVariable
```

测试传入一个假的环境（就是一个字典），完全不碰真实进程环境：

- 开发者机器上有什么变量都不影响结果
- 测试之间不共享状态，xUnit 可以放心并行跑（修改进程环境变量会影响同时在跑的其他测试）
- 真实的 key 不会因为测试失败被打印到输出里

这和 `TimeProvider` 是同一个原则：**测试依赖的外部状态（时间、环境变量、文件、网络），都应该能被替换。**

## 9. Go ↔ C# 对照

| 概念 | Go | C# |
|------|----|----|
| 刷新函数 | `func(ctx, rt) (OAuthToken, error)`（同步） | `Func<string, CancellationToken, Task<OAuthToken>>`（异步） |
| 可注入的时间 | `Now func() time.Time` | `TimeProvider` |
| "永不过期" | `time.Time` 零值 + `IsZero()` | `DateTimeOffset?` 为 null |
| 刷新期间持锁 | `sync.Mutex`（可以跨阻塞调用） | `SemaphoreSlim` + `WaitAsync`（`lock` 不能跨 await） |
| 测试改环境变量 | `t.Setenv` | 注入 `Func<string, string?>`，不碰真实环境 |
| 文件不存在 | `os.IsNotExist(err)` | `FileNotFoundException` **和** `DirectoryNotFoundException` |
| 打印结构体 | `%v` 打印所有字段 | record 的 `ToString()` 打印所有属性 → 重写 `PrintMembers` |
| 转大写 | `strings.ToUpper` | `ToUpperInvariant()`（不受系统语言影响） |

## 10. 测试

```bash
dotnet test
```

应该看到 104 个测试通过（原有 91 个 + 本篇 13 个）。

| 测试 | 验证什么 |
|------|---------|
| `EnvApiKey` | 已知变量名、通用兜底、找不到返回 "" |
| `LoadApiKeyConfig` | 解析 JSON；坏 JSON 抛 `FormatException` |
| `LoadApiKeyConfigFileMissing` | 目录不存在、文件不存在都返回空配置 |
| `CredentialStoreResolutionOrder` | OAuth > 环境变量 > 配置文件 |
| `TokenSourceRefresh` | 过期 → 刷新 1 次；有效期内不重复刷新 |
| `TokenSourceNoRefreshFunc` | 过期又没有刷新函数 → 报错；静态令牌永不过期 |
| `TokenSourceRefreshError` | 刷新失败 → `AuthenticationException`，保留原因，不泄露令牌 |
| `CredentialStoreOAuthRefreshFallback` | 刷新失败 → 回退到配置文件 |
| `LeewayRefreshesBeforeExpiry` | **新增**：提前刷新的边界 |
| `ConcurrentCallersShareOneRefresh` | **新增**：5 个并发调用只刷新 1 次 |
| `CancellationIsNotSwallowed` | **新增**：取消不会被当成刷新失败吞掉 |
| `SecretsAreRedacted` | **新增**：`ToString()` 不泄露令牌 |
| `StoreAssignsToLoopConfig` | **新增**：可以直接赋值给 `LoopConfig.GetApiKey` |

## 11. 动手实验

**实验 1：去掉信号量。** 把 `await gate.WaitAsync(...)` 换成 `await Task.Yield();`，把 `gate.Release()` 删掉，跑 `ConcurrentCallersShareOneRefresh`。刷新了几次？再试试只去掉"排到之后再检查一次 `Expired()`"这一步（提示：把检查挪到 `WaitAsync` 之前），又刷新了几次？做完改回来。

**实验 2：在 lock 里 await。** 把 `SemaphoreSlim` 换成 `lock (someObject) { ... }`，看编译器报什么错。

**实验 3：秘密泄露。** 删掉 `OAuthToken` 的 `PrintMembers`，在测试里 `Console.WriteLine(new OAuthToken("sk-test"))`，看输出。再把 `PrintMembers` 加回来。

**实验 4：吞掉取消。** 去掉 `GetApiKeyAsync` 里 `catch` 的 `when` 条件，跑 `CancellationIsNotSwallowed`。想一想：用户按了 Ctrl+C 却拿到了一个 key，接下来循环会做什么？

**实验 5（思考）：** 刷新令牌轮换时，`TokenAsync` 只在新的 `RefreshToken` 非空时才更新。为什么不直接覆盖？如果服务器没有返回新的刷新令牌，直接覆盖会怎样？

## 12. 自测题

**Q1.** 三层凭证的优先级是什么？为什么这样排？

<details><summary>参考答案</summary>

OAuth → 环境变量 → 配置文件。越显式、越临时的越优先：OAuth 是用户专门登录拿到的，环境变量是这次运行临时注入的，配置文件是长期默认值。离这次运行越近的设置，越能代表用户此刻的意图。

</details>

**Q2.** 为什么要提前（Leeway）刷新令牌？

<details><summary>参考答案</summary>

检查时令牌还有效，不代表请求到达服务器时还有效：请求在网络上要花时间。如果令牌恰好在这段时间里过期，请求就会被拒绝。提前 30 秒刷新，留出余量，避开过期边界。

</details>

**Q3.** 为什么 `TokenSource` 不能用 `lock`，而要用 `SemaphoreSlim`？排到之后为什么要再检查一次是否过期？

<details><summary>参考答案</summary>

刷新要 await 网络请求，而 `lock` 里不能 await（编译错误）：`lock` 绑定线程，await 之后可能换了线程，释放时就对不上了。`SemaphoreSlim.WaitAsync` 可以异步等待，适合临界区里有 await 的场景。排到之后再检查，是因为排队期间前面的人可能已经刷新过了，令牌已经是新的，直接返回即可，这样并发调用只会刷新一次。

</details>

**Q4.** OAuth 刷新失败时，`GetApiKeyAsync` 为什么回退到静态 key？为什么取消时又不能回退？

<details><summary>参考答案</summary>

回退是因为它的约定是"尽力返回一个能用的 key"，一次 OAuth 抖动不应该连可用的静态 key 都用不了。取消不能回退，因为取消是用户的意图（比如按了 Ctrl+C），不是故障；吞掉取消会让程序悄悄继续执行用户已经想停止的操作。

</details>

**Q5.** 为什么第 4 篇的 `GetApiKey` 要改成返回 `ValueTask<string>`？为什么是 `ValueTask` 而不是 `Task`？

<details><summary>参考答案</summary>

刷新令牌要发网络请求，应该是异步的。如果钩子是同步的，只能用 `.Result` 同步包异步，会阻塞线程，甚至死锁。用 `ValueTask` 是因为大多数时候没有 OAuth，方法查完环境变量和配置文件就同步返回了；`ValueTask` 是结构体，同步完成时不需要在堆上分配对象，而这个方法每次请求都会调用。

</details>

**Q6.** C# 的 record 在保存秘密时有什么风险？怎么解决？

<details><summary>参考答案</summary>

record 自动生成的 `ToString()` 会打印所有属性，令牌只要被打印进日志就泄露了。解决办法是重写 `PrintMembers`，把秘密替换成 `***`；或者不用 record，用普通 class（默认 `ToString()` 只打印类名）。

</details>

**Q7.** 为什么 C# 版的测试不用修改真实的环境变量？

<details><summary>参考答案</summary>

开发者的机器上可能设置了真实的 `ANTHROPIC_API_KEY`，会干扰测试结果；修改进程环境变量是全局状态，会影响并行运行的其他测试；测试失败时还可能把真实的 key 打印出来。C# 版让环境变量读取可以注入，测试传入一个假环境，完全不碰真实环境。

</details>

## 13. 掌握标准

- [ ] 能说出三层凭证的优先级和理由
- [ ] 能解释 Leeway 和"再检查一次"各自解决什么问题
- [ ] 知道 `lock` 和 `SemaphoreSlim` 的区别和各自的适用场景
- [ ] 能解释为什么要避免同步包异步，以及 `ValueTask` 的适用场景
- [ ] 知道 record 的 `ToString()` 会泄露秘密，以及怎么防范
- [ ] 能解释为什么时间和环境变量要可注入
- [ ] 完成实验 1、2、3
- [ ] 自测题至少答对 6 道

## 14. 下一站预告

pigo 第 12 个提交 `f26301a`：**read 工具**。Provider 层的基础设施告一段落，接下来进入第 3 阶段"内置工具"：让 Agent 能读文件。这是第一个真正和文件系统打交道的工具，会遇到路径处理、大文件截断、二进制文件识别等问题。
