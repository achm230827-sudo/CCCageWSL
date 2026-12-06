# P3-06 项目入口与目录授权验收

2026-12-03（Asia/Shanghai），用本机 WPF 面板、Windows 原生控制台和两份已登记的产品测试 WSL 验收。工作台沿用 G2 通过的专用 ext4 项目盘、宿主目录授权及私有 FUSE 文件通道。验收使用合成项目和文件。[任务验收标准](../../TASKS.md#p3-轻量工作台) · [G2 结论](../P2-09/README.md#g2-结论)

## Linux 持久项目入口

从「项目」创建项目，或按 ID 选择已有项目。宿主按产品登记核对专用 ext4 卷及选中目录，受管终端从 `/project` 打开。实际 UID 20001 的终端子进程写入合成文件，定向停止后按同一 ID 选择已有项目，在新代次读回原内容。[Linux 项目盘证据](../P2-01/README.md) · [工作台项目入口](../../../src/CCCageWSL.Workbench/ProjectWindow.xaml)

## Windows 原目录与附加授权

用户为主目录和每个附加目录分别确认 Windows 范围及权限，默认只读。项目窗口显示 Windows 原路径、Linux 位置、权限和状态。界面说明读写授权下的创建、修改、改名和删除直接作用于原文件。工作台保留一个当前项目。停止环境后可以切换主项目，重新选择 Windows 主目录会创建一组新授权。环境运行中可以为当前 Windows 项目追加目录或撤销已选附加目录。[主目录与附加目录界面](directory-grants.png) · [宿主项目操作](../../../src/CCCageWSL.Host/WorkbenchLifecycle.Project.cs)

| 场景 | 预期 | 本机实测 |
| --- | --- | --- |
| Windows 只读主目录 | 受管终端进入 `/share/files/main`，按授权读取 | 子进程从当前目录读取合成原文件，写打开被拒绝，原内容保留。未授权同级目录不可见，选择受保护仓库及追加覆盖主目录的祖先范围均被宿主拒绝。 |
| 独立追加读写目录 | 运行中的终端只获得显式选定的范围 | 在已打开的终端中出现独立映射。Linux 写入立即出现在 Windows 原文件，Windows 编辑立即可从同一 Linux 终端读到。 |
| 独立撤销附加目录 | 停止已有文件描述符的访问，拒绝新打开并从目录列表移除 | 同一终端先用已打开的描述符成功读取，撤销后旧描述符和新打开均被拒绝，映射从列表移除。面板保留撤销记录，原文件保留已提交内容。[撤销后界面](directory-revoked.png) |
| 显式读写主目录 | 主项目的写操作直接影响选定的 Windows 原文件 | 重新授权原主目录为读写后，普通用户子进程创建并改名文件，Windows 核对改名结果。Linux 删除后，Windows 原文件消失。 |

管理宿主在当前产品代次验证文件通道和私有挂载视图，终端守卫校验挂载后进入选中的根。文件后端以 UID/GID 20002 及 `NoNewPrivs=1` 运行。终端守卫记录 UID 20001、零 capabilities、`NoNewPrivs=1` 和 `Seccomp=2`。FUSE 保留 G2 的 `nodev,nosuid,noexec`。宿主同步执行授权与文件请求，旧文件描述符的后续读取也需通过当前授权检查。[目录授权执行](../../../src/CCCageWSL.Host/DirectoryGrants.Workbench.cs) · [工作台共享通道](../../../src/CCCageWSL.Host/WslTestLifecycle.Project.cs) · [G2 实时共享验收](../P2-03/README.md)

## 重启与授权复核

| 场景 | 预期 | 本机实测 |
| --- | --- | --- |
| 重启宿主管理进程与产品环境 | 从受保护记录加载选中项目，重新核验仍有效的根 | 启动后原只读根可用。已撤销附加目录仍不可打开。 |
| 同名目录被替换 | 路径相同而对象不同，拒绝启动共享 | WPF 显示目录或授权未通过核验。无活动代次记录，替换目录的保护文件内容一致。 |
| Windows 收回当前写权限 | 按当前 ACL 复核读写授权，权限不足时拒绝启动 | 移除合成主目录的新增文件权限后，原读写授权被拒绝。WPF 显示故障，无活动代次记录。验收恢复了夹具 ACL。 |

## 共存与证据

最终轮有 50 条通过记录，包括 6 次独立 WSL 对照。每次保持已有 TCP，4 项新 TCP/UDP 和 4 项 DNS 均通过，合成端点的产品命中均为零。两份产品测试发行版最终停止，当前项目选择还原至验收前状态，合成原目录和项目文件保留。验收首末的 WSL 清单、登记、设置与服务快照 SHA-256 均为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。[脱敏验收记录](acceptance.txt)

同一构建通过 66 条宿主管理与协议检查、38 条定向启停与恢复检查、43 条终端检查、30 条订阅及出口检查，以及 P2-06 的双存储重启恢复。宿主管理检查覆盖匿名目录授权、实例不匹配、缺少权限模式和缺少当前授权组标识的请求拒绝。[脱敏回归记录](regressions.txt)

## 本机环境与复现

Windows 10 企业版 22H2（10.0.19045.6456）、WSL 3.0.5.0、Linux 6.18.58.1-1、Alpine 3.24.4、runc 1.5.3、Zig 0.15.2、.NET SDK 10.0.404、Desktop Runtime 10.0.15。锁定依赖离线还原及 Release 构建通过，0 警告、0 错误。验收脚本通过 UI Automation 操作真实 WPF 窗口，在 WPF 启动的终端内执行 Linux 子进程。从仓库根目录运行，需要交互式 Windows 会话、已登记且停止的两份产品测试 WSL、可写的仓库同级目录及仓库所列离线依赖。[本机构建前置](../../../README.md) · [独立 WSL 夹具](../P1-05/README.md) · [WPF 和终端验收脚本](../../../fixtures/p3-06/workbench-projects.ps1)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Terminal -SharedDirectory -StorageRecovery
& $dotnet restore .\CCCageWSL.slnx --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Projects -CaptureDirectory '.artifacts/P3-06'
```

| 实测工件 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `554A4CF5507C9996B06C1A7E88A5A7A845BBB6655209EA30307BB5514A0665BB` |
| `CCCageWSL.Workbench.dll` | `273634B92B7B08AAAF0443FB523E3DB9856CCDD3ECBC1FC0D972BBF2561EB6DA` |
| `CCCageWSL.Management.dll` | `D05B6AF83A93333E5D1F4CE3A16F22302AFDE1283626D05563075C3B4C19FC11` |
| Linux `gate` | `596B45AF725360D16EE6067FB789EC8549206E2AF371D92C273B078A43209B29` |
| Linux `sharefs` | `657BDEC25CF37593AF532B23C23E92B2526458B0E91DA5A372009D499C42EE48` |
