# 第 14.1 篇（.NET 专属）：diff 先裁掉首尾相同的行

> 对应 pigo 提交：无。这是 pi-net 自己的优化提交。
> 前置：[第 14 篇](0014-edit-tool.md)
> 预计学习时间：1 小时

## 1. 要解决的问题

第 14 篇第 5.5 节实测：LCS 表有 `(n+1) × (m+1)` 个格子，一个 3000 行的文件只改一行，就要分配 34 MB。这一篇先写了一个 10000 行的测试，在旧代码上跑：

```
LargeFileSmallEditUsesLittleMemory
  allocated 381 MB      （耗时 3 秒）
```

改一行，花 381 MB 内存和 3 秒，就为了生成一个 diff。几万行的文件（自动生成的代码、大数据文件）甚至可能耗尽内存。

## 2. 思路：没变的行不用进表

改一行时，前面 5000 行和后面 4999 行**两边完全一样**。它们一定是"没变的行"，不需要 LCS 来判断。

```
旧:  [line 0 ... line 4999]  [line 5000]  [line 5001 ... line 9999]
新:  [line 0 ... line 4999]  [changed]    [line 5001 ... line 9999]
      └──── 公共前缀 ────┘   └─ 中间 ─┘   └──── 公共后缀 ────┘
```

1. 从头往后比，相同的行直接输出为"没变"（**公共前缀**）
2. 从尾往前比，相同的行也直接输出为"没变"（**公共后缀**）
3. 只有中间不同的部分才进 LCS 表

改一行时，中间只有 1 行对 1 行，表是 2 × 2 = 4 个格子。

这是几乎所有 diff 工具（包括 git）都会做的优化。

## 3. 代码

```csharp
// 公共前缀
var prefix = 0;
while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix])
    prefix++;

// 公共后缀，不能伸进前缀里
var suffix = 0;
while (suffix < a.Length - prefix && suffix < b.Length - prefix
       && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
    suffix++;

// 前缀 → Equal；中间 → LCS；后缀 → Equal
AppendLcsDiff(ops, a.AsSpan(prefix, a.Length - prefix - suffix), b.AsSpan(prefix, b.Length - prefix - suffix));
```

原来的 LCS 代码几乎没动，只是改名为 `AppendLcsDiff`，参数从数组改成了 `ReadOnlySpan<string>`。

### 3.1 Span：不复制的"切片"

`a.AsSpan(prefix, length)` 得到数组中间一段的**视图**，不复制任何元素。它就像 Go 的切片 `a[prefix:prefix+length]`：Go 的切片本来就是对底层数组的一个窗口。C# 的数组不能直接这样切（`a[1..3]` 会**复制**出一个新数组），需要 `Span<T>` / `ReadOnlySpan<T>`。

| | Go | C# |
|--|----|----|
| 取一段，不复制 | `a[i:j]` | `a.AsSpan(i, j - i)` |
| 取一段，复制 | `append([]T(nil), a[i:j]...)` | `a[i..j]` |

`ReadOnlySpan` 是 `ref struct`，只能放在栈上，不能存进字段、不能跨 `await`。这里只在一个同步方法里用，正合适。

### 3.2 一个容易漏掉的边界

注意后缀循环的条件是 `suffix < a.Length - prefix`，而不是 `suffix < a.Length`。

考虑 `旧 = [a, a]`、`新 = [a, a, a]`：

- 前缀：两个 a 都相同，`prefix = 2`
- 后缀：如果不限制，从尾往前比，旧的两个 a 和新的最后两个 a 也相同，`suffix = 2`

前缀和后缀**都用了旧文件的这两行**，同一行被算了两次。中间部分的长度 `a.Length - prefix - suffix = 2 - 2 - 2 = -2`，`AsSpan` 抛出 `ArgumentOutOfRangeException`。

我做了实验：去掉这个限制，三个测试失败，都是 `ArgumentOutOfRangeException`：

```
TrimmedEdges("a\na\n", "a\na\na\n", ...)     ← 前缀和后缀重叠
TrimmedEdges("a\nb\n", "a\nb\n", ...)         ← 完全相同的文件：前缀吃掉全部，后缀又吃一遍
TrimmedDiffIsValidAndMinimal                  ← 随机测试也撞上了
```

"完全相同"这个看起来最简单的情况也会出错，这正是边界条件容易漏的原因。

## 4. 怎么确认优化没改坏 diff

优化最怕"快了，但结果错了"。这次用了三种测试。

### 4.1 内存测试（修复前失败）

`LargeFileSmallEditUsesLittleMemory`：10000 行改一行，分配不能超过 2 MB，并检查 diff 的内容（9999 行没变、第 5000 行先删后加）。

| | 内存 | 耗时 |
|--|------|------|
| 修复前 | 381 MB | 约 3 秒 |
| 修复后 | 313 KB | 约 0.6 毫秒 |

剩下的 313 KB 主要是结果列表本身（10001 个 `Op`），这部分是必须的。

### 4.2 边界测试

`TrimmedEdges` 覆盖了改动在开头、改动在结尾、完全不同、完全相同、从空文件开始、前缀和后缀重叠，每种都断言完整的 diff 输出。

### 4.3 性质测试：不管怎么切，结果都要对

裁剪以后，diff 一定和原来**逐字相同**吗？不一定。在有很多重复行的情况下，同一对文件可能有好几种同样正确、同样短的 diff，裁剪可能让它选了另一种。

