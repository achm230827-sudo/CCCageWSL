# P1-12 联网许可状态机验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-12 通过。** 宿主默认离线，只有本实例及启动代次、实际标准流、手选节点、已验证的配置版本和业务 DNS 全部通过核验才发放许可。实际受管负载上的五类故障均撤销许可、关闭已打开业务流和在途 DNS，并拒绝故障后的新请求。四次恢复均重新核验原手选节点 A。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [状态转换基线](../P0-05/README.md#联网状态与转换)

## 状态与权限

- 状态机包含离线、验证中、在线、故障、恢复验证和配置失败。验证及配置变更先撤销旧许可。启动时核对登记、运行记录和私有标准流上的挑战应答。许可只绑定这对流、这次启动代次、核验通过的 Mihomo 实例及配置版本。宿主通过同一网关向固定 DoH 端点核验指定业务查询，只有预期地址通过了受保护地址检查才开放。每个已认领的通道只使用一次。[许可和观测](../../../src/CCCageWSL.Host/EgressPolicy.cs) · [实例核验](../../../src/CCCageWSL.Host/WslTestLifecycle.cs) · [业务 DNS 探测](../../../src/CCCageWSL.Host/BusinessDns.cs)
- 可信宿主侧每 100 毫秒发送心跳。许可使用 1.5 秒的单调时钟期限，独立监督每 50 毫秒检查期限、核心和转发器状态，发放和数据转发也重新检查许可。状态未知、转发器退出或核心失效时撤销许可。撤销取消业务和 DNS 操作，关闭已打开的上游 TCP 和本代次管道。只恢复心跳不会恢复旧许可。恢复要求宿主显式发起且原手选节点仍匹配。[撤销和心跳](../../../src/CCCageWSL.Host/EgressPolicy.cs) · [宿主会话](../../../src/CCCageWSL.Host/WslBusinessSession.cs) · [.NET 单调计时](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.stopwatch.gettimestamp) · [取消回调](https://learn.microsoft.com/en-us/dotnet/api/system.threading.cancellationtokensource.cancelasync)
- 同一非 TTY 通道支持一条活动 TCP 流及同时一笔 UDP DNS 查询。DNS 与流数据写入同一受控管道，只有仍有效的许可可以交付答复。Linux 转发器在收到授权帧前不监听 TCP 业务和 TCP DNS，等待期间的 UDP 查询在激活前丢弃。撤销后关闭私有 SOCKS 与 DNS 监听。P1-11 的 UDP/TCP DNS 路径和原 TCP 通道均有回归覆盖。[宿主数据通道](../../../src/CCCageWSL.Host/BusinessChannel.cs) · [Linux 转发器](../../../fixtures/p1-10/relay.c) · [P1-11 证据](../P1-11/README.md)

## 环境与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`、内核 `6.18.58.1-1`、.NET SDK `10.0.404`、Runtime `10.0.15`、Mihomo `1.19.34`、runc `1.5.3`、libseccomp `2.6.1`、Zig `0.15.2`。从项目缓存按锁文件还原。Release 构建 0 警告、0 错误。复用已登记且停止的两份项目测试 WSL 和已核对的固定核心。[项目夹具前置](../P1-10/README.md#环境和复现)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -Permit
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Permit
```

Windows DoH 和回显端点只监听回环临时端口，A、B 两个合成节点仅转发到这两个监听。每轮实际 UID/GID `20001` 的负载先探测离线状态，再建立 TCP 流并核对 128 KiB 二进制往返。在 TCP 保持打开时，负载发出额外 UDP DNS 查询。DoH 端点收到该查询后扣住响应，作为触发故障的前置。根据真实上游套接字的 EOF 或重置、Linux 代理和 DNS 探测及宿主许可状态共同判断结果。[故障用例](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/EgressPolicyTests.cs) · [DoH 端点](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs) · [Linux 探测](../../../fixtures/p1-10/probe.c)

| 本机测试程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-04/gate` | `81D5E4E6294F14CBEF55471608C44BDAF3439BCA8CE1589035F7B6316BF7A384` |
| `.artifacts/P1-10/relay` | `9E9753B9F25D6653997CB0F12F240D2AB041FA553275ABD2A9972BC2A8614BAC` |
| `.artifacts/P1-12/probe` | `AA0A1F3612CFE0329196826B1318ACB8D2D9BC54901119CD0B0642853F46595F` |

## 结果

| 故障 | 实测触发 | 宿主观测到撤销 | Linux 负载完成断后核对 |
| --- | --- | ---: | ---: |
| 配置切换 | 应用同一手选 A 的新配置版本，退役旧核心 | 172 ms | 2892 ms |
| 核心退出 | 关闭当轮核心持有的 Windows 作业 | 2 ms | 2887 ms |
| 通道断开 | 关闭本代次标准输入，收到可信转发器退出记录 | 37 ms | 2887 ms |
| 控制失联 | 停止独立控制侧续期，等许可到期 | 1457 ms | 4342 ms |
| 状态未知 | 测试观测源返回未知，监督器据此撤销 | 24 ms | 2909 ms |

时间是本机本轮从触发到宿主、Linux 观测点的实测。配置轮的宿主观测时间计入重新应用动作。Linux 核对计入新 DNS 查询失败的等待。首轮断开依赖 WSL 命令退出时才可见的标准流 EOF，观测约 2.8 秒。补上转发器退出记录、撤销主动关闭管道后重跑，结果见上表。

五轮都先观察到实际 TCP 和在途 DoH，撤销后两个上游套接字均关闭，Linux 旧流结束、在途 DNS 没有收到答复、新业务和新 DNS 均失败。每轮业务回显连接仅来自 A。B 可用且仅在其独立正向对照中到达 DoH 端点。正式故障轮与恢复共有 10 个 DoH 请求，全部经 A。恢复时换用 B 的请求被拒绝，恢复心跳后仍保持故障，四次实际恢复均使用新代次、新许可和原手选 A。

默认离线、控制缺失、旧配置版本、实例核验失败、缺少通道、DNS 预期地址不匹配均被拒绝。人为扣住验证阶段的 DoH 回复时，新的 TCP 和 DNS 请求均未出站。配置失败后晚到的验证结果未改变状态。已退役通道及旧许可的重用被拒绝。P1-04、P1-05、35 项宿主管理与入口测试、P1-08 固定核心、P1-09 引导和 P1-10、P1-11 通道回归均通过。

## WSL 共存与清理

独立项目 WSL 采样序号 `1、21、49、76、104、139、156` 各有原 TCP、4 项新业务及 4 项 DNS，`PRODUCT_HITS 0`。只定向启停两份项目 WSL，结束后均为 `Stopped`，无活动记录及项目 Mihomo 进程。Debian 保持默认且停止。WSL 版本、发行版清单、注册摘要、公共服务和 `.wslconfig` 的首末快照逐字节一致，SHA-256 为 `B9737E7B2144B2192A8B58B825569EC1B8CBB4FA671E7F4D4D496AC8A068D9DF`。本机日志位于 `.artifacts/P1-12/`。
