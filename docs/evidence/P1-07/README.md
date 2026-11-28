# P1-07 受控 Mihomo 运行配置验收

2026-11-28（Asia/Shanghai），Codex 执行。**P1-07 通过。** 从 P1-06 的节点数据生成单节点运行配置，由产品确定业务规则、业务 DNS 路径和控制接口。34 项生成与校验用例、7 项固定版 Mihomo 语法对照及既有回归通过。空清单、当前选择失效和序列化失败均无配置结果。[P1-07 任务](../../TASKS.md#p1-出口隔离原型) · [G0 路线](../P0-08/UNPRIVILEGED.md) · [E08 场景](../P0-07/README.md)

## 配置约束

`MihomoRuntimeConfig.Generate` 只接受当前清单中显式手选的已解析节点，以及绑定同一节点和端口的已核实 IP。节点地址本身是 IP 时还须匹配原地址。合成测试以项目保留地址模拟宿主的已核实端点。Trojan 输出固定为 TCP，启用证书校验。节点地址替换为 IP 时会保留显式 SNI，或从原域名生成 SNI。重导入产生的同名节点需要重新选择，旧对象引用不能套用到新清单。[配置生成器](../../../src/CCCageWSL.Host/MihomoRuntimeConfig.cs)

- **业务规则**使用 `mode: rule`。唯一节点使用固定别名 `CCCAGE-SELECTED`。规则依次为 `MATCH,CCCAGE-SELECTED` 和 `MATCH,REJECT`，生成结果不包含代理组、规则提供器、代理提供器或链式引用。固定版本对 UDP 不受支持的节点会继续匹配后续规则，未命中时会使用内置 `DIRECT`。产品以终止规则覆盖此路径，内置 `REJECT` 可处理 UDP。[固定版规则匹配](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/tunnel/tunnel.go#L615-L668) · [固定版 REJECT](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/adapter/outbound/reject.go#L30-L61)
- **DNS**使用产品指定 IP 的 HTTPS `/dns-query`。`nameserver`、`default-nameserver` 和 `proxy-server-nameserver` 均绑定 `#CCCAGE-SELECTED`。直连解析器及后备列表为空，禁用 hosts 和系统 hosts，DNS 服务在本轮配置中不监听。裸 DNS 上游、未知代理引用和系统回退候选均未通过校验。[Mihomo DNS 绑定](https://wiki.metacubex.one/en/config/dns/#dns-specifies-proxyinterface-for-connection)
- **业务和控制接口**各使用不同的 `127.0.0.1` 端口，关闭 LAN 监听以及认证例外。每份配置分别生成两枚 256 位随机凭据，关闭保存节点和 fake IP。上游中间件将空 CORS 来源表视为允许所有来源，因此显式列出控制接口自身来源，并关闭私有网络访问的 CORS 授权。验收摘要不包含凭据。[Mihomo 控制接口](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/hub/route/server.go#L73-L85) · [固定版 CORS 默认值](https://github.com/MetaCubeX/chi/blob/v0.1.1/cors/cors.go#L123-L148)
- **结果校验**仅接受本次生成的完整 UTF-8 YAML 字节。测试以修改过的候选和此前一次生成的结果验证拒绝。全部步骤成功后才返回配置对象，生成器未写入活动配置文件。

## 环境与复现

Windows 10 企业版 22H2 x64（`10.0.19045.6456`）、.NET SDK `10.0.404`、YamlDotNet `18.1.0`。锁定还原、Release 构建通过，构建为 0 警告、0 错误。固定代理核心报告 `Mihomo Meta v1.19.34 windows amd64 with go1.26.11`。[项目构建](../../../README.md#构建启动和测试) · [上游发布件](https://github.com/MetaCubeX/mihomo/releases/expanded_assets/v1.19.34)

| 核对对象 | SHA-256 |
| --- | --- |
| `mihomo-windows-amd64-v1-v1.19.34.zip` | `703E325BFEEE582F874B06D054EAAE55AB7C194645D1835411685AAFA85DA5EA` |
| 解出的 `mihomo.exe` | `513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C` |

从仓库根目录构建 Release，将发布件放入 `.artifacts/P1-07/`，再运行下列脚本。测试复用 P1-06 的合成本地配置，并在内存中提供额外的 IPv6 DoH 和 Unicode 凭据样本。核心以 `-t -d <项目临时目录> -f -` 验收配置，退出后确认临时目录为空。危险候选只用于配置语法对照。[验收脚本](../../../scripts/Test-MihomoConfig.ps1) · [合成用例](../../../tests/CCCageWSL.Host.ProxyConfig.Tests/MihomoConfigTests.cs) · [固定版语法检查入口](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/main.go#L141-L178)

```powershell
$dotnet = Join-Path (Get-Location).Path '.artifacts/dotnet/dotnet.exe'
.\scripts\Test-MihomoConfig.ps1 -Dotnet $dotnet
.\scripts\Test-ProxyImport.ps1 -Dotnet $dotnet
.\scripts\Test-Host.ps1 -Dotnet $dotnet
```

## 实测结果

| 场景 | 预期 | 实际 |
| --- | --- | --- |
| 手选节点 | 只保留所选节点及其地址和端口，输入规则、DNS、控制接口和组由产品设置取代 | 分别生成 Shadowsocks、IPv6 Trojan 及原节点为域名的 Trojan，重读后逐项核对。三份配置的核心 `-t` 均退出 `0`。 |
| 隐式直连 | 缺规则或缺终止拒绝的候选不能通过 | 两项均返回 `config_mismatch`。带 UDP 禁用节点且缺 `MATCH,REJECT` 的危险候选通过核心的语法检查，产品仍拒绝。 |
| `COMPATIBLE` 和空组 | 拒绝兼容路径、过滤后空组及其隐式或显式回退 | `MATCH,COMPATIBLE` 和含隐式回退的空组均通过核心 `-t`，未通过产品校验。设置显式 `DIRECT` 空组回退、直接路由及直接模式也均被拒绝。[空组默认回退](https://wiki.metacubex.one/en/config/proxy-groups/#empty-fallback) · [内置 COMPATIBLE](https://wiki.metacubex.one/en/config/proxies/built-in/#compatible) |
| 不受支持的引用 | 缺失的规则目标、链式节点、DNS 未知目标与系统回退均不能替换生成结果 | 所有修改均失败。未知规则目标另使核心 `-t` 退出 `1`。改变控制地址、清空 CORS 来源列表和使用旧配置字节也均失败。 |
| 空节点、删除和同名替换 | 返回明确错误，无新配置 | 空清单为 `empty_node_list`，删除当前节点或用同名节点替换为 `selected_node_missing`。未选择、选错端点或端口同样不返回配置。 |
| 生成失败 | 任何错误均无部分输出，也不生成直连结果 | 无效 DNS、冲突端口、未知协议均失败。注入合成破损 Unicode 凭据使序列化路径返回 `serialization_failed`，配置结果为空，错误未暴露凭据。 |

回归另通过 56 项节点解析、7 项导入命令及 28 项宿主用例。在线流量、进程应用及撤销由 P1-08、P1-11 和后续隔离任务验收。[任务表](../../TASKS.md#p1-出口隔离原型)

## WSL 首末核对

Windows 侧只读采集 `wsl.exe --version`、`wsl.exe --list --verbose`、注册值摘要、`.wslconfig` 和公共服务状态。首末 JSON 快照一致。WSL 版本为 `3.0.5.0`，内核为 `6.18.58.1-1`。默认 Debian、P1-03 产品和 P1-05 对照三个 WSL 2 发行版均显示 `Stopped`，公共设置、注册和服务状态与基线一致。
