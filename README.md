# CCCageWSL

P1 的 Windows 宿主原型使用 C# 和 .NET 10。默认启动报告业务出口不可用，宿主管理通道提供原型实例的状态查询。产品专用 WSL 2、可信 Linux 启动器和 Windows 宿主代理的设计见 [G0 评审](docs/evidence/P0-08/UNPRIVILEGED.md)。

## 构建、启动和测试

在 Windows x64 上用 PowerShell 7.4 或更高版本从仓库根目录执行。下载 `global.json` 固定的 .NET SDK `10.0.404` Windows x64 ZIP，用 `Get-FileHash -Algorithm SHA512` 校验，再解压到 `.artifacts/dotnet/`。该目录应直接包含 `dotnet.exe`。[微软下载页](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) · [发布元数据](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json)

```text
330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee
```

下列设置仅对当前 PowerShell 进程及其子进程生效。SDK 准备好后，还原、构建和测试可以离线完成。`NuGet.Config` 清空软件源，宿主和管理通道测试工程各自的 `packages.lock.json` 固定空 NuGet 依赖图。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repoRoot = (Get-Location).Path
$dotnet = Join-Path $repoRoot '.artifacts/dotnet/dotnet.exe'
$env:DOTNET_CLI_HOME = Join-Path $repoRoot '.artifacts/dotnet-cli'
$env:NUGET_PACKAGES = Join-Path $repoRoot '.artifacts/nuget/packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_SDK_VULNERABILITY_CHECK_DISABLE = 'true'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_NOLOGO = 'true'

& $dotnet --version
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode --disable-build-servers -m:1
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore --disable-build-servers -m:1
& $dotnet run --project .\src\CCCageWSL.Host -c Release --no-build -- status
& .\scripts\Test-Host.ps1 -Dotnet $dotnet
```

无参启动和 `status` 均以 `0` 退出。遇到不支持的命令或多余参数时输出用法并以 `2` 退出。测试入口先执行这四种调用，再启动独立的 Windows 宿主进程，验证实际命名管道上的身份、调用范围及参数限制。

## Windows 宿主管理通道

在获准的 Windows 登录会话中运行以下命令。宿主在标准输出发布本次启动的 `pipeName` 和 `instanceId`。按 Ctrl+C 结束该宿主。

```powershell
& $dotnet run --project .\src\CCCageWSL.Host -c Release --no-build -- serve-management
```

客户端连接 `\\.\pipe\<pipeName>`，使用 `PipeAccessRights.ReadWrite`、`TokenImpersonationLevel.Identification` 和消息模式。每次连接发送一条 UTF-8 JSON 消息，最多 256 字节，收到回复后关闭连接。连接限时 5 秒。请求只包含 `operation` 和 `instanceId` 两个字符串字段，实例 ID 取自宿主发布的 GUID。

```json
{"operation":"status","instanceId":"<instanceId>"}
```

管道 ACL 仅授予宿主的 Windows 登录 SID 读写权限，并拒绝 `NETWORK`。读取请求后，服务端从同一管道的 Windows 客户端令牌核对用户 SID 和登录 SID。凭据和权限不取自请求内容。[命名管道访问控制](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipes) · [客户端令牌](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-impersonatenamedpipeclient)

本实例的 `status` 返回 `{"status":"offline"}`。身份无法验证、操作未获准或实例不匹配时返回 `{"error":"forbidden"}`，非法消息或参数返回 `{"error":"invalid_request"}`。Windows ACL 也可以在连接时直接拒绝访问。实际产品发行版绑定和普通 Linux 用户的通道验证由后续 P1 任务完成。[P1 任务表](docs/TASKS.md#p1-出口隔离原型)

## WSL 2 测试发行版

在当前获准的 Windows 用户会话中，从仓库根目录执行。将 Alpine 3.24.4 x86-64 最小根文件系统的发行件 `alpine-minirootfs-3.24.4-x86_64.tar.gz` 放入 `.artifacts/P1-03/`。准备命令会核验固定的 SHA-256。[Alpine 发布目录](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/x86_64/) · [SHA-256](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/x86_64/alpine-minirootfs-3.24.4-x86_64.tar.gz.sha256)

```powershell
$hostAssembly = Join-Path $repoRoot 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
& $dotnet $hostAssembly test-wsl prepare
& $dotnet $hostAssembly test-wsl provision
& $dotnet $hostAssembly test-wsl verify
wsl.exe --list --verbose
```

`prepare` 离线生成带专用 Linux 测试身份和资源标记的导入归档。`provision` 在现有默认发行版可见时导入一个全新命名的 WSL 2 夹具，并核对默认项、已注册对象和运行状态。`verify` 复核同一用户的产品记录、WSL 注册 GUID、磁盘文件标识及停止状态。再次执行 `provision` 会对已登记的同一对象执行复核。遇到同名未确认对象、归属不匹配或运行状态未知时，命令返回失败。[WSL 导入命令](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#import-a-distribution)

本机记录 `.runtime/P1-03/resource.json` 和磁盘 `.runtime/P1-03/distro/ext4.vhdx` 保存在受保护的项目目录。镜像内的 `cccage-load` 使用 UID 和 GID `20001`，密码锁定。测试发行版保留在 `Stopped` 状态。P1-04 接续验证启动时的实际用户、隔离及定向启停。[P1-03 验收证据](docs/evidence/P1-03/README.md)

## 原型运行依赖

宿主工程使用 SDK 自带的 .NET Runtime `10.0.15`。为后续 P1 任务选定以下上游发布件，接入产品测试资源时核对文件摘要和有效版本。

| 组件 | 固定发布件 | 发布件 SHA-256 | 来源 |
| --- | --- | --- | --- |
| Linux 隔离运行时 | runc `1.5.3` 的 `runc.amd64`，静态链接 libseccomp `2.6.1` | `50dcc0b257d724fe07f3852c2dda52340223f038227c7572644eec870741223e` | [上游版本](https://github.com/opencontainers/runc/releases/tag/v1.5.3) · [发布件](https://github.com/opencontainers/runc/releases/expanded_assets/v1.5.3) |
| Windows 代理核心 | Mihomo `1.19.34` 的 `mihomo-windows-amd64-v1-v1.19.34.zip` | `703e325bfeee582f874b06d054eaae55ab7c194645d1835411685aafa85da5ea` | [发布件](https://github.com/MetaCubeX/mihomo/releases/expanded_assets/v1.19.34) |
