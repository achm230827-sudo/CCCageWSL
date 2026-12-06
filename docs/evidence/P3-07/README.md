# P3-07 按需隔离浏览器

2026-12-04（Asia/Shanghai）。在本机使用登记的产品 WSL、独立 WSL 对照及合成 HTTPS、DoH 和开发服务验证。浏览器由 WPF 按需接入，沿用 G2 的产品代次、私有网络和手选节点许可。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [浏览器选型](../P3-01/README.md#按需隔离浏览器) · [G2 结论](../P2-09/README.md#g2-结论)

## Firefox、沙箱与私有画面

宿主通过受当前 Windows 登录 SID 保护的管理管道接纳一个浏览器会话。观看窗口核对宿主进程和一次性会话票据。可信 Linux 守卫核对产品代次、私有网络、挂载、文件描述符和系统调用限制。受管 Firefox、Xvnc 和子进程的 UID/GID 均为 20001，capability 集为空，`NoNewPrivs=1`。可信外层检查实际 Firefox 内容进程在环境过滤器之上加载了自身 seccomp 过滤器。Firefox 在用户命名空间创建被拒绝时仍安装内容沙箱。[浏览器启动](../../../src/CCCageWSL.Host/WslTestLifecycle.Browser.cs) · [进程核验](../../../fixtures/p3-07/scope.sh) · [Mozilla Linux 沙箱实现](https://github.com/mozilla-firefox/firefox/blob/main/security/sandbox/linux/Sandbox.cpp)

X11 使用会话私有文件套接字，Xvnc 的 RFB 套接字为 `0600`，接入校验对端进程和普通用户身份。RFB 与 X11 的 TCP 监听关闭。WPF 只接收有界的 1024×720 像素更新，发送键鼠事件。Xvnc 和 RFB 入口分别关闭剪贴板传送。画面不触发 Windows URL 处理或宿主程序执行。[Linux 会话](../../../fixtures/p3-07/session.c) · [Windows RFB 客户端](../../../src/CCCageWSL.Workbench/RfbClient.cs) · [Xvnc 文档](https://tigervnc.org/doc/Xvnc.html) · [RFB RFC](https://datatracker.ietf.org/doc/html/rfc6143)

## 业务与 DNS

Firefox 锁定现有私有 SOCKS5，启用代理域名解析，关闭浏览器内置 DoH。本机验收通过真实地址栏导航，两个合成 HTTPS 源及两个对应域名的 DNS 均由手选 A 承载，归属通过 Windows 连接 PID 与 DoH 上游记录确认。未选节点时访问失败。注入 DNS 故障后，宿主撤销许可，后续请求没有经备用 B 或直连到达夹具。另用独立合成资料启动禁用代理的实际 Firefox，向测试目标发起字面 IP 直连，端点记录无新增请求。[HTTPS 主页面](browser-online.png) · [Firefox 代理策略](../../../fixtures/p3-07/policies.json) · [受控出口](../../../src/CCCageWSL.Host/WorkbenchEgress.cs) · [Mozilla 代理策略](https://firefox-admin-docs.mozilla.org/reference/policies/proxy/) · [Mozilla DoH 策略](https://firefox-admin-docs.mozilla.org/reference/policies/dnsoverhttps/)

工作台当前沿用 G2 单通道的逐条 TCP 转发。本轮两个 HTTPS 源均完成加载，持续占用连接时的多连接吞吐留待后续真实负载评估。[G2 业务通道](../P1-10/README.md)

## 私有开发预览

在实际受管终端以 UID 20001 运行仅绑定私有回环的合成 HTTP 服务。终端请求与离线 Firefox 画面均确认页面可达。Windows 同端口的连接失败。开发监听与代理和 DNS 监听处于同一代次的私有网络，Windows 侧只接收 RFB 画面。可信组件保留代理和 DNS 端口，普通负载可选择高端口启动开发服务。[离线预览](browser-preview.png) · [预览夹具](../../../fixtures/p3-07/preview.c)

## 关窗与独立资料

关闭观看窗口会使专用通道结束。监督进程要求 Firefox 正常退出，再回收 Xvnc 和浏览器的 cgroup。本轮三次关窗均记录正常退出和 cgroup 回收，受管环境继续运行。同一资料目录的第二次启动从开发页面读回了首次写入的 localStorage 标记。浏览器资料位于产品 ext4 上的独立目录。终端和项目入口均无该挂载，Firefox 禁止从其他浏览器导入资料。验收使用独立的合成资料目录和测试 CA。[重新打开后的资料](browser-profile.png)

## 共存与证据

最终轮有 29 条通过记录。五次独立项目 WSL 对照均保持既有 TCP，并各通过 4 项新 TCP/UDP 和 4 项 DNS，端点未收到来自产品负载的请求。两份测试发行版最终均停止，Debian 保持默认且停止。WSL 清单、注册、设置和相关服务首末快照 SHA-256 均为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[脱敏验收记录](acceptance.txt)

锁定还原与 Release 构建通过，0 警告、0 错误。同一构建通过 68 条宿主管理检查、38 条定向启停检查、43 条交互终端检查、30 条订阅与出口检查以及 50 条项目和目录授权检查。[脱敏回归记录](regressions.txt)

首轮发现 Alpine 浏览器根的 `/etc` 权限阻止读取受控 DNS 文件，离线安装已固定目录权限。Xvnc 用受限的同 UID/GID 操作初始化键盘。Firefox 初次尝试在 seccomp 安装中使用 `SPEC_ALLOW` 时获得 `EINVAL`，随后按上游路径安装同步过滤器。复测同时观察环境过滤器和 Firefox 内容过滤器。[Mozilla Linux 沙箱实现](https://github.com/mozilla-firefox/firefox/blob/main/security/sandbox/linux/Sandbox.cpp)

## 环境与复现

Windows 10 企业版 22H2（10.0.19045.6456）、WSL 3.0.5.0、内核 6.18.58.1-1、Alpine 3.24.4 x86-64、runc 1.5.3、Zig 0.15.2、.NET SDK 10.0.404、Desktop Runtime 10.0.15。Firefox `160.0-r0`、TigerVNC `1.16.2-r0`。宿主核对 156 个包的 SHA-256，Alpine 以现有签名公钥在无网络命名空间离线安装。首次安装根文件系统约 710 MiB。浏览器打开时才启动 Firefox 和 Xvnc。[锁定包及摘要](../../../fixtures/p3-07/packages.lock) · [Alpine Firefox 包](https://pkgs.alpinelinux.org/package/v3.24/community/x86_64/firefox) · [Alpine TigerVNC 包](https://pkgs.alpinelinux.org/package/v3.24/community/x86_64/tigervnc)

在本机交互式 Windows 会话从仓库根目录运行。需要已登记且停止的两份产品测试发行版、仓库离线 .NET 依赖和固定版 Mihomo。已有浏览器包缓存时可以省略 `-FetchPackages`。[本机工具与依赖](../../../README.md) · [验收入口](../../../scripts/Test-Workbench.ps1) · [浏览器验收夹具](../../../fixtures/p3-07/workbench-browser.ps1)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Browser -WorkbenchProxy
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Initialize-WorkbenchBrowser.ps1 -Dotnet $dotnet -FetchPackages
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Browser -CaptureDirectory '.artifacts/P3-07'
```

| 实测工件 | SHA-256 |
| --- | --- |
| `packages.lock` | `3FC6ED9C4C6CB20BE5C20DB36FEBB87A13CFF9A2AA5C708E9AB4A2D5B18F9B53` |
| `CCCageWSL.Host.dll` | `A74E5D71E09E37DC678A901BAD1410B5E797CD3A9903BE7B52C70AF26ADBA4B8` |
| `CCCageWSL.Workbench.dll` | `1396D4E7C94854182C81974324FFEFF7DA7EA07A5F9B091F43ECC7FBF640068F` |
| Linux `session` | `43F59FFA939B3728B72EB68C72C6679F78BB88CC48D79363EAF4D142BB8E1714` |
| Linux `gate` | `6D8F2BFFE1F42AFECFCAE0E52A1BD2ED5372195C4E811D91F7BA2DECD0DE8E0E` |
| Linux `relay` | `F16627990CBECD3A4B12351B06C71F35549C642E8F52466B57E17B535F9A5322` |
