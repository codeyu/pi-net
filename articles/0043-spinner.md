# 第 43 篇：运行动画和工具卡片

> 对应 pigo 提交：`3e917b5` TUI: streaming status spinner and tool-call cards (#93) (#100)
> 对应 pi-net 提交：本篇
> 预计学习时间：35 分钟

## 1. 这次提交做了什么

agent 工作时，有时很久没有文字输出。没有任何东西在动，就分不清是在工作还是卡住了。现在提示行前面有一个转动的符号：

```text
⠹ running — type to steer, Ctrl+C to interrupt
```

```bash
git -C C:/github/pigo show 3e917b5 -- internal/tui
```

pigo 的这次提交还有第二部分：给工具调用和工具结果上色，叫做"工具卡片"。pi-net 在第 39 篇做主题时已经把颜色用上了，第 41 篇又改成按类型决定颜色，所以这部分不需要再改。

## 2. 两种做动画的方法

### pigo：一条接一条的消息

```text
开始运行 → 发出 tick → 收到 tick：换下一帧，再发出 tick → …
                      收到 tick，但已经不在运行：不再发出 → 停止
```

动画的状态保存在 spinner 里，每次收到消息前进一帧。需要有人启动它，也需要有人停下它。

### pi-net：由时间决定

```csharp
Spinner.Frame(Spinner.Dots, nowMs, SpinnerMs)
```

现在是第几毫秒，就能算出应该显示哪一帧。没有计数器，没有启动，也没有停止：运行时画出来，不运行就不画。

> 能从已有的数据算出来的东西，就不要另外保存一份状态。没有状态，就没有"忘记停止"这种 bug。

另一个好处：如果画面卡了一下，按时间计算会直接跳到正确的帧，速度不变；数消息的做法会变慢。

## 3. 什么时候醒来

程序不能一直重画，那样空闲时也会占用 CPU。Tuinet 每次循环会问程序两个问题：

| 方法 | 含义 |
|------|------|
| `IsAnimating` | 是否要按完整的帧率一直重画 |
| `NextDueMs` | 下一次需要重画是什么时候 |

```csharp
public bool IsAnimating(long nowMs) => false;

public long NextDueMs(long nowMs) =>
    State.Running ? (nowMs / SpinnerMs + 1) * SpinnerMs : long.MaxValue;
```

符号每 80 毫秒才变一次，用 `IsAnimating` 会多画好几次一模一样的画面。所以只告诉它下一次变化的时间。空闲时返回"永远不需要"，程序就一直睡眠。

注意 `+ 1`：返回的时间必须在**将来**。如果返回当前或过去的时间，循环会以为"已经到时间了"，不停地重画，永远不睡眠（实验 4）。

每一帧动画写到终端的内容只有 39 字节，因为 Tuinet 只输出变化的格子。

## 4. 没有做的事

**工具执行时，看不到正在执行哪个工具。** 工具调用和结果要等整个回合结束才一起出现。如果一条命令运行一分钟，这一分钟里只能看到符号在转。

pigo 的这一版也是这样。它在很后面的 `c127a9a`（#387）才把工具的开始事件接到界面上。按照一比一的规则，这里先不提前做。

现在动画的意义就在这里：它至少说明程序还活着。

不过要清楚它**不能**说明什么：符号由时间决定，即使模型的服务器已经没有响应，它也会继续转。

## 5. 与 pigo 的差异

| | pigo | pi-net |
|---|------|--------|
| 动画的状态 | spinner 对象，由消息推动 | 没有，由时间计算 |
| 启动和停止 | `tea.Batch` 启动，空闲时不再续 | 不需要 |
| 工具卡片的颜色 | 这一篇加上 | 第 39、41 篇已经有 |
| 位置 | 输入行的后面 | 输入行上方的提示行 |

## 6. 测试

845 个测试全部通过（新增 5 个，在 `TuiSpinnerTests.cs`）。

| 测试 | 验证什么 |
|------|---------|
| `ARunShowsTheSpinnerAndHowToInterrupt` | 符号和原来的提示都在 |
| `TheSpinnerGoesThroughEveryFrameWithNoInput` | 没有输入时也会转，10 帧都出现 |
| `AnIdleTuiDrawsNothing` | 空闲 10 秒，向终端写入 0 次 |
| `ASpinnerFrameRepaintsOnlyItself` | 每一帧输出很少 |
| `TheSpinnerDoesNotDisturbTyping` | 草稿和光标位置不变 |

时间是由测试推进的（`Advance`），不需要真的等待，所以 5 个测试只用 0.1 秒。

工具卡片的颜色和前缀由 `TuiThemeTests` 检查。

## 7. 动手实验

| 实验 | 改坏什么 | 结果 |
|------|---------|------|
| 1 | `NextDueMs` 总是"永远不需要" | 动画不动，3 个测试失败 |
| 2 | 空闲时也定时醒来 | `AnIdleTuiDrawsNothing` 失败 |
| 3 | 运行时 `IsAnimating` 返回 `true` | `AnIdleTuiDrawsNothing` 失败 |
| 4 | 去掉 `+ 1` | 2 个测试失败 |
| 5 | 帧不看时间，固定为 0 | 2 个测试失败 |

都做过，在临时副本里进行。

## 8. 自测题

**Q1.** 为什么由时间计算帧，就不需要"停止动画"的代码？

<details><summary>参考答案</summary>

没有一直在运行的东西。运行时按时间画出一帧，不运行就不画，也不再要求被唤醒。

</details>

**Q2.** `IsAnimating` 返回 `true` 也能让符号转，为什么不用？

<details><summary>参考答案</summary>

它会按完整的帧率重画，而符号每 80 毫秒才变一次，大部分重画都是浪费。

</details>

**Q3.** `NextDueMs` 返回过去的时间会怎样？

<details><summary>参考答案</summary>

循环每次都认为已经到时间，不停地重画，占用 CPU。

</details>

**Q4.** 符号在转，能说明模型正在回答吗？

<details><summary>参考答案</summary>

不能。它只说明界面还在工作，并且这次运行还没有结束。

</details>

## 9. 掌握标准

- [ ] 能说出两种动画做法的区别
- [ ] 能解释为什么空闲时不应该重画
- [ ] 完成实验 2、4
- [ ] 自测题至少答对 3 道

## 10. 下一站预告

第 44 篇对应 pigo `246fd94`：把回答里的 Markdown 显示成标题、列表和代码块。
