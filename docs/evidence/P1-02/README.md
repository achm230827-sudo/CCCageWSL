# P1-02 受保护的宿主管理通道验收

2026-11-27（Asia/Shanghai），Codex 执行。**P1-02 通过。** 实际 Windows 命名管道验证了登录会话访问控制、客户端令牌校验、实例作用域和请求参数。当前管理接口只接受本次宿主启动实例的 `status` 请求，返回原型的离线状态。[通道协议](../../../README.md#windows-宿主管理通道) · [G0 评审](../P0-08/UNPRIVILEGED.md)

## 环境与复现

| 项目 | 核对结果 |
| --- | --- |
| Windows | Windows 10 企业版 22H2，x64，`10.0.19045.6456`。运行验收的 Windows 令牌管理员角色检查和 SYSTEM 检查均返回 `False`。 |
| WSL | `wsl.exe --version` 报告 WSL `3.0.5.0` 和内核 `6.18.58.1-1`。 |
| 构建与运行 | .NET SDK `10.0.404`、PowerShell `7.6.9`。宿主和测试工程锁定还原、Release 构建及控制台启动通过。构建 0 个警告、0 个错误。 |
| 测试资源 | 本仓库生成的宿主子进程和本机命名管道、随机原型实例 ID、合成请求和 Windows 匿名令牌。测试通过进程句柄结束并等待本次启动的宿主。 |

从仓库根目录执行 README 中的命令。最后一步 `scripts/Test-Host.ps1` 先复跑 4 项控制台启动测试，再启动 `serve-management`，读取本次实例描述并执行 24 项管理通道集成检查。脚本退出 `0`。[构建与测试命令](../../../README.md) · [测试夹具](../../../tests/CCCageWSL.Host.Management.Tests/Program.cs)

## 验收结果

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 授权调用 | 同一 Windows 用户及登录会话可查询本实例 | 以 `Identification` 级别连接，返回 `{"status":"offline"}`。 |
| 管道 ACL | 授予宿主登录 SID 客户端权限，拒绝 `NETWORK` 和未获授权的身份 | 从真实管道读出的受保护 DACL 只有一个允许项和一个拒绝项，分别为宿主登录 SID 和 `NETWORK`。以 Windows 匿名令牌尝试打开管道时得到访问拒绝。 |
| 服务端身份校验 | 已连接的客户端也必须提供可核验的 Windows 令牌 | 同一 Windows 会话打开管道，客户端将令牌呈现级别设为 `Anonymous`，服务端返回 `{"error":"forbidden"}`。 |
| 实例和操作范围 | 错误实例、通用 Windows 执行、出口策略修改、代理凭据读取及引导请求均遭拒 | 其他 GUID 及四种合成操作都返回 `{"error":"forbidden"}`。 |
| 参数与消息限制 | 只接受两个字符串字段和有效实例 GUID。每条消息至多 256 字节 | 缺失字段、额外身份字段、重复字段、错误类型、非法或带填充的 GUID、空 GUID、无效 JSON、尾随 JSON、无效 Unicode 转义及 UTF-8 均返回 `invalid_request`。填充后的有效 256 字节消息成功，257 字节消息遭拒。 |
| 连接复用 | 闲置连接到期释放，后续授权请求可用 | 空闲客户端被关闭，随后合法 `status` 请求仍返回 `{"status":"offline"}`。 |

身份由管道 ACL 和 Windows 令牌决定。实现调用 `RunAsClient` 读取客户端用户 SID 和 `TokenLogonSid`，在还原服务端身份后才分发请求。[命名管道访问控制](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights) · [命名管道客户端令牌](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-impersonatenamedpipeclient) · [令牌信息类型](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ne-winnt-token_information_class)

## WSL 状态对照

WSL 操作限于版本查询和测试首末的只读发行版枚举。两次 `wsl.exe --list --verbose` 均退出 `0`，输出一致。

```text
  NAME      STATE           VERSION
* Debian    Stopped         2
```

实际产品发行版身份及句柄绑定在 P1-03、P1-04 和 P1-10 继续核验。普通 Linux 负载及子进程的管理访问边界由 P1-15 验收。[P1 任务表](../../TASKS.md#p1-出口隔离原型)
