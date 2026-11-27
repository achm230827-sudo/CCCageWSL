# P1-01 最小宿主工程验收

2026-11-27（Asia/Shanghai），Codex 执行。**P1-01 通过。** C#/.NET 宿主可以锁定还原、构建、启动并执行冒烟测试。宿主接入产品专用 WSL 2 发行版与 Windows 代理的设计依据见 [G0 评审](../P0-08/UNPRIVILEGED.md)。

## 环境与资源

| 项目 | 核对结果 |
| --- | --- |
| Windows 与执行令牌 | Windows 10 企业版 22H2，x64，`10.0.19045.6456`。当前 Windows 令牌的管理员角色检查和 SYSTEM 检查均返回 `False`。 |
| WSL | `wsl.exe --version` 退出 `0`，报告 WSL `3.0.5.0`、内核 `6.18.58.1-1`。 |
| 构建工具 | PowerShell `7.6.9`，仓库 `.artifacts/dotnet/` 中的 .NET SDK `10.0.404`，`Microsoft.NETCore.App` `10.0.15`。下载的 Windows x64 SDK ZIP 与微软 SHA-512 一致。 |
| 测试资源 | 仓库内的 Release 构建产物、测试脚本、SDK 缓存与临时 NuGet 项目副本。 |
| 原型运行依赖 | 固定 runc `1.5.3`（libseccomp `2.6.1`）与 Mihomo `1.19.34` 的发布件及摘要。运行时核验随产品测试实例及代理核心接入执行。[依赖记录](../../../README.md#原型运行依赖) |

## 复现与结果

从仓库根目录执行 README 的 SDK 校验、锁定还原、Release 构建、`status` 启动和冒烟测试命令。`& $dotnet nuget list source --configfile .\NuGet.Config` 可核对配置中没有软件源。[构建和测试命令](../../../README.md)

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| SDK 与锁定还原 | SDK 恰为 `10.0.404`，使用空 NuGet 依赖图完成还原 | `--version` 输出 `10.0.404`，找不到任何 NuGet 源。仓库工程和新建临时项目副本的锁定还原均退出 `0`。 |
| 依赖锁反例 | 更改项目依赖后拒绝还原，锁文件保持原摘要 | 临时副本加入合成引用后退出 `1`，报告 `NU1004`，副本锁文件 SHA-256 前后一致。 |
| Release 构建与启动 | 构建成功，`status` 输出宿主状态并退出 `0` | 构建退出 `0`，0 个警告、0 个错误，生成 `src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll`。`dotnet run` 退出 `0`。 |
| 宿主冒烟测试 | 无参和 `status` 输出宿主状态并退出 `0`。`start` 和 `status unexpected` 输出用法并退出 `2`。 | 四项结果均符合预期，测试脚本退出 `0`。 |

依赖锁反例在 `.artifacts/P1-01/` 的新目录中执行。复制 `CCCageWSL.Host.csproj` 和 `packages.lock.json`，使用仓库的 `NuGet.Config` 对副本先执行 `dotnet restore --locked-mode`。在副本项目中新增 `<ItemGroup>`，其中包含 `<PackageReference Include="P1Fixture.Dependency" Version="1.0.0" />`，再重复命令。用 `Get-FileHash -Algorithm SHA256` 比对副本锁文件的前后摘要。

```text
CCCageWSL.Host prototype ready. Business egress unavailable.
PASS default startup (exit 0)
PASS status command (exit 0)
PASS unsupported command (exit 2)
PASS extra argument (exit 2)
```

## WSL 状态对照

对 WSL 的操作限于宿主侧的版本查询和发行版列表查询。沙箱内的列表查询返回 `Wsl/EnumerateDistros/Service/E_ACCESSDENIED`，随后在沙箱外用同一个只读命令 `wsl.exe --list --verbose` 获取构建前和测试后的快照。两次均退出 `0`，输出一致。

```text
  NAME      STATE           VERSION
* Debian    Stopped         2
```

本次验收覆盖宿主构建、依赖锁、启动和测试入口。实际隔离、数据通道及运行中的 WSL 联网对照按后续 P1 任务验收。[P1 任务表](../../TASKS.md#p1-出口隔离原型)
