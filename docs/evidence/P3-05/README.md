# P3-05 订阅导入、更新与手选节点验收

2026-12-03（Asia/Shanghai），在本机使用实际 WPF 面板、已登记的产品 WSL 和两条合成代理链验收 P3-05。导入与更新复用受限 HTTPS 获取和节点校验。应用复用 G2 的定向代次、固定版 Mihomo、业务转发器和业务 DNS 许可。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [G2 出口结论](../P2-09/README.md#出口)

## 交互与许可

- 用户从遮蔽输入框提交 HTTPS 订阅。宿主在经核验的 Windows 管道接收导入、更新和应用请求，订阅地址保留在当前宿主管理会话中。面板接收通过校验的订阅序号、协议及操作状态。序号保留原位置，跳过项会留下间隔。重启管理宿主后需重新导入。[WPF 订阅流程](../../../src/CCCageWSL.Workbench/MainWindow.Proxy.cs) · [宿主操作与节点清单](../../../src/CCCageWSL.Host/WorkbenchLifecycle.Proxy.cs) · [管理协议](../../../src/CCCageWSL.Management/WorkbenchProxy.cs)
- 更新成功产生新版本的待应用清单，旧版本的选择被拒绝。更新只修改待应用清单，应用前需显式选择。失败时关闭业务出口、清空待应用清单，并保留先前已批准的地址供更新。应用先撤销旧许可，再验证新版本。[订阅、节点与业务状态](../../../src/CCCageWSL.Host/WorkbenchLifecycle.Proxy.cs)
- 宿主依次核验产品代次、所选代理、核心配置、受管通道、业务 DNS 和业务 TCP 路径。正式路径通过手选节点向产品固定的 DoH 上游发出校验查询，并核实固定业务目标的 TLS 握手。各项通过且私有监听已启用后，可信宿主才报告在线。业务和业务 DNS 只使用手选节点。控制失联或发现故障时撤销许可、关闭旧连接并拒绝新请求。[许可验证](../../../src/CCCageWSL.Host/WorkbenchEgress.cs) · [许可监督](../../../src/CCCageWSL.Host/EgressPolicy.cs) · [固定 DoH 上游文档](https://developers.cloudflare.com/1.1.1.1/encryption/dns-over-https/)

## 本机验收

Windows 10 企业版 22H2（10.0.19045.6456）、WSL 3.0.5.0、内核 6.18.58.1-1、Alpine 3.24.4、runc 1.5.3、Zig 0.15.2、Mihomo 1.19.34、.NET SDK 10.0.404、Desktop Runtime 10.0.15。锁定依赖离线还原、Release 构建和 Linux 夹具交叉编译均通过。Release 构建为 0 警告、0 错误。用 UI Automation 操作面板。业务验证使用合成 TCP 回显，DNS 使用本机 TLS DoH，上游按 Windows 连接 PID 归属到合成 A 或 B。验收只使用本机订阅、合成证书和合成凭据。[窗口与网络验收夹具](../../../fixtures/p3-05/workbench-proxy.ps1) · [合成服务与归属核验](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WorkbenchProxyAcceptance.cs)

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 导入与筛选 | HTTPS 订阅按指定地址获取，清单仅显示通过校验的节点 | 面板显示节点 1、3 及其协议，跳过中间不支持的一项。TLS SNI 与 GET 路径和查询匹配批准的地址。 |
| 未应用和验证中 | 初始离线，完成单项核验时仍关闭业务和 DNS | 实际 UID `20001` 的终端子进程在启动后及业务验证扣留期间均无法通过私有出口或直连访问测试端点。面板持续显示「验证中」。 |
| 首次手选 A | 业务和 DNS 均验证通过后才显示在线 | 释放业务验证后窗口显示在线。终端 TCP 回显和 UDP DNS 仅经 A，直连失败。 |
| DNS 故障 | 停止受控业务，旧连接关闭，重新应用前保持关闭 | 让 DoH 返回故障。窗口显示 DNS 故障，终端已建立的 TCP 连接关闭，新 TCP 和 DNS 均失败。DNS 故障时再次手选 A 也无法获得许可。 |
| 单独业务验证失败 | 业务不可用时，即使 DNS 恢复也保持关闭 | A 的 DNS 测试可用，合成代理拒绝业务验证目标。窗口显示业务验证失败，B 没有收到连接。 |
| 更新、版本和手选 B | 成功更新只发布待应用清单，拒绝旧版本。再次手选才更换 | 刷新后新清单显示节点 1、2，旧版本请求被拒绝。点击应用节点 2 后，终端 TCP 和 DNS 经 B，A 的 DNS 与 TCP 计数均未新增，直连仍失败。 |
| 更新失败 | 无受支持节点的更新关闭活动许可 | 窗口显示故障，旧清单不可选，更新入口保留。终端新 TCP 和 DNS 均失败。 |
| 凭据与共存 | 界面与日志不暴露凭据，其他 WSL 保持可用 | 用合成令牌和密码扫描界面自动化属性及管理宿主的标准输出和错误流，均无命中。测试名称中故意含合成秘密，面板仍只显示序号与协议。独立测试 WSL 在 6 个检查点均保持已有 TCP，并各通过 4 项新 TCP/UDP 和 4 项 DNS。 |

实测在同一产品代次先关闭一个已建立的 TCP 连接，再手动切换节点。会话转发器在该私有回环上支持重新绑定 TCP 监听，复测覆盖上一条连接结束后的再次验证。每次启用监听前均有新的许可核验。[受管转发器](../../../fixtures/p1-10/relay.c)

同一构建的两轮完整验收各留下 30 条通过记录。两份产品测试发行版最终均已停止，活动记录已释放。Debian 保持默认且停止。WSL 清单、登记、设置及服务的首末快照 SHA-256 均为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[脱敏验收记录](acceptance.txt) · [验证中](verifying.png) · [手选后在线](selected-online.png) · [更新失败关闭出口](failed-closed.png)

同一构建通过 62 条宿主管理检查、64 条导入检查、16 条引导联网检查、44 条配置生成检查、10 条核心运行检查，以及 P3-02 至 P3-04 的面板、生命周期和终端回归。P3-03 的重叠请求经同一管理管道连续提交，窗口检查观察恢复至已核验代次前的离线结果。P1-12 的五类故障与四次同节点恢复、P1-16 的在途 DNS 和现有 TCP 关闭均通过。[脱敏回归记录](regressions.txt)

## 复现

从仓库根目录准备已登记且停止的产品测试发行版与独立对照，并准备固定版 Mihomo。按仓库说明配置 .NET 离线依赖。[本机前置与构建](../../../README.md) · [独立对照](../P1-05/README.md)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -WorkbenchProxy -Permit -DnsFault
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Proxy -CaptureDirectory '.artifacts/P3-05'
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-BootstrapNetwork.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoRuntime.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Lifecycle
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Terminal
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Permit
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -DnsFault
```

| 实测工件 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `755F7620A62FF3A7671D1C687178D81BC776F0A25DBB24B70797D4A5D3646288` |
| `CCCageWSL.Workbench.dll` | `EEA02FD653F3CF432BC2729F58C45269055D8C8B5DB15449C3A447F80B8A7061` |
| `CCCageWSL.Management.dll` | `723A07A0648DEC630AE76918D9F91461285C3B579A3A8211436E2B5CB758F0E7` |
| `CCCageWSL.Host.ProxyConfig.Tests.dll` | `9FECE498AAAC9A8D10D39787452D8E2BD182949F375B57610488BBA5FE984027` |
| Linux `relay` | `6391EB3F900AC9BE7064F5897DAB0DD6FA999D4550F5D330F2415D67853047C9` |
| Linux `P3-05/probe` | `0B1A02EE57D5D0E8DFFC5B0FB20648EC81D3FD1615E4EA2885779AD415029D5C` |
| `mihomo.exe` | `513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C` |
