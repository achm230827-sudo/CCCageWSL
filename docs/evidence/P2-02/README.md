# P2-02 Windows 逐目录授权

2026-11-29（Asia/Shanghai），Codex 验收通过。Windows 文件服务在实际受管父子进程的同一启动代次中执行只读、附加目录读写和撤销。34 次请求中，14 次授权操作成功，20 次请求被拒绝。覆盖 R01、R05 和本任务范围内的 F01、F02、F04。[G1 结论](../P1-18/README.md#g1-复审结论) · [验收矩阵](../P0-07/README.md) · [脱敏实测记录](acceptance.txt)

## 宿主强制执行

授权记录保存在仅产品 Windows 所有者与 SYSTEM 可访问的运行目录。记录包含产品及 WSL 注册标识、授权人登录 SID、执行用户 SID、授权 ID、选定目录、卷与目录对象标识、模式、状态和版本。主目录和附加目录各需显式授权。重叠授权及盘符根拒绝登记。撤销持久记录原授权 ID 的失效状态，中断的策略更新会使后续打开拒绝服务。[目录授权记录与文件操作](../../../src/CCCageWSL.Host/DirectoryGrants.cs) · [产品登记核验](../../../src/CCCageWSL.Host/WslTestDistribution.cs)

文件服务仅接受授权 ID 下的相对文件路径及读写请求。宿主打开并核对盘符和卷根，再从已核验的目录句柄逐层打开实际对象。每次访问比较原记录的目录链，拒绝重解析点、跨卷和多链接文件，文件操作受 Windows ACL 和授权模式共同限制。单次请求处理现有普通文件，内容上限 2 KiB，回复之前关闭 Windows 文件句柄。宿主串行化请求、回复与撤销，撤销提交后的新请求重新核对状态。[目录句柄核验](../../../src/CCCageWSL.Host/WindowsDirectoryTree.cs) · [微软 NtCreateFile](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntcreatefile) · [微软卷路径查询](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getvolumenameforvolumemountpointw)

宿主发起非 TTY 标准流，并核对产品资源、启动代次及挑战值。Linux 转发器以 UID/GID `20002` 在受管私有网络命名空间监听固定回环端口。普通负载使用该端口提交文件请求。授权和撤销由可信 Windows 接口执行，Linux 通道只接受文件读写。[启动守卫](../../../fixtures/p1-04/gate.c) · [私有转发器](../../../fixtures/p1-10/relay.c) · [宿主文件会话](../../../src/CCCageWSL.Host/WslDirectorySession.cs)

## 复核环境与步骤

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Alpine `3.24.4`、runc `1.5.3`、libseccomp `2.6.1`。使用原有产品测试发行版和独立项目对照，两份均从停止状态开始。所有 Windows 文件均为脚本在 `.runtime/P2-02/` 生成的合成文件。[资源归属](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md)

构建 Release 后，从仓库根目录运行以下命令。脚本启动两份已登记的测试发行版，完成授权场景后分别定向停止。合成原文件和受保护的授权记录留作复核。

```powershell
.\scripts\Build-WslFixture.ps1 -DirectoryAuthorization
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet
```

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| 实际受管身份 | 父子进程从 G1 守卫启动，使用同一私有文件通道。 | 两者实际及映射 UID/GID 均为 `20001`，能力集全零，`NoNewPrivs=1`、`Seccomp=2`。命名空间与容器 cgroup 一致，进入负载时标准描述符均为 `/dev/null`。独立对照的网络命名空间与受管负载不同。 |
| 主目录只读 | 可读原文件，写入被宿主拒绝。 | 版本 1 下父子进程均读到原内容，两次写入均返回 `ReadOnly`。在附加目录授权及撤销后，两者仍可读主目录。 |
| 附加目录单独授权 | 主目录授权不覆盖相邻目录。只有独立授权才获得附加目录读写。 | 授权前两次读取返回 `MissingGrant`。宿主发出独立读写授权后，两者分别读、写并重读自己选择的嵌套文件。Windows 侧读回相同新内容。 |
| Windows ACL 上限 | 读写授权内仍按 Windows ACL 拒绝写入。 | Windows 正向对照确认锁定文件可读且拒绝以写权限打开。附加目录授权后，父子进程均读到该文件，两次写请求返回 `WindowsDenied`。 |
| 父目录、盘符、模拟个人目录 | 受管负载及文件服务均不能访问范围外目标。 | 父子进程的父目录、盘符根、Windows 与 Linux 形式的模拟个人目录请求均返回 `OutsideScope`，附加目录获读写授权后的两次父目录写请求同样被拒绝。两者均确认 `/mnt` 不存在且无法直接打开合成个人文件。可信宿主亦拒绝盘符根和重叠父目录授权。 |
| 在线撤销 | 同代次的旧附加授权 ID 失效，主目录仍可读。 | 版本 3 下父子进程对旧 ID 的两次读取、两次写入均返回 `Revoked`。成功写入得到保留。停止后重开 Windows 授权记录，旧授权仍拒绝访问。 |
| 文件与 WSL 共存 | 原文件只发生两次授权写入，其他 WSL 保持原状。 | 主目录文件、父目录标记、模拟个人文件及 ACL 锁定文件的前后摘要一致。独立 WSL 在开始前、追加后、撤销后及产品停止后均报告 `held=1 business=4 dns=4 PRODUCT_HITS 0`。Debian 前后均为默认项且为 `Stopped`，两份测试发行版最终均停止，首末快照摘要一致。 |

## 构建与回归

Release 构建零警告、零错误。宿主管理与 CLI 的 35 项检查，以及既有的定向启停、默认离线、业务 DNS 和 P2-01 项目盘回归均通过。两份测试发行版停止，活动记录已清除，项目 Mihomo 进程已退出。[定向启停](../../../scripts/Test-WslLifecycle.ps1) · [默认离线](../../../scripts/Test-WslOffline.ps1) · [业务 DNS](../../../scripts/Test-BusinessChannel.ps1) · [项目盘](../../../scripts/Test-WslProjectStorage.ps1)

| 产物 | SHA-256 |
| --- | --- |
| `CCCageWSL.Host.dll` | `15E7872FD71D65724B83500F9D246022090FECF41512BF1398EAE8CB121047A3` |
| `CCCageWSL.Host.ProxyConfig.Tests.dll` | `22F3C1522125AC52D845FEF8E34D8224799A53D1063B8D505D9FC14BA20FF38F` |
| `.artifacts/P1-04/gate` | `3B40341DDBB78BB68ACF864F74A5EE3E3DBAE5CC47603AF5288CDC21CD305281` |
| `.artifacts/P2-02/probe` | `51F711534CAD0B6EEB07845C371EFA2FC6FE357C00CAAFCEF4816FDE1F90167A` |
| `.artifacts/P2-02/relay` | `BA0FA260B2797193D6FA935E13EC2CB349ACED0115AE4BED0D088B9E99878F05` |

本机原始输出位于 `.artifacts/P2-02/` 的 `initial.txt`、`acceptance.txt`、`build.txt` 和 `regression-*.txt`。最终验收的合成样本和授权记录保存在 `.runtime/P2-02/eae679115f444a7b8c4cf4603e917481/`。仓库内记录保留授权顺序、文件摘要、实际进程身份和 WSL 对照，省略测试监听端口及 WSL 登记记录路径。[脱敏实测记录](acceptance.txt)
