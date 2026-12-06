# P3-10 正常停止与重启后的资料保留

2026-12-06（Asia/Shanghai）。本机验收从 WPF 操作已登记的产品测试 WSL，以受管终端和隔离 Firefox 实际读回持久资料。66 项断言通过，其中 7 次为运行中的独立 WSL 对照。Claude 使用 P3-08 的合成授权、回调和 CLI。按用户决定继续跳过真实订阅登录。[脱敏实测记录](acceptance.txt) · [相关回归](regressions.txt)

Windows 10 22H2、WSL 3.0.5.0、内核 6.18.58.1-1、.NET SDK 10.0.404、Desktop Runtime 10.0.15。沿用已锁定的 Alpine 3.24.4、Mihomo 1.19.34、Firefox 160.0-r0、TigerVNC 1.16.2-r0 和 Claude Code 2.1.332。锁定还原和 Release 构建通过，0 警告、0 错误。[Mihomo 版本](../P3-05/README.md) · [浏览器和显示版本](../P3-07/README.md) · [Claude Code 版本](../P3-08/README.md)

## 场景与核对方式

| 场景 | 预期与观测 |
| --- | --- |
| 关闭面板和终端 | 两窗关闭后仍为原运行代次。重开面板报告后台会话，接回终端能读原 Shell 的临时变量。显式停止后原终端以宿主回收状态退出，重启后的新 Shell 没有这个变量。 |
| Linux 持久项目 | 实际 UID 20001 的子进程在 `/project` 写入合成文件。定向停止回收旧代次，启动后 WPF 显示同一项目，受管子进程核对同一文件 inode 与 SHA-256。 |
| 产品配置 | Linux 项目选择、Windows 主项目选择和授权记录由可信宿主加载。选择文件的 SHA-256 跨停止、重启和恢复一致。重启时出口先为离线，重新手选同一节点并通过业务和 DNS 验证才在线。订阅清单属于本次宿主管理会话。 |
| 隔离浏览器资料 | 受管终端启动只绑定私有回环的合成预览。实际 Firefox 写入本地存储与持久 Cookie，点击「停止」时 Firefox 正常退出，私有进程范围回收。新代次在离线状态打开同源只读页面，只有两项原值均匹配才显示通过颜色。两次预览通过实际 RFB 画面断言。 |
| Claude 合成登录资料 | 合成授权在隔离 Firefox 完成私有回调，资料存入专用受管测试目录。新终端通过原资料发起合成 CLI 请求，权限仍为 `0600`，所有者仍为 UID 20001。路由观测覆盖 Firefox 和 CLI 的请求及 DNS，均归属手选 A，备用节点和直连命中均为零。 |
| Windows 原文件 | 指定主目录为读写。受管子进程修改原文件，Windows 侧直接读到写入。主、附加原文件在正常停止后摘要均一致。新终端读回修改，Windows 后续原文件写入即时反映到同一终端。 |
| Windows 授权重验 | 附加目录在撤销前可读，其授权在正常重启后仍为撤销，原文件保留。可信宿主核验并恢复同一主目录读写授权。向测试主目录的当前用户加入写入拒绝 ACL 后，启动在挂载前报告授权故障，没有新的运行回执。恢复测试 ACL 后从面板恢复，再次读回原文件。 |
| WSL 共存 | 同期独立测试 WSL 的已有 TCP 连接、TCP/UDP 新请求及 DNS 持续通过，网络命名空间和配置摘要一致。产品启停前后的 WSL 注册及状态快照一致。 |

验收覆盖关窗、定向停止、启动和故障恢复。重置用于显式清空选定配置或资料，删除用于显式移除选定的产品资源。两者属于独立操作，当前面板只提供启停和故障恢复。Windows 原目录归用户所有。合成资料保留在各自测试范围内，测试结束恢复原项目选择和测试目录 ACL。[工作台操作说明](../../../README.md#关窗停止与数据保留) · [P4-07 交付任务](../../TASKS.md#p4-性能与个人交付)

## 复现

从 Windows 交互会话的仓库根目录运行。两份已登记的测试 WSL 须处于停止状态。准备固定版 Mihomo、Zig、Firefox、TigerVNC 和 Claude Code。下列命令使用本地缓存。[浏览器依赖](../P3-07/README.md) · [Claude 依赖](../P3-08/README.md)

```powershell
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -Terminal -SharedDirectory -WorkbenchProxy -Browser -Claude
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Persistence
```

合成订阅、代理、授权与回显端点均来自本机夹具。像素断言生成的图像位于忽略跟踪的 `.artifacts/P3-10/`。归档文本只保留场景结果、非敏感状态和快照摘要。验收扫描面板、受管终端和管理输出中的合成令牌标记。[验收入口](../../../scripts/Test-Workbench.ps1) · [复现场景](../../../fixtures/p3-10/workbench-persistence.ps1)
