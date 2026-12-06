# P3-09 关窗保活与原终端重连

2026-12-05（Asia/Shanghai）。沿用 P3-03 的产品代次与定向启停，复用 P3-04 的 Windows 原生控制台和受管 Linux PTY。本机 44 项验收通过，锁定还原与 Release 构建通过，0 警告、0 错误。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [定向启停](../P3-03/README.md) · [受管终端](../P3-04/README.md)

## 会话归属

可信管理宿主持有 Linux PTY 代理进程的标准流。控制台窗口只持有本轮 Windows 命名管道。客户端退出时释放这条管道，宿主继续读 PTY 输出。同一受管代次仅开放一个接入名额，每次重连生成独立管道和一次性票据，并核验 Windows 登录 SID、宿主进程与当前产品代次。[宿主会话](../../../src/CCCageWSL.Host/WorkbenchTerminal.cs) · [终端协议](../../../src/CCCageWSL.Management/TerminalProtocol.cs)

面板重新连接同一管理宿主时，从状态快照读取终端正在连接、已连接、后台运行、已退出或失联等状态。Linux 退出状态来自可信代理。管理宿主和产品代次存活是重连的前提。宿主在内存保留至多 128 KiB、128 块近期终端输出，并在保留前过滤 VT 控制串。窗口连接期间保留尚未发送的输出，窗口脱离后继续读取 PTY 并滚动保留近期内容。重连会同步当前尺寸并回放保留的内容。[状态快照](../../../src/CCCageWSL.Management/WorkbenchStatus.cs) · [回放缓冲区](../../../src/CCCageWSL.Host/TerminalHistory.cs)

## 关窗与重连

先关原面板，仍连接的原生终端收到了同一前台 Linux 进程的新输出。重开面板后，宿主仍报告终端已连接，第二个窗口请求被拒绝。随后用 UI Automation 关闭本轮标记的 Windows Terminal 标签页。面板显示后台运行，并在面板也关闭且重开后读到相同的后台状态。[Windows 伪控制台窗口说明](https://learn.microsoft.com/en-us/windows/console/getconsolewindow) · [本机夹具](../../../fixtures/p3-09/workbench-background.ps1)

接回终端后，回放记录包含两扇窗口均关闭时同一前台进程的两条心跳。Ctrl+C 到达原前台任务并返回 130。原 Shell 的 PID、起始时钟计数及 PID 命名空间匹配，重连尺寸同步。正在连接的终端收到了超过回放上限的合成输出末尾标记。直接运行的 Shell 和前台进程均为 UID 20001，前台进程的有效能力为空，`NoNewPrivs=1`，`Seccomp=2`。旧票据被拒绝后会话继续运行。退出状态 47 在终端窗口关闭期间由宿主收到，重开的面板仍显示该状态。[脱敏验收记录](acceptance.txt)

## 停止与共存

显式停止前，前台任务仍存在于已脱离窗口的会话中。停止后，宿主报告产品离线并已停止，旧代次运行记录和待连接管道被释放。再次启动产生新的离线代次和私有 PTY，旧会话的临时文件缺席。另一次停止也关掉了仍连接的终端窗口。独立 WSL 在产品启停和两扇窗口关闭期间持续通过 TCP、UDP 和 DNS 对照，首末宿主与 WSL 快照一致。[脱敏验收记录](acceptance.txt)

## 相关回归

宿主管理与状态协议 73 项、定向启停 38 项、交互终端 44 项、手选代理出口 30 项、合成认证 26 项通过。合成认证首轮在重启应用节点时停在故障，测试服务报告连接提前结束。DoH 夹具改为按连接处理 EOF，继续接收后续查询。合成认证和手选代理出口随后复跑通过。[DoH 夹具](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs) · [脱敏回归记录](regressions.txt)

## 本机复现

实测使用 Windows 10 22H2（19045）、WSL 3.0.5.0、Zig 0.15.2、.NET SDK 10.0.404 和 Desktop Runtime 10.0.15。在交互式 Windows 会话从仓库根目录执行。使用已登记且停止的产品和独立 WSL 夹具。独立 WSL 提供 TCP、UDP、DNS 和配置哈希对照。[本机验收入口](../../../scripts/Test-Workbench.ps1) · [P3-09 夹具](../../../fixtures/p3-09/workbench-background.ps1)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Terminal
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Background
```
