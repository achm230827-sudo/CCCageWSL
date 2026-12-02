# P2-05 Windows 原目录编辑与受管 Linux 执行

2026-12-01（Asia/Shanghai），Codex 完成两轮端到端实测。Windows 查看和保存了合成 Lua 项目的原文件。受管普通 Linux 用户完成字节码构建、测试、格式化和 Git 提交，格式化结果回写原文件。宿主观测只捕获到测试人员单独启动的正向对照。覆盖 R01、R05 和 F06 的宿主编辑与环境执行流程。[P2-03 实时共享](../P2-03/README.md) · [脱敏实测记录](acceptance.txt)

## 环境与复现

Windows `10.0.19045.6456`、WSL `3.0.5.0`、内核 `6.18.58.1-1`、PowerShell `7.6.9`、.NET SDK `10.0.404`、Zig `0.15.2`。复用已登记的 Alpine `3.24.4` 项目发行版与独立项目对照。守卫报告 runc `1.5.3`、libseccomp `2.6.1`。[发行版登记与核验](../P1-03/README.md) · [独立 WSL 对照](../P1-05/README.md)

工具版本为 Lua `5.4.8`、StyLua `2.6.0` 和 Git `2.54.1`。准备输入时，Windows 将固定版本的发布件放到仓库的 `.artifacts/P2-05/`，运行时按 SHA-256 核对。受信任的 Linux 启动器离线校验六个 Alpine 包的签名，只将本轮工具解包到测试目录。工具在只读根文件系统中启动，源码和项目钩子从私有 FUSE 读取，字节码与 Git 均使用本轮私有 `/work`。守卫核验两个挂载的 `rw,nosuid,nodev,noexec` 标志和 `/work` 的归属。[工具版本与摘要](../../../fixtures/p2-05/tools.json) · [StyLua 发布件](https://github.com/JohnnyMorganz/StyLua/releases/tag/v2.6.0) · [Alpine 校验接口](https://github.com/alpinelinux/apk-tools/blob/master/doc/apk-verify.8.scd)

在仓库根目录按项目说明构建 Release。缺少本地工具发布件时可用以下命令取得固定输入。验收脚本创建独立的合成项目目录，使用登记的测试发行版运行，并在结束时定向收尾。[构建说明](../../../README.md#构建启动和测试) · [验收入口](../../../scripts/Test-WslDirectoryAuthorization.ps1) · [项目夹具](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WslProjectWorkflowTests.cs)

```powershell
$cache = (New-Item -ItemType Directory -Path '.artifacts/P2-05' -Force).FullName
foreach ($tool in (Get-Content -LiteralPath 'fixtures/p2-05/tools.json' -Raw | ConvertFrom-Json)) {
    $archive = Join-Path $cache $tool.file
    if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
        Invoke-WebRequest -Uri $tool.url -OutFile $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $tool.sha256) {
        throw "Workflow package digest mismatch for $($tool.file)."
    }
}
$dotnet = (Resolve-Path -LiteralPath '.artifacts/dotnet/dotnet.exe').Path
.\scripts\Build-WslFixture.ps1 -ProjectWorkflow
.\scripts\Test-WslDirectoryAuthorization.ps1 -Dotnet $dotnet -ProjectWorkflow
```

## 工作流实测

守卫核验实际父子进程的 UID/GID 与映射均为 `20001`，capability 集与附加组为空，`NoNewPrivs=1`、`Seccomp=2`。执行脚本与两次实际 Git 钩子也逐一核验身份、能力、提权限制，并核对它们与容器 PID 1 的网络、挂载、PID、IPC 命名空间及 cgroup 一致。受管流程在确认 Windows 通知和保存内容后，由验收同步标记显式启动。[实际身份与挂载](acceptance.txt) · [执行脚本](../../../fixtures/p2-05/workflow.sh) · [实际钩子](../../../fixtures/p2-05/project/pre-commit.sh)

| 场景 | 预期 | 实测 |
| --- | --- | --- |
| Windows 查看与保存 | 从授权原目录读取源文件，编辑后运行中的 Linux 可见。 | Windows 查看了 3 个源文件与 2 个执行观测标记。保存 `main.lua` 后 NTFS 文件标识一致。Linux 收到变更通知并从保存前打开的同一文件描述符读到新内容。 |
| Linux 构建与测试 | 编译 Windows 保存的原文件，在受管环境执行测试。 | `luac5.4` 生成字节码，其输入 SHA-256 与 Windows 保存结果相同。Lua 测试只加载字节码，预期值与实际值均为 `42`。 |
| Linux 格式化 | 格式化回写原文件，Windows 收到通知并可查看。 | StyLua 调整缩进与空格，格式检查及格式化后的行为核对通过。Windows 原生观察器收到变更，NTFS 文件标识保持一致，Windows 读回内容与 Linux 记录的 SHA-256 一致。 |
| Git 提交钩子 | 未格式化的暂存内容被实际钩子拒绝，格式化后可正常提交。 | 两次 Linux `git commit` 都触发 `pre-commit`。第一次拒绝且没有生成 HEAD，第二次接受并生成提交 `d4723da03c807b678530c9a33fa33a3118fff059`。提交对象中的源码、格式化结果和 Windows 原文件摘要一致。 |

Git 元数据和可执行的钩子入口位于私有 Linux 环境。入口由 Git 调用，并通过受管 shell 执行授权项目中的钩子脚本。[Git 钩子机制](https://git-scm.com/docs/githooks) · [实测记录](acceptance.txt)

## Windows 执行边界

Windows 通过文件 API 查看、保存并接收原目录变更。测试人员在授权项目外启动一次持续两秒的合成 PE 正向对照，观测器捕获其进程和退出码 `73`。最终轮共采样 276 次，最大间隔 40 毫秒。项目中同名 PE 无额外进程，批处理应写的执行标记也未出现。查看、保存、通知和格式化回写均通过同一个共享会话验证。用户若在 Windows 上主动运行项目命令、构建任务或能执行项目配置的编辑器扩展，需要单独信任该宿主执行。[Windows 观测器](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/WindowsMarkerAudit.cs) · [执行观测与正向对照](acceptance.txt)

## 共存与回归

每轮在启动前、挂载中、执行后及产品停止后完成 4 次独立项目 WSL 对照。已有 TCP 连接、4 项新业务和 4 项 DNS 均通过，合成端点记录的产品命中均为零。两份项目发行版最终均为 `Stopped`，Debian 继续是默认项且处于停止状态，WSL 清单、注册、配置及相关服务的首末快照一致。[共存记录](acceptance.txt)

Release 构建零警告、零错误，宿主管理和 CLI 的 35 项检查、P1-04 启动守卫、P2-03 实时共享及 P2-04 路径边界回归均通过。首两轮分别在 BusyBox 导出 Git 日期和 Git 查询带冒号的对象名时中断，修正后完成两轮完整实测，字节码、格式化内容与提交对象摘要一致。原始输出保存在本机 `.artifacts/P2-05/`，包含三份尝试记录、最终验收、构建和回归日志。归档省略临时端口、发行版与代次标识及登记路径。[脱敏证据](acceptance.txt)
