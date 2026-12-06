# P3-08 Claude Code 安装与订阅登录

2026-12-05（Asia/Shanghai）。本轮使用本机产品测试发行版和合成授权服务。按用户决定，P3-08 以本机夹具验收结项，真实订阅登录跳过。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [G2 结论](../P2-09/README.md#g2-结论)

## 安装和资料边界

锁定 Anthropic 原生 Linux x64 musl CLI `2.1.332`，二进制为 386,855,640 字节，SHA-256 为 `81F466623D672AED9504AD29B8BB2F240B24F3CC05C255054649250720A1900F`。准备命令复核发布件及 10 个 Alpine 依赖的摘要。产品守卫在无网络命名空间中用 Alpine 公钥核验并安装依赖，安装时跳过软件包脚本。运行时由宿主核对产品登记并按只读挂载。只在用户打开受管终端并调用 `claude` 时启动原生 CLI。[锁定文件](../../../fixtures/p3-08/releases.lock) · [准备入口](../../../scripts/Initialize-WorkbenchClaude.ps1) · [Anthropic 安装指南](https://code.claude.com/docs/en/setup)

CLI 在项目工作目录中以 UID/GID 20001 运行，固定的 `/claude` 是受管 ext4 内 UID 20001 所有的 `0700` 资料目录。入口清除继承环境，把 `HOME` 和 `CLAUDE_CONFIG_DIR` 指到 `/claude` 及 `/claude/config`。正式 CLI 资料和每轮合成 CLI 资料分开，Firefox 只挂载自身资料及当代私有授权管道。厂商 CLI 在 Linux 上使用 `.credentials.json` 保存登录资料。证据只使用合成值和筛选后的状态标记。[CLI 启动器](../../../fixtures/p3-08/claude.sh) · [资料存储检查](../../../fixtures/p3-08/storage.sh) · [Anthropic 凭据存储](https://code.claude.com/docs/en/authentication)

## 授权和受控出口

Claude Code 使用本代私有回环上的 HTTP CONNECT，Firefox 使用同一入口的 SOCKS5。两种入口均通过现有 G2 出口许可和手选节点的业务 DNS。授权打开器只接收明确的 HTTPS 授权路由、S256 和 Linux loopback 回调；链接经私有 FIFO 交接给 Linux Firefox。Windows 观看窗口仍通过私有 RFB 显示画面。返回授权码及令牌交换由原生 CLI 处理，应用诊断只记录阶段。退出、停止和网络故障沿用 P3-04、P3-05 和 P3-07 的处理。[CONNECT 入口](../../../fixtures/p1-10/http-connect.h) · [授权校验](../../../fixtures/p3-08/login-url.h) · [Anthropic 网络配置](https://code.claude.com/docs/en/network-config)

## 本机验收与范围

本机使用 Windows 10 22H2（19045）、.NET SDK 10.0.404、Desktop Runtime 10.0.15、固定 Zig 0.15.2，以及 P3-07 已准备的 Linux Firefox 和 TigerVNC。锁定还原与 Release 构建通过，0 警告、0 错误。P3-08 套件通过 26 条检查。[脱敏验收记录](acceptance.txt)

- 实际受管终端运行原生 CLI，版本检查返回 0。注入合成 API key、OAuth 环境变量和替代配置目录后，新的受管资料仍显示未登录。离线运行官方 `claude auth login --claudeai` 实际打开隔离 Firefox，守卫核对厂商授权链接使用本地回调。测试随后结束等待中的 CLI，未向厂商服务发起登录。
- 合成授权页经 HTTPS 到达 Firefox。Linux loopback 回调拒绝不匹配的状态和授权码，随后接受正确的返回。Windows 对同一端口的连接被拒绝。合成 CLI 使用 CONNECT 和合成业务报文验证转发，浏览器与 CLI 的业务和 DNS 记录都归属手选 A，备用 B 与直连均无命中。未选节点时没有上游请求。
- 合成凭据文件以 `0600` 创建，属 UID 20001，定向重启后通过新终端读回。终端和面板断言、宿主管理诊断均未出现合成凭据。测试前后 WSL 和宿主设置快照一致。

普通终端仍禁止创建命名 Unix 套接字。Claude 终端允许 Bun 创建显式 TCP 协议套接字和用于子进程 I/O 的匿名本地 socketpair，守卫继续核验私有网络、挂载与进程身份。[终端 seccomp 配置](../../../src/CCCageWSL.Host/WslTestLifecycle.Terminal.cs) · [守卫检查](../../../fixtures/p1-04/gate.c)

真实账号认证、厂商令牌交换及登录后的真实 CLI 请求均未验证。当前沿用 G2 单通道逐条 TCP 转发，实际服务的多连接表现待真实负载验证。[真实登录步骤](../../../README.md#安装和登录-claude-code) · [G2 业务通道](../P1-10/README.md)

## 相关回归

宿主管理 68 项、受管终端 43 项、手选出口 30 项、显示协议 3 项、隔离 Firefox 29 项通过。独立 WSL 在产品运行、出口故障和停止期间持续通过连接与 DNS 对照。[脱敏回归记录](regressions.txt)

浏览器回归发现 Xvnc 发送单字节 RFB Bell 时，旧客户端把它当作帧更新，导致观看窗口退出。客户端现在限量静默处理 Bell。用受测 Release 程序输入两条 Bell 后接原始像素更新，像素读回一致。剪贴板消息和超出上限的 Bell 被拒绝。真实 Firefox 回归重新验证了开发预览、节点故障、重开资料、禁用代理时的直连拒绝及关窗回收。[RFB Bell 规范](https://datatracker.ietf.org/doc/html/rfc6143#section-7.6.3) · [显示客户端](../../../src/CCCageWSL.Workbench/RfbClient.cs) · [脱敏回归记录](regressions.txt)

## 复现

在本机交互式 Windows 会话从仓库根目录执行。需要已登记且停止的产品测试发行版，以及已准备的 P3-07 浏览器、Mihomo、Zig 和 .NET 依赖。首次缺少固定发布件时显式追加 `-FetchPackages`。本机夹具的授权和业务名称使用 `.test`，测试 CA 只导入专用的 Firefox 测试资料，CLI 夹具使用一次性资料标识。[本机依赖](../../../README.md) · [验收入口](../../../scripts/Test-Workbench.ps1) · [合成授权夹具](../../../fixtures/p3-08/workbench-claude.ps1)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Claude -WorkbenchProxy
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Initialize-WorkbenchClaude.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Claude
```
