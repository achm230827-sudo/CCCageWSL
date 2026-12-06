# P3-11 本地诊断与脱敏导出

2026-12-06（Asia/Shanghai）。实际 WPF 面板和已登记的产品测试 WSL 通过 32 条验收，其中 4 次为独立 WSL 的联网对照。导出含 8 条有序事件。合成代理和合成 Claude 登录资料用于脱敏正向对照。[本机验收记录](acceptance.txt) · [诊断窗口](diagnostics-fault.png) · [脱敏导出样例](diagnostics.json) · [回归记录](regressions.txt)

Windows 10 22H2（10.0.19045.6456）、WSL 3.0.5.0、内核 6.18.58.1-1、.NET SDK 10.0.404、Desktop Runtime 10.0.15。固定 Mihomo 1.19.34、Firefox 160.0-r0、TigerVNC 1.16.2-r0 与 Claude Code 2.1.332 沿用原测试环境。锁定还原与 Release 构建通过，0 警告、0 错误。[代理版本](../P3-05/README.md) · [浏览器版本](../P3-07/README.md) · [Claude 版本](../P3-08/README.md)

## 数据范围

可信宿主通过原 Windows 管道提供只读诊断查询。管道仍核对登录 SID 和管理实例，面板核对服务端 PID。查询只接收操作名和实例 ID。导出文件由面板在用户选择本地路径后写入。[管理通道](../../../src/CCCageWSL.Host/ManagementChannel.cs) · [诊断窗口](../../../src/CCCageWSL.Workbench/DiagnosticsWindow.xaml.cs)

宿主在内存中保留最近 64 条带顺序号和 UTC 时间的结果。生命周期操作完成时记录结果和原因，出口许可撤销时记录可信出口原因。读取诊断会返回状态快照及当前宿主会话的历史。关闭面板和停止产品均可保留这段历史，结束管理宿主则释放历史。用户可随时导出所查看的快照。[诊断记录](../../../src/CCCageWSL.Host/WorkbenchDiagnosticHistory.cs) · [出口许可](../../../src/CCCageWSL.Host/EgressPolicy.cs)

JSON 由固定字段生成。包含面板、宿主、管理协议库、.NET、Windows 和固定 Mihomo 版本，以及环境、出口、当前操作、验证状态、时间、操作结果和原因码。节点标签及地址、订阅参数、代理凭据、Claude 资料、项目路径、实例 ID、异常原文和原始日志均不进入报告结构。Mihomo 字段表示项目锁定的核心版本，实际出口验证仍核对运行中的核心。[诊断协议与导出字段](../../../src/CCCageWSL.Management/WorkbenchDiagnostics.cs) · [核心校验](../../../src/CCCageWSL.Host/MihomoCore.cs)

## 验收场景

| 场景 | 观测 |
| --- | --- |
| 启动失败 | 持有产品资源锁时在 WPF 点击启动。宿主报告资源占用，未创建活动代次。显式恢复成功后环境仍离线，原启动失败保留在历史。 |
| 已在线的出口断开 | 手选 A 并完成业务和 DNS 验证。在面板关闭时使本机 DoH 返回故障。可信诊断通道记录一次 DNS 故障，UID 20001 子进程的 TCP、DNS 和直连探测均失败。重新打开面板可看到当前故障和历史原因。 |
| 验证失败与正常停止 | 手动重新应用同一节点时 DNS 仍失败，分别记录出口故障和应用失败。点击停止后读到停止、离线和停止完成，前述原因继续可查。 |
| 脱敏导出 | 在本机对话框保存实际 JSON，核对字段、版本、UTC 时间及顺序，并检查诊断界面、管理通道、导出与宿主输出中的合成令牌标记。合成 Claude 回调已产生并复用专用资料，为扫描提供正向对照。真实订阅登录继续跳过。 |
| 其他 WSL | 独立测试发行版保持已有 TCP 连接、TCP/UDP 新请求和 DNS，网络命名空间与配置摘要一致。首末 WSL 注册、状态和宿主设置快照一致。 |

## 复现

从 Windows 交互会话的仓库根目录运行。两份已登记的测试 WSL 应处于停止状态，使用既有的固定版 Mihomo、Firefox、TigerVNC 和 Claude 本机夹具依赖。[代理夹具](../P3-05/README.md) · [浏览器夹具](../P3-07/README.md) · [合成 Claude 夹具](../P3-08/README.md)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -LocalDiagnostics
```

本机结果及画面保存在忽略跟踪的 `.artifacts/P3-11/`。归档仅收录通过脱敏核对的诊断 JSON 和筛选后的结果。[本机验收夹具](../../../fixtures/p3-11/workbench-diagnostics.ps1)

调试验收时，把仅适用于首次授权前的离线探针换成兼容已存在合成登录资料的 TCP、DNS 和直连探针。Windows 保存对话框的编辑框和按钮由原生窗口消息操作。夹具等待诊断窗口完全关闭且主窗口重新启用，再关闭面板。一次浏览器启动核验未通过，等待受管终端就绪后重跑通过。[探针与窗口同步](../../../fixtures/p3-11/workbench-diagnostics.ps1) · [保存对话框夹具](../../../fixtures/p3-11/SaveDialogInput.cs)
