# VLESS 节点补充验收

2026-12-07（Asia/Shanghai），使用 Windows 工作台、固定版 Mihomo Meta v1.19.34（Windows x64）和仓库已登记的两份 WSL 2 测试环境复测。验收使用合成 HTTPS 订阅、回环代理和测试业务端点。

## 支持范围

本地 YAML 与 HTTPS 订阅可导入独立 VLESS/TCP 节点。支持普通 TCP、TLS 和 REALITY，可使用 `xtls-rprx-vision`。宿主用经核验的 IP 和端口连接手选节点，TLS 保留验证域名，REALITY 使用节点配置的公钥。订阅中的规则、DNS、控制接口和代理组由导入器忽略，链式代理等未支持选项拒绝导入。[字段与示例](../../../README.md#代理节点导入)

## 验收结果

| 场景 | 预期 | 结果 |
| --- | --- | --- |
| 导入和运行配置 | 验证 UUID、证书校验、传输与 REALITY 参数。生成单节点配置，绑定产品 DoH，末条规则为 `MATCH,REJECT` | 70 项解析检查、8 项 CLI 检查、37 项配置检查和固定版 Mihomo `-t` 检查通过。普通 TCP、TLS、REALITY/Vision 三种 VLESS 配置均通过 `-t`。 |
| 手选和独占出口 | 初始及验证中离线。手选 A 后业务和 DNS 只走 A | WPF 正确显示 VLESS 节点。UID `20001` 的受管终端子进程实测普通 TCP VLESS，TCP 和 DNS 归属 VLESS A，直连探测失败。备用 Shadowsocks B 未接到业务。 |
| REALITY/Vision 主机链路 | 用合成公钥认证手选代理，业务仅经该代理，停止后旧连接关闭 | 固定版 Mihomo 在回环完成 REALITY/Vision 握手，回显连接只由手选代理进程建立。停止受管核心后客户端连接关闭。 |
| 故障关闭 | DNS 故障关闭旧连接，拒绝新 TCP 与 DNS。业务验证失败也保持关闭 | 两项故障均使工作台报告故障。DNS 故障时实际关闭已建立的 TCP。受管子进程的新探测被拒绝，备用节点无业务或 DNS 命中。 |
| 更新与手选切换 | 更新只产生新清单。显式应用 B 后才切换，更新无有效节点时关闭出口 | 旧清单选择被拒绝。仅手选后业务和 DNS 归属 Shadowsocks B。无效更新撤销许可并清空候选。 |
| 非提权、脱敏和共存 | 验证受管用户及隔离，保护订阅和节点凭据，保持独立 WSL 业务 | 启动守卫记录 UID `20001`、能力为 `0`、`no-new-privs=1` 和 seccomp `2`。工作台和宿主输出的合成 UUID 等凭据扫描无命中。独立 WSL 在 6 个检查点的已有连接、4 项新 TCP/UDP 和 4 项 DNS 均通过。首末 WSL 与宿主快照 SHA-256 均为 `7D3A3C8AC952D599544A41C06CACDA68E73E30A8D8276DD72505F415D979EDD4`。 |

Release 构建为 0 警告、0 错误。标准 VLESS TLS 本轮覆盖字段、运行配置与内核语法校验。原有 Shadowsocks 故障回归通过 12 组故障和 12 次显式同节点恢复，覆盖代理核心、网关、管理续期、通道、DNS 和配置异常。两份项目发行版最终已停止，WSL 清单与基线一致。

## 复现

准备 [P3-05 的测试环境](README.md#复现)，从仓库根目录运行以下命令。工作台测试只定向启停已登记的项目和独立对照发行版。

```powershell
$dotnet = (Resolve-Path '.artifacts/dotnet/dotnet.exe').Path
& $dotnet build .\CCCageWSL.slnx -c Release --no-restore
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
.\scripts\Test-MihomoRuntime.ps1 -Dotnet $dotnet
.\scripts\Test-BootstrapNetwork.ps1 -Dotnet $dotnet
.\scripts\Test-Host.ps1 -Dotnet $dotnet
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -Proxy
.\scripts\Test-BusinessChannel.ps1 -Dotnet $dotnet -NetworkFaults
```
