# P1-08 Windows 宿主 Mihomo 生命周期验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-08 通过。** Windows 宿主使用固定版 Mihomo 完成真实启停和手选节点应用。无管理凭据、错误或已撤销的凭据，以及未经授权的 Windows 匿名令牌均被拒绝。加载失败关闭旧业务流，核实候选核心已回收。手选节点不可达时，独立回显端点未观测到自动切换或直连。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [P1-07 配置证据](../P1-07/README.md)

## 实现和权限边界

- **固定进程与配置。** 启动前在只读共享句柄上校验可执行文件 SHA-256。创建当前授权 Windows 用户与 SYSTEM 持有权限的独立工作目录，清除会覆盖核心配置、凭据或代理设置的环境变量。核心启动参数只含自己的工作目录和 `-f -`。宿主在传入配置前就将子进程加入随句柄关闭而终止的 Windows 作业。文件系统只产生核心私有缓存，完整 YAML 与两个访问凭据经私有标准输入交给核心，发送副本在传输后清零。[进程管理实现](../../../src/CCCageWSL.Host/MihomoProcess.cs) · [Windows 作业对象](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects) · [固定版标准输入](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/main.go#L141-L147) · [环境覆盖参数](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/main.go#L51-L69)
- **先撤销再应用。** 换节点时先撤销已发出的业务入口，关闭当前受管核心，核实退出，再生成并启动候选。空清单、配置失败和候选启动或核验失败保持离线。配置以单一流式 YAML 映射序列化，截断的前缀无法成为可加载配置。运行状态只保存当前成功核验的入口，旧实例停止时已有连接随进程关闭。[应用与回收实现](../../../src/CCCageWSL.Host/MihomoCore.cs) · [生成器](../../../src/CCCageWSL.Host/MihomoRuntimeConfig.cs)
- **授权与归属。** 操作限宿主内部的授权 Windows 登录。管理和业务均绑定 Windows 回环端口，使用分别生成的独立凭据。宿主检查两个监听端口属于本次子进程，建立管理 TCP 后再次核对连接对端的 Windows PID，再发送 Bearer 令牌。管理请求检查实际版本、规则模式、业务端口、选中节点和两条路由。只有上述检查都通过才发布供授信组件使用的内存业务入口。权限验收以 G0 的 Windows 信任边界为准，具备合法宿主进程操作权限的 Windows 操作者和系统管理员属于控制侧。[Windows TCP 归属表](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedtcptable) · [Mihomo Bearer 校验](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/hub/route/server.go#L311-L342)

## 环境与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`）、PowerShell `7.6.9`、.NET SDK `10.0.404`。锁定还原和 Release 构建通过，0 警告、0 错误。受管核心和对照均使用 `v1.19.34` Windows amd64 可执行文件，启动时核对 SHA-256 `513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C`。[固定发布件核验](../P1-07/README.md)

从仓库根目录构建 Release，在授权 Windows 用户会话运行以下脚本。脚本复用 P1-07 核对过的发布件，并在 Windows 回环动态分配端口。合成 A、B 经 P1-06 节点解析并使用实现内部的回环夹具入口。该入口只接受 IPv4 回环 Shadowsocks 节点。标准 `ApplyAsync` 另用文档保留 IP 执行启停和无效选择测试，无业务连接拨向该地址。[运行验收入口](../../../scripts/Test-MihomoRuntime.ps1) · [合成用例](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/MihomoRuntimeTests.cs)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Test-MihomoRuntime.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-Host.ps1 -Dotnet $dotnet
```

两个独立 Shadowsocks 对照各只允许连接同一个项目回显端点。回显端点通过 Windows TCP 表按来源 PID 计数，并回传固定探测字节。测试进程先建立一次受控直连作为正向对照，验证可以记录直连及其来源。随后接受的业务必须来自显式选中的对照进程。

## 实测结果

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 初始离线与手选 A | 初始无业务入口，核对新核心版本、监听和配置后只用 A 代理 | 正向回显成功，记录来源 A，B 无记录。故意设置的环境变量覆盖凭据未生效。 |
| 管理接口与凭据 | 无凭据的读请求、错误凭据的修改请求和匿名 SOCKS 均失败 | `/configs`、`/proxies`、`/rules` 的无令牌读取和错令牌修改均返回 401。SOCKS 返回密码挑战，随后明确拒绝空凭据。首轮用例误将密码挑战视作匿名放行，已按固定版本握手行为复测。[固定版 SOCKS 握手](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/transport/socks5/socks5.go#L101-L169) |
| 配置和 Windows 令牌 | 授权宿主成功访问本实例，匿名令牌不得读取宿主数据或取得进程句柄 | 已授权进程可读私有目录的合成标记并打开其子进程。Windows 匿名令牌读取标记、取业务入口、打开宿主和子进程的内存读取及复制句柄权限均被拒绝。 |
| 显式换到 B | 旧流关闭，旧进程和监听回收，新流只用 B | B 的回显由 B 的 PID 建连。A 的旧连接结束，旧入口的连接请求和旧业务凭据均遭拒绝，旧端口消失。 |
| 管理端口被占用 | 旧业务先关闭，候选失败时不向其他监听者发送令牌，也不发布新入口 | 项目占位监听保有原 PID 且未接到连接，旧 B 流关闭，候选业务端口已回收，宿主读到离线。回显目标无新增记录。 |
| 选中节点故障 | 明确重选 A 后，A 停止时请求失败，B 保持可用 | 重选 A 有真实回显。定向停止 A 后，新 TCP 探测失败，核心仍绑定 A。B 仍运行，无新 B 回显或直连记录。 |
| 进程回收与配置错误 | 只回收所属核心。截断的 stdin 或无效选择不得留下业务入口 | 定向停止后两个核心监听消失，对照 B 继续运行。截断的 YAML 使固定版核心非零退出且两个监听均未建立。标准入口遇空清单也关闭了此前的核心。 |

最终回显计数为直接正向对照 `1`、A `2`、B `1`、其他进程 `0`。P1-07 的 34 项配置用例与 7 项固定版语法对照、P1-06 的 56 项解析与 7 项命令行用例以及 28 项宿主回归均通过。P1-08 的业务验证使用合成 TCP 回显，受管 WSL 数据通道和业务 DNS 对照归后续任务验收。[任务表](../../TASKS.md#p1-出口隔离原型)

## 清理与 WSL 对照

已通过进程路径复核项目固定版核心全部退出，私有运行目录中只观测到核心的 `cache.db` 文件。测试前后只读快照一致，覆盖 WSL 版本、发行版清单、注册摘要、`.wslconfig` 和公共服务。WSL `3.0.5.0`、内核 `6.18.58.1-1`。默认 Debian、P1-03 产品与 P1-05 对照三个 WSL 2 发行版始终为 `Stopped`。
