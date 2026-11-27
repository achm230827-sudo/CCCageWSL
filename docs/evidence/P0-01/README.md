# P0-01 本机环境只读清单

采集日期：2026-11-24（Asia/Shanghai）\
范围：当前 Windows 主机及执行账号可见的 WSL 发行版、开发工具和宿主资源。

## Windows 与宿主资源

| 项目 | 实测结果 |
| --- | --- |
| 操作系统 | Windows 10 企业版 22H2，x64，内部版本 `10.0.19045.6456` |
| CPU | AMD Ryzen 7 3700X，8 核 / 16 逻辑处理器 |
| 内存 | 物理内存 34,274,664,448 B（31.92 GiB）；OS 可见 33,471,352 KiB，采样时可用 20,299,604 KiB（19.36 GiB） |
| 虚拟化 | `VirtualizationFirmwareEnabled=True`，`HypervisorPresent=True`。CIM 返回 `SecondLevelAddressTranslationExtensions=False`，实际 SLAT 能力未独立核实 |
| Windows 可选功能 | `Microsoft-Windows-Subsystem-Linux` 和 `VirtualMachinePlatform` 已启用（`InstallState=1`）；`Microsoft-Hyper-V-All` 未启用（`InstallState=2`） |

固定逻辑卷均为 NTFS。下表以 GiB 为单位，余量为采样值。

| 卷 | 容量 | 可用 |
| --- | ---: | ---: |
| C: | 256.00 | 57.21 |
| D: | 209.45 | 175.91 |
| E: | 250.00 | 166.41 |
| F: | 681.51 | 355.65 |
| G: | 1863.02 | 999.12 |
| H: | 931.51 | 521.52 |
| J:（仓库所在卷） | 1407.73 | 1210.66 |
| K: | 500.00 | 397.48 |

## WSL 与发行版状态

| 组件 | `wsl.exe --version` |
| --- | --- |
| WSL | 3.0.5.0 |
| 内核 | 6.18.58.1-1 |
| WSLg | 1.0.79 |
| MSRDC | 1.2.7391 |
| Direct3D | 1.611.1-81528511 |
| DXCore | 10.0.26100.1-240331-1435.ge-release |

沙箱外的首次和末次 `wsl.exe --list --verbose` 均只返回 `* Debian  Stopped  2`，退出码均为 0。`wsl.exe --status` 报告默认发行版为 Debian、默认版本为 2。`wsl.exe --list --running --quiet` 退出码为 0，输出为空。

宿主服务采样中，`WslService` 运行中（自动），`vmcompute` 和 `hns` 运行中（手动），`LxssManager` 已停止（手动）。发行版运行状态以 WSL 枚举为准。

## Windows 开发工具

| 工具 | 结果与口径 |
| --- | --- |
| PowerShell | 7.6.9 Core，由 `$PSVersionTable` 报告 |
| .NET SDK | PATH 中的 `dotnet.exe --list-sdks` 退出 0、输出为空。标准 x86 路径未找到 `dotnet.exe`，其他位置的 SDK 未核实 |
| .NET 运行时 | `Microsoft.NETCore.App` 6.0.8、6.0.36、10.0.11；`Microsoft.WindowsDesktop.App` 6.0.36、10.0.11 |
| Git | 2.51.0.windows.1 |
| Node.js / npm / pnpm / Corepack | 22.14.0 / 11.1.0 / 11.5.1 / 0.31.0 |
| Python | 注册的解释器文件产品版本为 3.14.5。PATH 首选 `python.exe` 指向 WindowsApps 别名，实际调用解析未核实 |
| Visual Studio Code | `Code.exe` 产品版本 1.121.0 |
| Visual Studio / MSBuild | 标准位置未找到 `vswhere.exe`，当前 shell 未解析到 `msbuild`。安装状态与版本未核实 |
| Claude Code / winget | 当前 shell 可解析到 `claude.bat` 和 WindowsApps 的 `winget.exe` 入口，实际版本与可用性未核实 |
| Mihomo / Docker | 当前 shell 未解析到命令，其他位置的安装状态与版本未核实 |

## 复核步骤与错误证据

在 Windows PowerShell 执行以下查询。预期从宿主读取版本和资源，首末枚举中的发行版状态相同。实际结果见上文。

```powershell
wsl.exe --list --verbose
wsl.exe --version
wsl.exe --status
wsl.exe --list --running --quiet
wsl.exe --list --verbose
Get-Service WslService,LxssManager,vmcompute,hns

Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' |
    Select-Object EditionID,DisplayVersion,CurrentBuild,UBR
[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
Get-CimInstance Win32_OperatingSystem |
    Select-Object Caption,Version,OSArchitecture,TotalVisibleMemorySize,FreePhysicalMemory
Get-CimInstance Win32_Processor |
    Select-Object Name,NumberOfCores,NumberOfLogicalProcessors,VirtualizationFirmwareEnabled,SecondLevelAddressTranslationExtensions |
    Format-List
Get-CimInstance Win32_ComputerSystem | Select-Object TotalPhysicalMemory,HypervisorPresent
Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' |
    Select-Object DeviceID,FileSystem,Size,FreeSpace
Get-CimInstance Win32_OptionalFeature -Filter "Name='Microsoft-Windows-Subsystem-Linux' OR Name='VirtualMachinePlatform' OR Name='Microsoft-Hyper-V-All'" |
    Select-Object Name,InstallState

$PSVersionTable
Get-Command dotnet,git,node,npm,pnpm,corepack,python,py,code,winget,mihomo,docker,msbuild,claude
dotnet.exe --list-sdks
dotnet.exe --list-runtimes
git.exe --version
node.exe --version
npm.cmd --version
pnpm.cmd --version
corepack.cmd --version
```

Python 可从 `HKCU:\Software\Python\PythonCore`、`HKLM:\Software\Python\PythonCore` 或对应的 `WOW6432Node` 项定位 `InstallPath` 下的 `ExecutablePath`，再通过 `Get-Item` 读取 `VersionInfo.ProductVersion`。VS Code 可通过 `Get-Command code.cmd` 定位安装目录的 `bin`，读取上一级目录 `Code.exe` 的同一字段。

| 查询 | 沙箱内实际错误 | 沙箱外复核 |
| --- | --- | --- |
| `wsl.exe --list --verbose`、`--status`、`--list --running --quiet` | `拒绝访问`，`Wsl/EnumerateDistros/Service/E_ACCESSDENIED`，退出码 `-1`。`--version` 退出 0 | 各查询均退出 0，结果见上文 |
| OS、处理器、计算机、逻辑卷和可选功能 CIM 查询 | `拒绝访问`，`HRESULT 0x80041003,Microsoft.Management.Infrastructure.CimCmdlets.GetCimInstanceCommand` | 五类查询均返回结果 |

## 验收结论

P0-01 通过。已从宿主取得 Windows、WSL、发行版运行状态、开发工具及宿主资源清单，查询错误和复核结果见上表。本次未进入 Debian，用户空间版本及 Linux 工具链未核实。执行期间没有发出发行版启动、停止或修改命令，首末枚举均显示 Debian 已停止。候选 API 能力与 G0 结论留待对应任务评审。
