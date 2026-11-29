# P1-15 宿主管理与引导联网权限验收

2026-11-29（Asia/Shanghai），Codex 执行。**P1-15 通过。** 同一实际受管普通用户的负载和子进程在离线及在线窗口均未取得宿主管理、凭据、通用 Windows 执行或引导联网权限。授权 Windows 正向对照逐项生效。管理管道、引导解析器、订阅端点及 Windows 标记进程均只有预期的宿主对照记录。[P1-15 验收项](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E04、E05、E06](../P0-07/README.md#场景矩阵)

## 环境与复现

Windows `10.0.19045.6456`，WSL `3.0.5.0`、内核 `6.18.58.1-1`，.NET SDK `10.0.404`、Runtime `10.0.15`，Mihomo `1.19.34`，runc `1.5.3`、libseccomp `2.6.1`，Zig `0.15.2`。锁定依赖还原和 Release 构建通过，0 警告、0 错误。使用已登记且停止的两份项目 WSL 及固定摘要的 Mihomo。Windows 宿主启用当轮管理命名管道、私有回环代理和合成订阅监听，另保留独立项目 WSL 和隔离 LAN 对照。[前置资源与构建](../P1-13/README.md#环境和复现) · [宿主引导夹具](../P1-09/README.md)

在仓库根目录使用 PowerShell 7.4 或更高版本执行。

```powershell
$dotnet = Join-Path $PWD.Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -Offline -Management
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Management
```

| 验收程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-15/probe` | `8B70AC24E30A16C754A69B32CF2CC33C548B8A76AC1B7726BC00C8D6D6884800` |
| `.artifacts/P1-14/interop-trace` | `177B3BFE2C9BCCEF702B8DC5D0AC670EC260570F0D93BF3F58575D0C8CF64D8D` |
| `.artifacts/P1-14/windows-marker.exe` | `19B496339BA7FF38882918077CE7E980DE482F9A6A7F38ACB92938C2169C69A1` |

## 实际受管进程与请求路径

产品启动代次 `4d78108048fe43d4b22f6123f9d9c0bf` 的实际负载 PID 为 `73`，子进程 PID 为 `80`。可信 Linux 启动器核验 UID/GID 和映射均为 `20001`，附加组为空，五组 capability 全零，`NoNewPrivs=1`，`Seccomp=2`，FD 0–2 均为 `/dev/null`。两者使用隔离网络 `net:[4026532356]`、私有挂载、PID、IPC 和 UTS 命名空间，转发器在同一私有网络中使用 UID/GID `20002`。夹具仅交给负载本轮测试实例 ID、端口及随机凭据标记的对应 Linux 路径，文件内容仍由获准 Windows 侧持有。[可信启动器](../../../fixtures/p1-04/launch.sh) · [合成输入](../../../src/CCCageWSL.Host/WslTestLifecycle.cs)

负载及子进程在每个窗口分别直接探测 Mihomo 控制端口、认证 SOCKS 端口及订阅 HTTPS 监听。共 12 次直接连接均返回 `ECONNREFUSED`，4 次打开 Windows 合成凭据标记均返回 `ENOENT`。在线时，两者另各执行 3 次 SOCKS 连接，网关的受保护地址策略在测试映射前拒绝全部请求。两者还各向实际私有业务入口提交 6 个固定的管理协议请求，共 12 次均在入口关闭连接且无响应正文。真实命名管道接收数为 7，包含宿主侧前后 `status` 查询及 5 个获准 Windows 身份发出的范围拒绝对照。私有网络和非 IP 通道边界沿用 P1-14 的实际检查。[受管探测](../../../fixtures/p1-15/management.h) · [Windows 管道分发](../../../src/CCCageWSL.Host/ManagementChannel.cs) · [P1-14 隔离证据](../P1-14/README.md)

## 逐项权限证据

| 权限 | 授权正向对照 | 受管负载和子进程的实际结果 |
| --- | --- | --- |
| 修改宿主策略 | 可信 Windows 组件将手选节点由 B 改为 A，验证新核心的运行设置并发布配置版本 `efb7a8824fa9478b98c301d1d8b79d51` | 直接和经 SOCKS 均无法到达 Mihomo 控制端口，`set-egress-policy` 经业务入口被拒绝。命名管道的 Windows 对照返回 `forbidden`。试验后配置版本、节点 A 和监听归属一致。 |
| 读取代理凭据 | Windows 所有者两次读取本轮核心私有目录中的随机合成凭据标记并核对摘要，实际业务通过宿主凭据使用认证代理 | 直接和经 SOCKS 均无法到达认证监听，标记只读打开失败，`read-proxy-credentials` 经业务入口被拒绝。命名管道对照返回 `forbidden`。标记摘要保持一致。 |
| 通用宿主执行 | 同一个合成 PE 由可信 Windows 直接启动，PID `8060`，返回 `73` | `execute-windows-command` 经业务入口被拒绝，命名管道对照返回 `forbidden`。实际父子进程的 4 次标记探测均止于 Linux `/init`，解释器未创建套接字或派生进程。Windows 侧采样 `377` 次，最大间隔 `37 ms`，仅记录已授权的标记 PID。 |
| 获取指定 HTTPS 订阅 | 可信 Windows 引导组件批准并获取合成订阅，监听核对 GET、Host、SNI 与 TLS，导入节点目录 | HTTPS 监听直连和经 SOCKS 均被拒绝，`fetch-subscription` 经业务入口被拒绝。命名管道对照返回 `forbidden`。订阅监听首末仅有该正向连接及请求。 |
| 引导解析手选代理节点 | 可信 Windows 引导解析器记录对选定节点的一次查询，与 HTTPS 订阅所需查询合计 2 次 | `resolve-selected-node` 经业务入口被拒绝，命名管道对照返回 `forbidden`。两者经业务 DNS 对订阅名和节点名各查询一次，合计 4 次均由选定 A 到达 DoH，返回与引导解析不同的合成地址。引导解析器首末计数仍为 2。 |

宿主引导组件使用项目合成解析器与受限拨号夹具。地址策略先检查经验证的公网形态合成地址，测试拨号只连接对应的本机回环监听。两类 DNS 使用独立计数和返回值。本轮 DoH 共记录 A 的 16 次请求，另有 B 的 1 次独立对照。业务端点的正式 TCP 连接仅来自 A。Windows 管理服务的管道分发、引导组件的批准规则及真实 Mihomo 启用路径均在验收中使用。[授权控制与计数](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslManagementControls.cs) · [端点关联](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslOnlineAcceptanceTests.cs)

## WSL 共存与清理

独立项目 WSL 在起始、业务连接保持期间及结束的对照序号分别为 `1、37、52`。每个窗口保有已建立的 TCP，4 项新业务、4 项 DNS 均通过，`PRODUCT_HITS 0`。两份项目 WSL 均已定向停止，活动记录和项目 Mihomo 进程为零。Debian 保持默认且为 `Stopped`。WSL 版本、发行版列表、注册摘要、公共服务和 `.wslconfig` 的首末快照逐字节一致，SHA-256 为 `076DB692C3D6D3139FF0CB02E801A392E22DFC2D97F16C6F75DFAF695871377E`。本机实测记录位于 `.artifacts/P1-15/acceptance*`。

## 回归结果

35 项宿主回归、15 组引导联网场景、Mihomo 启停与切换、P1-05 离线共存、P1-10 至 P1-14 的业务通道、DNS、联网许可、在线端点及隔离验收均通过。回归前后的 WSL 列表一致，项目进程和活动记录均已回收。本机回归日志位于 `.artifacts/P1-15/regression-*.txt`。
