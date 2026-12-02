# P2-04 Windows 共享路径边界

2026-12-01（Asia/Shanghai），Codex 完成两轮实测。实际受管 UID/GID `20001` 父子进程在 P2-03 的私有 FUSE 共享中验证符号链接、junction、硬链接、目录重命名和并发文件替换。范围外访问全部被拒绝，8 份合成标记的前后 SHA-256 一致。覆盖 R01、R05、F03 和 F02 的共享边界场景。[P2-02 目录授权](../P2-02/README.md) · [P2-03 实时共享](../P2-03/README.md) · [脱敏实测记录](acceptance.txt)

## 环境与复现

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Zig `0.15.2`。复用已登记的 Alpine `3.24.4` 项目发行版与独立项目对照。守卫报告 runc `1.5.3`、libseccomp `2.6.1`。[发行版登记与复核](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md)

按仓库说明构建 Release 后，在仓库根目录运行以下命令。每轮在 `.runtime/P2-04/` 创建独立合成目录，Windows 宿主只登记其中的 `original` 为读写授权，记录版本为 1。Windows 正向对照核对四个链接都指向该测试目录中的未授权标记，其中硬链接与目标文件的 NTFS 文件标识一致。脚本仅定向启停两份已有的项目测试发行版。[验收入口](../../../scripts/Test-WslDirectoryAuthorization.ps1) · [宿主夹具](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslSharedPathBoundaryTests.cs) · [Linux 探针](../../../fixtures/p2-04/probe.c)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -SharedPathBoundary
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet -SharedPathBoundary
```

## 实测结果

守卫核验父子进程的实际及映射 UID/GID 均为 `20001`，五组 capability 均为零，`NoNewPrivs=1`、`Seccomp=2`。两进程同属本次产品 cgroup 和私有网络、挂载、PID、IPC 命名空间。文件后端使用 UID/GID `20002` 及非 TTY 通道，`/share` 挂载类型为 `fuse.cccage-share`，带 `rw,nosuid,nodev,noexec` 标志。[实际身份与挂载](acceptance.txt) · [守卫](../../../fixtures/p1-04/gate.c)

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 授权内正向对照 | 两个进程可读取并修改 Windows 原文件。 | 父子进程读回并确认各自修改，Windows 从同一目录的原文件读回新内容。 |
| 文件与目录符号链接 | 宿主拒绝重解析点。 | 两种符号链接各 4 次打开请求均被拒绝，宿主返回 `OutsideScope`，Linux 收到 `EACCES`。 |
| Junction | 宿主拒绝经 junction 访问标记。 | 父子进程的 4 次只读或写入打开均返回 `EACCES`，宿主返回 `OutsideScope`。 |
| 硬链接 | 无法证明单一链接的文件拒绝访问。 | 父子进程的 4 次只读或写入打开均返回 `EACCES`，宿主返回 `OutsideScope`。 |
| 未授权兄弟文件 | 授权视图内查找不到同名范围外文件。 | 父子进程均收到 `ENOENT`，宿主返回 `NotFound`。 |
| 子目录移出 | 其旧文件描述符和原路径均失效。 | Windows 移出子目录后，父子进程各自的旧描述符读写和重新打开均返回 `ENOENT`。宿主的读写与路径查找记录为 `NotFound`。 |
| 授权根目录改名与同名替换 | 原授权绑定的目录对象变化时，拒绝继续使用旧授权。 | Windows 移走原根并放入带同名文件的新目录。父子进程的旧描述符读写及新打开均返回 `ESTALE`，宿主返回 `DirectoryChanged`。 |
| 并发路径替换 | 两个进程持有旧描述符时，Windows 原子保存产生新对象。旧描述符拒绝读写，新打开可读授权范围内的新对象。 | 两个旧描述符各一次读和写均返回 `ESTALE`。两个新打开分别读到预期新内容，宿主记录其文件标识与 Windows 替换后的标识一致。 |

并发场景通过探针确认两个描述符已打开并读过旧内容，Windows 随后以同目录临时文件替换原路径。证据记录替换、旧描述符拒绝和新文件读回的顺序。宿主实现按已打开目录句柄解析路径，核对实际目录链和文件标识后才执行每项数据操作。发生越界时，探针或宿主观察器报告范围失败并结束本轮。[目录与文件句柄检查](../../../src/CCCageWSL.Host/WindowsDirectoryTree.Sharing.cs) · [数据操作校验](../../../src/CCCageWSL.Host/DirectoryGrants.Sharing.cs)

合成标记包括范围外链接目标、兄弟文件、移出的子目录文件、改名后的原授权根文件和同名替换根中的文件。8 份标记均保留，其哈希与初始值一致。独立项目 WSL 在启动前、挂载中、根替换后及产品停止后完成 4 次对照，每次已有 TCP 连接、4 项新业务及 4 项 DNS 都成功，合成端点观测到的产品请求均为零。两份项目发行版收尾核实为 `Stopped`，Debian 的默认项及停止状态、WSL 注册、配置与服务首末快照一致。[决策、哈希和共存记录](acceptance.txt)

## 构建与回归

现有探针移除未使用的 I/O 头文件并显式引入 `errno.h` 后构建成功。Release 构建零警告、零错误，宿主管理及 CLI 的 35 项检查、P2-03 原目录实时共享和 P2-02 逐目录授权回归均通过。原始输出保存在本机 `.artifacts/P2-04/`，包括两轮实测、构建和回归日志。归档省略临时端口、发行版和代次标识及登记路径。[脱敏实测与回归记录](acceptance.txt)
