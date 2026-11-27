# P1-03 专用 WSL 2 测试发行版验收

2026-11-27（Asia/Shanghai），Codex 执行。**P1-03 通过。** 新登记 `CCCageWSL-P1-Test-5c8f4a15e695476a8323d5738169104b`，核实其 Windows 所有者、WSL 注册和磁盘归属。验收采用保持受管负载停止的条件。[G0 评审](../P0-08/UNPRIVILEGED.md) · [P1 任务表](../../TASKS.md#p1-出口隔离原型)

## 环境与资源

| 对象 | 核对结果 |
| --- | --- |
| 本机 | Windows 10 企业版 22H2 x64（`10.0.19045.6456`），WSL `3.0.5.0`，内核 `6.18.58.1-1`，.NET SDK `10.0.404`。 |
| 基础镜像 | Alpine minirootfs `3.24.4` x86-64，官方 SHA-256 为 `CDAA38CB8DE3537967EE5B6C9B6CD00CC962DA2B018E6EEA48696BB274923012`。镜像下载到项目缓存，摘要一致。[Alpine 发布目录](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/x86_64/) |
| 导入归档 | 归档 SHA-256 为 `DAEA3CC0B6A94B9B9F32867968B55F516ADB9D20145CEA23244911FBB6991D0C`。`/etc/alpine-release` 为 `3.24.4`，`/etc/cccagewsl-fixture-id` 与本机记录中的产品资源 ID 一致。 |
| Windows 身份 | 执行用户 SID 与产品记录相同。管理员角色和 SYSTEM 检查均为 `False`。资源目录 ACL 只授予该用户和 SYSTEM 权限。 |
| Linux 测试身份 | 归档内 `cccage-load` 的 UID 和 GID 均为 `20001`，密码锁定，无附加组，登录 shell 是 `/sbin/nologin`。`wsl.conf` 指定该用户，关闭自动挂载、fstab 挂载、Windows 互操作、Windows PATH 注入、WSL 生成 hosts 和 DNS 配置，以及 systemd。 |
| 产品登记和磁盘 | 本机记录为 `.runtime/P1-03/resource.json`。WSL 注册位于执行用户的 HKCU，状态为已安装且版本为 2。注册 GUID、产品目录、磁盘卷序列号和文件索引均已写入本机记录并复核。磁盘 `.runtime/P1-03/distro/ext4.vhdx` 归同一 Windows 用户所有，文件长度为 64 MiB。 |

沙箱内创建资源锁返回访问拒绝。实际准备、导入和归属复核使用获准的普通 Windows 用户会话。SID、注册 GUID 及磁盘标识保存在本机受保护记录中。

## 复现和结果

构建宿主后，从仓库根目录依次执行 `test-wsl prepare`、`test-wsl provision` 和 `test-wsl verify`。准备命令核对 Alpine 发布件摘要并生成带资源标记的归档。使用 `tar.exe -xOf` 从归档读取账号、标记和 `wsl.conf`，复核压缩包和生成归档的摘要。导入使用 `wsl.exe --import` 的 WSL 2 路径，由 WSL utility VM 的导入助手解包。此轮只执行导入与宿主侧复核，导入完成及后续复查均显示产品发行版为 `Stopped`。[构建和命令](../../../README.md#wsl-2-测试发行版) · [WSL 3.0.5 导入路径](https://github.com/microsoft/WSL/blob/3.0.5/src/windows/service/exe/LxssUserSession.cpp#L1473-L1514)

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 准备与导入 | 生成专用账号和标记，新增一个 WSL 2 注册及产品磁盘 | 归档身份与设置核验通过。导入退出 `0`，目标出现在已注册列表中，运行列表中无目标。 |
| 归属重查和重试 | 当前 Windows 用户、注册 GUID、磁盘标识匹配，重复调用复核同一对象 | `verify` 和再次 `provision` 的结果一致，记录的 SHA-256 相同。 |
| 拒绝未确认资源 | 本地草稿、错误 SID、篡改归档、其他安装路径均被拒绝 | 在工作区临时副本分别测试，四项均退出 `1`，实际登记和磁盘保持可验证。 |
| 宿主回归 | 锁定还原和构建通过，既有宿主和管理通道测试通过 | Release 构建 0 警告、0 错误。4 项冒烟测试和 24 项管道检查通过。 |

WSL 注册表的 `DefaultUid` 仍为导入时的 `0`。普通用户设置以导入归档中的账号文件和 `wsl.conf` 复核为准。P1-04 将核验受管进程的实际 UID、降权和默认断网。[导入发行版的默认用户设置](https://learn.microsoft.com/en-us/windows/wsl/use-custom-distro#add-wsl-specific-components-like-a-default-user)

## WSL 前后对照

| 对象 | 导入前 | 导入后 |
| --- | --- | --- |
| Debian | 默认，`Stopped`，WSL 2 | 默认，`Stopped`，WSL 2 |
| 项目测试发行版 | 尚未注册 | `Stopped`，WSL 2 |
| 运行中的发行版列表 | 空 | 空 |
| 用户级 WSL 设置与既有发行版注册值 | 采集摘要 | 摘要一致 |
| 全局 `.wslconfig` | 不存在 | 不存在 |
| 公共服务 | `WslService`、`vmcompute`、`hns` 运行，`LxssManager` 停止 | 四项服务的启动类型和状态均与基线一致 |

当前产品发行版和磁盘保留供 P1-04 使用。
