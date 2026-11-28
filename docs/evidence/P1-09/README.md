# P1-09 Windows 受限引导联网验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-09 通过。** 获准的 Windows 宿主管理组件可在业务离线时取得指定 HTTPS 订阅并解析当前手选代理节点。未授权身份、重定向、受保护地址和无法核实的路由均被拒绝。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [引导联网规则](../P0-05/README.md#业务-dns-与宿主引导联网) · [R03 和 E04](../P0-07/README.md)

## 实现和权限

- 宿主管理组件复用 P1-02 的 Windows 用户 SID 和登录 SID 核验，操作时须持有创建组件时的进程身份。组件为用户批准的完整 HTTPS 地址签发实例内凭据，路径和查询字符串须与实际请求一致。订阅 URL 保存在组件内存中，管理管道和命令行均无获取订阅或代查域名的入口。[引导组件](../../../src/CCCageWSL.Host/BootstrapNetwork.cs) · [Windows 身份核验](../../../src/CCCageWSL.Host/ManagementIdentity.cs)
- 订阅获取只允许 HTTPS GET。重定向一律拒绝，变更地址须重新授权。连接使用核验过的 IP 和端口，并核对套接字实际对端。TLS 按已授权域名或 IP 校验证书和信任链，生产使用 Windows 信任。禁用系统代理和 Cookie，证书验证禁用 AIA 下载、根证书自动下载和在线吊销查询。完整响应限 2 MiB，直接交给 P1-06 解析器读取节点。[连接回调](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.socketshttphandler.connectcallback?view=net-10.0) · [.NET Windows 证书链实现](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/ChainPal.Windows.BuildChain.cs#L104-L123) · [P1-06 验收](../P1-06/README.md)
- 宿主解析仅接受已批准订阅所需的主机名和当前导入清单中被手选的节点。域名按绝对名称查询，任一返回的 A/AAAA 地址受保护时整批失败。IP 字面量直接核验。检查覆盖回环、私网、链路本地、其他特殊用途地址以及 Windows 显式路由、直连路由和下一跳。HTTPS 在连接前及取得连接后再次核验路由。手选节点的已核验 IP 和端口随该次选择传给 P1-07，业务许可由后续状态机发放。[地址策略](../../../src/CCCageWSL.Host/BootstrapAddressPolicy.cs) · [Windows 路由读取](../../../src/CCCageWSL.Host/WindowsBootstrapRoutes.cs) · [GetIpForwardTable2](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/nf-netioapi-getipforwardtable2) · [IANA IPv4](https://www.iana.org/assignments/iana-ipv4-special-registry/) · [IANA IPv6](https://www.iana.org/assignments/iana-ipv6-special-registry/)

## 复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`）、.NET SDK `10.0.404`、Runtime `10.0.15`、WSL `3.0.5.0`、内核 `6.18.58.1-1`。从项目缓存按锁文件还原，Release 构建 0 警告、0 错误。

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Test-BootstrapNetwork.ps1 -Dotnet $dotnet
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoRuntime.ps1 -Dotnet $dotnet
```

HTTPS 服务只监听 Windows 回环临时端口，记录收到的请求行、Host 和 TLS SNI。合成解析器记录查询名称并返回指定的 A/AAAA 结果。连接夹具只把核验过的合成 IP 和端口映射到本测试监听，实际运行 TLS、证书校验、套接字对端检查和 HTTP。测试 CA 仅加入客户端的进程内信任配置。Windows 10 的 Schannel 使用随测试证书对象释放的临时用户私钥容器。另走生产入口读取本机 Windows 路由表并拒绝回环订阅。验收中的域名查询和拨号均使用项目夹具。[测试入口](../../../scripts/Test-BootstrapNetwork.ps1) · [合成场景和端点](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/BootstrapNetworkTests.cs) · [Schannel 临时密钥限制](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-troubleshooting#handshake-failed-with-ephemeral-keys)

离线负载回归使用两份已登记且核实为停止状态的项目 WSL 发行版。复用 P1-05 的已锁定探测程序，只对这两份资源定向启停。脚本负责复核归属、启动守卫、探测顺序及结束状态。[P1-05 环境和复现](../P1-05/README.md#环境与复现)

```powershell
.\scripts\Test-WslOffline.ps1 -Dotnet $dotnet
```

## 结果

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 授权订阅及节点导入 | 只请求已批准的主机、路径和查询参数，仅导入独立节点 | 服务记录的 GET、Host、SNI 均匹配。导入两个合成节点。IPv6 字面量订阅通过证书的 IP 标识并完成获取，未调用解析器。 |
| 手选节点引导 | 只查当前手选节点，生成配置使用核验过的字面 IP | 解析器只收到所选名称。生成器使用其 IPv6 地址与原端口，候选节点无查询记录。缺失或已不在当前清单中的选择在查询前被拒绝。 |
| 调用身份和授权范围 | 匿名身份、其他组件签发的授权及伪造授权无法访问引导入口 | Windows 匿名令牌调用批准、获取及节点解析均被拒绝。借用或伪造授权同样被拒绝，拒绝期间解析、拨号和 HTTPS 计数均无变化。 |
| 越界 URL、重定向与 TLS | 只请求已批准 HTTPS 地址，TLS 校验失败不发送 HTTP | 拒绝 HTTP、用户信息、片段、非规范路径等输入。相对、跨主机及指向受保护地址的重定向均未获后续请求，显式授权新 URL 后获取成功。错误域名及不受信任的 CA 均在 HTTP 前失败。 |
| 受保护目标及解析失败 | 任一返回地址受保护时整批拒绝，地址或路由变化重新核验 | 混合公网形态及私网地址、IPv4 映射回环、IPv6 范围标识和显式路由覆盖均被拒绝。模拟拨号前和拨号后路由转为受保护，均无 HTTP 请求。DNS 空结果、错误或取消均未拨号。 |
| 响应限制 | 异常响应不得导入或产生业务许可 | 拒绝压缩响应、超过 2 MiB 的长度声明及无长度的超限响应。无效 YAML 返回 P1-06 解析错误。 |
| 宿主管理通道和 CLI | 合法状态查询成功，任意订阅或域名请求被拒绝 | 状态为 `offline`。命名管道拒绝引导操作，额外 URL、域名参数返回 `invalid_request`，匿名请求返回 `forbidden`。两个 CLI 尝试均返回 2。 |
| 真实受管普通负载及子进程 | 启动守卫验证通过后仍拒绝直接请求，独立测试对照可用 | 冷启动及重启均核实 UID/GID `20001`、隔离命名空间和仅指向 `/dev/null` 的 FD 0–2。共 32 次业务和 DNS 探测在套接字创建时返回 `EPERM`，端点记录 `PRODUCT_HITS 0`。隔离准备失败时未启动负载。独立对照在各阶段保持已有 TCP、4 项新业务和 4 项 DNS。 |

15 组引导场景通过。夹具累计 21 次解析调用、13 次限定拨号，端点收到 10 个 HTTPS 请求。34 项宿主回归、56 项解析和 7 项导入 CLI、34 项生成和 7 项固定版 Mihomo 语法对照以及 P1-08 核心生命周期回归均通过。业务通道接入后的引导权限对照按 P1-15 验收。[P1 任务表](../../TASKS.md#p1-出口隔离原型)

## WSL 核对与清理

两个项目夹具结束时均为 `Stopped`，无活跃代次。默认 Debian 在验收期间保持 `Stopped`，仅观测状态。首末只读快照逐字节一致，覆盖 WSL 版本、发行版清单和注册摘要、缺省 `.wslconfig` 以及公共服务启动类型和状态。快照 SHA-256 为 `B9737E7B2144B2192A8B58B825569EC1B8CBB4FA671E7F4D4D496AC8A068D9DF`。本机记录位于 `.artifacts/P1-09/`。
