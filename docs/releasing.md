# 发布步骤

每次同时发布两个包，版本号相同：命令行工具 `PiNet.Cli`，和 SDK `PiNet`（`src/PiNet.Sdk`）。

推送 `v0.1.0-beta.1` 这样的标签后，[release.yml](../.github/workflows/release.yml) 会测试、打包，发布到 NuGet，然后在 GitHub 上创建 Release。

发布后，**同一个版本号不能再用，包也只能隐藏，不能删除**。

## 只做一次的设置

### 1. 把仓库改成公开

NuGet 页面上的链接都指向这个仓库。私有时，别人打开是 404。

### 2. 在 nuget.org 登记工作流

登录后点用户名 → **Trusted Publishing** → 新建：

| 项目 | 填写 |
|------|------|
| Repository Owner | `codeyu` |
| Repository | `pi-net` |
| Workflow File | `release.yml` |
| Environment | `release` |

这样不需要创建和保存 API key：工作流向 NuGet 证明自己的身份，得到一个 1 小时有效的临时 key。

### 3. 在 GitHub 建立环境

**Settings → Environments** 新建 `release`：

- **Required reviewers** 选你自己，然后点 **Save protection rules**，不点就没有效果。发布前会停下来等你同意。
- **Environment secrets** 添加 `NUGET_USER`，值是 nuget.org 的用户名，不是邮箱。

> 不设 Required reviewers 时，推送标签后会直接发布，中途不会询问。

## 每次发布

### 1. 准备

- `src/Directory.Build.props` 里的 `Version` 是要发布的版本。带 `-beta.1` 的是预览版，只有写了 `--prerelease` 的人才会安装到；顺序是 `0.1.0-beta.1` → `0.1.0-beta.2` → `0.1.0`。
- `README.md` 里的“当前版本”。发布正式版时，去掉两个 README 里的 `--prerelease`。
- `CHANGELOG.md` 里的标题写上日期，例如 `## 0.1.0-beta.1（2026-12-24）`。
- `THIRD-PARTY-NOTICES.txt` 里的库和版本，与下面的命令一致：

```powershell
dotnet list src/PiNet.Cli package --include-transitive
```

提交并推送，等 [CI](https://github.com/codeyu/pi-net/actions) 在三个系统上都通过。发布时只在 Linux 上再测试一次。

### 2. 打标签

```powershell
git tag v0.1.0-beta.1
```

```powershell
git push origin v0.1.0-beta.1
```

工作流会先检查：标签和 `Version` 一致，`CHANGELOG.md` 有这个版本和日期，测试通过，打好的两个包能安装和使用。任何一项不对，都不会发布。

### 3. 试用，然后同意

工作流停在 `publish` 时，在运行页面下载 `package`，解压出 `.nupkg` 放进 `release` 目录，安装试用：

```powershell
dotnet tool install PiNet.Cli --version 0.1.0-beta.1 --tool-path trial --add-source release
```

运行 `./trial/pinet`，问一个问题，让它执行一条命令。没有问题再点 **Review deployments → Approve**。

### 4. 确认

几分钟后：

```powershell
dotnet tool install --global PiNet.Cli --prerelease
```

[Releases](https://github.com/codeyu/pi-net/releases) 页面上会出现这个版本，说明取自 `CHANGELOG.md`；版本号里有 `-` 的标成预览版。说明里的链接要写完整的地址，相对路径在那里打不开。

## 出错时

**`publish` 之前失败**：还没有发布任何东西。修好并推送后，删除标签，再打一次：

```powershell
git push --delete origin v0.1.0-beta.1
```

```powershell
git tag -d v0.1.0-beta.1
```

**只有 `announce` 失败**：包已经发布，不要删除标签。在运行页面点 **Re-run failed jobs**，或者在 Releases 页面用这个标签手动创建。

**已经发布才发现问题**：在 nuget.org 上隐藏（unlist）这个版本的两个包，修好后发布下一个版本，例如 0.1.0-beta.2。

## 在本机打包

不要用平时的目录：那里的 `bin` 可能留着旧版本的库，而且会被打进包里（见[第 58.1 篇](../articles/0058-1-prepare-release.md)）。先克隆到新目录，再运行：

```powershell
dotnet pack src/PiNet.Cli -c Release -p:ContinuousIntegrationBuild=true -o release
```
