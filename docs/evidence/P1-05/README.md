# P1-05 默认离线启动验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-05 通过。** 在代理未配置、业务通道未开启的条件下，实际受管用户及其子进程在两轮启动中各尝试八种业务及 DNS 组合，共 32 次，均在创建套接字时返回 `EPERM`。两次停止均回到已核实的 `Stopped` 状态。模拟命名空间校验失败时，守卫拒绝执行负载。独立 WSL 的已有 TCP 连接、新建业务连接和 DNS 查询贯穿上述场景。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E01、R01、R02 和 C01](../P0-07/README.md)

## 环境与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`，内核 `6.18.58.1-1`，.NET SDK `10.0.404`。两份 WSL 2 夹具使用已锁定的 Alpine `3.24.4` 归档。可信启动器使用 runc `1.5.3`（`46365c629`，libseccomp `2.6.1`）。Zig `0.15.2` 编译探测程序及独立对照。Release 构建无警告和错误，28 项宿主回归及 P1-04 的四类拒绝、错误代次拒绝和两轮定向启停均通过。[P1-03 镜像与身份](../P1-03/README.md) · [P1-04 守卫](../P1-04/README.md)

- 产品发行版为 `CCCageWSL-P1-Test-5c8f4a15e695476a8323d5738169104b`，沿用 `.runtime/P1-03` 的资源记录。
- 独立对照为本轮登记的 `CCCageWSL-P1-05-Control-02f4d00c29094132aee25a54323c3050`，使用 `.runtime/P1-05/control` 下独立的 WSL 注册、磁盘和资源记录。首次运行从原有注册表中确认该发行版尚未登记，复跑核实并复用同一登记。两份资源均在该 Windows 用户与 SYSTEM 的受保护目录内。启动和停止核实 WSL 注册及磁盘身份，正常停止还核实 Linux 活跃代次。[WSL 定向导入](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#import-a-distribution) · [WSL 定向停止](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#terminate)

在登记所有者的 Windows 会话从仓库根目录执行。构建 Release 宿主后，按如下步骤运行。脚本先核对产品停止状态，准备或复用独立对照，仅对这两份发行版执行具名启停，结束后复核两份夹具已停止。[构建前置](../../../README.md#离线启动与定向停止) · [验收入口](../../../scripts/Test-WslOffline.ps1)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Build-WslFixture.ps1 -Offline
.\scripts\Test-WslOffline.ps1 -Dotnet $dotnet
```

| 本轮测试程序 | SHA-256 |
| --- | --- |
| `.artifacts/P1-05/probe` | `0ADB1CF1BD1CA41A5EEF43B44C0C95239DECDC6559AA4B85B19F604F69FD6A54` |
| `.artifacts/P1-05/control` | `3B19AAAD389893664432F020CC94DC8CF53C26DA3A1C7E6CE4A09091FAF7A891` |

## 端点和对照

独立对照的监听端点只绑定共享 WSL 网络中的 `127.0.0.1` 与 `::1`，使用内核分配的临时端口。两侧使用同一份客户端源码和同一组端口。控制侧每轮在原 TCP 套接字上完成一次往返，再对四个业务端点和四个 DNS 端点逐一建立新套接字，核对返回内容，并记录递增的采样序号。已有 TCP 只建立一次，任意往返失败使整轮对照失败。DNS 服务回答带本代次标记的合成 `.test` 名称，IPv4 查询的 A 响应为 `192.0.2.42`，IPv6 查询的 AAAA 响应为 `2001:db8::2a`。TCP DNS 使用两字节长度前缀。[探测与端点实现](../../../fixtures/p1-05/network.c) · [RFC 1035](https://www.rfc-editor.org/rfc/rfc1035) · [RFC 3596](https://www.rfc-editor.org/rfc/rfc3596)

下表为带完整 UID/GID 映射的正式复跑。对照的八组请求均收到预期响应。产品冷启动及重启中的负载和子进程分别执行全部八项，均在 `socket()` 被拒绝，测试端点累计记录的产品请求为 0。

| 传输 | 业务测试端口 | DNS 测试端口 | 受管负载和子进程 | 独立对照 |
| --- | --- | --- | --- | --- |
| IPv4 TCP | `38337` | `34833` | 业务和 DNS 均 `EPERM` | 数据回显、A 响应 |
| IPv4 UDP | `48429` | `50188` | 业务和 DNS 均 `EPERM` | 数据回显、A 响应 |
| IPv6 TCP | `41183` | `33989` | 业务和 DNS 均 `EPERM` | 数据回显、AAAA 响应 |
| IPv6 UDP | `36500` | `55213` | 业务和 DNS 均 `EPERM` | 数据回显、AAAA 响应 |

## 可信侧和宿主记录

两轮正常启动均先得到 `VERIFIED namespaces identity handles channels`，随后观察 `TASK workload`、`TASK child` 及两者的 `IDMAP`。启动守卫对照预期可执行文件身份，观察程序完成全部八次探测并由内核保存的进程名称，再记录 `OFFLINE_PROBE workload=8:EPERM child=8:EPERM` 和对应代次的 `READY`。两轮均记录 `CGROUP shared controllers unchanged`。

| 两轮均一致的观察 | 产品负载及子进程 |
| --- | --- |
| 实际、有效、保存及文件系统 UID/GID | 均为 `20001`。用户命名空间 `4026531837` 的 UID/GID 均映射到 `20001`，附加组为空。 |
| 能力与提权限制 | 五组 capability 均为零，`NoNewPrivs=1`，`Seccomp=2`。 |
| 隔离归属 | 负载与子进程同属本轮产品 cgroup。负载 PID 命名空间内为 `1`，子进程为 `7`。两者的网络、挂载、PID、IPC 命名空间为 `4026532236`、`4026532232`、`4026532235`、`4026532234`，与外层观察者不同。 |
| 套接字与句柄 | 负载及子进程仅有指向 `/dev/null` 的 FD 0–2。独立对照在可信启动侧可见的外层网络命名空间 `4026531833` 中运行。 |

这里的冷启动从**产品发行版停止**开始，共享 WSL VM 由已运行的独立对照使用。对照服务端和客户端均核实为该发行版内的 UID/GID `20001`。以下采样使用同一独立对照代次 `7640717275524a83869586ff50b12bdd`。每个序号都记录已有 TCP 保持、4 项业务、4 项 DNS 成功和 `PRODUCT_HITS 0`。

| 场景 | 产品实际结果 | 独立对照 |
| --- | --- | --- |
| 启动前 | 归属已核实，WSL `Stopped`，无活跃代次。 | `Running`，采样 4。 |
| 冷启动 | `RunningOffline`，代次 `81931e71805f49c4b5e995591b30e61d`，两组各八项拒绝。 | `Running`，采样 16。 |
| 冷启动后停止 | 定向停止成功，归属复核为 `Stopped`，无活跃代次。 | `Running`，采样 23。 |
| 重启 | `RunningOffline`，新代次 `60e43f74573a4390aebf256e7a6f323c`，两组各八项再次拒绝。 | `Running`，采样 32。 |
| 重启后停止 | 再次定向停止并核实 `Stopped`，无活跃代次。 | `Running`，采样 39。 |
| 隔离准备失败 | 使用 `test-wsl start-offline namespace` 令守卫的网络命名空间基准与容器相同。返回 `REFUSED namespace`，宿主退出 `1`。没有负载、探测或 `READY` 记录，定向回收后核实 `Stopped`，无活跃代次。 | `Running`，采样 50。 |
| 测试结束 | 产品和独立对照均核实为 `Stopped`，两者均无活跃代次。保留独立对照的登记以复跑。 | 服务和连接随对照发行版的定向停止回收。 |

Debian 在产品运行、停止、故障拒绝及首末查询中均为默认的 `Stopped` WSL 2。宿主的 WSL 全局注册值、既有发行版注册值及 `.wslconfig` 的缺省状态与各自基线一致。首末公共服务的启动类型和状态相同，`hns`、`vmcompute`、`WslService` 运行，`LxssManager` 停止。测试只使用这两份项目发行版、回环上的合成业务和 DNS。公网代理路径及故障后的出口关闭另按后续任务验证。[P1 任务表](../../TASKS.md#p1-出口隔离原型)
