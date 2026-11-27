# 专用 Windows 身份与 WFP 能否在 WSLC 启动前强制断网

本页记录 2026-11-25 至 26 日对真实 root 基线的评审。现行结论见 [2026-11-27 普通用户 G0 评审](UNPRIVILEGED.md)。

**2026-11-26 DeviceHost 补证结论：G0 不通过，P0-08 阻塞，P1 待前置。** 已核对微软原版 1.2.69-0 包。它按 VM 创建设备，所提供的接口没有按查询拒绝 DNS 或标记代办套接字归属的能力。在既有 Windows 10 19045.6456 基线上，WSL 3.0.5 会采用适配器 DNS；尚无仅针对产品的完整拒绝依据。节点许可已有可实施的绑定路径：从产品会话返回的已连接套接字核对本次 VM，把许可、代理进程和故障撤权限定到该通道。实际时序与共存效果待验。本次仅读取资料及包内文件。[DeviceHost 接口证据](#devicehost-1269-0-的-dns-控制范围) · [实例许可与撤权](#唯一出口和故障关闭) · [G0 验收口径](../../TASKS.md#阶段门槛)

## 启动前能建立多大的拒绝范围

| 核查项 | 可落实的宿主行为 | 仍须满足的条件 |
| --- | --- | --- |
| 首次建 VM | WFP 的应用层授权（ALE）可按本地用户的安全描述符及应用镜像匹配。管理员可在 BFE（基本筛选引擎）的事务中提交持久拒绝，在 `ALE_AUTH_CONNECT_V4/V6` 等适用层按 `ALE_USER_ID` 拒绝出站，对入站接收、监听另按对应层约束，再由管理器核对生效策略，成功才允许创建产品资源。规则无需等待 VM、PID 或网卡出现。[ALE 身份](https://learn.microsoft.com/en-us/windows/win32/fwp/application-layer-enforcement--ale-) · [各授权层](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-layers) · [事务与对象生存期](https://learn.microsoft.com/en-us/windows/win32/fwp/object-management) | 专用 SID 只承载产品。须列出实际经过各层的端点，包括回环、宿主其他地址、局域网和其他 WSL。须核对规则启用状态、子层优先级及最终裁决。单看规则已登记无法确认流量受约束。[过滤器仲裁](https://learn.microsoft.com/en-us/windows/win32/fwp/filter-arbitration) |
| Windows 或 BFE 重启 | 持久规则在 BFE 启动时按 provider 及其关联服务的启动条件装载。系统早期启动另有 boot-time 过滤器。微软规定同一提供方正确配置的 boot-time 和持久过滤器可原子交接，两个标志须分属不同过滤器。[启动时策略](https://learn.microsoft.com/en-us/windows/win32/fwp/basic-operation) · [过滤器标志](https://learn.microsoft.com/en-us/windows/win32/api/fwpmtypes/ns-fwpmtypes-fwpm_filter0) · [装载条件](https://learn.microsoft.com/en-us/windows/win32/fwp/object-management) | 若产品只在 BFE 就绪后运行，须说明所有启动与自动恢复路径均受门禁，以及运行中策略失效时如何继续封闭；若声称覆盖早启，则须另证早启层能按产品范围匹配。BFE 状态未知时不能发给新实例联网许可。 |
| 重建和恢复 | SDK 在创建时指定 Consommé 并请求 DNS 隧道。VM 工厂保存设置，每次建 VM 取得用户令牌并生成新的 HCS GUID。网络初始化和状态恢复早于 VM 启动通知。已生效的 SID 拒绝可先于这些动作，但同一 SID 也会匹配下一台 VM。[SDK 创建设置](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/WslcSDK/wslcsdk.cpp#L675-L693) · [建 VM 与 Windows 10 分支](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L83-L112) · [工厂重用设置](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L977-L1023) · [启动与恢复顺序](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCSessionRuntime.cpp#L390-L430) | 永久拒绝可以复用，上一台 VM 的在线许可必须失效。宿主要把会话 ID、本次 VM 标识、已打开的数据通道和许可版本关联。仅按 SID 放行节点，会让同身份的新实例落入旧许可范围。该路线以 SDK 固定的 Consommé 为边界。若产品还允许 NAT 等其他创建路径，须另证其覆盖，或在创建前拒绝该路径。 |

## Consommé 和 DNS 的流量归属

**普通 TCP/UDP 有按用户过滤的依据。** 微软将数据路径描述为 guest 以太网帧经 virtio 到代表会话所有者的 Windows 进程，再由宿主转发。3.0.5 创建 virtio 网络设备时传入用户令牌，首次打开对应权限级别的设备宿主时模拟该令牌，并按运行时 VM ID 调用 `OpenVm`。安装清单将设备 DLL 注册到系统 COM 代理进程，默认的启动用户模式按客户端账号区分服务实例。这支持用专用 SID 约束正常转发。DLL 文件名不能用作 ALE 识别进程的镜像路径，按共享代理程序一律封禁会扩大作用域。[微软 WSLC 网络架构](https://devblogs.microsoft.com/commandline/wslc-architecture-deep-dive/#networking) · [创建设备](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DeviceHostProxy.cpp#L94-L109) · [模拟令牌与打开 VM](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DeviceHostProxy.cpp#L402-L420) · [COM 代理注册](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/msipackage/package.wix.in#L188-L196) · [设备类注册](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/msipackage/package.wix.in#L244-L263) · [COM 启动用户](https://learn.microsoft.com/en-us/windows/win32/com/launching-user)

3.0.5 的构建从固定版本设备包读取 IDL 和 DLL。产品 SID 可以约束确实以该用户进入 ALE 的端点。WSL 调用方交给设备的用户令牌及服务器参数，不能证明后续每次解析都保留这个身份。下列分支判定与包接口应合并阅读。[构建输入](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/CMakeLists.txt#L171-L179) · [ALE 各层字段](https://learn.microsoft.com/en-us/windows/win32/fwp/filtering-conditions-available-at-each-filtering-layer) · [DeviceHost 接口证据](#devicehost-1269-0-的-dns-控制范围)

| 3.0.5 的 DNS 分支 | 固定版本行为 | 对本机的判断 |
| --- | --- | --- |
| Windows Raw DNS API 探测成功 | Consommé 在宿主代理内处理隧道 DNS。HCS 加载三个 DNS API，并在导出齐备时探测 `DnsQueryRaw` 是否可用。隧道启用时，Consommé 下发默认网关对应的 DNS 设置。[宿主代理与 NAT 分支](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCVirtualMachine.cpp#L431-L439) · [API 探测](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DnsResolver.cpp#L15-L52) · [HCS 判定](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L468-L484) | 本机三个导出均缺失。按源码，该探测在加载阶段失败，当前基线不会进入这条 Raw DNS 隧道分支。Windows 或 WSL 版本变化后应重新判定。若该分支可达，须另证产品专属拒绝点及宿主缓存和代办归属。 |
| 探测失败或隧道标志关闭 | HCS 使用清除隧道标志后的设置创建 Consommé。网络引擎读取适配器 DNS 地址，包括 VPN 及适用的 IPv6 服务器，并在网络变化时更新已有设备。[清除标志并创建引擎](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L471-L529) · [设置与动态更新](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/ConsommeNetworking.cpp#L402-L438) | 这是当前基线需要约束的 DNS 分支。传入服务器列表只证明配置来源。实际查询和回环转发是否以产品 SID 进入 ALE，还须与宿主过滤裁决对应。拒绝须覆盖适配器或 VPN 变化、IPv4/IPv6 和 guest 使用其他解析器的情况。全机 DNS 或共享程序封禁会扩大影响范围。 |

### 本机只读取证

2026-11-26（Asia/Shanghai）在 64 位宿主进程确认系统版本为 `19045.6456`，`System32\dnsapi.dll` 文件版本为 `10.0.19041.4522`，本机 `wslservice.exe` 文件版本为 `3.0.5.0`。用 Python 3.14.5 从系统目录加载同名 DLL，三个导出均返回 `False`。探测限于导出查找，没有触发 DNS 查询或 WSL 会话启动。[WSL 的系统目录加载及探测](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DnsResolver.cpp#L15-L47)

```powershell
@'
import ctypes
import os
from pathlib import Path

path = Path(os.environ["SystemRoot"]) / "System32" / "dnsapi.dll"
dns_api = ctypes.WinDLL(str(path), winmode=0x00000800)
for name in ("DnsQueryRaw", "DnsCancelQueryRaw", "DnsQueryRawResultFree"):
    print(f"{name}={hasattr(dns_api, name)}")
'@ | python -B -
```

```text
DnsQueryRaw=False
DnsCancelQueryRaw=False
DnsQueryRawResultFree=False
```

### 创建时断开会话网络的备选入口

3.0.5 的 SDK 底层兼容 COM 接口 `IWSLCCompatSessionManager2::CreateSession2` 接受显式 `NetworkingMode`。服务把这个字段及功能标志传入具名新会话和 VM 工厂。使用非空设置、不启用复用、显式传入 `WSLCNetworkingModeNone`，并关闭 DNS 隧道标志及 `HostLoopback`，可以避开 CLI 默认 YAML 和启动后通知。源码中，None 使会话侧在分配 `/gns` 和 DNS 通道前返回，宿主侧也在创建网络引擎前返回。工厂按同一设置重建 VM，因而两条 Consommé DNS 分支都无需启用。[COM 设置及建会话方法](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/inc/WSLCCompat.idl#L252-L275) · [字段转换](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/APICompat.cpp#L381-L405) · [新会话与复用判定](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/WSLCSessionManager.cpp#L274-L304) · [工厂重建](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L978-L1023) · [会话侧 None](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCVirtualMachine.cpp#L424-L439) · [宿主侧 None](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L452-L469)

本机只读检查确认会话管理器的 COM 类和 `IWSLCCompatSessionManager2` 的代理项已注册。该接口为 SDK 内部兼容层，候选适配器须与已审查运行时版本绑定，并在接口或创建失败时停止。注册存在仅说明有本地调用入口。尚未用产品身份激活或建会话，也未确定如何约束该 VM 的全部非 IP 宿主入口。HCS 创建代码设置的 HvSocket 默认描述符检查的是宿主进程绑定和连接权限。仍须对 guest 可达服务及通配监听给出该 VM 的有效授权依据。[SDK 连接与版本检查](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/WslcSDK/wslcsdk.cpp#L420-L443) · [COM 建会话实现](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/WSLCSessionManager.cpp#L748-L765) · [WSLC 的 HvSocket 设置](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L295-L304) · [HCS 服务权限](https://learn.microsoft.com/en-us/virtualization/api/hcs/schemareference#hvsocketserviceconfig)

## DeviceHost 1.2.69-0 的 DNS 控制范围

**包的来源。** 3.0.5 的 `packages.config` 锁定 `Microsoft.WSL.DeviceHost 1.2.69-0`，`nuget.config` 指定微软的 `WslDependencies` 源。本轮从该源读取 nupkg，核对清单及包内接口。整包 SHA-256 为 `81215b2f3c9b3316e09cd172f8d2d618aaffe81d40d524070fedada3ec71c598`。下列行号均在包内。IDL 的 SHA-256 为 `4050f5385cb1550f0c0895db9bac653c9621908b1c3687f3c3267221452c378d`。清单的项目链接指向 WSL，未列出构建该 DLL 的源码提交。[固定版本与包源](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/nuget.config#L19-L22) · [依赖版本](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/packages.config#L22) · [微软 WSL 源中的原版 nupkg](https://pkgs.dev.azure.com/shine-oss/wsl/_packaging/WslDependencies/nuget/v3/flat2/microsoft.wsl.devicehost/1.2.69-0/microsoft.wsl.devicehost.1.2.69-0.nupkg)

| 原版包中的接口 | 能裁定的问题 |
| --- | --- |
| `build/native/idl/WslDeviceHost.idl` 第 72–81、103–109、217–228 行 | `OpenVm(vmId)` 返回该 VM 的设备接口；创建网卡另传设备实例 ID、地址配置和 DNS 服务器列表。地址结构只有客户端及网关地址、MAC、掩码等字段。接口未返回宿主解析请求的调用身份、代办套接字或 WFP 流标识。 |
| 同一 IDL 第 28–32、116–146、153–182 行 | 设备能更新服务器列表、绑定或解绑端口映射、添加静态 A 记录、创建虚拟地址及拆除设备。回调处理门铃通知和内存映射。接口未定义逐查询拒绝、清空列表即禁止 DNS、枚举既有转发流或撤回在途答复的语义。`Teardown` 作用于所持设备；WSL 从自己的设备表取已有网卡，并在清理过程中调用它。没有供产品在首包前对现有 WSLC 网卡安装 DNS 策略的对应调用。[WSL 的设备表](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DeviceHostProxy.cpp#L319-L327) · [设备清理调用](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DeviceHostProxy.cpp#L444-L454) |
| `build/native/proto/VMService.proto` 第 323–344、921–928 行 | 同包 OpenVMM 协议中，`VirtioNet` 缺省 backend 表示无宿主连接；`ConsommeBackend` 描述网段与端口映射。已核对的 WSLC/HCS 路径通过 DeviceHost COM 建网卡。没有证据表明产品能把该 proto 设置提交给这台 HCS VM，或用它关闭现有 Consommé 的 DNS。[HCS 创建设备管理器](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L318-L329) · [实际 COM 创建调用](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/DeviceHostProxy.cpp#L94-L109) |

**对本机的判断。** 前次只读记录已排除 19045.6456 上依赖 Raw API 的隧道分支，本轮未重做探测。在支持该 API 的基线上，本包接口也没有宿主代办查询前的产品专属授权钩子。本机应评估的回退路径会在适配器或 VPN 变化时重新下发 DNS 列表。即使某类查询最终以产品 SID 发出并可由 ALE 拒绝，现有契约仍未给出所有相关端点的授权身份。空 `HostLoopback` 只跳过别名设置；当 `LocalhostRelay` 开启时还会单独建立回环设备。须指出覆盖自动下发地址、root 自选解析器及适用回环代办的产品拒绝点，且其他 WSL 的 DNS 仍可用。全机封禁 DNS 服务或共享 COM 代理镜像无法满足该条件。[DNS 选择与运行期更新](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/ConsommeNetworking.cpp#L402-L438) · [回环设备与别名的条件](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/common/ConsommeNetworking.cpp#L157-L173) · [前次本机取证](#本机只读取证)

## 唯一出口和故障关闭

本设计以产品 SID 的普通 IP 出口持续受拒绝为前提。业务与 DNS 都从宿主发起并绑定本次 VM 的数据通道进入网关。独立宿主代理进程以自己的身份只连接手选节点 A 的已验证地址、端口及协议。管理组件通过独立受限接口获取指定 HTTPS 订阅及解析节点域名，业务域名经 A 解析。[产品出口状态机](../P0-05/README.md)

**按已连接套接字核对实例。** 固定版会话服务按调用者 SID 和提升状态授权。宿主可在产品非提升身份取得的会话对象上创建非 TTY 助手，在一次 VM 租约内得到 `IWSLCProcess`。WSLC 从 HCS 取得本次 VM GUID，以该 GUID 连到每个标准流的 Hyper-V socket，以 socket 类型返回句柄，并从同一进程对象提供退出事件。此处须取 WSLC 返回的原始套接字；CLI 外层重定向管道不携带该地址。[会话授权](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/WSLCSessionManager.cpp#L605-L621) · [同一租约返回进程](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCSession.cpp#L3047-L3067) · [读取 VM ID](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCVirtualMachine.cpp#L331-L337) · [按 VM 连接标准流](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCVirtualMachine.cpp#L761-L783) · [以套接字类型封装](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCVirtualMachine.cpp#L938-L950) · [返回事件与带类型的句柄](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCProcess.cpp#L36-L62)

微软说明 Winsock 的 `getpeername` 可读取任意地址族已连接套接字的对端，`SOCKADDR_HV` 给出 VM ID 和服务 ID。由此可设计宿主核验：在实际用于转发的各个句柄上确认 `AF_HYPERV`、同一个具体 VM GUID 和各自的服务端点，保留这些已连接对象。按该 GUID 打开 HCS 实例，登记退出回调后再复核运行状态、进程退出事件及通道存活，才签发许可。3.0.5 用同一 GUID 创建 HCS 计算系统。查询或权限检查失败、地址不一致、通配标识、退出或对象替换均保持离线。HCS `Owner` 是显示名，不能单独决定授权。固定版内部会话接口的访问权限和返回句柄能否按上述方式查询，留给 R01 实测。[Winsock 对端查询](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-getpeername) · [Hyper-V socket 寻址](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/make-integration-service) · [HCS 名称与 GUID](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L83-L99) · [HCS 实例创建](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/service/exe/HcsVirtualMachine.cpp#L318-L329) · [打开实例](https://learn.microsoft.com/en-us/virtualization/api/hcs/reference/hcsopencomputesystem) · [实例回调](https://learn.microsoft.com/en-us/virtualization/api/hcs/reference/hcssetcomputesystemcallback)

网关拟按以下顺序实施许可和撤销。该设计需要在真实会话上验证时序和端点效果。

1. 宿主确认受授权的会话对象及其 ID、VM GUID 和已连接的通道对象后，完成对手选节点和经该节点解析 DNS 的验证。WFP 的宿主 ALE 许可只能限制该代理的用户、应用与节点地址等条件；虚拟交换机的 VM ID 字段不适用于此处的宿主代理套接字。由网关为本次连接签发包含上述身份、节点及配置版本、许可序号和宿主单调时钟截止时间的短期许可。网关在接收、转发和回传时核验当前许可。同一代理身份一次只承载一个有效许可。重建或换节点先使旧许可失效，撤销旧 WFP 例外并确认旧 Job 进程退出，才准许新实例上线。若要并发，须另有可独立匹配的代理身份。[WFP 各层条件](https://learn.microsoft.com/en-us/windows/win32/fwp/filtering-conditions-available-at-each-filtering-layer)
2. 宿主监督器监视本次 VM、通道和代理进程状态。收到退出、断开、节点失效或配置变更时撤销。控制链路沉默时停止续期，网关在许可到期后拒绝后续转发及回传。撤销先使当前许可失效，随后关闭存量 TCP 和 UDP 套接字及会话，取消待处理的 DNS，丢弃旧许可的排队数据和晚到响应。旧连接池和 DNS 缓存随许可销毁。故障恢复按同一手选节点重新验证。 3.0.5 在 VM 终止时使旧进程控制对象失效并置位退出事件。收到断线通知即启动撤权。无通知的失联须由独立监督器按约定期限判定，网关自身卡住也由该监督器终止其 Job。E07 分别记录故障至识别、识别至最后转发的时间。[VM 终止事件](https://github.com/microsoft/WSL/blob/e7ef9a88db1e5e5745ed93bdce3eb9d8ee5f8aee/src/windows/wslcsession/WSLCProcessControl.cpp#L266-L277)
3. 代理和转发进程放在该次许可独占的 Windows Job Object 中，并在进程开始处理业务前完成绑定。监督器独占不可继承的 Job 句柄，禁止子进程脱离。主动撤销时可定向终止该 Job，监督器进程退出时由 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 清理。若使用 WFP 动态许可限制代理到节点的连接，撤权同时关闭动态会话。ALE 对受影响的存量流在下一包重新授权，网关与代理进程负责实际关闭套接字和处置在途 DNS。[Job Object 生命周期](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects#managing-job-objects) · [WFP 动态会话](https://learn.microsoft.com/en-us/windows/win32/fwp/object-management) · [ALE 重授权](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-re-authorization)

使用代理独占的套接字和应答队列，撤销后不向任一新通道投递旧数据。TCP 需区分会继续发送排队数据的正常关闭与中止式关闭；已交给网络的报文无法追回。UDP 会话映射及待处理 DNS 要按同一许可销毁。监督器只关闭本产品该次许可的 Job、WFP 动态会话和流，持续拒绝留在会话外。Win10 内核另有 `FwpsFlowAbort0`，须由 callout 驱动持有已归属的流 ID；它不能按 WSLC VM ID 枚举或撤销宿主代办查询。[Winsock 关闭语义](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-closesocket) · [定向终止 Job](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-terminatejobobject) · [WFP 中止已知流](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/fwpsk/nf-fwpsk-fwpsflowabort0)

## 改变 G0 裁决所需的证据

| 待补依据 | G0 通过后可实施的验证及判据 |
| --- | --- |
| WFP 路线须给出本机适配器 DNS、普通转发及回环的产品专属宿主控制点，将实际端点、ALE 层和身份对应到发起 VM，并说明 BFE 状态未知时如何保持拒绝。若采用显式 COM None，须确定产品身份的调用条件及该 VM 可达的非 IP 服务和拒绝点。 | R01 取得容器外 VM root 正向对照。E01–E06 同步核对宿主裁决、连接身份、A/B 和独立端点。经 A 的业务及 DNS 有正向记录，其余出口、宿主代查与管理请求有拒绝证据。 |
| 实例与通道已有可实施的宿主接口组合。准入时核实产品身份有权取原始 SOCKET、查具体 VM 和订阅退出；定义并记录无通知失联的最迟撤权时限，独立撤权执行者覆盖代理或网关停止响应。 | E07–E09 对齐故障、识别、许可失效、最后一次转发、关闭及恢复的时间点。区分撤权前已交给系统发送的数据与撤权后的新转发。确认迟到的 DNS 响应和旧连接无法交付给新实例，也没有到 B 或直连的业务。 |
| 划定专用 SID、策略对象和宿主服务的范围，给出独立运行的非产品 WSL 与测试 DNS 端点。 | C01/C02 在产品启动、重建、撤权与定向清理期间，独立的非产品对照保持已有连接、可新建连接并解析 DNS，配置和运行状态一致。P0-01 已停止的 Debian 只作历史状态基线。 |

WFP 路线仍缺本机适配器 DNS、回环和策略故障期的产品专属拒绝点。实例许可的宿主接口与存量流关闭已具备设计依据，效果留待验证。业务测试、故障注入和共存对照属于后续验收。P0-08 保持阻塞，P1 继续待前置。[P0-07 场景矩阵](../P0-07/README.md#场景矩阵) · [P0-08 主报告](README.md)
