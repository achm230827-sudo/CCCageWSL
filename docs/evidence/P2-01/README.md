# P2-01 Linux 持久项目磁盘

2026-11-29（Asia/Shanghai），Codex 验收通过。产品复用 G1 已核验的专用 WSL 2 `ext4.vhdx`，提供项目创建、启动以及显式归档导入导出。实际受管父子进程写入的文件在定向停止及再次启动后仍可读，文件 inode 与 SHA-256 一致。覆盖 R01、R05 和 F05 的本任务范围。[G1 结论](../P1-18/README.md#g1-复审结论) · [验收矩阵](../P0-07/README.md) · [脱敏实测记录](acceptance.txt)

## 磁盘与目标边界

宿主在每次启动和传输时以原资源记录核验 WSL 注册 ID、磁盘文件标识及 Windows 归属。Linux 启动器核验根文件系统为 ext4、项目存储属于该卷、根目录的所有者标记与产品实例一致。每次启动在私有挂载命名空间将指定项目绑定为 `/project`，守卫核对源目录的设备号和 inode 及 `rw,nosuid,nodev` 挂载标志。定向停止回收该代次的容器并刷新产品卷。[WSL 2 磁盘说明](https://learn.microsoft.com/en-us/windows/wsl/disk-space) · [宿主归属核验](../../../src/CCCageWSL.Host/WslTestDistribution.cs) · [Linux 项目存储](../../../fixtures/p2-01/storage.sh) · [挂载守卫](../../../fixtures/p1-04/gate.c)

宿主只接受明确给出的项目 ID 和本地普通 `.tar` 文件。在停止状态下，导入校验归档条目并在产品卷上暂存，完成后才发布为新项目目录。导出由固定的 Linux 归档命令在 UID/GID `20001` 下读取选定目录，经非 TTY 标准输出返回。宿主校验归档并将其发布为指定的新文件。已有目标、链接、重解析目录及无效路径均拒绝。支持 32 MiB、4096 个条目以内的未压缩 tar，保留普通文件内容、目录及文件所有者执行位。[归档校验](../../../src/CCCageWSL.Host/ProjectArchive.cs) · [Windows 文件边界](../../../src/CCCageWSL.Host/WslTestStorage.cs) · [宿主命令](../../../README.md#linux-持久项目与归档传输)

## 环境与复核

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Alpine `3.24.4`、runc `1.5.3`、libseccomp `2.6.1`。沿用 P1 登记的产品发行版与独立对照。测试前两者均处于停止状态，Debian 只作清单和状态对照。[产品磁盘登记](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md)

构建 Release 后在仓库根目录运行。脚本在产品卷内创建带随机后缀的合成项目，在 `.runtime/P2-01/` 下生成合成 Windows 源、目标和 junction，并在末尾复核两份项目发行版均为停止状态。保留项目和归档供复核。

```powershell
.\scripts\Build-WslFixture.ps1 -ProjectStorage
.\scripts\Test-WslProjectStorage.ps1 -Dotnet $dotnet
```

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 创建与显式导入 | 新项目只进入各自目录。输入归档内容保全。 | 主项目、相邻项目和空项目的目录 inode 分别为 `4808`、`4816`、`4865`。主项目含常规文件、点文件、带执行位的嵌套二进制文件与空目录。两个源归档及 junction 实际目标中的样本在结束时摘要一致。 |
| 普通用户及挂载 | 两次启动均为同一项目盘的同一目录。实际父子进程为普通用户并处于私有命名空间。 | 两个新代次均核验项目 inode `4808`。每次的实际父子进程 UID/GID 及映射均为 `20001`，能力集全零，`NoNewPrivs=1`、`Seccomp=2`，标准描述符均为 `/dev/null`。父子进程均验证项目区以外的探测路径不可见、根目录写入和提权请求被拒绝。 |
| 停止及重启 | 父子进程各自提交写入，定向停止后重新打开同一文件。 | 首轮均报告 `written`，第二轮均报告 `retained`。负载和子进程的文件分别保持 inode `4844`、`4843`，各自的 SHA-256 与首轮一致。两轮结束后均复核产品处于停止状态。 |
| 显式导出 | 发布到选定的新归档。相邻项目的内容保全。 | `selected.tar` 的条目集合、内容摘要和模式与预期精确匹配，空项目也能导出。相邻项目首末归档的 SHA-256 均为 `76368F22385C625C7AAF558F11E0CE028C6DF702B8A356AAFDBACE2E0431C1F1`。 |
| 目标拒绝 | 非法、冲突或越界选择失败，拒绝的输出路径保持不存在。 | 共 10 次拒绝，覆盖缺少归档路径、非法项目 ID、Linux 目标已存在、Windows 目标已存在、归档父路径、归档符号链接、Windows junction 导入及导出、项目不存在，以及运行中请求导出。拒绝的源归档、相邻目标和输出位置均通过前后核对。 |
| 共存和收尾 | 独立 WSL 保有已建连接，并能新建连接和查询 DNS。既有 WSL 的清单、配置与注册前后一致。 | 7 次独立对照均报告 `held=1 business=4 dns=4 PRODUCT_HITS 0`，命名空间匹配。Debian 前后均为默认项及 `Stopped`。产品与对照均已停止，活动代次记录均已清除，Windows 首末快照摘要一致。 |

## 构建及回归

Release 构建零警告、零错误。宿主管理与 CLI 共 35 项检查通过，原有守卫拒绝、定向启停、默认离线及业务 DNS 回归通过。业务 DNS 的 A/B 对照各记录 15 次 DoH，其中各有 1 次许可核验，其余来源为零。回归完成后 WSL 清单与各自的基线一致。[定向启停](../../../scripts/Test-WslLifecycle.ps1) · [默认离线](../../../scripts/Test-WslOffline.ps1) · [业务 DNS](../../../scripts/Test-BusinessChannel.ps1)

| 产物 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `360645994D87F4B794FF07ECA375ED9388407F438592ECCD1A5815C68BBBA2EB` |
| `CCCageWSL.Host.ProxyConfig.Tests.dll` | `01E3473BDF78F8E77C339924F77164A9085D6F7E818E74F79AAF58E758823C0B` |
| `.artifacts/P1-04/gate` | `35959F8DCB63AA7C7DB91D20CC99FF59BB2B33668759640B12C97C3690117B37` |
| `.artifacts/P2-01/probe` | `7C4D79A641C5995D1F5CB975A1D0FDE6A0EEF104C12C5BEA67D6FBDD41C54404` |

早期空归档试跑因 Alpine 缺少 `chpst` 停在导出，改用 `su` 并核验普通身份。两次整轮试跑分别遇到 Windows 目录句柄的共享冲突、目录 tar 条目的数据流设置错误。两轮均按作用域恢复到停止状态，首末快照一致。修正后第三次整轮复测通过。

本机原始记录位于 `.artifacts/P2-01/` 下的 `acceptance.txt`、`attempt-01.txt`、`attempt-02.txt`、`build.txt`、`regression-host.txt`、`regression-lifecycle.txt`、`regression-offline.txt` 与 `regression-dns.txt`。正式合成归档位于 `.runtime/P2-01/4fdd80cbf78d/`。仓库内记录省略宿主卷及文件标识、原型资源位置和测试监听端口。[脱敏实测记录](acceptance.txt)
