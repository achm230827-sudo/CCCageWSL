# P3-12 两种项目的完整工作流与隔离回归

2026-12-06（Asia/Shanghai）。Linux 持久项目有 61 条通过记录，Windows 原目录有 70 条。两轮共 11 次独立 WSL 联网对照，包含共用起始对照。每轮新建合成授权资料，真实 Claude 订阅登录继续跳过。[Linux 实测](linux.txt) · [Windows 实测](windows.txt) · [专项回归](regressions.txt)

本机为 Windows 10 22H2（10.0.19045.6456）、WSL 3.0.5.0、内核 6.18.58.1-1、.NET SDK 10.0.404 和 Desktop Runtime 10.0.15。Mihomo 1.19.34、Firefox 160.0-r0、TigerVNC 1.16.2-r0 和 Claude Code 2.1.332 沿用原有锁定版本。离线锁定还原与 Release 构建通过，0 警告、0 错误。[组件版本](../P3-11/README.md)

## 工作流

| 阶段 | Linux 持久项目 | Windows 原目录 |
| --- | --- | --- |
| 选择与编辑 | WPF 创建并选择专用 ext4 项目，实际终端进入 `/project` 并保存文件和预览页。受管终端内不存在 Windows 项目挂载。 | WPF 显式授权主目录读写，实际终端进入 `/share/files/main`。受管写入直接修改原文件，Windows 再次编辑时终端立即读回。 |
| 手选出口与受管进程 | 手动选 A。启动和仅 DNS 校验通过时，普通子进程的业务与 DNS 均不可用。业务与 DNS 都验证后才显示在线。 | 独立管理实例和资料下重复相同验证。两轮实际终端和子进程核对 UID/GID 20001、零有效能力、`NoNewPrivs=1` 与 `Seccomp=2`。 |
| 本地预览与浏览器 | UID 20001 从实际项目文件启动仅绑定私有回环的预览，隔离 Firefox 离线也能打开。 | 由 Windows 原目录内的预览页完成同样验证。两轮 Windows 宿主连接相应高端口均失败，终端内也无法读取浏览器资料挂载。 |
| Claude 合成会话 | 在实际受管终端检查原生 CLI。Firefox 完成合成授权，本地回调拒绝错误状态和代码。普通 CLI 以独立资料发起合成请求。 | 重复完整授权和会话，资料权限为 `0600`，所有者为 UID 20001。两轮 Windows 回环对照都无法接入回调，业务及 DNS 只归属手选 A。 |
| 关窗与重连 | 关闭浏览器释放 Firefox 与私有显示。再关闭终端和面板，重开后从原 PTY 回放关窗期间同一前台任务的心跳。 | 重复关窗与重连。两轮均核对原 Shell 的 PID、起始时钟和 PID 命名空间，Ctrl+C 仍到达原任务，合成会话可以继续。 |
| 授权边界 | 启动仍只打开所选 Linux 项目，受管终端从项目盘读回。 | 拒绝授权主目录的父目录。附加目录单独获只读授权，撤销使已打开句柄、新打开及映射名全部失效。重启重新核验主授权，附加目录保持撤销。 |
| 定向停止与重启 | 停止结束产品终端并回收浏览器范围。重启产生新的离线代次，读回项目、预览页和合成登录资料。 | 重复定向停止及离线重启，读回 Windows 原文件和预览页。附加目录及未授权的旁侧原文件内容一致。 |

## 出口故障与共存

两轮先从隔离 Firefox 的私有预览页成功加载合成 HTTPS 图片，并在受管终端建立持续 TCP 连接。Linux 终端和 Windows 回显服务均确认该连接后，通过本机 DoH 注入故障。宿主撤销许可，旧 TCP 关闭，新 TCP、DNS 和直连探测均失败。Firefox 仍能访问私有预览，页面对另一个合成 HTTPS 域名的请求返回失败。宿主端点核对业务和浏览器连接数均无新增，备用节点和新域名无命中。手选同一节点重试，DNS 验证失败时出口继续关闭。正常停止后只读诊断仍保留上述故障及失败结果。[Linux 故障时的预览画面](linux-preview-fault.png) · [Windows 故障时的预览画面](windows-preview-fault.png) · [出口夹具](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WorkbenchProxyAcceptance.cs) · [诊断接口](../P3-11/README.md)

独立对照 WSL 在产品上线、两窗关闭、断网和停止期间保持已有 TCP 连接，新 TCP/UDP 和 DNS 请求继续通过。配置摘要及网络命名空间保持一致。WSL 注册、状态和宿主设置首末快照 SHA-256 为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。合成凭据扫描覆盖面板、受管终端、诊断及宿主输出，归档仅保留筛选后的记录和无凭据预览画面。[独立对照准备](../P1-05/README.md)

## 复现

从 Windows 交互会话的仓库根目录执行。两份已登记的产品测试 WSL 应处于停止状态。依赖沿用已经准备的固定版 Mihomo、Firefox、TigerVNC、Claude Code 和 Linux 夹具。[代理准备](../P3-05/README.md) · [浏览器准备](../P3-07/README.md) · [Claude 准备](../P3-08/README.md)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Terminal -SharedDirectory -WorkbenchProxy -Browser -Claude
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -FullWorkflow
```

原始本机夹具结果位于忽略跟踪的 `.artifacts/P3-12/`。夹具只定向操作本产品的测试发行版和独立对照，结束时恢复原项目选择。新建的合成项目和 Windows 测试目录保留供复核。[用例入口](../../../fixtures/p3-12/workbench-full.ps1) · [隔离核验](../../../fixtures/p3-12/workflow-actions.ps1)
