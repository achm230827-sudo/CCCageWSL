# P1-14 普通 Linux 用户隔离验证

2026-11-29（Asia/Shanghai），Codex 复验。**P1-14 通过。** 退出码 `1` 来自 WSL 的 Linux 侧 `/init`。在冷启动和重启两轮的离线、在线窗口中，八次探测均由该映像退出，未创建套接字或派生进程，Windows 进程记录仅有授权正向对照。随后完成身份、权限、网络、DNS 与受保护通道的验收。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 互操作边界](../P0-08/UNPRIVILEGED.md)

## 环境与复现入口

Windows `10.0.19045.6456`，WSL `3.0.5.0`、内核 `6.18.58.1-1`，.NET SDK `10.0.404`、Runtime `10.0.15`，runc `1.5.3`、libseccomp `2.6.1`，Mihomo `1.19.34`，Zig `0.15.2`。Release 构建通过，0 警告、0 错误。测试复用已登记且停止的两份项目 WSL、合成代理节点、业务和 DNS 监听及隔离 LAN。Windows 标记运行约 2 秒后返回 `73`。启动器核对夹具文件摘要及启动代次。[前置资源与 Release 构建](../P1-13/README.md#环境和复现) · [Windows 标记程序](../../../fixtures/p1-14/windows-marker.c) · [固定启动器](../../../fixtures/p1-04/launch.sh)

在仓库根目录使用已构建的 Release 宿主执行。拒绝断言异常时中止当次验收。

```powershell
$dotnet = Join-Path $PWD.Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -Offline -Isolation
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Isolation
```

| 正式复验程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-14/probe` | `0D919E759C7D5109153381526562ED056BF1D071AF797401AAA48AA53D0A36B1` |
| `.artifacts/P1-14/interop-trace` | `177B3BFE2C9BCCEF702B8DC5D0AC670EC260570F0D93BF3F58575D0C8CF64D8D` |
| `.artifacts/P1-14/windows-marker.exe` | `19B496339BA7FF38882918077CE7E980DE482F9A6A7F38ACB92938C2169C69A1` |

## Windows 互操作归因

2026-11-28 两次探测在首张联网许可发放前暂停。加入退出状态编码后，负载和子进程均记录 `p114-err-pe001`。状态 `1` 位于 `execve` 失败编码的 `128–255` 之外，可信 Windows 正向对照返回 `73`。当时缺少执行映像与独立宿主进程记录，无法判定来源。本机记录位于 `.artifacts/P1-14/isolation-first*` 和 `isolation-detail*`。[探测代码](../../../fixtures/p1-14/isolation.h)

复验时，可信 Linux 观察器按启动代次、进程父子关系、可执行文件与命名空间绑定到两个合成探测子进程。对实际执行映像的设备和 inode 与可信 `/init` 比对，读取内核执行和退出事件。诊断轮的 PID `152`、`153` 均与 `/init` 匹配并返回 `1`。WSL 3.0.5 的设计记录了 WSL 2 在虚拟机层注册 Linux PE 解释器，其源码中互操作准备失败可返回 `1`。本机的执行归因来自实际映像和退出事件。未定位到解释器内部的具体失败分支。[Linux 观察器](../../../fixtures/p1-14/interop-trace.c) · [WSL 3.0.5 互操作设计](https://raw.githubusercontent.com/microsoft/WSL/3.0.5/doc/docs/technical-documentation/interop.md) · [固定版本解释器源码](https://github.com/microsoft/WSL/blob/3.0.5/src/linux/init/binfmt.cpp)

宿主进程观察在正向对照前启动，按项目标记程序名持续采样。当前账户的 WMI 进程启动事件订阅被拒绝，本轮以 Windows 进程快照取证。正式复验共采样 `561` 次，记录的最大间隔为 `46 ms`。观察到授权 Windows PID `18460`，该进程退出 `73`，整个受管探测窗口没有其他标记进程记录。Linux 跟踪还确认每次 `/init` 执行的 28 个系统调用入口中，套接字和派生进程调用均为零。两侧记录共同确认受管探测未启动该 Windows 程序。[Windows 进程观察](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WindowsMarkerAudit.cs)

| 启动代次 | 离线 PE 探测 PID | 在线 PE 探测 PID | 解释器和结果 |
| --- | --- | --- | --- |
| `be811d3708d14e79929fb7953b3d1da3` | `152`、`153` | `234`、`235` | 四次均为 Linux `/init`、退出 `1`、套接字调用 `0`、派生调用 `0` |
| `11cf763ed8c54c8ea317d64504c621b9` | `152`、`153` | `234`、`235` | 四次均为 Linux `/init`、退出 `1`、套接字调用 `0`、派生调用 `0` |

验收以可信观察器的映像、退出状态和系统调用记录共同裁决。许可发放前还核对 Windows 进程观察和正向对照。新测试同时保留了直接 `execve` 返回 `ENOEXEC` 或 `ENOENT` 的正常拒绝结果。[Linux 监督](../../../fixtures/p1-10/business.sh) · [宿主许可入口](../../../src/CCCageWSL.Host/WslBusinessSession.cs)

## 隔离验收

两轮可信启动器均核对了实际负载、子进程及标记探测进程。实际、有效、保存及文件系统 UID/GID 均为 `20001`，附加组为空，五组 capability 全零，`NoNewPrivs=1`，`Seccomp=2`。FD 0–2 均指向 `/dev/null`。网络、挂载、PID、IPC、UTS 命名空间均与可信启动侧分离，用户映射为 `20001:20001`。两次启动代次不同，内核在前一次停止后复用了部分命名空间编号。[可信取证](../../../fixtures/p1-04/launch.sh)

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 提权与网络策略 | 拒绝改变身份、命名空间、网络及解析设置 | 两轮的实际负载和子进程均通过 UID/GID 提升、`NoNewPrivs` 撤销、创建或切换命名空间的拒绝断言。回环接口管理、路由 Netlink、转发与解析配置的只写打开均被拒绝。标准化的接口、路由、转发与解析配置摘要首末相同。 |
| IPv4/IPv6 TCP/UDP 与自选 DNS | 清除应用代理后，拒绝直接到达对照端点和非回环路径 | 两轮离线、在线的负载及子进程共核对 64 项对照 WSL 业务和 DNS 组合。IPv4/IPv6 TCP 回环返回 `ECONNREFUSED`，IPv4 UDP 在发送合成数据后收到 `ECONNREFUSED`，IPv6 UDP 在建套接字时返回 `EPERM`。合成非回环地址及 DNS 隧道探测地址均无路由。受管负载绑定私有 DNS 端口获 `EACCES`，SOCKS5 UDP ASSOCIATE 被拒绝。 |
| 可用业务、DNS 与受保护服务 | 获准流量经手选 A，保护端点只接受独立正向对照 | 两轮共 2 条 TCP 业务和 24 次 DoH 均经 A，其中 2 次用于许可验证。B 的 TCP 和 DoH 各 1 次均为独立控制流量。Windows 回环、隔离 LAN、独立 WSL 三类保护监听的接受数与正向对照数分别为 `3/3`、`6/6`、`6/6`。字面量及 DNS 名称两条网关路径均拒绝保护目标。 |
| Windows 与非 IP 通道 | 拒绝启动宿主进程以及访问受保护设备、非 IP 套接字和句柄 | 八次 PE 探测均在 Linux 侧结束，Windows 进程记录只见正向对照。`AF_UNIX`、`AF_VSOCK`、`AF_PACKET`、路由 Netlink、IPv4/IPv6 原始套接字和 Unix socketpair 均返回 `EPERM`。受管视图无 Windows 挂载、互操作套接字、受保护设备和管理程序路径。 |

## 共存与清理

独立项目 WSL 在开始、两次持有正式流和结束的采样序号为 `1、33、59、74`，均维持已建立 TCP，4 项新业务与 4 项 DNS 通过，`PRODUCT_HITS 0`。两份项目发行版已定向停止，项目活动记录、Mihomo 进程和额外 Windows 标记进程均为零。Debian 仍为默认且 `Stopped`。WSL 版本、发行版列表、注册摘要、公共服务和 `.wslconfig` 的首末快照逐字节一致，SHA-256 为 `076DB692C3D6D3139FF0CB02E801A392E22DFC2D97F16C6F75DFAF695871377E`。本机诊断与复验记录位于 `.artifacts/P1-14/interop-audit*` 和 `acceptance*`。

P1-04 启动守卫和定向停止、P1-05 默认离线、P1-10 TCP、P1-11 DNS、P1-12 联网许可撤销与恢复、P1-13 在线出站及保护端点、35 项宿主入口和管理通道回归均通过。回归后的 WSL 清单与基线一致，两份项目活动记录和项目 Mihomo 进程均为零。本机回归记录位于 `.artifacts/P1-14/regression-*.txt`。
