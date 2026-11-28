# P1-10 Windows 宿主唯一业务通道验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-10 通过。** 在实际受管普通用户上验证了非 TTY 二进制双向传输、发行版与启动代次归属，以及 Windows 网关到手选 Mihomo 节点的绑定。通道断开后已打开的连接关闭，去掉代理设置也无法直连。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [验收场景](../P0-07/README.md#场景矩阵)

## 实现和边界

- Windows 按已登记的专用发行版启动固定 Linux 帮助程序，持有进程和重定向标准流。在开始代理及每次新开流前核实归属。首次接入须匹配产品资源、启动代次与当次随机值，后续只使用绑定到这对流的固定 Mihomo 核心和节点。报文只携带 TCP 目标、流数据及关流状态。未知类型、非法长度和无效目标格式使通道失败。[定向 WSL 命令](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#run-a-specific-linux-distribution-from-powershell-or-cmd) · [宿主会话](../../../src/CCCageWSL.Host/WslBusinessSession.cs) · [通道实现](../../../src/CCCageWSL.Host/BusinessChannel.cs)
- 可信启动器先核验命名空间、降权、描述符、挂载及适用系统调用。转发器独立以 UID/GID `20002` 在已核验的私有网络命名空间监听 `127.0.0.1:1080`，保持零 capability 和 `NoNewPrivs`。Linux 两个标准流须分别为非 TTY 的只读和只写 FIFO。UID/GID `20001` 的普通负载和子进程只能经隔离内的 SOCKS5 入口提交业务。私有网络只有回环设备和回环路由。UDP、非 IP 套接字、互操作入口及外部描述符继续受限。[Linux 启动守卫](../../../fixtures/p1-04/gate.c) · [可信监督](../../../fixtures/p1-10/business.sh) · [转发器](../../../fixtures/p1-10/relay.c)
- 网关复用非公网地址及 Windows 显式路由保护策略。目标获准后，通过 Windows 回环连接核验过进程归属的 Mihomo SOCKS 端口，凭据在宿主侧发送。每个通道一次处理一条 TCP 流。本轮验收的是 IP 字面量连接，域名请求在入口拒绝，业务 DNS 和正式联网许可分别由 P1-11、P1-12 接入。[目标策略](../../../src/CCCageWSL.Host/BootstrapAddressPolicy.cs) · [Mihomo 连接](../../../src/CCCageWSL.Host/MihomoCore.cs) · [任务表](../../TASKS.md#p1-出口隔离原型)

## 环境和复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`、内核 `6.18.58.1-1`、.NET SDK `10.0.404`、Runtime `10.0.15`、Mihomo `1.19.34`、runc `1.5.3`、libseccomp `2.6.1`、Zig `0.15.2`。锁定依赖从项目缓存还原，Release 构建 0 警告、0 错误。复用 P1-03 和 P1-05 已登记的项目 WSL 发行版，校验固定版 Mihomo 后在仓库根目录运行。[WSL 资源登记](../P1-03/README.md) · [固定核心](../P1-08/README.md)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -Business
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet
```

两份 Windows 回环 Shadowsocks 对照均使用同一项目回显端点。合成 TCP 目标通过原生地址策略后，测试接入只把该固定目标映射到回显监听。正向流用真实 WSL 标准流、Windows Mihomo 和 Shadowsocks 传输。非法目标及命令用合成数据，Windows 回环和独立 WSL 的回环端口使用各自实际监听端点，IPv4/IPv6 直连探测使用文档保留地址。回显端点用连接 PID 区分授权直连正向对照、A、B 和其他来源。[验收入口](../../../scripts/Test-BusinessChannel.ps1) · [宿主测试](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslBusinessTests.cs) · [负载探测](../../../fixtures/p1-10/probe.c)

| 本轮 Linux 测试程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-10/relay` | `D0C9AD65E9F393885ECE07D8E6236F23475165EE630D6E626831A32F5120759E` |
| `.artifacts/P1-10/probe` | `13CA62DED72C2182DB1E395B219EACF28C2407D6FE111DBE5841900C8C6561EF` |

## 实测

| 场景 | 预期 | 结果 |
| --- | --- | --- |
| 归属和非 TTY | 接受持有的本实例标准流，拒绝错误资源、代次和随机值 | 两轮均由登记 `3f8b3bd0-ca8a-44d2-952d-e2e72f48c201` 的项目发行版启动。记录不同的启动代次、WSL 进程和核心 PID。转发器实际看到两条独立 FIFO。宿主报文对照中错误资源、代次和随机值均被拒绝。 |
| TCP 双向完整性 | 先从服务器收到数据，随后往返二进制负载 | 每轮从端点先收到 8 字节，随后核对 131072 字节模式数据及回显，包括 NUL、CR 和 LF。宿主记录向端点 131072 字节、向负载 131080 字节。 |
| 手选节点 | 先只经 A，明确改选后只经 B | A 轮记录 A=1、B=0，B 保持可用。换节点后旧核心入口失效，新代次只经 B。端点总计授权直连对照=1、A=1、B=1、其他=0。 |
| 受保护目标 | IPv4/IPv6 回环、私网、WSL 目标及映射回环在连接核心前拒绝 | 每轮网关拒绝 6 次，包括实际 Windows 回环、实际独立 WSL 回环、IPv6 回环、IPv4 映射回环和合成 LAN/WSL 私网。回显端点和独立 WSL 对照均无越界记录。 |
| 控制面与执行 | 业务入口只传获准 TCP，无法通过其调用 Windows 命令、修改策略或代查域名 | 实际负载的 SOCKS BIND、UDP ASSOCIATE、未知操作及域名均被拒绝。宿主拒绝未知帧、提前发送的数据帧、超长帧、域名字段和零端口。实测负载无 `/init`，启动守卫验证无互操作挂载或外部句柄。P1-02 命名管道回归拒绝通用 Windows 执行与策略修改。 |
| 通道断开和弃用代理 | 关闭旧流，之后无法新建代理流或直接连外部目标 | 每轮在持有连接时切断 Windows 到 Linux 的标准输入，两端套接字在进程回收前观测到关闭，隔离内代理端口随后拒绝连接。清除代理设置后，连接前、持有流时及断开后的 IPv4/IPv6 直连、Windows 和独立 WSL 回环探测均失败，UDP 套接字返回 `EPERM`。 |

最终复跑的 A 代次为 `81f957e7f2fe4aa189ddbc827d2d454a`，WSL/Core PID 为 `28228/26244`。B 代次为 `3749a8f314994c41b021a22ef189e17f`，WSL/Core PID 为 `16056/19828`。实际负载和子进程在连接前后均复核 UID/GID `20001`、能力为零、`NoNewPrivs=1`、`Seccomp=2`、隔离网络和 PID 命名空间以及仅指向 `/dev/null` 的 FD 0–2。

首轮发现非交互 shell 后台启动时把标准输入指向了 `/dev/null`。守卫拒绝建立业务通道且定向回收。改为在创建后台转发器前显式复制宿主读端后，最终复跑核实了两条不同的 FIFO。P1-04 启停与四类启动拒绝、P1-05 冷启动及重启的 32 次离线探测、34 项宿主回归、P1-08 固定核心及 P1-09 15 组引导联网回归均通过。

## WSL 共存与清理

独立项目 WSL 的同一条 TCP 对照连接跨越两次产品启动和两次断开。开始、A 持流、B 持流和结束的采样序号分别为 `1、18、32、36`，每次已有 TCP、4 项新业务与 4 项 DNS 均通过，`PRODUCT_HITS 0`。Debian 全程只读观察，保持默认及 `Stopped`。测试结束，两份项目 WSL 均为 `Stopped`，无活动运行记录，项目 Mihomo 进程均已退出。首末快照覆盖发行版及注册摘要、WSL 版本、公共服务和 `.wslconfig`，逐字节一致，SHA-256 为 `B9737E7B2144B2192A8B58B825569EC1B8CBB4FA671E7F4D4D496AC8A068D9DF`。本机日志保存在 `.artifacts/P1-10/`。
