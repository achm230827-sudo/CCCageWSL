# P3-02 WPF 控制面板验收

2026-12-02（Asia/Shanghai），Codex 在本机完成验收。**.NET 10 WPF 面板可启动，并通过可信宿主管理通道展示环境、网络、手选节点和当前操作。** 本机真实宿主返回停止和离线，其余状态使用合成宿主管理观测驱动实际 WPF 窗口。无法核验的状态显示为未知。[任务要求](../../TASKS.md#p3-轻量工作台) · [P3-01 选型](../P3-01/README.md#界面壳) · [窗口验收记录](acceptance.txt)

## 实现与状态来源

- Windows 宿主在原管理管道上提供 `workbench-status` 只读操作，沿用同一登录 SID 的 ACL、客户端用户与登录 SID 检查及实例校验。面板用宿主启动时发布的管道、实例 ID 和 PID 附着，持有对应进程句柄，并在每次查询前核对 Windows 返回的管道服务端 PID。原 `status` 查询继续返回原型离线响应。[宿主管理通道](../../../src/CCCageWSL.Host/ManagementChannel.cs) · [面板客户端](../../../src/CCCageWSL.Workbench/WorkbenchClient.cs) · [Windows 管道服务端 PID](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getnamedpipeserverprocessid)
- 宿主把环境阶段和原有 `EgressStatus` 投影成一次回复。环境为运行中、网络状态为在线、当前手选节点存在且宿主明确标注出口验证通过时，面板才显示在线。节点仅传显示名和协议。请求限制 256 字节，客户端接收单条至多 2 KiB 的消息，检查实例和状态组合。启动中和恢复验证分别显示离线及验证中。[宿主状态投影](../../../src/CCCageWSL.Host/WorkbenchObservation.cs) · [状态协议](../../../src/CCCageWSL.Management/WorkbenchStatus.cs)
- 面板每秒请求一次状态，单次请求限时 1.25 秒，在线快照从请求开始最多保留 1.5 秒。管道身份不符、响应不可用或在线快照过期时，环境、网络和节点显示未知。关闭窗口释放面板进程和附着，宿主管理进程继续运行。[WPF 窗口](../../../src/CCCageWSL.Workbench/MainWindow.xaml.cs)
- 当前真实宿主只读核对产品登记、专用磁盘身份和 WSL 运行列表。已登记的产品实例处于停止时报告停止和离线。发现产品发行版已运行但当前宿主未持有可核验的受管会话时报告故障。实际启动、联网和节点应用期间的状态供给随 P3-03、P3-05 接入。[本机状态来源](../../../src/CCCageWSL.Host/WslTestDistribution.cs) · [G2 边界](../P2-09/README.md#g2-结论)

## 本机结果

Windows 10 企业版 22H2 `10.0.19045.6456`，WSL `3.0.5.0`，PowerShell `7.6.9`。使用固定 SDK `10.0.404`、.NET Desktop Runtime `10.0.15` 和锁定的项目依赖。离线锁定还原与 Release 解决方案构建成功，0 警告、0 错误。通过 Windows UI Automation 读取实际窗口中的状态文字，并检查窗口截图。[SDK 锁定](../../../global.json) · [本机窗口验收脚本](../../../scripts/Test-Workbench.ps1)

| 场景 | 预期显示 | 实际结果 |
| --- | --- | --- |
| 本机真实宿主，请求产品当前状态 | 环境停止、网络离线、节点未选择、操作待命 | 四项均相符。关闭面板后宿主仍运行。 |
| 合成启动中，同时提供先前在线状态 | 环境启动中、网络离线、操作启动环境 | 三项均相符。 |
| 合成验证中及故障后恢复验证 | 环境运行中、网络验证中、操作验证出口 | 两个场景均相符。 |
| 合成验证通过 | 环境运行中、网络在线、操作待命，显示测试节点 A 和 Shadowsocks | 五项均相符。 |
| 合成运行中离线 | 环境运行中、网络离线、操作待命 | 三项均相符。 |
| 合成 DNS 故障及环境故障 | 网络故障、操作需要处理，显示对应故障说明或未知节点 | 两个场景均相符。 |
| 无宿主、服务端 PID 不匹配、请求超时和已连接宿主退出 | 出口状态未知。超时后须收到新的有效回复才能恢复在线。 | 全部相符。 |

窗口验收共 17 条通过记录。宿主管理与状态协议回归共 46 条通过记录，包含错误实例、不可核验的 Windows 客户端、缺少验证标志、字段重复、状态冲突和截断回复。节点显示投影核对了合成代理凭据和服务器地址均未进入状态消息。现有代理导入 56 项解析和 7 项命令行验收通过。WSL 首末列表、注册、用户配置及相关服务快照一致，SHA-256 为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[窗口验收输出](acceptance.txt) · [宿主管理回归入口](../../../scripts/Test-Host.ps1) · [代理导入回归入口](../../../scripts/Test-ProxyImport.ps1)

[真实宿主的停止与离线窗口](stopped.png) · [合成验证中窗口](verifying.png) · [合成验证通过窗口](verified-online-fixture.png)

## 复现

在同一获准的交互式 Windows 登录会话中，从仓库根目录按锁定依赖构建 Release 后执行。窗口测试只启动自己的 Windows 宿主、WPF 客户端和合成状态夹具，并使用 WSL 只读对照。选填 `-CaptureDirectory` 可保存测试窗口截图。[构建和面板启动方式](../../../README.md#打开-wpf-控制面板)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -CaptureDirectory '.artifacts/P3-02'
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
```

本机完整还原、构建及回归输出位于 `.artifacts/P3-02/`。用于窗口验收的 Release 工件摘要如下。

| 工件 | SHA-256 |
| --- | --- |
| `CCCageWSL.Workbench.dll` | `6B5E30A5A6AE1C51101299C0CF5F92B98294CB3CB71FEACAF4BE1991487BB4CF` |
| `CCCageWSL.Management.dll` | `6F1CC4FF802599F6EA75A704FC925419303996C4A547734C39BF423F50A169EE` |
| `CCCageWSL.Host.dll` | `7073054864943FC186E7E2896D1AF3A7C46D2649C2BE21D0854C70CCE58F190E` |
| `CCCageWSL.Host.Management.Tests.dll` | `7ADE7ED35C8EC841705B029AF48CCA79CA05C809250E9B63E99F6BD8EC41091F` |
