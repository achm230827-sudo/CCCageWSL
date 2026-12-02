# P2-03 Windows 原目录实时共享

2026-12-01（Asia/Shanghai），Codex 验收通过。G1 守卫启动的 UID 20001 父子进程通过挂载路径读取、修改、重命名和删除授权的 Windows 原文件。Windows 保存、改名和删除后，Linux 在同一启动代次中观察到变化，两端均验证了通知。覆盖 R01、R05 和 P2-03 范围内的 F01。[G1 结论](../P1-18/README.md#g1-复审结论) · [逐目录授权验收](../P2-02/README.md) · [脱敏实测记录](acceptance.txt)

## 共享接口

可信启动器在产品专用私有挂载命名空间内挂载 FUSE，再将其绑定到受管负载的 `/share`。守卫核验 `rw,nosuid,nodev,noexec` 和挂载类型。FUSE 后端持有设备句柄，初始化后以 UID/GID `20002` 运行。宿主发起的非 TTY 文件通道绑定产品资源、启动代次和挑战值。普通负载通过 `/share/files` 使用文件系统接口，其标准描述符均为 `/dev/null`。[启动守卫](../../../fixtures/p1-04/gate.c) · [FUSE 后端](../../../fixtures/p2-03/sharefs.c) · [宿主文件会话](../../../src/CCCageWSL.Host/WslDirectorySession.cs)

宿主按 P2-02 的授权 ID、目录链和 Windows ACL 重新核对请求。数据读写按 Windows 文件对象标识校验并分段执行，FUSE 使用直接 I/O 及零目录项和属性缓存时限。重命名和删除作用于经校验的 Windows 文件句柄。原型投影一个本地 NTFS 授权根，支持枚举已有目录及操作普通文件。重命名使用同一授权根内的新名称。[宿主权限与文件操作](../../../src/CCCageWSL.Host/DirectoryGrants.Sharing.cs) · [Windows 句柄操作](../../../src/CCCageWSL.Host/WindowsDirectoryTree.Sharing.cs) · [Linux FUSE I/O](https://www.kernel.org/doc/html/latest/filesystems/fuse/fuse-io.html) · [Windows 文件重命名信息](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_rename_information)

宿主对经核验的授权根目录句柄订阅 Windows 原生事件。一个 Linux 订阅者可非阻塞打开 `/share/changes`，使用 `poll` 等待并通过 `read` 获取根目录直接子项的事件和相对名称。溢出返回 `overflow`，客户端可重新枚举当前目录。订阅关闭或授权撤销时取消并释放 Windows 观察句柄。[宿主通知实现](../../../src/CCCageWSL.Host/WindowsDirectoryWatch.cs) · [Windows 目录变更接口](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-readdirectorychangesw)

## 环境与复核

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Alpine `3.24.4`、runc `1.5.3`、libseccomp `2.6.1`。预检确认产品发行版已有 `/dev/fuse`，定向停止后 WSL 清单与预检前一致。沿用已登记的产品发行版与独立项目对照。[资源归属](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md)

构建 Release 后在仓库根目录运行。测试创建独立合成原目录，执行 Windows 与实际受管父子进程的文件和通知操作，最后定向收尾。

```powershell
.\scripts\Build-WslFixture.ps1 -SharedDirectory
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet -SharedDirectory
```

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 身份和挂载 | 普通父子进程在受管私有挂载命名空间访问授权共享。 | 实际及映射 UID/GID 均为 `20001`，能力集全零，`NoNewPrivs=1`、`Seccomp=2`。两者的网络、挂载、PID、IPC 命名空间与 cgroup 归属通过。守卫核对 `/share` 类型和标志，父子进程直接打开 `/dev/fuse` 均失败。 |
| Windows 到 Linux | Windows 正常保存、改名和删除后的结果可由运行中的 Linux 观察。 | Linux 在 Windows 编辑前已打开文件。保存后用同一文件描述符读到新内容，最终轮中从 Windows 三项操作完成到宿主返回读取结果为 `5.7 ms`。Linux 枚举及打开确认新名称和移除结果，并读到嵌套目录中的原文件。 |
| Linux 到 Windows | 两个普通进程的修改、改名和删除都落在授权原文件。 | 父子进程各改写 `5000` 字节。Windows 核对原文件标识与内容摘要，改名后文件标识一致，删除后原目录条目消失。两进程另各创建一个文件，Windows 从原目录读回预期内容。 |
| 双向通知 | Windows 和 Linux 都观察到对方引起的原目录改动。 | Windows 独立观察器匹配 8 个预期事件，覆盖父子进程的修改、改名、删除和创建。Linux 使用 `poll` 和 `read` 匹配 14 个预期事件，含 4 个 Windows 编辑事件及 10 个由 Linux 操作引起的 Windows 原生事件。 |
| 拒绝及错误定位 | 范围外、ACL 锁定、缺失名称和重名目标分别处理。 | 未授权兄弟文件和已移除名称返回 `ENOENT`，Windows ACL 拒绝返回 `EACCES`，已占用的改名目标返回 `EEXIST`。宿主决策分别记录 `NotFound`、`WindowsDenied`、`AlreadyExists`。四份保护文件前后 SHA-256 一致。 |
| 共存及清理 | 只处理产品资源，独立项目 WSL 保持已有连接及新业务和 DNS。 | 开始前、挂载中、卸载前和定向停止后的 4 次对照通过。WSL 首末快照一致，Debian 始终为默认项且为 `Stopped`。两份项目测试发行版最终停止。 |

## 构建与回归

Release 构建零警告、零错误。宿主管理及 CLI 的 35 项检查通过，P2-02 目录授权、P2-01 持久盘、定向启停、默认离线及合成业务 DNS 回归通过。结束后活动记录清除，项目 Mihomo 进程已退出。[完整实测与回归摘要](acceptance.txt)

| 产物 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `A3C40AB57253FFB026C2641862E107063AEB8E03E647572A6B13BF2AABD500A7` |
| `CCCageWSL.Host.ProxyConfig.Tests.dll` | `9B6D65CDCE236BBA9F162AFC4409D7B8BA0E517E2A97C15AC4F6FABD07AB47E1` |
| `.artifacts/P1-04/gate` | `1BDB810111256F74582393A6DEC0A32CF7D9EA63173EA720822BCCF4A40E9346` |
| `.artifacts/P2-03/probe` | `DC48745930FF76D3FFEEAFACBAAF6E709A6F3E6B63B9405EE5C3E25B27BE0BAF` |
| `.artifacts/P2-03/sharefs` | `657BDEC25CF37593AF532B23C23E92B2526458B0E91DA5A372009D499C42EE48` |

首轮完成原文件操作后，宿主等待订阅关闭确认时超时，两份测试发行版均定向收尾，首末快照一致。将 FUSE 的释放消息按内核清理请求处理后，连续两轮完整实测通过。本机原始记录保存在 `.artifacts/P2-03/`，含 `attempt-01.txt`、`first-pass.txt`、`acceptance.txt`、`build.txt` 和 `regression-*.txt`。最终合成文件保存在 `.runtime/P2-03/1a9909fa087f4fbf9fdf0c51edea3f87/`。归档省略测试监听端口和登记记录路径。[脱敏实测记录](acceptance.txt)
