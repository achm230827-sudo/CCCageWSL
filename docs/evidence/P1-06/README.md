# P1-06 只导入节点的配置解析验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-06 通过。** 本地 Clash/Mihomo 文件与已取得的订阅 YAML 正文共用 Windows 宿主的解析器。两条入口均导入了合成的 Shadowsocks 和 Trojan 节点。带有链式引用的输入被拒绝，规则、DNS、控制接口、代理组与资源提供器均未进入节点数据。[任务要求](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E08 验证场景](../P0-07/README.md)

## 实现范围

解析器按 YAML 事件读取单一 UTF-8 文档的顶层 `proxies` 序列，构造只含获准字段的节点对象。其他顶层值只读取其 YAML 结构。订阅入口接受正文流，本地入口接受 Windows 本地文件。导入为待应用数据，HTTPS 订阅获取、运行配置生成和代理启动各由相应后续任务验证。[宿主解析器](../../../src/CCCageWSL.Host/ProxyConfigImporter.cs) · [Mihomo YAML 节点格式](https://wiki.metacubex.one/en/config/proxy-providers/content/)

| 协议 | 本轮字段范围 |
| --- | --- |
| Shadowsocks `ss` | 必填 `name`、`type`、`server`、`port`、`password`、`cipher`。密码套件限 `aes-128-gcm`、`aes-256-gcm`、`chacha20-ietf-poly1305`，可选布尔 `udp`。[Shadowsocks 配置](https://wiki.metacubex.one/en/config/proxies/ss/) |
| Trojan `trojan` | 必填 `name`、`type`、`server`、`port`、`password`。可选布尔 `udp`、DNS 形式的 `sni`、`network: tcp` 及 `skip-cert-verify: false`。证书校验是协议约束。[Trojan 配置](https://wiki.metacubex.one/en/config/proxies/trojan/) |

地址接受 DNS 名称、标准 IPv4 或 IPv6，端口单独使用 `1–65535` 的十进制值。域名按 IDN 规则规范化，导入期间不做解析。省略 `udp` 时为 `false`。混合输入中的其他协议逐项报告 `unsupported_type`。受支持节点的链式引用、超出字段范围的选项、保留名称和无效值导致整个导入失败。YAML 导入路径上的锚点、别名、合并键、显式标签与重复键也会报告错误。资源上限为 `2 MiB`、`4096` 个列表条目和单个 YAML 值嵌套 `64` 层。[Mihomo 链式代理说明](https://wiki.metacubex.one/en/config/proxies/dialer-proxy/) · [Mihomo 内置策略](https://wiki.metacubex.one/en/config/proxies/built-in/)

## 构建与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`）、PowerShell `7.6.9`、.NET SDK `10.0.404`、.NET Runtime `10.0.15`。YamlDotNet `18.1.0` 的 NuGet 仓库签名验证通过。宿主和解析测试的锁文件固定同一内容哈希，从空包缓存使用仓库离线源的锁定还原通过。Release 构建 0 警告、0 错误。[包发布记录](https://github.com/aaubry/YamlDotNet/releases/tag/v18.1.0) · [宿主依赖锁](../../../src/CCCageWSL.Host/packages.lock.json) · [构建步骤](../../../README.md#构建启动和测试)

| 校验值 | 实测结果 |
| --- | --- |
| 发布件 SHA-512 | `B9EC6E231B7B90819A5A5A7E2A3E554ED10012205F9712E890B69FA57F570D029BDA369375D8A894B9476C571766B985C5EEAF6B474BAE9BB9D47B594274ABCE` |
| NuGet 内容哈希 | `5K+9KFg2TdTl7VXv88Qzi/0lqK6JFoNP3lRuImPYGRV7K/QYklDyTrj4+A+KAki1JsQi6qKY+hDyY7d6WRqjrw==` |

按项目 README 准备依赖并构建 Release，从仓库根目录运行解析和宿主回归。所有导入用例使用项目合成夹具，订阅域名和密码为测试占位值。[复现入口](../../../scripts/Test-ProxyImport.ps1) · [解析测试](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/Program.cs)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-Host.ps1 -Dotnet $dotnet
```

## 验收结果

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 完整本地配置 | 只导入节点，跳过不受支持的协议 | 导入 `ss`、`trojan` 各 1 个，报告跳过第 3、4 项，退出 `0`。核实规则、DNS、控制接口、代理组、嵌套节点及 HTTP/本地提供器均未进入结果。[本地夹具](../../../fixtures/p1-06/local.yaml) |
| 订阅正文 | 导入独立节点并校验类型、地址和端口 | 原始字节通过标准输入导入 2 个节点，退出 `0`。解析用例另覆盖 UTF-8 BOM、国际化域名、IPv4、IPv6、流式 YAML 写法和端口边界。[订阅夹具](../../../fixtures/p1-06/subscription.yaml) |
| 链式节点 | 两条入口拒绝整次导入，成功预览为空 | 有效节点写在前面时，两条入口仍只在标准错误输出 `chained_proxy`，退出 `1`。定位在第 2 个节点的 `dialer-proxy`，第 8 行第 5 列。[链式夹具](../../../fixtures/p1-06/chained.yaml) |
| 无效 YAML 或缺失节点 | 返回明确的错误码与可用位置 | 空文档、语法和 Unicode 错误、非法编码、重复键、多文档、合并、别名、空节点列表及仅有未支持协议的列表均失败。 |
| 无效节点项 | 拒绝缺失、越界或会改变连接语义的字段 | 缺密码或类型、保留名、重复名、错误端口与地址、非法 cipher、UDP 值、禁用 TLS 证书校验和非 TCP Trojan 等用例均失败。补测覆盖 .NET 能读成 IP 的带端口 IPv6 写法，最终返回 `invalid_server`。 |
| 读取范围与诊断 | 输入大小和入口受限，输出不包含凭据 | 大小恰为 2 MiB 可导入，多一个字节即拒绝。超深、超条目数、本地文件缺失、UNC 路径和直接传订阅 URL 等用例均得到预期结果。成功只输出摘要，失败输出固定消息和位置。 |

正式复测通过 56 项解析用例、7 项宿主命令行验收和 28 项原有宿主回归。已有的命名管道继续拒绝订阅获取和读取代理凭据等请求。链式输入的实测诊断如下。

```json
{"error":{"code":"chained_proxy","message":"A proxy must connect independently.","line":8,"column":5,"nodeIndex":2,"field":"dialer-proxy"}}
```

## WSL 状态对照

测试前后只在 Windows 侧读取 `wsl.exe --version`、`wsl.exe --list --verbose`、注册值摘要、`.wslconfig` 和公共服务状态。首末快照一致。WSL 为 `3.0.5.0`，内核 `6.18.58.1-1`。默认 Debian、P1-03 产品发行版和 P1-05 对照发行版均为 `Stopped` WSL 2。WSL 注册值摘要相同，`.wslconfig` 始终不存在，公共服务启动类型和运行状态与基线一致。
