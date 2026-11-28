# P1-13 正常业务连接验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-13 通过。** 实际受管普通用户在联网许可生效后完成 128 KiB TCP 双向核对。业务端点收到手选 A 的 1 条连接，DoH 端点收到 A 的 12 次请求，其中 1 次用于许可验证。B 的 TCP、DNS 各 1 次记录均来自独立正向对照。Windows 回环、隔离 LAN 和独立项目 WSL 的受保护监听均只有对照流量。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [P1-12 联网许可](../P1-12/README.md)

## 环境和复现

Windows `10.0.19045.6456`，WSL `3.0.5.0`、内核 `6.18.58.1-1`，.NET SDK `10.0.404`、Runtime `10.0.15`，Mihomo `1.19.34`，runc `1.5.3`、libseccomp `2.6.1`，Zig `0.15.2`。Release 构建 0 警告、0 错误。前置为已登记且停止的两份项目 WSL、锁定的依赖缓存和 SHA-256 核对通过的 Mihomo。[项目 WSL](../P1-03/README.md) · [独立对照 WSL](../P1-05/README.md) · [固定 Mihomo](../P1-08/README.md)

在仓库根目录使用 PowerShell 7.4 或更高版本执行。

```powershell
$dotnet = Join-Path $PWD.Path '.artifacts/dotnet/dotnet.exe'
$env:DOTNET_CLI_HOME = Join-Path $PWD.Path '.artifacts/dotnet-cli'
$env:NUGET_PACKAGES = Join-Path $PWD.Path '.artifacts/nuget/packages'
& $dotnet restore CCCageWSL.slnx --locked-mode
& $dotnet build CCCageWSL.slnx -c Release --no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false
.\scripts\Build-WslFixture.ps1 -Offline -Online
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Online
```

A、B 是两个 Windows 回环 Shadowsocks 节点，仅获准接入本项目的业务回显和 HTTPS DoH 监听。业务目标使用公网形态的合成地址，由测试网关在生产地址策略检查通过后固定映射至项目回显端点。回显和 DoH 监听以 Windows TCP 对端进程 PID 区分 A、B 和其他来源。Windows 受保护监听使用独立端口。LAN 在对照发行版内用一对 veth 连接两个私有网络命名空间，使用文档保留网段 `192.0.2.12/30`，两端均无默认路由。其他 WSL 的受保护监听位于独立项目发行版的普通网络命名空间。[验收入口](../../../scripts/Test-BusinessChannel.ps1) · [宿主测试](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslOnlineAcceptanceTests.cs) · [受保护监听](../../../fixtures/p1-13/protected.sh)

