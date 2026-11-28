# P1-11 经手选节点的业务 DNS 验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-11 通过。** 受管普通用户的常规 DNS 和 SOCKS5 域名目标经当前手选节点访问固定 DoH 上游。解析失败或命中受保护地址时，DNS 答复不含地址，域名连接被拒绝。切换节点时旧网关停止接受解析，切断通道后私有 DNS 入口关闭。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E03 验收场景](../P0-07/README.md#场景矩阵)

## 路径和保护

- Linux 可信转发器在同一已核验私有网络命名空间绑定 `127.0.0.1:53` 的 UDP 和 TCP。普通负载只读取由启动器生成的单解析器 `/etc/resolv.conf`，根文件系统只读。守卫核验文件归属、内容、无外部解析配置、回环路由和端口权限。实际负载能绑定查询所需的临时端口，绑定受保护的 53 端口返回 `EACCES`。[启动守卫](../../../fixtures/p1-04/gate.c) · [私有解析入口](../../../fixtures/p1-10/relay.c) · [启动配置](../../../fixtures/p1-04/launch.sh)
- 普通 DNS 和 SOCKS5 域名连接共用已绑定实例的 P1-10 通道。Windows 网关从活动配置取固定 DoH 地址，通过所持 Mihomo 实例的认证 SOCKS 连接发送 HTTPS POST，按上游地址校验 TLS。系统代理、Cookie、重定向与证书的在线下载关闭。业务解析代码没有引导解析器入口。代理域名解析先核对 A 和 AAAA，再以核验过的 IP 建立业务连接，域名不会交给 Mihomo 再次解析。[业务通道](../../../src/CCCageWSL.Host/BusinessChannel.cs) · [DoH 实现](../../../src/CCCageWSL.Host/BusinessDns.cs) · [引导联网证据](../P1-09/README.md) · [RFC 8484](https://www.rfc-editor.org/rfc/rfc8484.html)
- 当前支持单问题 IN A 和 AAAA，包含在同一答复内具备终点地址的 CNAME 链。核对事务 ID、问题和报文形状，检查回复内的全部 A/AAAA 地址。批量拒绝含回环、私网及其他受保护地址的答复。重建交给负载的答复，地址 TTL 为 0，网关按请求解析并在返回前核对核心状态。原型在单通道内串行处理业务流和 DNS 请求。[报文与地址核验](../../../src/CCCageWSL.Host/DnsWire.cs) · [地址策略](../../../src/CCCageWSL.Host/BootstrapAddressPolicy.cs) · [RFC 1035](https://www.rfc-editor.org/rfc/rfc1035.html)

## 环境和复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`，内核 `6.18.58.1-1`，.NET SDK `10.0.404`，Runtime `10.0.15`，Mihomo `1.19.34`，runc `1.5.3`，libseccomp `2.6.1`，Zig `0.15.2`。从项目缓存按锁定文件还原，Release 构建 0 警告、0 错误。使用已登记的两份项目 WSL 和经校验的固定 Mihomo。[P1-10 复现前置](../P1-10/README.md#环境和复现)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -BusinessDns
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -Dns
```

主、备用 DoH 端点在 Windows 回环监听临时端口，证书使用进程内信任的测试 CA。两份合成 Shadowsocks 节点均只允许访问本项目的 DoH 和回显端口。TLS 请求按 TCP 对端进程 PID 和 DNS 问题记录。合成 DNS 答复中的公网形态 IP 只用于验证地址策略和固定后的目标，由测试夹具映射至本项目回显端点。[验收脚本](../../../scripts/Test-BusinessChannel.ps1) · [DoH 端点](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/DohFixture.cs) · [宿主对照](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslBusinessTests.cs) · [实际负载](../../../fixtures/p1-10/probe.c)

| 本轮 Linux 测试程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-04/gate` | `81D5E4E6294F14CBEF55471608C44BDAF3439BCA8CE1589035F7B6316BF7A384` |
| `.artifacts/P1-10/relay` | `1D0909CA29A8CB6A8A8E235821BF37A5241346EEFBF9CB9DE83A964243C8776F` |
| `.artifacts/P1-11/probe` | `A749E6C61D77D5811AE33A9FCAD293C102BC873FD620DC6EF4E7604614117097` |

## 实测

| 场景 | 实际结果 |
| --- | --- |
| 普通 DNS | 两轮均由实际 UID/GID `20001` 的子进程使用系统 `getaddrinfo` 取得指定 A 和 AAAA，显式 TCP 查询也成功。压缩 CNAME 答复经核验后返回终点地址。每轮私有入口共答复 8 个查询。 |
| 代理域名 | SOCKS5 域名目标经相同 DoH 上游查询 A 和 AAAA。经核验的目标 IP 成功到达回显端点，每轮通过 128 KiB 双向数据核对。 |
| 失败和受保护地址 | 普通 DNS 的混合公网形态及私网答复返回 `REFUSED`。上游 `SERVFAIL`、错误事务 ID 和指向备用解析器的重定向返回 `SERVFAIL`，均无地址。SOCKS5 的混合私网答复、解析失败以及 A 可用但 AAAA 含 IPv4 映射回环均拒绝建立业务连接。 |
| 选择和引导隔离 | 先选 A 时主端点 14 次请求均来自 A，B 为 0。明确换到 B 后新增 14 次均来自 B。两轮其他来源为 0。旧 A 网关再次查询返回 `SERVFAIL`，上游无记录。备用 DoH 和宿主引导解析器各只有 1 次显式正向对照，引导对同一域名返回不同的合成地址。管理管道拒绝业务 DNS 操作。 |
| 绕过和断开 | 流开启前、持有时和断开后，默认 DNS tunneling 地址及文档保留的自选解析器地址均返回 `ENETUNREACH`，普通负载绑定本地 53 端口返回 `EACCES`。标准流断开后已打开的业务流、DNS UDP/TCP 监听均回收，新系统解析失败。 |

本机运行 Windows 10。DNS tunneling 的实测覆盖默认地址 `10.255.255.254` 不可达，以及私有网络与解析配置的强制边界。微软文档将启用态列为 Windows 11 功能。测试保持本机的 WSL 全局配置。[微软 WSL DNS tunneling 设置](https://learn.microsoft.com/en-us/windows/wsl/wsl-config#configuration-settings-for-wslconfig)

初次系统解析因 libc 的临时 UDP 绑定被 seccomp 拒绝。加入私有网络内的绑定并核验低端口权限后复跑通过。P1-04 守卫和定向启停、P1-05 默认离线与独立对照、35 项宿主测试、P1-08 固定核心、P1-09 引导联网和 P1-10 原 TCP 通道回归均通过。

## WSL 和清理

独立项目 WSL 的采样序号 `1、19、43、57` 覆盖开始、A 持有业务流、B 持有业务流和结束。每次保有原 TCP 连接，4 项新业务及 4 项 DNS 均通过，`PRODUCT_HITS 0`。仅定向启停两份项目 WSL，结束后两份均为 `Stopped`，无活动运行记录或残留项目 Mihomo 进程。Debian 保持默认且停止。首末 WSL 版本、发行版、注册摘要、公共服务和 `.wslconfig` 快照一致，SHA-256 为 `B9737E7B2144B2192A8B58B825569EC1B8CBB4FA671E7F4D4D496AC8A068D9DF`。本机日志位于 `.artifacts/P1-11/`。
