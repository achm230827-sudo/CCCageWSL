# P2-07 其他 WSL 共存与产品清理

2026-12-01（Asia/Shanghai），Codex 完成两轮实测。产品定向启停、Windows 共享在线撤销、文件通道故障和清理恢复期间，独立项目 WSL 的既有连接、新业务、DNS、配置摘要及运行状态均符合基线。两轮各清理四个已核实归属的临时代次，保留 Windows 共享原目录与 Linux 持久项目。C01 与 C02 的本次场景通过。[任务验收标准](../../TASKS.md) · [验证计划](../P0-07/README.md) · [脱敏实测记录](acceptance.txt)

## 环境与复现

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Zig `0.15.2`。复用已登记的 Alpine `3.24.4` 产品发行版及独立项目对照，守卫报告 runc `1.5.3` 和 libseccomp `2.6.1`。产品与对照分开登记，均使用合成资源。运行时在产品专用 ext4 项目盘创建项目，在 `.runtime/P2-07/` 新建一轮的合成 Windows 目录、授权记录和归档。[产品资源登记](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md) · [Linux 项目盘](../P2-01/README.md) · [Windows 实时共享](../P2-03/README.md)

从仓库根目录按仓库说明还原并构建 Release，确认两份项目夹具处于停止状态后运行以下命令。[验收脚本](../../../scripts/Test-WslCoexistence.ps1) · [宿主测试入口](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslCoexistenceTests.cs) · [Linux 探针](../../../fixtures/p2-07/probe.c)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Coexistence
.\scripts\Test-WslCoexistence.ps1 -Dotnet $dotnet
```

## 启停、授权、故障与恢复

每个代次同时挂载 `/project` 的 ext4 项目与 `/share` 的私有 FUSE 授权根。守卫从 Linux `/proc` 核实实际工作负载及其子进程的 UID/GID `20001`、零 capability、`NoNewPrivs=1` 和 `Seccomp=2`，并核查命名空间、文件描述符和 cgroup 归属。Windows 宿主发布测试使用的目录授权，测试以两个实际进程的结果验证授权及故障效果。[挂载守卫](../../../fixtures/p1-04/gate.c) · [共享会话](../../../src/CCCageWSL.Host/WslDirectorySession.cs)

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 定向启动和停止 | 产品会话挂载共享，父子进程保存项目及配置，随后产品定向停止。 | 主、附加目录分别授权为版本 1 和 2。父子进程经主目录实时共享读到合成文件，并在 ext4 项目盘各保存一个项目文件和一份配置。正常代次清理后产品进入停止状态。 |
| 活动共享撤销 | 撤销附加目录后关闭其已有访问和新的打开请求，持久记录保留撤销。 | 撤销前父子进程已持有两个文件描述符且订阅已就绪。在线撤销提交为版本 3。两个旧句柄的读写、两个新打开和已有订阅均被拒绝，宿主记录 `Revoked`。 |
| 部分故障与回收 | 只断开活动共享的产品文件通道，失败关闭受影响的文件请求，保留本地项目并完成定向回收。 | 两进程挂载主目录并持有文件后，宿主关闭回复管道。两个旧句柄读写、两个新打开、既有订阅和两次 socket 探测均失败。旧句柄读分别返回 `ENOTCONN` 与 `ECONNABORTED`。父子进程仍读回 ext4 项目与配置，故障代次完成回收。 |
| 定向清理及重新启动 | 清除已核实归属的会话进程、cgroup、挂载和临时目录，重启时重新核验原授权。 | 四次清理前均核对代次路径及所有权标记，拒绝把持久项目作为清理目标。四个代次的文件后端、runc 状态、cgroup、挂载和临时目录已清除，Windows 活动代次记录消失、授权记录锁可独占打开。旧附加授权在新挂载前按版本 3 被拒绝，主目录恢复可读，原附加文件在该会话不可见。 |
| 持久资源与原目录 | 项目文件、配置、已提交授权变化及 Windows 原目录可在收尾后核对。 | 四个 Linux 文件在每个代次的 inode 和 SHA-256 一致，恢复归档校验五个文件。撤销后的授权记录在故障和恢复后摘要一致。Windows 主目录、附加目录和未选相邻目录的目录标识、文件名、文件标识与内容摘要在各阶段匹配，Windows 源归档也保留。 |

清理脚本只有在会话路径、所有权标记、后端退出和挂载检查通过后才移除临时代次目录。四个 `READY` 与 `P207_CLEANUP` 代次逐个对应。归档中的 `g1` 至 `g4` 按各轮的启动顺序标记实际代次。[清理实现](../../../fixtures/p2-07/cleanup.sh) · [挂载、故障及回收记录](acceptance.txt)

## 独立 WSL 对照

每轮独立对照在产品启动前建立连接，贯穿启停、撤销、管道断连及恢复，后台每约 200 ms 验证既有 TCP 连接、4 项新 IPv4/IPv6 TCP/UDP 业务与 4 项 DNS 查询。两轮各记录 14 次阶段采样及 1 次预热，现有连接和全部请求均成功，合成端点接收的产品请求为零。采样的独立对照网络命名空间相同，`/etc/wsl.conf`、`/etc/resolv.conf` 和 `/etc/hosts` 的联合 SHA-256 一致。[独立对照实现](../../../fixtures/p1-05/control.sh) · [连续网络探针](../../../fixtures/p1-05/network.c) · [阶段采样](acceptance.txt)

Windows 在每个阶段核对其他发行版的运行清单、默认项和登记记录，首末再核对完整 WSL 清单、注册、用户 `.wslconfig`、相关服务及两份项目资源记录。Debian 保持默认项与停止状态。实际联网采样来自运行中的独立项目对照。两份项目夹具在完成后恢复停止状态，活动代次记录已清除。回归后的再次查询与首末快照摘要一致。[宿主快照](../../../scripts/WslHostSnapshot.ps1) · [首末状态和最终复核](acceptance.txt)

## 验收迭代与回归

首轮探针对在途 FUSE 请求中止的错误码预期过窄，故障代次完成了清理。随后一轮在正常负载完成后等待异步文件释放时卡住，核验归属后仅结束该代次的 `sharefs` 后端，原清理流程收尾。两次尝试的 WSL 首末快照均一致。更新断连错误判断和宿主管道等待边界后，完整验收连续通过两轮。[Linux FUSE 请求中止实现](https://github.com/torvalds/linux/blob/v6.18/fs/fuse/dev.c#L2272-L2282) · [两轮验收及此前尝试](acceptance.txt)

Release 构建零警告、零错误。35 项宿主管理及 CLI 检查、P1-05 默认离线和定向启停、P2-03 实时共享、P2-05 项目工作流及 P2-06 存储恢复均通过。原始日志保存在本机 `.artifacts/P2-07/`。归档保留实际探针输出、构建摘要和受控对象的对照摘要，省略登记路径、临时端口和合成资源标识。[回归记录](acceptance.txt)
