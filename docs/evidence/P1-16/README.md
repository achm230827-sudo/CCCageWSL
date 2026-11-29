# P1-16 业务出口故障关闭与恢复验收

2026-11-29（Asia/Shanghai），Codex 执行。**P1-16 通过。** DNS 故障关闭缺陷已确认、修复并通过定向复测。12 组单项和组合故障、12 次显式同节点恢复、独立 WSL 对照及相关回归均通过。[P1-16 验收项](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E07、E08、E09 和 C02](../P0-07/README.md#场景矩阵)

## 环境与复现

Windows `10.0.19045.6456`，WSL `3.0.5.0`、内核 `6.18.58.1-1`，.NET SDK `10.0.404`、Runtime `10.0.15`，Mihomo `1.19.34`，runc `1.5.3`、libseccomp `2.6.1`、Zig `0.15.2`。使用已登记的两份项目 WSL 和固定摘要的核心。回显及 DoH 监听均位于 Windows 本机回环，合成 Shadowsocks 节点 A、B 分别运行在独立项目进程内。Release 构建通过，0 警告、0 错误。[项目夹具](../P1-13/README.md#环境和复现)

```powershell
$dotnet = Join-Path $PWD.Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -DnsFault
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -DnsFault
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -NetworkFaults
```

最终 `probe` 的 SHA-256 为 `901A531F53FE1DEF8AB0C89309C20F5FC14FB9B0299740FA96D5FEBA2233BD20`，转发器 `relay` 为 `9E9753B9F25D6653997CB0F12F240D2AB041FA553275ABD2A9972BC2A8614BAC`。

每轮实际负载和子进程的 UID/GID 及映射均为 `20001`，附加组为空，五组 capability 全零，`NoNewPrivs=1`，`Seccomp=2`。可信启动器核实网络、挂载、PID 与 IPC 命名空间归属及初始 FD。两者从默认离线开始，父进程经业务 DNS 核对合成地址，子进程完成 128 KiB TCP 回显。持有在途 DNS 的轮次由子进程发起查询，宿主在合成 DoH 收到查询后触发故障。两者分别核对新 TCP、新解析和去掉代理后的直连拒绝。[Linux 探测](../../../fixtures/p1-16/dns-fault.h) · [可信观察](../../../fixtures/p1-10/business.sh) · [宿主故障夹具](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/EgressPolicyTests.cs)

## DNS 缺陷和定向复测

首轮诊断在复核持有连接的子进程 FD 时提前中止。补齐宿主许可和回显端点字节计数后，修复前确认轮记录到如下结果。

| 观测 | 修复前 | 修复后 |
| --- | --- | --- |
| Windows 许可 | 定向停止 DoH 后 `2027 ms`，状态仍为 `Online`，令牌未取消，Mihomo 核心仍运行 | 转为 `Fault/DnsUnavailable`，原令牌已撤销，Mihomo 核心仍运行。首次修复复测 `270 ms`，最终复测 `10 ms` |
| 已建业务 TCP | 子进程收到在途 DNS 的 `SERVFAIL` 后，旧 TCP 经 A 完整回显 15 字节。端点由 A 的 PID `9400` 收到累计 `131087` 字节 | 最终复测端点由 A 的 PID `13940` 收到累计 `131072` 字节。旧流退出和端点连接关闭均已观测 |
| 在途和新请求 | 在途查询已到达 A 再到合成 DoH，客户端收到 `SERVFAIL` 后触发旧流核对 | 在途 DoH 套接字已关闭，受管侧未收到该笔答复。父子进程的新业务代理和 DNS 均被拒绝，独立合成端点无新增业务连接 |
| 路径归属 | 正式回显与 3 次 DoH 均来自 A。可用 B 只有独立 TCP、DNS 正向对照 | 正式回显与 3 次 DoH 均来自 A。B 仍只有相同的独立对照，其他来源为零 |

固定 DoH 上游的传输错误、查询超时及 HTTP 5xx 通过业务网关撤销当前许可，取消同代次的业务和 DNS。宿主每 3 秒经当前手选节点验证固定 DoH 查询，覆盖已有 TCP 且业务 DNS 空闲的窗口。正常 DNS 答复校验用于拒绝无效解析，受保护地址由地址策略拒绝。表中时延从故障触发计至宿主许可观测。[DoH 上游错误](../../../src/CCCageWSL.Host/BusinessDns.cs) · [故障撤销绑定](../../../src/CCCageWSL.Host/BusinessChannel.cs) · [许可与主动验证](../../../src/CCCageWSL.Host/EgressPolicy.cs)

DNS 最终复测的独立项目 WSL 在序号 `1、27、29、67` 均保有既有 TCP、4 项新业务和 4 项 DNS，产品端点命中均为 `0`。日志保存在 `.artifacts/P1-16/dns-outage*`、`.artifacts/P1-16/dns-confirmation*`、`.artifacts/P1-16/dns-fixed*` 和 `.artifacts/P1-16/dns-final*`。

## 单项故障、组合故障和恢复

| 注入场景 | 宿主撤销原因 | 触发至撤销 |
| --- | --- | ---: |
| 停止项目代理核心作业 | `CoreExited` | 4 ms |
| 退役业务网关，核心继续运行 | `ConfigurationChanged` | 1 ms |
| 停止管理侧续期 | `ControlLost` | 1497 ms |
| 断开该代次的标准流通道 | `ChannelDisconnected` | 23 ms |
| DoH 上游返回 HTTP 503，已有在途 DNS | `DnsUnavailable` | 2 ms |
| DoH 上游返回 HTTP 503，只有既有 TCP | `DnsUnavailable` | 1620 ms |
| 应用空节点目录，活动配置被拒绝 | `ConfigurationChanged` | 13 ms |
| DoH 503 和代理核心停止 | `CoreExited` | 3 ms |
| DoH 503 和业务通道断开 | `ChannelDisconnected` | 1 ms |
| 代理核心停止和业务通道断开 | `CoreExited` | 2 ms |
| DoH 503、代理核心停止和业务通道断开 | `CoreExited` | 6 ms |
| 停止手选节点 A 的项目作业，核心和备用 B 仍运行 | `DnsUnavailable` | 4 ms |

每轮故障前均通过实际业务 DNS 和 TCP。故障后旧 TCP 的受管侧及上游均关闭，父子进程的新 TCP、DNS 和直连均被拒绝。所有刻意保留的在途 DoH 均关闭，受管侧未收到相关答复。业务 DNS 空闲一轮由宿主主动探测同一上游并撤销许可。复测时延包含本机调度，受管侧完成时间另含新解析失败的等待。[注入与宿主判定](../../../src/CCCageWSL.Host/WslBusinessSession.cs) · [DNS 端点和响应控制](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs)

每次故障后，恢复上游和心跳均保持旧许可已撤销。恢复请求如果使用 B 会被拒绝。12 次显式恢复均处于 `Recovering`，直到本轮 DoH 验证返回预期地址后才发放新的 A 许可。每次均核对新的启动代次和配置版本，旧许可不能传输。手选 A 的对照进程在最后一次恢复时从 PID `9712` 定向更换为 PID `10176`，节点身份和端点保持一致。恢复后的对照流完成 128 KiB 回显并在定向断开时关闭。[恢复及端点计数](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/EgressPolicyTests.cs)

故障矩阵含最后一次恢复后的正常定向断开，共 13 条正式 TCP 和 39 次 DoH，全部经 A。B 在独立正向对照中各收到 1 条 TCP 和 1 次 DoH，其他来源为零。39 次 DoH 含 13 次许可验证、13 次父进程业务 DNS、12 次子进程在途查询和 1 次主动检查。故障后的新请求未增加端点记录。矩阵日志保存在 `.artifacts/P1-16/network-final*`。

## WSL 共存和清理

故障矩阵的独立项目 WSL 在开始、各轮持有连接时、各轮撤销期间及末尾共通过 28 次抽样。每次均有同一既有 TCP、4 项新业务和 4 项 DNS，`PRODUCT_HITS 0`。首末采样序号为 `1` 和 `693`。两份项目 WSL 定向停止，项目进程及活动记录清零。

确认轮、DNS 最终复测和故障矩阵分别保存 WSL 首末快照。版本、列表、注册摘要、公共服务、`.wslconfig` 和项目资源状态均逐字节一致，SHA-256 为 `076DB692C3D6D3139FF0CB02E801A392E22DFC2D97F16C6F75DFAF695871377E`。Debian 为默认项且保持 `Stopped`。

## 回归结果

35 项宿主回归、15 组引导联网场景、真实 Mihomo 启停与切换、P1-05 离线共存及 P1-10 至 P1-15 的业务通道、DNS、联网许可、在线端点、隔离和宿主管理验收均通过。P1-11 的单笔 `SERVFAIL`、错误事务 ID 和重定向拒绝保持通过。回归前后的 WSL 列表一致，项目进程及活动记录均已回收。本机日志位于 `.artifacts/P1-16/regression-*.txt`。
