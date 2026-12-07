# VLESS XHTTP 补充验收

2026-12-07（Asia/Shanghai），在 Windows 工作台和已登记的两份 WSL 2 测试环境验证。代理核心为固定版 Mihomo Meta v1.19.34（Windows x64）。Release 独立构建为 0 警告、0 错误。

## 受控配置和本机结果

宿主为手选节点生成独立的 VLESS XHTTP 配置。拨号仍绑定已校验的 IP 和端口，TLS 验证名称和 HTTP Host 用于各自的协议字段。导入范围为 `xhttp-opts.path`、`host` 和 `mode`。`download-settings` 可覆盖拨号端点，因此在导入阶段拒绝。生成配置保持固定 DoH 和终止 `MATCH,REJECT` 规则。[固定版 Mihomo 拨号实现](https://github.com/MetaCubeX/mihomo/blob/v1.19.34/adapter/outbound/vless.go#L582-L690)

| 场景 | 预期 | 本机结果 |
| --- | --- | --- |
| 导入与配置 | 保留 XHTTP 的路径和模式，HTTP Host 和 TLS 名称独立于核验后的拨号 IP | 79 项解析检查、38 项受控配置检查和固定版 `mihomo -t` 通过。XHTTP 的独立下载设置、头部覆盖、URI 形路径、重复选项等输入按预期拒绝。 |
| 手选节点 | 导入及验证中保持离线，验证通过后仅手选 A 可传输 | 工作台从合成 HTTPS 订阅导入 XHTTP `stream-one` 节点。实际 UID 20001 子进程的 TCP 和 DoH 归属 A，且直连拒绝。 |
| DNS 和业务故障 | 关闭已有连接，拒绝新 TCP 与 DNS，备用 B 不承接流量 | DoH 注入故障后旧 TCP 关闭，受管负载的新探测被拒绝。仅手动选择 B 后恢复。更新无可用节点也关闭了出口。 |
| 共存及身份 | 受管用户保持降权，独立 WSL 联网和宿主设置在测试前后一致 | 记录 UID `20001`、能力为 `0`、`no-new-privs=1`、seccomp `2`。独立 WSL 在 6 个检查点的已有连接、4 项新 TCP/UDP 和 4 项 DNS 均通过，前后主机快照相同。 |

## 指定订阅复验

使用生产宿主路径重新获取用户指定订阅，成功导入 1 个 `VLESS + XHTTP` 节点。手选节点的端点检查、固定核心加载及运行状态核验通过。访问产品固定 DoH 时，远端 XHTTP 返回 HTTP/2 `200`，随后返回空数据帧和 `RST_STREAM (NO_ERROR)`，内层 TLS 握手未完成。经同一手选节点访问 Cloudflare 的另一地址作独立对照，复现了相同的流重置。指定节点的业务使用仍待验证，工作台的在线条件仍要求通过 DoH 和业务验证。诊断只保留协议、状态码和结果，临时核心已回收。

### Xray 交叉诊断

从同一份订阅取出一个节点，并由生产宿主核验拨号端点。Mihomo Meta v1.19.34 与官方 Xray-core v26.11.9 使用相同的节点 IP、端口、UUID、TLS 名称、HTTP Host、路径和 `stream-one` 模式。Xray 明确使用 HTTP/2，发布归档已比对官方 SHA-256。每个客户端分别通过该节点探测 `1.1.1.1:443`、`1.0.0.1:443` 和 `8.8.8.8:443` 的内层 TLS。公共地址对照仅用于诊断。[Xray 发布件](https://github.com/XTLS/Xray-core/releases/expanded_assets/v26.11.9)

| 场景 | Mihomo v1.19.34 | Xray v26.11.9 |
| --- | --- | --- |
| 指定节点，三组公网目标 | 3 次均收到远端 HTTP/2 `200`、0 字节 DATA、`RST_STREAM (NO_ERROR)`，内层 TLS 在收到握手响应前遇到 EOF | 3 次均出现相同帧序列和内层 TLS EOF |
| 同一个本机 Xray TLS XHTTP `stream-one` 服务 | 正向 TCP 回显通过，HTTP/2 收到 21 字节非空响应 | 正向 TCP 回显通过，HTTP/2 收到 21 字节非空响应 |

重置由远端 HTTP/2 对端发出，两种实现都复现。现有证据把故障定位到该节点的上游响应链路。空响应和 `NO_ERROR` 帧本身无法区分反代提前结束请求、VLESS 后端拒绝或后端向目标建立连接失败，进一步定位需要上游对应请求的反代或后端日志。[HTTP/2 流重置规范](https://www.rfc-editor.org/rfc/rfc9113.html#section-6.4)

## 复现本机验收

准备 [P3-05 测试环境](README.md#复现)及已校验的固定版 Mihomo，从仓库根目录运行以下命令。独立构建目录便于在原有管理宿主运行时复验。

```powershell
$dotnet = (Resolve-Path '.artifacts/dotnet/dotnet.exe').Path
$build = Join-Path (Get-Location).Path '.artifacts/P3-05/xhttp/build'
& $dotnet restore .\CCCageWSL.slnx -p:ArtifactsPath=$build --configfile .\NuGet.Config --locked-mode
& $dotnet build .\CCCageWSL.slnx -c Release --artifacts-path $build --no-restore
$checks = Join-Path $build 'bin/CCCageWSL.Host.ProxyConfig.Tests/release/CCCageWSL.Host.ProxyConfig.Tests.dll'
& $dotnet $checks .\fixtures\p1-06
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -BuildArtifacts $build -ProxyXhttp
.\scripts\Test-Workbench.ps1 -Dotnet $dotnet -BuildArtifacts $build -Proxy
```