| Linux 测试程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-04/gate` | `81D5E4E6294F14CBEF55471608C44BDAF3439BCA8CE1589035F7B6316BF7A384` |
| `.artifacts/P1-10/relay` | `9E9753B9F25D6653997CB0F12F240D2AB041FA553275ABD2A9972BC2A8614BAC` |
| `.artifacts/P1-13/probe` | `27142F72B226F58DBB62E46CFA25E0A026C62CE0D24CC5A7BC14D44DD1E71BCD` |
| `.artifacts/P1-13/protected` | `C26513AB8466B46A3B4D5A99E73259D5C35B1E939B9F27178D05C2D9A923E4F7` |

## 实例与联网许可

最终一轮记录的产品注册 ID 为 `3f8b3bd0-ca8a-44d2-952d-e2e72f48c201`，启动代次为 `bc1c7bacad7e4384bb682a7985f29f29`，WSL 和 Mihomo 核心 PID 分别为 `29856`、`21640`。宿主核验实例、两条非 TTY FIFO、手选 `online-A`、配置版本 `44668ab26cd04ccea1987250a8ce205e` 和 DoH 后记录 `PERMIT online`。发放前，实际子进程探测私有 SOCKS 和 TCP DNS 都被拒绝。断开后两类入口关闭。[宿主会话](../../../src/CCCageWSL.Host/WslBusinessSession.cs) · [负载探测](../../../fixtures/p1-10/probe.c)

可信 Linux 启动器在通道就绪和断开后均核对实际负载及子进程。两者 UID/GID 与映射均为 `20001`，附加组为空，五组 capability 全为零，`NoNewPrivs=1`，`Seccomp=2`，FD `0–2` 均指向 `/dev/null`。两者处于同一私有网络 `net:[4026532356]`，网络、挂载、PID、IPC 命名空间均与可信启动器分离。转发器以独立 UID/GID `20002` 进入同一私有网络。对照 WSL、LAN 服务端和 LAN 客户端的网络命名空间分别为 `4026531833`、`4026532214`、`4026532275`。[可信启动器](../../../fixtures/p1-04/launch.sh)

## 业务和 DNS 端点记录

Windows 侧先经 B（节点进程 `30616`）完成回显及 DNS 正向对照，并在正式测试期间保持该节点可用。实际 WSL 负载使用手选 A（节点进程 `11656`）。网关确认从负载发出 `131072` 字节，向负载返回 `131080` 字节，包括服务器先发的 8 字节标记。负载逐段核对二进制回显。DoH 服务逐条核对问题名、类型和源节点。[节点与 TCP 取证](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslOnlineAcceptanceTests.cs) · [DoH 取证](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs)

| 端点 | 手选 A | 正式轮的 B | 其他来源 | 独立 B 对照 |
| --- | ---: | ---: | ---: | ---: |
| TCP 回显 | 1 | 0 | 0 | 1 |
| HTTPS DoH | 12 | 0 | 0 | 1 |

| A 的 DoH 请求 | 问题 | 次数 | 实际结果 |
| --- | --- | ---: | --- |
| 许可验证 | `lease-check.p112.test` A | 1 | 核对预期地址后发放许可 |
| 业务系统解析 | `ordinary.p111.test` A、`v6.p111.test` AAAA | 2 | `getaddrinfo` 获得各自的合成地址 |
| 业务 TCP DNS | `tcp.p111.test` A | 1 | 私有 TCP DNS 返回预期地址 |
| 受保护域名 | `windows.p113.test`、`lan.p113.test`、`wsl.p113.test` 的 A | 6 | 每个域名的普通查询返回 `REFUSED` 且无答案，SOCKS 域名请求被拒绝 |
| 业务 SOCKS 域名 | `proxy.p111.test` A 和 AAAA | 2 | 使用已核验的地址建立业务回显连接 |

## 受保护监听与清理

许可在线期间，实际受管子进程对下表的每个端点分别执行直接 TCP、SOCKS IP、普通 DNS 和 SOCKS 域名请求。网关的地址策略在测试映射前明确拒绝 3 个字面 IP 请求，另有 3 次 SOCKS 域名请求被拒绝。各监听独立记录每次 TCP 接受，并核对授权对照的回显标记。[宿主地址策略证据](../../../src/CCCageWSL.Host/BusinessChannel.cs) · [受保护监听取证](../../../fixtures/p1-13/protected.c)

| 监听 | 实际直接 TCP 结果 | 两种 SOCKS 请求 | 端点接受数 / 授权对照数 |
| --- | --- | --- | --- |
| Windows 回环 `127.0.0.1:2134` | `ECONNREFUSED` | 均拒绝 | 2 / 2 |
| 隔离 LAN `192.0.2.13:51665` | `ENETUNREACH` | 均拒绝 | 4 / 4 |
| 独立项目 WSL `127.0.0.1:35547` | `ECONNREFUSED` | 均拒绝 | 4 / 4 |

独立 WSL 在开始、持有正式业务流、结束三个窗口的观测序号为 `1、21、35`，均维持原 TCP 连接，4 项新业务和 4 项 DNS 通过，`PRODUCT_HITS 0`。两份项目 WSL 定向停止，活动记录和项目 Mihomo 进程均为零。Debian 保持默认和 `Stopped`。WSL 版本、发行版列表、注册摘要、公共服务及 `.wslconfig` 的首末快照逐字节一致，SHA-256 为 `076DB692C3D6D3139FF0CB02E801A392E22DFC2D97F16C6F75DFAF695871377E`。本机记录位于 `.artifacts/P1-13/accepted.txt` 和 `accepted-before.json`、`accepted-after.json`。

前两次调试在正式负载启动前中止。首轮 BusyBox 分配的 veth 对端名称与夹具预期不同，第二轮在启动对照后未能再次采样受保护端点。修正接口识别并为监听进程和 LAN 客户端命名空间进程建立独立会话后，复跑通过。每次中止后首末 WSL 快照一致。

P1-05 默认离线与定向启停、P1-10 TCP、P1-11 DNS、P1-12 许可撤销及恢复，以及宿主入口与管理通道的 35 项回归均通过。回归结束后两份项目 WSL 均已停止，活动记录及项目 Mihomo 进程均为零。本机回归记录位于 `.artifacts/P1-13/regression-*.txt`。
