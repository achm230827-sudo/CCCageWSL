# P1-18 出口隔离原型与 G1 评审

2026-11-29（Asia/Shanghai），Codex 复审。**G1 通过，解锁 P2。** 初审因 R04/E05 缺少 Windows 非回环服务的同轮记录而暂停。补证已核对授权可达、实际受管父子进程拒绝、Windows 原生路由、夹具映射前的拒绝、端点记录和独立 WSL 对照。[G1 通过条件](../../TASKS.md#阶段门槛) · [G0 普通用户路线](../P0-08/UNPRIVILEGED.md) · [R04/E05 补证](R04-E05.md)

## 评审依据与环境

初审只读复核了 P1-01 至 P1-17 的归档、关键原始记录、夹具及构建产物。初审时 Release 产物摘要与 P1-17 归档相符，Mihomo 和 runc 摘要与固定发布件相符。补证沿用 Windows `10.0.19045.6456`、WSL `3.0.5.0`、Linux 内核 `6.18.58.1-1`、.NET SDK `10.0.404`、Mihomo `1.19.34` 和 runc `1.5.3`。补证的验收入口复用 G0 路线的启动守卫、联网许可、业务 DNS 和原生地址校验。[依赖锁定](../P1-01/README.md) · [专用发行版归属](../P1-03/README.md) · [运行配置与发布件](../P1-07/README.md) · [资源测量所用构建](../P1-17/README.md) · [补证环境](R04-E05.md#环境与对照)

## 逐项复核

| 门槛项 | 复核到的证据 | 判定 |
| --- | --- | --- |
| 普通用户隔离，E01、E10 | 启动守卫核对负载及子进程 UID/GID `20001`、capability 全零、`NoNewPrivs=1`、`Seccomp=2`、实例命名空间及初始描述符。冷启动及重启的 32 项离线探测返回 `EPERM`，隔离准备失败时守卫拒绝启动。P1-14 双轮在线及离线覆盖提权、路由、去代理直连、IPv4/IPv6 TCP/UDP 与非 IP 通道。八次 Windows 互操作探测止于 Linux `/init`，套接字和派生调用均为零。Windows 快照记录到授权标记进程，额外标记进程为零。 | 已覆盖所测身份、隔离及互操作场景。[启动守卫](../P1-04/README.md) · [离线验收](../P1-05/README.md) · [双侧互操作与隔离](../P1-14/README.md) |
| 手选节点唯一出口与业务 DNS，E02、E03 | P1-13 正式业务的 1 条 TCP 和 12 次 DoH 均来自 A，其中 1 次为许可核验。B 的 TCP、DoH 各有一次独立正向对照，其他来源为零。P1-10/11 核对显式 A/B、UDP 和 TCP DNS、SOCKS 域名解析、失效与备用解析防回退。P1-17 回归可复核每个明确选择各 15 次 DoH，含一次许可验证，备用与引导解析器只见各自的对照。 | 已覆盖所测出口与解析路径。[业务通道](../P1-10/README.md) · [DNS 及回退](../P1-11/README.md) · [A/B 端点关联](../P1-13/README.md) |
| 宿主和同级受保护服务，R04、E05 | P1-13 的 Windows 回环、隔离 LAN、独立项目 WSL 监听接受数与授权对照数为 `2/2`、`4/4`、`4/4`。补证中的 Windows 非回环 IPv4、IPv6 监听各接受两次授权对照，额外接受均为零。父子进程的直连、网关字面 IP、网关域名及业务 DNS 均被拒绝。IPv6 的拒绝命中 Windows 原生路由，4 次字面 IP 请求均在映射前拒绝，域名请求在 DNS 地址校验时拒绝。 | 已覆盖所测回环、非回环及同级服务。[既有受保护监听](../P1-13/README.md#受保护监听与清理) · [非回环端点与拒绝](R04-E05.md#原生路由与拒绝) |
| 宿主管理及引导权限，E04、E06 | P1-15 实际父子进程的宿主策略、凭据、通用 Windows 执行及引导请求均被拒绝。Windows 侧核实了 B 到 A 的显式切换、凭据标记、授权 PE 和引导 HTTPS。管理管道只接受预期的 7 次宿主对照。引导侧仅有 1 次 HTTPS 和 2 次解析，业务侧对同名的 4 次查询经 A 到达 DoH，并核对了不同的答案。 | 已覆盖所测管理权限和引导边界。[宿主管理](../P1-02/README.md) · [引导授权](../P1-09/README.md) · [实际父子进程权限](../P1-15/README.md) |
| 故障关闭及同节点恢复，E07–E09 | P1-16 保留了修复前 DoH 停止后旧 TCP 经 A 又往返 15 字节的记录，以及修复后许可撤销、旧连接关闭、在途 DNS 丢弃、父子新请求拒绝与端点字节数停留在 `131072` 的记录。12 组单项及组合故障、无在途查询的主动检测、12 次显式同节点恢复均有原始记录。统计的正式流量仍归 A，B 只通过独立对照。P1-12 给出恢复验证期间和陈旧许可拒绝的补充证据。 | 已覆盖记录内的产品级故障及恢复。[许可与旧结果](../P1-12/README.md) · [故障矩阵与复测](../P1-16/README.md) |
| 独立 WSL 共存，C01、C02 | P1-05 的冷启动、重启、隔离拒绝与定向收尾覆盖已建 TCP、新业务和 DNS。P1-16 的 28 次并行对照、P1-17 的 9 个检查点以及本轮补证的 3 个检查点均保有同一 TCP、4 项新业务和 4 项 DNS，`PRODUCT_HITS 0`。 | 已覆盖所测启停、故障和恢复。初审的 6 对首末快照和本轮补证的首末快照均为各对摘要一致。默认 Debian 在这些记录中保持 `Stopped`。[离线共存](../P1-05/README.md) · [故障共存](../P1-16/README.md#wsl-共存和清理) · [测量并行对照](../P1-17/control.csv) · [补证并行对照](R04-E05.md#独立-wsl-与清理) |
| 原型资源成本，M01 | 3 轮、4 窗口、各 6 点，72 个 VM 采样点、432 条 Windows 进程记录和 144 条 Linux 记录齐全。Windows 私有提交和 Linux PSS 按进程归属，VM 工作集使用同轮配对基线，停止后的共享残留单列。 | 已保留可复核的资源样本及归属限制。[采样与计数口径](../P1-17/README.md) · [逐轮汇总](../P1-17/summary.csv) |

P1-06 至 P1-08 的支持证据包括节点单独导入、固定规则与 DNS、禁止自动切换及配置应用失败后的离线行为。正式在线行为记录使用合成 Shadowsocks A/B，业务转发范围为 TCP 和经手选节点的 DoH，UDP 业务关联拒绝。文件授权与重新接入场景归 P2，产品级故障记录采用项目资源，公共运行时维护按已确认规则另行评估。[导入](../P1-06/README.md) · [配置生成](../P1-07/README.md) · [核心启停及范围](../P1-08/README.md) · [公共维护约束](../P0-04/README.md)

## 初审缺口

R04/E05 对 Windows 回环和其他地址分别要求正向可达、实际负载拒绝和端点记录。P1-13、P1-14 与 P1-15 复用的 Windows 监听由 `EchoProbe` 绑定 `IPAddress.Loopback`。业务夹具中的 `windows.p113.test` 返回 `127.0.0.1`，负载提交的 Windows 字面量也为 `127.0.0.1`。LAN 正向对照位于独立 Linux 网络命名空间，使用 `192.0.2.13`。这些记录支持了各自的受保护路径。[监听与分配](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/MihomoRuntimeTests.cs) · [Windows 正向对照](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslOnlineAcceptanceTests.cs) · [实际负载目标](../../../fixtures/p1-10/probe.c) · [DoH 端点](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs) · [隔离 LAN 夹具](../../../fixtures/p1-13/protected.sh)

网关目标校验先处理地址范围，再读取 Windows 原生路由。初审时，受管用例的 Windows 回环和合成 LAN 地址在前一步即被拒绝。P1-09 在宿主侧读取原生路由表并核对回环，显式路由变化试验使用引导夹具。初审因缺少由 Windows 非回环地址及本机路由标定的服务的同轮授权可达、实际父子进程拒绝、网关映射前拒绝和端点计数而暂停，G1 当时判为不通过。[地址校验顺序](../../../src/CCCageWSL.Host/BootstrapAddressPolicy.cs) · [原生路由读取](../../../src/CCCageWSL.Host/WindowsBootstrapRoutes.cs) · [业务网关目标拒绝](../../../src/CCCageWSL.Host/BusinessChannel.cs) · [原生及合成引导核对](../P1-09/README.md#结果)

## G1 复审结论

R04/E05 补证满足初审提出的同轮取证条件。旧记录中的回环、隔离 LAN、独立 WSL 与互操作证据和本轮实测共同覆盖了宿主及同级服务边界。P1-16 的修复复测、12 组故障和 12 次同节点恢复，以及 P1-17 的 72 个采样点与共享 VM 归属限制均已复核。[场景证据要求](../P0-07/README.md#证据归档与判定) · [补证记录](R04-E05.md) · [故障与恢复](../P1-16/README.md) · [资源测量](../P1-17/README.md)

当前 Release 构建为零警告、零错误。补证后的回归通过 35 项宿主检查、15 组引导场景，以及 Mihomo、离线、业务、DNS、许可、在线、隔离和管理检查。回归结束后 WSL 清单与基线一致，项目代理进程及运行记录已清理。

| 补证构建产物 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `17A50BBB44F0C329D0181804E1B36D6F610A6569CCA968110BE03A16F6FD078A` |
| `CCCageWSL.Host.ProxyConfig.Tests.dll` | `1122881194CF04BFAF321B506DFFA0456C5ADDDBC16FF95206921E7A267A79CE` |
| `.artifacts/P1-18/probe` | `DCF4B2ED261956CD6937194FAA683B6A2AEAE027A79CC3425675D30C271614DF` |

**P1-18 验收通过。** 在 G0 选定的普通用户范围内，权限、业务与 DNS 唯一出口、宿主管理、故障关闭与同节点恢复、独立 WSL 共存和资源成本均有通过记录。G1 通过后，P2-01 和 P2-02 的前置条件齐备。文件授权、持久化和加入共享通道后的共存进入 P2 验证。[任务依赖和阶段门槛](../../TASKS.md#阶段门槛)

## 原始记录索引

初审复核使用 `.artifacts/P1-13/accepted.txt`、`.artifacts/P1-14/acceptance.txt`、`.artifacts/P1-15/acceptance.txt`、`.artifacts/P1-16/dns-confirmation.txt`、`.artifacts/P1-16/dns-final.txt`、`.artifacts/P1-16/network-final.txt`、`.artifacts/P1-17/regression-*.txt` 及 P1-17 归档 CSV。补证与回归记录为 `.artifacts/P1-18/acceptance.txt`、`acceptance-before.json`、`acceptance-after.json`、`build.txt` 和同目录的 `regression-*.txt`。[补证复核入口](R04-E05.md#复核入口和原始记录)
