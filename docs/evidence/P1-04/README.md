# P1-04 启动前断网与定向启停验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-04 通过。** 在 P1-03 登记的 `CCCageWSL-P1-Test-5c8f4a15e695476a8323d5738169104b` 上完成两轮离线启动和定向停止，以及命名空间、身份、描述符和通道四类拒绝测试。[G0 选定路线](../P0-08/UNPRIVILEGED.md) · [产品登记](../P1-03/README.md)

## 环境与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`，内核 `6.18.58.1-1`，.NET SDK `10.0.404`。使用 Alpine `3.24.4` 的产品夹具、核对摘要的 runc `1.5.3`（`46365c629`，libseccomp `2.6.1`）和 Zig `0.15.2` 构建的 x86-64 静态守卫及合成负载。Release 构建 0 警告、0 错误，既有 28 项宿主回归通过。[构建和复现命令](../../../README.md#离线启动与定向停止)

从已登记用户的 Windows 会话执行 `scripts/Test-WslLifecycle.ps1`。宿主核对当前用户、WSL 注册 GUID、安装路径和 VHDX 文件标识后，通过非 TTY 子进程向具名发行版的固定启动脚本传输夹具。Linux 侧复核发行版资源标记和文件摘要。停止还核对活跃启动代次及该发行版的挂载和 PID 命名空间。runc 在单独的挂载命名空间内只管理本代次的产品 cgroup，正常停止时先清理该 cgroup，再调用定向的 WSL 停止命令。[验收脚本](../../../scripts/Test-WslLifecycle.ps1) · [定向停止](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#terminate)

## 启动守卫与实际负载

- runc 建立独立的网络、挂载、PID、IPC 及 UTS 命名空间。守卫在执行负载前读取实际命名空间 ID，核对网络仅有 `lo`，IPv4 和 IPv6 路由仅涉及回环。守卫核对只读根文件系统、只读 procfs 和私有 dev tmpfs，以及 Windows 互操作、挂载、管理通道和设备入口的可见性。
- 守卫核验非 root UID/GID、附加组、五组 capability、`NoNewPrivs` 和 seccomp。实际创建 IPv4、IPv6、Unix、VSOCK、Netlink 和 Packet 套接字，以及 Unix socketpair 的尝试均须返回 `EPERM`。测试只创建套接字，不发送网络请求。
- 守卫按设备和 inode 确认只写的验收日志文件，封闭临时记录句柄后才执行固定负载。可信 Linux 观察侧通过可执行文件身份和 procfs 找到实际负载及其子进程，核对两者只有指向 `/dev/null` 的 FD 0、1、2。

下表为一轮正式验收快照。两次运行均先记录 `VERIFIED namespaces identity handles channels`，随后观察实际负载和子进程，再记录不同启动代次的 `READY`。

| 项目 | 可信启动侧 | 负载 | 子进程 |
| --- | --- | --- | --- |
| 网络命名空间 | `4026531833` | `4026532219` | `4026532219` |
| 挂载命名空间 | `4026532211` | `4026532215` | `4026532215` |
| PID 命名空间 | `4026532213` | `4026532218` | `4026532218` |
| IPC 命名空间 | `4026532199` | `4026532217` | `4026532217` |
| 命名空间内 PID | — | `1` | `7` |
| 实际、有效、保存及文件系统 UID/GID | — | 均为 `20001` | 均为 `20001` |
| 附加组及五组 capability | — | 空组，capability 全零 | 空组，capability 全零 |
| `NoNewPrivs`、seccomp 模式 | — | `1`、`2` | `1`、`2` |
| 描述符与 cgroup | — | 仅 FD 0–2 指向空设备，属于本代次 cgroup | 同负载 |

## 拒绝、启停和共存

| 场景 | 实际结果 |
| --- | --- |
| 命名空间基准相同 | `REFUSED namespace`，退出 `1`，未放行负载，产品回到 `Stopped`。 |
| 预期 UID 与实际身份不符 | `REFUSED identity`，退出 `1`，未放行负载，产品回到 `Stopped`。 |
| 标准输入指向合成普通文件 | `REFUSED handles`，退出 `1`，未放行负载，产品回到 `Stopped`。 |
| 根文件系统出现未批准的 `/run` | `REFUSED channels`，退出 `1`，未放行负载，产品回到 `Stopped`。 |
| 范围和代次 | 指定未登记目标的参数退出 `2`。运行时重复启动退出 `1`。合成的错误代次停止请求退出 `1`，原负载继续运行。 |
| 两轮正常启停 | 预检通过后 WSL 显示产品 `Running`，宿主报告 `RunningOffline`。正确代次停止后，归属复查通过，宿主回报 `Stopped`，活跃代次记录释放。 |
| 其他 WSL | Debian 在测试开始、两轮运行中和结束时均为默认的 `Stopped` WSL 2。其他运行列表、既有注册值、`.wslconfig` 状态及公共服务启动类型和状态与基线一致。 |

初期试跑的守卫因 musl 文件检查所需调用及 runc 对空设备的打开方式被拒绝，合成负载没有执行。补齐本地只读检查并按字符设备 `1:3` 核对空设备后复测通过。初期使用直接 cgroup 路径时未采样父级控制器值。复核 runc 源码后将 cgroup 操作限制在产品子树，最终四项拒绝和两轮正常启动均记录 `CGROUP shared controllers unchanged`。[runc 标准描述符实现](https://github.com/opencontainers/runc/blob/v1.5.3/libcontainer/rootfs_linux.go#L876-L900) · [cgroup 父级控制器实现](https://github.com/opencontainers/runc/blob/v1.5.3/vendor/github.com/opencontainers/cgroups/fs2/create.go#L129-L139)

产品测试发行版保留为 `Stopped`。后续 P1-05 使用实际受管应用验证离线业务和 DNS，并覆盖运行中的独立 WSL 联网对照。[P1 任务表](../../TASKS.md#p1-出口隔离原型)
