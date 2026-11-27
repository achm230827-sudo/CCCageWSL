# P0-08 普通 Linux 用户路线与 G0 复审

评审日期为 2026-11-27（Asia/Shanghai），评审人为 Codex。输入为用户确认的 [普通 Linux 用户需求](../../TASKS.md#已确认需求)和 P0-01 至 P0-07。采用既有本机记录的 Windows 10 企业版 22H2（19045.6456）、WSL 3.0.5.0 和 x86-64 内核 6.18.58.1。实际环境版本在 P1 开始时复核。[本机记录](../P0-01/README.md) · [WSL 3.0.5 发布记录](https://github.com/microsoft/WSL/releases/tag/3.0.5)

**G0 通过，P0-08 完成，解锁 P1 出口隔离原型。** 选定产品专用 WSL 2 发行版、可信 Linux 启动器、与共享 WSL 网络隔开的普通负载、宿主发起的专用数据通道，以及 Windows 网关和 Mihomo。该组合在目标版本有公开接口及内核能力依据。此次为文档评审，实际隔离、断网和共存由 G1、G2 验收。

## 强制控制和资源范围

1. **先隔离再启动。** Windows 产品组件按已登记的发行版和 Windows 身份定向启动固定的 Linux 启动器。可信 Linux 管理侧建立私有网络、挂载、PID 和 IPC 命名空间，只挂载明确批准的运行资源。应用网络仅有自身回环，禁止附加连到共享 WSL 网络的接口和路由。Windows 网卡、宿主回环及其他 WSL 网络均不在普通进程的路由范围内。通过独立 OCI 运行时（如具有 seccomp 支持的 runc）或等效的 Linux 启动器落实，P1-01 锁定实现依赖。[定向 WSL 命令](https://learn.microsoft.com/en-us/windows/wsl/basic-commands) · [网络命名空间](https://man7.org/linux/man-pages/man7/network_namespaces.7.html) · [OCI 配置](https://github.com/opencontainers/runtime-spec/blob/v1.2.1/config-linux.md#namespaces)
2. **用运行权限封闭其他入口。** 普通负载及子进程以专用非 root 身份运行，清除 capability，设置 `NoNewPrivs` 并加载适用的 seccomp 策略。负载不持有外部网络、命名空间或管理描述符，禁止访问不受控的设备、控制套接字、非 IP 宿主通道及外部进程。过滤需要核对架构和可用系统调用入口，包含 `AF_VSOCK` 等适用的宿主通信。产品发行版关闭 Windows 互操作与自动挂载，负载挂载中排除 WSL 管理入口、共享挂载、集成套接字和 Windows 文件系统。发行版配置只用于缩小集成面。内核权限与实际可达性是强制边界。[微软固定版本内核的命名空间](https://github.com/microsoft/WSL2-Linux-Kernel/blob/linux-msft-wsl-6.18.58.1/arch/x86/configs/config-wsl#L217-L223) · [seccomp 配置](https://github.com/microsoft/WSL2-Linux-Kernel/blob/linux-msft-wsl-6.18.58.1/arch/x86/configs/config-wsl#L833-L834) · [Linux 权限约束](https://docs.kernel.org/userspace-api/no_new_privs.html) · [WSL 安全模型](https://github.com/microsoft/WSL/blob/3.0.5/doc/docs/technical-documentation/security.md)
3. **保留一个只传业务和 DNS 的出口。** Windows 通过具名发行版的非 TTY 标准流启动固定助手，持有进程和管道。Linux 启动器只把数据通道交给独立服务身份的转发器，由该转发器在私有回环提供业务代理与 DNS 入口。应用拿到的只有隔离内的业务入口。宿主按实际发行版、启动代次、进程与管道授权，禁止业务数据通道改变命令、策略、节点或引导参数。P1 先验证有限的双向传输、数据完整性和断开，异步终端使用独立通道。[WSL 重定向](https://learn.microsoft.com/en-us/windows/wsl/filesystems#run-linux-tools-from-a-windows-command-line) · [WSL 标准流 API](https://learn.microsoft.com/en-us/windows/win32/api/wslapi/nf-wslapi-wsllaunch)
4. **宿主只通过手选节点转发。** 网关使用经产品校验的 Mihomo 配置，业务与业务 DNS 都绑定同一手选节点。DNS 可用经该节点转发至固定上游的 DoH 作正向对照。引导联网是宿主管理侧独立的指定 HTTPS 订阅和节点域名解析。业务目标在送入代理前检查地址和用途，拒绝 Windows 宿主、回环、链路本地、局域网及其他 WSL，域名经节点解析后只使用核验过的地址。无法校验目标或代理能力时拒绝该请求。原型用通过受控代理入口的普通应用验证受支持流量，去除代理配置时验证直连被拦截。[出口和 DNS 规则](../P0-05/README.md) · [Mihomo 的 DNS 代理参数](https://wiki.metacubex.one/en/config/dns/#dns-specifies-proxyinterface-for-connection)
5. **从默认关闭开始，故障后关闭新旧流。** 启动器在隔离不完整时拒绝启动负载。网关在无本次有效许可时拒绝业务，即使 Linux 转发器已经就绪。许可绑定当前实例、通道、手选节点和配置版本。代理、通道、DNS 或配置失败时撤销许可，关闭存量连接、UDP 映射和在途 DNS。独立监督和有限期许可覆盖静默失联。恢复前核验隔离、实例与同一手选节点，禁止启用其他节点或普通 WSL 网络作为回退。故障识别上限和关闭时序随 P1 的证据记录。[联网状态机](../P0-05/README.md#联网状态与转换)
6. **定向管理产品对象。** 只创建和控制专用发行版、磁盘、命名空间、通道和产品进程。隔离规则和回环均在产品命名空间内，宿主侧不向共享 WSL 网络发布端口。产品启停依靠经核对的发行版及实例身份，禁止更改全局 `.wslconfig`、公共网络、默认发行版或其他 WSL 的运行状态。P1 默认关闭 Windows 文件共享，P2 通过宿主授权引入逐目录共享并回归。[资源与恢复](../P0-04/README.md) · [共享验收](../P0-06/README.md) · [微软定向终止](https://learn.microsoft.com/en-us/windows/wsl/basic-commands#terminate)

## 门槛核对

| G0 条件 | 实施依据 | P1/P2 验证 |
| --- | --- | --- |
| 候选 API 和本机版本 | 现有 WSL 提供定向导入、启动、终止与进程标准流，发布内核包含所需隔离能力。 | P1-01 核对有效版本和原型依赖，P1-03 验证执行身份与资源归属，P1-10 验证双向通道及退出行为。 |
| 普通用户与可信控制点 | 可信 Linux 管理侧建立并强制隔离，Windows 网关控制业务和 DNS 出口。各负载包括子进程均经过受控入口。 | R01、E10 从实际进程核验权限、命名空间和可达端点。E01、E05、E06 验证初始状态及宿主和管理拒绝。 |
| 手选节点、DNS 和故障关闭 | 命名空间无共享网络通路，专用管道只提交业务和 DNS。网关拒绝无许可、受保护目标和失败后的旧请求。 | E02–E04 用独立端点证明业务与 DNS 都经 A，B 可用且无业务。E07–E09 验证断线、配置失败、存量流关闭及恢复。 |
| 定向启停与其他 WSL 共存 | 操作限定产品自有发行版和进程，命名空间和网关许可均为产品专用。 | C01/C02 在启停、故障、撤权、恢复和清理期间，对照运行中的独立 WSL 的已有连接、新连接、DNS、配置与状态。 |
| 测试可实施性与归档 | 临时 WSL 根文件系统、合成业务与 DNS、两节点、受保护端点及独立对照均有明确用途与观测方式。 | 隔离、网关和受控端点同时取证。相应阶段以实际结果评审，缺少关键变体或正向对照的场景保留待验证。 |

G0 依据以上可实施路径、[可信边界](../P0-03/README.md)和[夹具与证据要求](../P0-07/README.md)通过。P1 从 P1-01 开始，仅使用产品测试资源。若发现启动权限、实际通道或共存与设计假设不符，应记录结果并按门槛规则处置。现存 Debian 的停止快照只作历史状态基线，运行中联网对照须使用经授权的独立测试资源。此前真实 root 基线下的 COM、CLI 与 WFP 复审保留在 [历史评审](README.md)。
