# CCCageWSL

P1 的 Windows 宿主原型使用 C# 和 .NET 10。默认启动报告业务出口不可用，宿主管理通道提供原型实例的状态查询。产品专用 WSL 2、可信 Linux 启动器和 Windows 宿主代理的设计见 [G0 评审](docs/evidence/P0-08/UNPRIVILEGED.md)。

## 快速启动工作台

完成下方的 Release 构建后，双击仓库根目录的 `Start-CCCageWSL.cmd`。它会在后台启动管理宿主并打开 WPF 面板。若宿主由快速启动入口创建且仍在运行，再次双击会打开连接到同一宿主的面板。通过手动方式启动的宿主请继续使用其输出的连接信息。

在面板点「启动」以运行已登记的产品 WSL 环境。环境初始离线，应用手选节点并通过验证后才会上线。关窗后宿主和终端任务仍可继续。要结束受管任务并保留资料，在面板点「停止」。

## 构建、启动和测试

在 Windows x64 上用 PowerShell 7.4 或更高版本从仓库根目录执行。下载 `global.json` 固定的 .NET SDK `10.0.404` Windows x64 ZIP，用 `Get-FileHash -Algorithm SHA512` 校验，再解压到 `.artifacts/dotnet/`。该目录应直接包含 `dotnet.exe`。[微软下载页](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) · [发布元数据](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json)

```text
330ddd2665b43cd2e428216a0d8ea1ac7bb19b5434fdc530e62010dc3b52823a620bf95489d628e1ed6f5122401793ee4887cca4a019122361a1231497f632ee
```