所以测试不比较"和原来是否相同"，而是检查**任何正确的 diff 都必须满足的性质**：

1. 取"没变 + 删除"的行，正好拼回旧文件
2. 取"没变 + 插入"的行，正好拼回新文件
3. "没变"的行数等于两个文件的 LCS 长度（diff 是最短的，没有多删多加）

```csharp
var random = new Random(14_1);
for (var round = 0; round < 2_000; round++)
{
    var a = RandomLines(random);   // 0～8 行，每行是 a、b、c 之一
    var b = RandomLines(random);
    var ops = LineDiff.Lines(a, b);

    Assert.Equal(a, ops.Where(o => o.Kind != Kind.Insert).Select(o => o.Text));
    Assert.Equal(b, ops.Where(o => o.Kind != Kind.Delete).Select(o => o.Text));
    Assert.Equal(LcsLength(a, b), ops.Count(o => o.Kind == Kind.Equal));
}
```

这叫**性质测试**（property-based testing）：不写具体的输入输出，而是随机生成大量输入，检查每个结果都满足某些性质。几个要点：

- **字母表很小**（只有 a、b、c），所以行经常重复。重复正是让裁剪和 LCS 出现歧义的原因，要专门制造这种情况。
- **固定随机种子**（`new Random(14_1)`），每次运行生成同样的数据，失败了能复现。
- **参考答案独立实现**：`LcsLength` 是测试里另写的，用滚动数组，没有复用 `LineDiff` 的代码。如果复用同一份代码，它错了，测试也会跟着"对"。

第 3.2 节的实验里，随机测试也撞上了那个边界 bug。手写的边界用例和随机测试互相补充。

.NET 有专门的性质测试库（FsCheck、CsCheck），能自动把失败的输入缩小到最简形式。这里需求简单，一个循环就够了。

## 5. 动手实验

**实验 1：重叠的边界。** 按 3.2 节，把后缀循环的条件改成 `suffix < a.Length && suffix < b.Length`，看哪些测试失败、错误是什么。做完改回来。

**实验 2：只裁前缀。** 把后缀裁剪去掉（`suffix` 固定为 0），内存测试还能通过吗？如果改动在文件**开头**（`b[0] = "changed"`），又会怎样？

**实验 3：性质测试能抓住什么。** 故意改坏 LCS：把回溯里的 `a[x] == b[y]` 改成 `false`（永远不认为两行相同），跑 `TrimmedDiffIsValidAndMinimal`。三条性质里哪一条失败了？为什么前两条还成立？做完改回来。

**实验 4（思考）：** 有没有一种修改，裁剪完全帮不上忙，LCS 表仍然很大？（提示：第一行和最后一行都改了。）真正的 diff 工具（如 git）用的是 Myers 算法，它的内存和"改动的多少"有关，而不是和文件长度有关，有兴趣可以查一查。

## 6. 自测题

**Q1.** 为什么首尾相同的行不需要进 LCS 表？

<details><summary>参考答案</summary>

从开头连续相同的行、从结尾连续相同的行，一定属于最长公共子序列，不需要计算就能确定它们是"没变的行"。只有中间不同的部分才需要 LCS 来判断哪些行删了、哪些行加了。改一行时，中间只有 1 行对 1 行，表从千万级格子缩小到几个格子。

</details>

**Q2.** 后缀循环为什么要限制 `suffix < a.Length - prefix`？

<details><summary>参考答案</summary>

防止后缀伸进已经算作前缀的部分。比如 `[a, a]` 和 `[a, a, a]`，前缀已经用掉了旧文件的两行，后缀不加限制会再用一遍，中间部分的长度变成负数，`AsSpan` 抛异常。完全相同的两个文件也会出这个问题。

</details>

**Q3.** `a.AsSpan(i, n)` 和 `a[i..(i + n)]` 有什么区别？

<details><summary>参考答案</summary>

`AsSpan` 得到原数组一段的视图，不复制元素，和 Go 的切片类似；范围索引 `a[i..j]` 会复制出一个新数组。`ReadOnlySpan` 是 ref struct，不能存进字段、不能跨 await。

</details>

**Q4.** 为什么性质测试不直接比较"优化前后的 diff 是否完全相同"？

<details><summary>参考答案</summary>

同一对文件可能有多种同样正确、同样短的 diff，尤其是有很多重复行时。裁剪可能选了另一种，这并不是错误。所以测试检查所有正确 diff 都必须满足的性质：能拼回旧文件、能拼回新文件、没变的行数等于 LCS 长度。

</details>

**Q5.** 性质测试里，为什么要用小字母表、固定随机种子、独立实现参考答案？

<details><summary>参考答案</summary>

小字母表让行经常重复，制造出最容易出错的歧义情况；固定种子让每次运行的数据相同，失败可以复现；参考答案独立实现，是为了不和被测代码犯同样的错，否则被测代码错了，参考答案也会跟着错，测试照样通过。

</details>

## 7. 掌握标准

- [ ] 能解释首尾裁剪为什么正确、为什么能省内存
- [ ] 能说出后缀循环的边界条件，以及漏掉它会怎样
- [ ] 知道 `Span` 和范围索引的区别
- [ ] 理解性质测试，能说出这次检查的三条性质
- [ ] 完成实验 1、3
- [ ] 自测题全部答对
