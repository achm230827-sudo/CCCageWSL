# P3-03 定向启停与故障恢复验收

2026-12-02（Asia/Shanghai），Codex 完成 WPF 面板的启动、停止和恢复接入。在本机用已登记的产品测试发行版执行操作，复验重复与重叠请求、资源占用、管理宿主丢失及受管会话失联。启动和恢复后的受管环境均保持业务离线。产品盘中的合成项目和配置读回一致，独立测试 WSL 在运行中保持原有连接和 DNS 对照。[P3-03 验收标准](../../TASKS.md#p3-轻量工作台) · [G2 结论](../P2-09/README.md#g2-结论) · [本机实测记录](acceptance.txt)

## 操作与隔离

- 面板只通过原 Windows 管道提交 `workbench-start`、`workbench-stop` 和 `workbench-recover`。请求仅带当前管理实例 ID 和操作。宿主沿用 P1-02 的登录会话和客户端身份校验，面板仍核对 Windows 管道服务端 PID。宿主先返回受理或忙碌，再通过状态报告完成结果和故障。超时未确认的请求由面板显示为待确认，最终以宿主状态为准。[管理管道](../../../src/CCCageWSL.Host/ManagementChannel.cs) · [面板客户端](../../../src/CCCageWSL.Workbench/WorkbenchClient.cs) · [状态与操作协议](../../../src/CCCageWSL.Management/WorkbenchStatus.cs)
- 每项操作都在产品资源锁内复用原登记、根文件系统摘要、注册 GUID、专用 ext4 磁盘与当前运行归属核验。启动等待可信守卫核验父子进程并返回匹配的新代次。启动完成后，守卫继续观察该代次的父子进程与 cgroup。停止复用 G2 的代次所有权校验和定向终止，保留持久项目、配置和原授权数据。[产品资源入口](../../../src/CCCageWSL.Host/WslTestDistribution.cs) · [定向生命周期](../../../src/CCCageWSL.Host/WslTestLifecycle.cs) · [实际 Linux 守卫](../../../fixtures/p1-04/launch.sh)
- 恢复由用户显式发起。若旧代次仍在运行，先通过同一所有权检查停止旧代次，再用新代次验证环境。启动、恢复和状态未知时均无在线许可。当前只接入生命周期和离线守卫，代理节点应用与实际出口许可接入见 P3-05。[宿主操作与故障状态](../../../src/CCCageWSL.Host/WorkbenchLifecycle.cs) · [已验收的出口许可](../P1-12/README.md)

## 本机结果

本机为 Windows 10 企业版 22H2 `10.0.19045.6456`、WSL `3.0.5.0`、Linux `6.18.58.1-1`，测试发行版为 Alpine `3.24.4`。使用 .NET SDK `10.0.404`、Desktop Runtime `10.0.15` 和既有 runc `1.5.3`。离线锁定还原及 Release 构建通过，0 警告、0 错误。本机验收以 Windows UI Automation 操作实际 WPF 按钮和读取呈现后的状态。[版本依据](../P2-09/README.md#原型路线与评审依据) · [操作验收入口](../../../scripts/Test-Workbench.ps1) · [本机测试夹具](../../../fixtures/p3-03/workbench-lifecycle.ps1)

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 启动与停止 | 核验中的启动保持离线，只有已登记的产品启动或停止 | 窗口显示启动中、运行中和停止。实际运行清单匹配，正常停止释放活动代次。 |
| 重复和重叠操作 | 重复启动不更换代次，重复停止报告已停止，健康时恢复为无操作，重叠请求返回忙碌 | 四项均符合预期，重复启动和恢复保留原代次。 |
| 产品资源锁占用 | 启动拒绝且不产生新代次，释放锁后可显式恢复 | 窗口报告资源占用，产品保持停止。释放后恢复到已核验的新代次并保持离线。 |
| 管理宿主退出，旧环境仍运行 | 原面板显示未知。新宿主发现未核验的运行代次后报告故障 | 原面板和新宿主分别呈现预期状态。显式恢复核验并停止旧代次，返回新的离线代次。 |
| 产品受管会话意外终止 | 显示故障，普通启动不自动重试，只有显式恢复才启用新代次 | 按 G2 定向终止产品夹具模拟会话丢失。窗口提示失联及恢复要求，恢复新代次时一直显示离线。 |
| 持久内容 | 启停、故障和恢复后的项目及配置字节一致 | 导出 `project.txt` 和 `workspace.conf` 后与原摘要匹配，Windows 种子归档摘要一致。 |
| 其他 WSL | 独立项目 WSL 持有连接，任一操作不改变其配置或运行归属 | 最终轮 11 个检查点全部通过。各次含既有 TCP、4 项新 TCP/UDP、4 项 DNS，产品端点请求为零，配置摘要与网络命名空间一致。 |

最终轮留下 40 条通过记录。4 个实际启动代次均核验父子进程的 UID/GID `20001`、零能力、`NoNewPrivs=1`、`Seccomp=2`、私有命名空间和 cgroup 归属，标准描述符指向 `/dev/null`。两份项目夹具最终均为停止，活动代次记录已释放。Debian 保持默认项和停止状态。WSL 清单、登记、配置及服务的首末快照 SHA-256 为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[脱敏窗口、守卫与共存记录](acceptance.txt)

[真实启动后的离线窗口](running-offline.png) · [资源占用拒绝](resource-busy.png) · [定向停止结果](stopped-and-retained.png)

同一 Release 构建通过 55 条宿主管理及协议检查、17 条 P3-02 窗口检查和 P1-04 定向启停回归。三个新操作均拒绝错误实例、不可核验的客户端及额外发行版参数。P1-05 两轮由实际受管父子进程执行共 32 次离线业务和 DNS 探测，均被拒绝。P2-06 两种存储恢复回归通过，Windows 原文件与已撤销授权的处理符合预期。回归后两份项目测试发行版均停止，活动记录为空，宿主快照 SHA-256 为 `1FB935EA1917E8D35C52F6559E8108C7CA6D20E929EDEB1BDE1FFA5B7A8F754C`。[脱敏回归记录](regressions.txt)

## 复现

在仓库根目录按锁定依赖生成 Release。已登记的两份产品测试资源应处于停止状态。验收加载独立产品对照并创建合成项目，收尾时定向停止测试资源。合成项目和本机归档保留供复核。[产品夹具准备](../../../README.md#wsl-2-测试发行版) · [面板启动](../../../README.md#打开-wpf-控制面板)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Lifecycle -CaptureDirectory '.artifacts/P3-03'
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet
.\scripts\Test-WslLifecycle.ps1 -Dotnet $dotnet
.\scripts\Test-WslOffline.ps1 -Dotnet $dotnet
.\scripts\Test-WslProjectStorage.ps1 -Dotnet $dotnet -StorageRecovery
```

本机原始构建和运行记录位于 `.artifacts/P3-03/`。最终实测构建与守卫源码摘要如下。

| 工件 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `F240406EAB7BA1A741AD27D629FC9FE83572123B62690443423DA72CA4DF67C8` |
| `CCCageWSL.Workbench.dll` | `27A34045A6C12686656C15ED7890186342E505F338842F48797FFB9AF561730F` |
| `CCCageWSL.Management.dll` | `AD2E9C1CA228EBE697E5456BE0D0C54EDBA56CD4B4AD33F62EFECEAAE289047A` |
| `fixtures/p1-04/launch.sh` | `95CA7021EBEBDA95DABC6C797830FA8426A32C17BCB5AF9BFF0247C95AC6A2A3` |
