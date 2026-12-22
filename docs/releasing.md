# 发布步骤

推送 `v0.1.0` 这样的标签后，[release.yml](../.github/workflows/release.yml) 会测试、打包，并发布到 NuGet。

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

- **Required reviewers** 选你自己。发布前会停下来等你同意。
- **Environment secrets** 添加 `NUGET_USER`，值是 nuget.org 的用户名，不是邮箱。

> 不设 Required reviewers 时，推送标签后会直接发布，中途不会询问。

## 每次发布

### 1. 准备

- `src/PiNet.Cli/PiNet.Cli.csproj` 里的 `Version` 是要发布的版本。
- `CHANGELOG.md` 里的标题写上日期，例如 `## 0.1.0（2026-12-31）`。
- `THIRD-PARTY-NOTICES.txt` 里的库和版本，与下面的命令一致：

```powershell
dotnet list src/PiNet.Cli package --include-transitive
```

提交并推送，等 [CI](https://github.com/codeyu/pi-net/actions) 在三个系统上都通过。发布时只在 Linux 上再测试一次。

### 2. 打标签

```powershell
git tag v0.1.0
```

```powershell
git push origin v0.1.0
```

工作流会先检查：标签和 `Version` 一致，`CHANGELOG.md` 有这个版本和日期，测试通过，打好的包能安装和启动。任何一项不对，都不会发布。

### 3. 试用，然后同意

工作流停在 `publish` 时，在运行页面下载 `package`，解压出 `.nupkg` 放进 `release` 目录，安装试用：

```powershell
dotnet tool install PiNet.Cli --version 0.1.0 --tool-path trial --add-source release
```

运行 `./trial/pinet`，问一个问题，让它执行一条命令。没有问题再点 **Review deployments → Approve**。

### 4. 确认

几分钟后：

```powershell
dotnet tool install --global PiNet.Cli
```

## 出错时

**`publish` 之前失败**：还没有发布任何东西。修好并推送后，删除标签，再打一次：

```powershell
git push --delete origin v0.1.0
```

```powershell
git tag -d v0.1.0
```

**已经发布才发现问题**：在 nuget.org 上隐藏（unlist）这个版本，修好后发布 0.1.1。

## 在本机打包

不要用平时的目录：那里的 `bin` 可能留着旧版本的库，而且会被打进包里（见[第 58.1 篇](../articles/0058-1-prepare-release.md)）。先克隆到新目录，再运行：

```powershell
dotnet pack src/PiNet.Cli -c Release -p:ContinuousIntegrationBuild=true -o release
```
