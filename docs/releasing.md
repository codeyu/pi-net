# 发布步骤

以 0.1.0 为例。发布到 NuGet 后，**同一个版本号不能再用，包也只能隐藏，不能删除**。

## 1. 准备

- `src/PiNet.Cli/PiNet.Cli.csproj` 里的 `Version` 是要发布的版本。
- `CHANGELOG.md` 里把“未发布”换成日期。
- `THIRD-PARTY-NOTICES.txt` 里的库和版本，与下面的命令一致：

```powershell
dotnet list src/PiNet.Cli package --include-transitive
```

提交并推送，等 [GitHub Actions](https://github.com/codeyu/pi-net/actions) 在三个系统上都通过。

## 2. 在新克隆的目录里测试和打包

不要用平时的目录：那里的 `bin` 可能留着旧版本的库，而且会被打进包里（见[第 58.1 篇](../articles/0058-1-prepare-release.md)）。

```powershell
git clone https://github.com/codeyu/pi-net.git ../pi-net-release
```

```powershell
cd ../pi-net-release
```

```powershell
dotnet test
```

```powershell
dotnet pack src/PiNet.Cli -c Release -p:ContinuousIntegrationBuild=true -o release
```

`ContinuousIntegrationBuild` 让程序文件里不留下本机的路径。

## 3. 安装试用

```powershell
dotnet tool install PiNet.Cli --version 0.1.0 --tool-path trial --add-source release
```

```powershell
./trial/pinet --version
```

再运行 `./trial/pinet`，问一个问题，让它执行一条命令。

## 4. 发布

在 [nuget.org](https://www.nuget.org/account/apikeys) 新建 key，权限只选 “Push new packages and package versions”，包名写 `PiNet.Cli`，有效期尽量短。

```powershell
dotnet nuget push release/PiNet.Cli.0.1.0.nupkg --source https://api.nuget.org/v3/index.json --api-key "<你的 NuGet key>"
```

命令会留在 PowerShell 的历史记录里，发布后可以删除这个 key。

## 5. 打标签

```powershell
git tag v0.1.0
```

```powershell
git push origin v0.1.0
```

几分钟后，在别的目录里确认可以安装：

```powershell
dotnet tool install --global PiNet.Cli
```
