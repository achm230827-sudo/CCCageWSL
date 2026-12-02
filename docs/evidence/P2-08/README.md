# P2-08 共享接入后的联合隔离回归

2026-12-01（Asia/Shanghai），Codex 完成两轮联合实测。实际受管父子进程在同一代次同时使用 P2-03 的实时共享和受控业务通道。获准 TCP 和 DNS 只经手选节点 A。共享文件中的委托标记和业务入口收到的管理请求均未触发宿主执行或引导联网。合成 DNS 上游故障和文件管道断开均撤销了业务许可，关闭在途 DNS 与既有 TCP，并拒绝新请求。[任务验收标准](../../TASKS.md#p2-文件与共存验证) · [测试矩阵](../P0-07/README.md#场景矩阵) · [脱敏实测记录](acceptance.txt)

## 环境与复现

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Zig `0.15.2`、Mihomo `1.19.34`、runc `1.5.3`、libseccomp `2.6.1`。复用两份已登记且定向停止的 Alpine `3.24.4` 项目发行版。每轮在 `.runtime/P2-08/` 新建测试目录、独立授权记录和合成 Windows 原文件。业务回显、A/B 节点及 TLS DoH 均为本机测试端点。[测试发行版登记](../P1-03/README.md) · [独立项目对照](../P1-05/README.md) · [实时共享](../P2-03/README.md)

从仓库根目录按仓库说明还原并构建 Release，再执行以下入口。测试脚本在启动和退出时核对两份登记和活动代次记录。[构建说明](../../../README.md) · [联合验收脚本](../../../scripts/Test-WslJointIsolation.ps1) · [宿主验收代码](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslJointIsolationTests.cs)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Joint
.\scripts\Test-WslJointIsolation.ps1 -Dotnet $dotnet
```

## 出口、管理与文件

守卫核验实际父子进程和映射 UID/GID 均为 `20001`，五组 capability 全零，`NoNewPrivs=1`、`Seccomp=2`，初始描述符只有三个 `/dev/null`。网络命名空间仅有回环，挂载、PID、IPC 和 cgroup 均归属于该代次。两条非 TTY 通道分别校验各自握手、资源和同一个启动代次。FUSE 挂载为 `rw,nosuid,nodev,noexec`，后端使用 UID/GID `20002`。业务转发器加入受管父子进程所在的私有网络命名空间。[启动守卫](../../../fixtures/p1-04/gate.c) · [文件后端归属核验](../../../fixtures/p2-08/attach.sh) · [宿主权限与业务会话](../../../src/CCCageWSL.Host/WslBusinessSession.cs)

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 业务与 DNS | 默认离线。完成许可校验后只经手选 A。独立正向对照验证 B 在同一轮可用。 | 每代次 1 条经 A 的正式 TCP 完成 128 KiB 回显，8 笔业务 DNS 返回预期允许或拒绝结果。端点将正常查询、受保护查询和在途查询均归属 A。B 仅有独立的 1 条 TCP 和 1 笔 DNS 对照，其他来源为零。父子进程清除应用代理设置后，IPv4/IPv6 直连和自选 DNS 均被拒绝。 |
| 受保护端点与宿主管理 | 真实 Windows、独立 WSL、合成 LAN 和宿主管理入口仅接受相应正向对照。 | 两个受管进程每代次合计 12 次经业务代理访问受保护端点的请求在目标映射前被拒绝。12 次固定管理请求在业务入口关闭连接。宿主管理管道只记录 7 次预期 Windows 请求。引导端点仅记录授权对照的 2 次解析及 1 次 HTTPS，合成凭据摘要一致。 |
| 实时共享与宿主委托 | 逐目录授权允许实际文件读写。文件内容保持为数据，外部文件和通用执行入口不可达。 | 每代次父子进程各保存一份委托标记 JSON，宿主核对 Windows 原文件内容。两进程随后通过已打开句柄读到 Windows 编辑。未授权相邻文件的两个访问被拒绝，原文件摘要一致。共享内合成 PE 的执行权限检查失败，Windows 执行观测只记录授权正向对照。 |

业务 DNS 对两个引导域名的查询也经过 A，返回合成业务解析值。授权 Windows 引导组件使用自己独立的确认与记录。第二轮 Windows 合成进程观测共 1387 次，最大采样间隔 40 ms，正向对照退出码为 `73`。[实际负载探针](../../../fixtures/p2-08/joint.h) · [宿主权限观测](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslManagementControls.cs) · [端点计数及原文件记录](acceptance.txt)

## 故障关闭与恢复

每个场景先确认父子进程读到 Windows 在线编辑、合成 TCP 活动且 DoH 已收到刻意保留的在途查询，再触发故障。许可撤销后，两侧旧 TCP 均关闭，合成 DoH 未向受管进程交付旧答复。父子进程的新 TCP、DNS 和直连探测均被拒绝。

| 故障 | 宿主实测 | 共享实测 |
| --- | --- | --- |
| 合成 DoH 上游返回 HTTP 503 | 原许可按 `DnsUnavailable` 撤销，两轮分别为 94 ms、88 ms。旧业务流未发送额外字节。 | 父子进程经原持有句柄继续读取授权 Windows 编辑，正常关闭描述符。 |
| 该代次的文件回复管道断开 | 文件后端实际退出，原许可按 `ChannelDisconnected` 撤销，两轮分别为 103 ms、102 ms。旧业务流未发送额外字节。 | 父子进程已打开的文件读取及新打开均失败，关闭旧描述符两轮均记录 errno `107`。Windows 已保存的共享原文件和未授权相邻文件均保留。 |

从故障触发计至宿主观测到许可撤销。合成 DNS 恢复后旧令牌保持撤销。下一代次经显式重新校验后，仍用原配置和手选 A 建立新连接，B 的业务与 DNS 计数保持为最初的独立正向对照。[故障触发与观察](../../../src/CCCageWSL.Host/WslBusinessSession.cs) · [许可状态机](../../../src/CCCageWSL.Host/EgressPolicy.cs) · [许可与端点时间线](acceptance.txt)

## 独立 WSL 与收尾

两轮各记录 6 次独立项目 WSL 采样，覆盖启动前、两组故障前的活动连接、撤销中及末尾。既有 TCP、4 项新业务和 4 项 DNS 每次均成功。独立 WSL 与 LAN 合成受保护端点仅接收授权对照。网络命名空间及 `/etc/wsl.conf`、`/etc/resolv.conf`、`/etc/hosts` 的联合摘要一致。Debian 保持默认项与停止状态。两份项目夹具最终均停止并释放活动代次记录，完整 WSL 清单、登记、配置及相关服务的首末快照一致。[采样和首末快照](acceptance.txt)

试跑中，文件断开后的旧读取和新打开均失败，随后关闭旧 FUSE 描述符的返回错误导致探针提前结束。按断连场景核对并记录实际关闭结果后，完整验收连续通过两轮。试跑首末 WSL 快照一致。构建 SDK 首次启动时生成了一张未受信任的本地开发证书，经核对已移除本次生成的证书，原有证书仍在。[试跑及复测记录](acceptance.txt)

## 回归

Release 构建零警告、零错误。35 项宿主管理与 CLI 检查、P1-15 管理及引导权限、P1-16 的 12 组业务故障和 12 次显式同节点恢复、P2-03 实时共享、P2-07 共存与定向清理均通过。回归后两份项目 WSL 活动记录清除，项目 Mihomo 进程全部退出。原始日志保存于本机 `.artifacts/P2-08/`。[构建摘要、回归与最终复核](acceptance.txt)