将固定版本的 `YamlDotNet.18.1.0.nupkg` 放入 `.artifacts/nuget/feed/`。`NuGet.Config` 只启用该项目内的离线源，并只映射 `YamlDotNet`。SDK 和发布件就绪后，还原、构建和测试都可以离线完成。下列设置仅对当前 PowerShell 进程及其子进程生效。[NuGet 官方发布件](https://www.nuget.org/packages/YamlDotNet/18.1.0)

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
$env:NUGET_CERT_REVOCATION_MODE = 'offline'

$yamlPackage = Join-Path $repoRoot '.artifacts/nuget/feed/YamlDotNet.18.1.0.nupkg'
$yamlSha512 = 'B9EC6E231B7B90819A5A5A7E2A3E554ED10012205F9712E890B69FA57F570D029BDA369375D8A894B9476C571766B985C5EEAF6B474BAE9BB9D47B594274ABCE'
if ((Get-FileHash -LiteralPath $yamlPackage -Algorithm SHA512).Hash -ine $yamlSha512) {
    throw 'The YamlDotNet package does not match the pinned SHA-512.'
}
& $dotnet nuget verify $yamlPackage --all
& $dotnet --version
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode --disable-build-servers -m:1
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore --disable-build-servers -m:1
& $dotnet run --project .\src\CCCageWSL.Host -c Release --no-build -- status
& .\scripts\Test-Host.ps1 -Dotnet $dotnet
```

无参启动和 `status` 均以 `0` 退出。遇到不支持的命令或多余参数时输出用法并以 `2` 退出。测试入口先执行这四种调用，再启动独立的 Windows 宿主进程，验证实际命名管道上的身份、调用范围及参数限制。

## Windows 宿主管理通道

在获准的 Windows 登录会话中运行以下命令。宿主在标准输出发布本次启动的 `pipeName`、`instanceId` 和 `processId`。按 Ctrl+C 结束该宿主。

```powershell
& $dotnet run --project .\src\CCCageWSL.Host -c Release --no-build -- serve-management
```

客户端连接 `\\.\pipe\<pipeName>`，使用 `PipeAccessRights.ReadWrite`、`TokenImpersonationLevel.Identification` 和消息模式。每次连接发送一条 UTF-8 JSON 消息，最多 256 字节，收到回复后关闭连接。连接限时 5 秒。请求只包含 `operation` 和 `instanceId` 两个字符串字段，实例 ID 取自宿主发布的 GUID。

```json
{"operation":"status","instanceId":"<instanceId>"}
```

管道 ACL 仅授予宿主的 Windows 登录 SID 读写权限，并拒绝 `NETWORK`。读取请求后，服务端从同一管道的 Windows 客户端令牌核对用户 SID 和登录 SID。凭据和权限不取自请求内容。[命名管道访问控制](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipes) · [客户端令牌](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-impersonatenamedpipeclient)

本实例的 `status` 返回 `{"status":"offline"}`。身份无法验证、操作未获准或实例不匹配时返回 `{"error":"forbidden"}`，非法消息或参数返回 `{"error":"invalid_request"}`。Windows ACL 也可以在连接时直接拒绝访问。实际产品发行版绑定和普通 Linux 用户的通道验证由后续 P1 任务完成。[P1 任务表](docs/TASKS.md#p1-出口隔离原型)

### 打开 WPF 控制面板

保持上面的宿主管理进程运行。在同一 Windows 登录会话的另一 PowerShell 中进入仓库根目录，将该进程输出的整行 JSON 粘贴到 `$endpoint`。

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
$endpoint = '<宿主管理进程输出的 JSON>' | ConvertFrom-Json
$env:DOTNET_ROOT_X64 = Split-Path -Parent $dotnet
$panel = '.\src\CCCageWSL.Workbench\bin\Release\net10.0-windows\CCCageWSL.Workbench.exe'
& $panel $endpoint.pipeName $endpoint.instanceId $endpoint.processId
```

面板通过 `workbench-status` 读取环境、网络、手选节点、终端和操作状态。没有可核验的宿主连接时状态显示为未知。关闭面板会退出该窗口。保持管理宿主运行，用同一宿主发布的连接信息重开面板即可查看当前状态。[P3-02 状态显示验收](docs/evidence/P3-02/README.md) · [P3-09 关窗与重连](docs/evidence/P3-09/README.md)

启动、停止和恢复由同一个宿主管理进程执行，目标为当前仓库已登记的产品测试发行版。面板分别显示宿主受理和最终结果。重复操作会返回当前结果，重叠请求会收到忙碌。停止只处理该产品资源，保留已保存的项目与配置。恢复使用新代次重新检查隔离，当前生命周期入口保持业务出口离线，代理节点应用见 P3-05。可在交互式 Windows 会话运行 `Test-Workbench.ps1 -Lifecycle` 复现。[P3-03 验收与复现](docs/evidence/P3-03/README.md)

### 导入订阅与应用节点

准备固定版 Mihomo 与产品测试发行版，运行 `.\scripts\Build-WslFixture.ps1 -WorkbenchProxy` 后构建 Release。打开面板，在「订阅与节点」输入完整的 HTTPS 订阅地址并点击「导入」。宿主将地址保存在当前管理会话中，「更新」会重新读取同一地址。节点清单显示校验通过的订阅序号和协议，重新打开管理宿主后需重新导入。

启动受管环境后，从清单手动选择一项并点击「应用节点」。面板先进入验证中，宿主确认所选代理的业务与 DNS 均可用后显示在线。导入、更新或应用失败时会关闭业务出口。成功更新只生成待应用清单，应用前需重新手选。一轮本机验收可运行 `Test-Workbench.ps1 -Proxy`，使用本地的合成 HTTPS 订阅与代理端点。[P3-05 验收与复现](docs/evidence/P3-05/README.md)

### 打开受管终端

准备本机测试发行版和固定版本的构建工具，然后在仓库根目录运行 `.\scripts\Build-WslFixture.ps1 -Terminal`。启动面板和受管环境，等面板显示「运行中」后点击「终端」。宿主同时只接纳一个终端会话及一个窗口，命令在受管 Linux PTY 中以普通用户运行。独立控制台标题为「CCCageWSL 受管终端」，支持调整窗口大小、Ctrl+C 和 `exit`。[P3-04 本机验收与复现](docs/evidence/P3-04/README.md)

关闭终端窗口后，可信宿主继续持有 PTY，正在运行的任务可以继续。重新打开面板后点击「接回终端」，可接入原会话并查看近期输出。Linux 会话退出后，面板显示宿主报告的退出状态。点击「停止」会结束产品任务，释放终端会话及其私有临时目录，并保留已保存的项目和配置。[P3-09 验收与复现](docs/evidence/P3-09/README.md)

### 选择项目与授权目录

从仓库根目录运行 `.\scripts\Build-WslFixture.ps1 -Terminal -SharedDirectory` 并构建 Release。停止环境，在面板点击「项目」。Linux 持久项目使用小写字母、数字和连字符组成的项目 ID。创建或选择已有项目后，启动环境并打开终端，即可进入专用磁盘上的 `/project`。

Windows 项目使用本地 NTFS 原目录。在「项目」中选择目录和访问模式，再点击「授权并选择主目录」。终端从 `/share/files/main` 进入。只读允许查看，读写可创建、修改、重命名和删除授权范围内的原文件。附加目录逐个确认，挂载位置显示在授权表中。运行中可以追加或撤销附加目录，撤销也会结束旧文件句柄的访问。再次启动时宿主核对目录对象和 Windows 权限。切换主项目需先停止环境。[P3-06 本机验收与复现](docs/evidence/P3-06/README.md)

### 打开隔离浏览器

在产品测试发行版停止时准备 Firefox 与 TigerVNC。先构建 Release，再运行以下命令。`-FetchPackages` 由 Windows 下载锁定包到本机缓存。依赖已备齐时可以省略该参数。准备程序复核包摘要，并在产品发行版内离线安装签名包。

```powershell
.\scripts\Build-WslFixture.ps1 -Browser -WorkbenchProxy
.\scripts\Initialize-WorkbenchBrowser.ps1 -Dotnet $dotnet -FetchPackages
```

启动受管环境后点击「隔离浏览器」。窗口接收该代次的私有 Firefox 画面，地址栏输入和浏览器资料留在 Linux。外部业务和 DNS 使用面板中已验证的手选节点。要预览开发服务，请在受管终端启动服务，并在隔离浏览器中输入对应的 `http://127.0.0.1:<端口>/`。关闭浏览器窗口会退出该会话并保留独立资料。[P3-07 验收与复现](docs/evidence/P3-07/README.md)

### 安装和登录 Claude Code

首次使用时，先停止受管环境并构建 Release，再从仓库根目录执行以下命令。已备齐固定发布件时可省略 `-FetchPackages`。准备程序只在登记的产品发行版内安装 CLI 和运行依赖。

```powershell
.\scripts\Build-WslFixture.ps1 -Claude -WorkbenchProxy
.\scripts\Initialize-WorkbenchClaude.ps1 -Dotnet $dotnet -FetchPackages
```

启动受管环境，手选节点并等待面板显示「在线」。打开「隔离浏览器」和「终端」，在受管终端运行 `claude auth login --claudeai`。CLI 会把授权页交给隔离 Firefox，由你在那里完成订阅登录。登录后可在同一终端运行 `claude auth status` 查看状态，或者运行 `claude` 开始会话。CLI 登录资料保存在受管 Linux 内的独立目录。P3-08 已通过本机夹具验收，本轮按用户决定跳过真实订阅登录。[P3-08 验收与复现](docs/evidence/P3-08/README.md) · [Claude Code CLI 参考](https://code.claude.com/docs/en/cli-reference)

### 关窗、停止与数据保留

| 操作 | 对任务和资料的影响 |
| --- | --- |
| 关闭面板或终端窗口 | 终端内的任务和 PTY 继续运行。重开面板后可查看宿主状态并接回原终端。 |
| 关闭隔离浏览器窗口 | 退出本次 Firefox 和私有显示会话，保留隔离浏览器资料。 |
| 停止环境 | 结束当前产品任务，释放终端、浏览器和共享会话。保留已保存的 Linux 项目、Windows 原文件、项目与目录授权配置、Claude 登录资料和浏览器资料。 |
| 再次启动或故障恢复 | 启动新的受管代次，重新核验 Windows 目录对象及当前权限。业务出口等待手选节点通过业务和 DNS 验证。 |
| 重置 | 清空明确选定的配置或资料范围，需要单独确认。 |
| 删除 | 移除明确选定的产品资源，需要单独确认。Windows 共享原目录由用户自行管理。 |

当前面板提供定向启停和故障恢复。重置和产品数据删除由独立的交付流程处理。使用 Windows 目录读写授权时，终端内的文件删除会直接作用于授权范围内的原文件。可运行 `Test-Workbench.ps1 -Persistence` 用合成资料验证正常停止和重启。[P3-10 验收与复现](docs/evidence/P3-10/README.md) · [安装与卸载任务](docs/TASKS.md#p4-性能与个人交付)

### 查看本地诊断和导出 JSON

在控制面板点击「本地诊断」，查看可信宿主的状态快照、组件版本与最近 64 条记录。记录包含启停和恢复结果，以及订阅、节点应用和产品会话或出口故障的原因。面板关闭期间宿主仍能记录出口故障，再打开面板后可以刷新查看。本次管理宿主结束时，其内存中的历史随之释放。

点击「导出 JSON」并选择本地文件保存当前快照。报告只包含固定格式的版本、时间、状态、操作结果和错误码。订阅地址、代理节点详情、Claude 登录资料、项目路径和原始日志都在报告字段之外。[P3-11 验收与复现](docs/evidence/P3-11/README.md)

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

本机记录 `.runtime/P1-03/resource.json` 和磁盘 `.runtime/P1-03/distro/ext4.vhdx` 保存在受保护的项目目录。镜像内的 `cccage-load` 使用 UID 和 GID `20001`，密码锁定。使用下节的守卫入口启动测试负载。[P1-03 验收证据](docs/evidence/P1-03/README.md)

## 离线启动与定向停止

在已拥有 P1-03 发行版的 Windows 用户会话中构建宿主。将 `runc.amd64` 与 `zig-x86_64-windows-0.15.2.zip` 放入 `.artifacts/P1-04/`。构建脚本校验 Zig 发布件并交叉编译两个项目测试程序。宿主在启动前校验 runc 发布件，通过非 TTY 标准输入传送测试包。[runc 1.5.3](https://github.com/opencontainers/runc/releases/expanded_assets/v1.5.3) · [Zig 版本和校验值](https://ziglang.org/download/index.json)

```powershell
& .\scripts\Build-WslFixture.ps1
& .\scripts\Test-WslLifecycle.ps1 -Dotnet $dotnet
```

`test-wsl start` 以本机登记为目标，在私有命名空间内先运行守卫。守卫核对非 root 身份、空能力集、`NoNewPrivs`、路由、挂载、描述符和套接字限制。通过后仅执行固定的合成负载和子进程，宿主报告 `RunningOffline`。`test-wsl stop` 复核 Windows 登记及活跃代次，清理产品 cgroup 后定向停止该发行版。测试脚本运行两次启停，覆盖四类守卫拒绝和错误代次。[P1-04 验收证据](docs/evidence/P1-04/README.md)

## 默认离线验收

在已登记 P1-03 发行版且构建好 Release 宿主后，生成两份网络测试程序并执行验收。

```powershell
.\scripts\Build-WslFixture.ps1 -Offline
.\scripts\Test-WslOffline.ps1 -Dotnet $dotnet
```

脚本登记或复用独立的项目 WSL 2 对照。受管负载和子进程对其回环测试端点探测 IPv4、IPv6 的 TCP/UDP 业务和 DNS，脚本同时核对独立 WSL 的已有连接、新连接、DNS 和运行状态。验收覆盖产品冷启动、重启、停止和隔离准备失败，完成后两份项目发行版均保持停止。[P1-05 验收证据](docs/evidence/P1-05/README.md)

## 代理节点导入

Windows 宿主从本地文件或已取得的订阅 YAML 正文读取顶层 `proxies` 列表。支持独立的 Shadowsocks AEAD（`ss`）、启用证书校验的 Trojan/TCP（`trojan`）和使用 TCP 或 XHTTP 的 VLESS（`vless`）。两条入口共用验证逻辑，成功预览只显示导入数量、协议与跳过项。规则、DNS、控制接口、代理组和资源提供器留在原始输入中。[P1-06 验收证据](docs/evidence/P1-06/README.md)

VLESS 节点必填 `name`、`type: vless`、`server`、`port` 和 `uuid`，省略 `network` 时使用 TCP。启用 TLS 时使用 `tls: true`，可用 `servername` 指定证书验证域名。REALITY 还需设置 `servername`、`client-fingerprint` 和 `reality-opts.public-key`，可选 `reality-opts.short-id`。使用 Vision 时设置 `flow: xtls-rprx-vision` 并启用 TLS。允许布尔 `udp`，可选 `packet-encoding: xudp` 或 `packetaddr`。`encryption` 字段可省略或使用空字符串、`none`。

使用 `network: xhttp` 时，`xhttp-opts` 接受 `path`、`host` 和 `mode`。`path` 使用以 `/` 开头的路径，默认为 `/`。`host` 可填写 HTTP 主机名或 IP，`mode` 可选 `auto`（默认）、`stream-one`、`stream-up` 或 `packet-up`。固定版 Mihomo 使用 HTTP/2，上传和下载都连接同一手选节点经核验的 IP 和端口。独立下载设置和自定义请求头会被拒绝。[合成 VLESS YAML 示例](fixtures/p1-06/vless.yaml) · [XHTTP 验收](docs/evidence/P3-05/XHTTP.md)

```powershell
$hostAssembly = Join-Path $repoRoot 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
& $dotnet $hostAssembly import-proxy-nodes file .\fixtures\p1-06\local.yaml
Get-Content -Raw -LiteralPath .\fixtures\p1-06\subscription.yaml |
    & $dotnet $hostAssembly import-proxy-nodes subscription
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
```

混合列表中不受支持的协议会报告跳过的位置。空列表、无可用节点、重复键、无效参数或受支持节点的链式引用会使本次导入失败。错误位于标准错误流，退出码为 `1`，并在可定位时给出 YAML 行列、节点序号和字段。导入结果供受控运行配置生成器使用。HTTPS 订阅获取由 P1-09 实现。[P1 任务表](docs/TASKS.md#p1-出口隔离原型)

## Mihomo 运行配置验收

将已锁定的 `mihomo-windows-amd64-v1-v1.19.34.zip` 放入 `.artifacts/P1-07/`。构建 Release 后运行以下脚本。脚本核对归档和可执行文件摘要，使用合成节点生成配置，并通过标准输入提交给固定版 Mihomo 的 `-t` 检查入口。[Mihomo 发布件](https://github.com/MetaCubeX/mihomo/releases/expanded_assets/v1.19.34) · [P1-07 验收证据](docs/evidence/P1-07/README.md)

```powershell
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
```

宿主生成器接收当前清单中手选的节点、经宿主核实的 IP 及端口和产品 DNS 设置。生成结果在内存中绑定该节点，包含自身的规则、DNS 路径及带独立凭据的 Windows 回环接口。空清单、选择失效或配置生成失败会返回错误。生成和语法检查通过后，可运行 Windows 核心验收。[P1 任务表](docs/TASKS.md#p1-出口隔离原型)

## Windows 宿主核心验收

在登记的 Windows 用户会话构建 Release 后，使用 P1-07 固定发布件运行以下脚本。测试在 Windows 回环启动两份合成 Shadowsocks 对照和受管 Mihomo，只连接项目自己的回显端点。每个子进程使用 `.runtime/P1-08/` 下独立的受保护工作目录。[P1-08 验收证据](docs/evidence/P1-08/README.md)

```powershell
.\scripts\Test-MihomoRuntime.ps1 -Dotnet $dotnet
```

授信组件通过 `MihomoCore.ApplyAsync` 应用显式选择。宿主先撤销并停止旧核心，再将生成的完整配置通过私有标准输入交给固定版核心，并核实进程、两个回环监听及实际载入的路由。验证失败时回收候选，业务入口保持离线。`StopAsync` 只停止本实例持有的进程。真实受管负载的数据通道和业务授权由后续任务接入。[P1 任务表](docs/TASKS.md#p1-出口隔离原型)

## Windows 宿主引导联网验收

授信组件通过 `BootstrapNetwork` 获取用户明确批准的 HTTPS 订阅，并为当前手选节点核验 IP 和端口。重定向需要重新授权。宿主会拒绝受保护地址和不可核实的 Windows 路由。订阅 YAML 交给现有节点导入器，手选节点的核验结果可交给运行配置生成器。[P1-09 验收证据](docs/evidence/P1-09/README.md)

在 Windows 用户会话构建 Release 后运行测试。HTTPS 端点仅使用回环及测试证书，DNS 结果和路由变化由项目夹具提供。

```powershell
.\scripts\Test-BootstrapNetwork.ps1 -Dotnet $dotnet
```

## 受管 WSL 业务通道验收

Windows 通过产品发行版的非 TTY 标准流与可信 Linux 转发器传输业务。普通负载可在私有命名空间使用 `127.0.0.1:1080` 的 SOCKS5 入口。网关核验发行版、启动代次、通道和目标，连接固定版 Mihomo 的手选节点。P1-10 基线验收覆盖 IP 字面量 TCP。[P1-10 验收证据](docs/evidence/P1-10/README.md)

构建 Release、核对 P1-07 固定核心并确认两份已登记项目 WSL 均为停止状态后运行。夹具只定向启停项目发行版，Windows 端点只使用项目回环。

```powershell
.\scripts\Build-WslFixture.ps1 -Business
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet
```

## 受管 WSL 业务 DNS 验收

普通 DNS 使用私有回环 `127.0.0.1:53` 的 UDP/TCP。SOCKS5 域名目标和普通查询都通过当前手选节点访问固定 DoH 端点。网关校验 A、AAAA 所含地址，解析失败或命中受保护地址时拒绝请求。域名连接使用核验后的字面 IP。[P1-11 验收证据](docs/evidence/P1-11/README.md)

沿用业务通道验收的已登记项目 WSL 和固定核心。合成 DoH 与备用对照均在 Windows 回环运行。

```powershell
.\scripts\Build-WslFixture.ps1 -BusinessDns
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Dns
```

## 联网许可验收

实例、非 TTY 通道、手选节点、加载的配置版本和业务 DNS 全部核验后才开启私有业务入口。可信控制侧续期，宿主监督器在配置变更、核心退出、断线、控制超时或状态未知时撤销许可并关闭现有连接和在途 DNS。恢复重新核验原手选节点。[P1-12 验收证据](docs/evidence/P1-12/README.md)

构建 Release 后使用已登记且停止的项目 WSL 与已核验的固定版 Mihomo。测试会同时持有合成 TCP 连接和 DoH 查询，逐项触发撤销。

```powershell
.\scripts\Build-WslFixture.ps1 -Permit
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Permit
```

## Linux 持久项目与归档传输

产品使用已登记的专用 WSL 2 `ext4.vhdx`。启动时核验注册、宿主磁盘文件标识和 Linux 项目目录，将所选目录以可写方式挂载到受管普通负载的 `/project`，并以该目录作为工作目录。定向停止释放挂载并保留磁盘。[P2-01 验收证据](docs/evidence/P2-01/README.md)

在仓库根目录使用已构建的 Release 宿主和已登记的产品测试发行版。以下命令中的归档变量分别指向 Windows 上明确选定的输入文件和一个尚不存在的输出文件。

```powershell
& $dotnet $hostAssembly test-wsl project create empty-demo
& $dotnet $hostAssembly test-wsl project import imported-demo $selectedImportTar
& $dotnet $hostAssembly test-wsl project start imported-demo
& $dotnet $hostAssembly test-wsl stop
& $dotnet $hostAssembly test-wsl project export imported-demo $selectedNewExportTar
```

创建和导入均要求新项目 ID。导入导出在项目发行版停止时执行，每次只处理指定项目和一个本地 `.tar` 文件。已有目标、链接和越界路径会被拒绝。原型支持最多 32 MiB、4096 个条目的未压缩 tar，可传输普通文件与目录及文件的所有者执行位。项目 ID 使用小写字母、数字与连字符。

真实普通用户验收使用两个已登记且停止的项目发行版，以及脚本生成的合成归档。测试文件保留以供复核。

```powershell
.\scripts\Build-WslFixture.ps1 -ProjectStorage
.\scripts\Test-WslProjectStorage.ps1 -Dotnet $dotnet
```

## Windows 逐目录授权验收

Windows 宿主通过 `DirectoryGrants.AuthorizeAsync` 为明确选定的本地 NTFS 目录登记只读或读写授权，通过 `RevokeAsync` 撤销指定授权。受管负载通过私有文件通道提交授权 ID、相对文件路径和读写请求。宿主每次核对授权版本、目录对象和实际 Windows ACL，并在回复前关闭原文件句柄。[P2-02 验收证据](docs/evidence/P2-02/README.md)

在已构建 Release、两份已登记的项目测试发行版均已停止时运行。脚本生成合成主目录、附加目录和模拟个人目录，并在同一启动代次里验证授予和撤销。

```powershell
.\scripts\Build-WslFixture.ps1 -DirectoryAuthorization
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet
```

## Windows 原目录实时共享

受管环境的 `/share/files` 映射一个已授权的本地 NTFS 原目录。普通程序可枚举已有目录并创建、读取、修改、重命名和删除普通文件。改名目标须为同一授权根内的新名称。Linux 读取直接访问 Windows 原文件，Windows 保存后下一次读取可看到当前内容。Linux 文件操作的错误返回对应的 `errno`，宿主可区分范围、授权、Windows ACL、名称冲突和文件 I/O。[P2-03 验收证据](docs/evidence/P2-03/README.md)

打开 `/share/changes` 后可用 `poll` 等待已授权根目录的直接子项事件，再通过 `read` 读取包含事件类型及相对名称的 UTF-8 记录。队列溢出会报告 `overflow`，调用方可重新枚举。`/share/files` 和 `/share/changes` 都随定向停止释放。

在已构建 Release、两份项目测试发行版均已停止时运行。脚本分别从 Windows 和实际受管父子进程修改合成原文件并核对通知。

```powershell
.\scripts\Build-WslFixture.ps1 -SharedDirectory
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet -SharedDirectory
```

## 原型运行依赖

宿主工程使用 SDK 自带的 .NET Runtime `10.0.15`。为后续 P1 任务选定以下上游发布件，接入产品测试资源时核对文件摘要和有效版本。

| 组件 | 固定发布件 | 发布件 SHA-256 | 来源 |
| --- | --- | --- | --- |
| Linux 隔离运行时 | runc `1.5.3` 的 `runc.amd64`，静态链接 libseccomp `2.6.1` | `50dcc0b257d724fe07f3852c2dda52340223f038227c7572644eec870741223e` | [上游版本](https://github.com/opencontainers/runc/releases/tag/v1.5.3) · [发布件](https://github.com/opencontainers/runc/releases/expanded_assets/v1.5.3) |
| Windows 代理核心 | Mihomo `1.19.34` 的 `mihomo-windows-amd64-v1-v1.19.34.zip` | `703e325bfeee582f874b06d054eaae55ab7c194645d1835411685aafa85da5ea` | [发布件](https://github.com/MetaCubeX/mihomo/releases/expanded_assets/v1.19.34) |
