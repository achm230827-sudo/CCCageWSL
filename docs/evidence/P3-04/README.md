# P3-04 受管交互终端验收

2026-12-03（Asia/Shanghai），本机通过 P3-04 验收。WPF「终端」按钮通过 P3-03 管理链为已核验的产品代次打开一个独立 Windows 原生控制台，命令在受管 Linux PTY 中以普通用户运行。终端断连时回收该会话。关窗后台运行与会话恢复由 P3-09 实施。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [终端选型](../P3-01/README.md#交互终端) · [P3-03 定向管理](../P3-03/README.md)

## 会话边界

- WPF 以固定绝对路径启动随面板构建的终端客户端，由 Windows 创建独立控制台。客户端校验管理管道的宿主 PID 和实例。宿主对同一 Windows 登录会话签发一次性终端连接，仅准入当前已核验的产品代次。独立管道上只转发终端输入、行列尺寸、输出和退出状态。连接失败直接结束客户端，没有宿主 shell 执行入口。[管理通道](../../../src/CCCageWSL.Host/ManagementChannel.cs) · [终端宿主](../../../src/CCCageWSL.Host/WorkbenchTerminal.cs) · [原生控制台客户端](../../../src/CCCageWSL.Terminal/Program.cs)
- 可信 Linux 侧再次确认产品归属、启动守卫和私有网络，随后为该会话分配专属 cgroup 与 `devpts`。管理侧持有 PTY 主端。守卫核验从端的设备、权限、进程身份及隔离后，只将从端的三个标准描述符交给 `/bin/sh`。受管进程使用只读根目录和私有临时 `/tmp`。本任务验收基于 P3-03 的离线代次，项目入口和业务出口分别由 P3-06 和 P3-05 接入。[终端启动与 OCI 配置](../../../src/CCCageWSL.Host/WslTestLifecycle.Terminal.cs) · [Linux PTY 转发](../../../fixtures/p3-04/broker.c) · [Linux 守卫](../../../fixtures/p1-04/gate.c)
- 控制台把 Ctrl+C 作为输入交给 Linux 前台进程组。退出状态 `0` 至 `255` 由可信 Linux 侧返回。通道断开使用原生客户端结果 `256`，与 Linux `125` 区分。Windows 侧只放行显示所需的 VT 序列，丢弃 OSC 等消息。断连和定向停止只释放该终端或对应产品资源。[输入、退出与渲染](../../../src/CCCageWSL.Terminal/Program.cs) · [显示过滤](../../../src/CCCageWSL.Terminal/VtOutput.cs)

## 本机实测

Windows 10 企业版 22H2 `10.0.19045.6456`、WSL `3.0.5.0`、Linux `6.18.58.1-1`、Alpine `3.24.4`、runc `1.5.3`、Zig `0.15.2`、.NET SDK `10.0.404`、Desktop Runtime `10.0.15`。锁定依赖离线还原、Linux 工件构建及 .NET Release 构建均通过，Release 为 0 警告和 0 错误。验收使用实际 WPF 按钮和独立控制台。夹具按 WPF 子进程 PID 和构建输出路径定位控制台，再通过 Win32 控制台 API 写入按键并读取显示缓冲区。[本机测试入口](../../../scripts/Test-Workbench.ps1) · [控制台实测夹具](../../../fixtures/p3-04/workbench-terminal.ps1)

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 准入和归属 | 只接受已核验的产品代次，同一时刻只开一个终端 | 停止时拒绝准入。错误票据连接收到 EOF，活动终端期间第二次请求返回忙碌。错误宿主实例和不可核验的客户端由管理管道拒绝。 |
| shell、子进程和 PTY | 命令及其子进程以普通用户运行，使用正确的网络和从端 | Linux shell 报告 UID/GID `20001` 和 `/dev/pts/0`，网络命名空间与同代次守卫一致。子进程 UID `20001`，五类能力掩码均为零，`NoNewPrivs=1`、`Seccomp=2`，无 `cmd.exe` 入口。 |
| 输入、输出与窗口 | 中文经过真实键盘和显示路径往返，PTY 行列与控制台视口一致 | 输入并显示 `你好`，ANSI 输出可见，OSC 标题修改未生效。`stty size` 从 `30 120` 变为 `27 115`。 |
| Ctrl+C 与正常退出 | Ctrl+C 中断 Linux 前台任务，退出状态原样返回 Windows 和面板 | 前台任务被中断，shell 继续运行并报告 `130`。`exit 37` 和 `exit 125` 均以同值结束原生客户端，面板显示对应状态。 |
| 客户端丢失 | 终端通道关闭，旧会话释放，可在同一产品代次新开终端 | 在测试任务运行时结束原生客户端，随后能新开终端，旧会话的 `/tmp` 标记不存在。 |
| 产品定向停止及宿主丢失 | 已连接的终端结束，通道不回退。重新启动仍由守卫核验 | 两类失效中原生客户端均以 `256` 结束。定向停止后面板显示停止、离线，活动代次记录释放。新代次启动后仍为离线。管理宿主退出后，面板显示宿主状态不可用、网络未知。 |
| WSL 共存 | 独立测试 WSL 保留已有连接、配置和网络归属，新 TCP/UDP 与 DNS 正常 | 6 个检查点各通过既有 TCP、4 项新 TCP/UDP 和 4 项 DNS，产品端点命中为零。测试首末 WSL 清单、注册、设置与服务摘要一致。 |

同一构建两轮完整验收各留下 43 条通过记录。两份产品测试发行版最终均为停止且无活动记录，Debian 保持默认和停止。两轮验收的首末快照 SHA-256 均为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[脱敏实测记录](acceptance.txt) · [面板收到 Linux 退出状态 37](linux-exit-37.png) · [定向停止后的面板](stopped-terminal.png)

同一 Release 构建通过 57 条宿主管理及协议检查、17 条 P3-02 窗口检查及 40 条 P3-03 生命周期与持久内容检查。P1-04 定向生命周期回归通过，P1-05 两轮实际普通父子进程共 32 次离线业务和 DNS 探测均被拒绝。[脱敏回归记录](regressions.txt)

## 复现

在仓库根目录按锁定依赖配置 .NET，并准备已登记且停止的产品测试发行版和独立测试对照。脚本使用合成命令和临时文件，收尾按产品登记定向停止夹具。[离线构建和本机夹具准备](../../../README.md) · [独立对照的准备](../P1-05/README.md)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Terminal
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode --disable-build-servers -m:1
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore --disable-build-servers -m:1
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Terminal -CaptureDirectory '.artifacts/P3-04'
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Lifecycle
.\scripts\Test-WslLifecycle.ps1 -Dotnet $dotnet
.\scripts\Test-WslOffline.ps1 -Dotnet $dotnet
```

| 实测工件 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `4F09EB3D85664EA8D790977F8B0C4E4D424CBDCFFA61D648E438D8A21DC2AD22` |
| `CCCageWSL.Workbench.dll` | `52B97B0E66D5B57C02B4AE23ACB6D30B964226A63D5750198529682999B6447F` |
| `CCCageWSL.Terminal.dll` | `BB83B86746B872154335FCB78280D3E148259F11E7240126A1E124C21B639923` |
| `CCCageWSL.Terminal.exe` | `FBB82D520E2DA84970DD24E461D632A2ADDD2A60F440537BCDAFC44B11FC8793` |
| `CCCageWSL.Management.dll` | `76D664930B183007C9E24D60CF342821C3064FE39DBD5490DB8F355A55CD78FA` |
| Linux `broker` | `2C2D75B2C1DC486068B1F14FD31B49CF3DE23FB2058E61A1D8166DFCCA678303` |
| Linux `gate` | `BD16AE233EC0AC55FC64998C529531990DA8F1CD576E9E5C992BBA847685E064` |
| `fixtures/p3-04/terminal.sh` | `004DCD887206A6B5B3B8A4EC26884E28B012E8CDCDACC790AB9E253A2AA96522` |
