# P3-01 轻量工作台选型

2026-12-02（Asia/Shanghai），Codex 完成选型。**采用 .NET 10 WPF 控制面板、Windows 原生控制台与受管 Linux PTY、按需启动的 Linux Firefox 与私有 Xvnc 画面。** 先以 G2 隔离边界和首版所需功能筛选候选，再依次比较常驻内存、工作负载性能和启动速度。首版使用一个控制面板、一个交互终端和按需打开的浏览器窗口，支持既定的启停、Claude Code、手选代理节点与两种项目入口。[P3-01 验收要求](../../TASKS.md#p3-轻量工作台) · [G2 结论](../P2-09/README.md#g2-结论)

## 选型输入

G2 已在专用 WSL 2 发行版核验实际普通负载及子进程的 UID/GID `20001`、零能力、`NoNewPrivs=1`、seccomp、命名空间和 cgroup 归属。私有网络只有回环。业务和 DNS 经绑定代次、配置及手选节点的 Windows 网关。启动默认离线，代理、DNS 或联合场景中的文件通道故障会撤销许可并关闭业务流，恢复时重新验证原手选节点。Windows 共享由宿主按目录授权。工作台接入沿用这些控制点和产品资源归属，图形与终端各有独立授权的会话。[G2 五项门槛](../P2-09/README.md#五项门槛复核) · [受保护的 Windows 管理通道](../P1-02/README.md)

本机开发基线为 Windows 10 企业版 22H2 `10.0.19045.6456`、WSL `3.0.5.0`、Linux `6.18.58.1-1` 和 Alpine `3.24.4` x86-64。仓库锁定 .NET SDK `10.0.404`。本轮用仓库 `.artifacts/dotnet/dotnet.exe` 的 `--version` 确认 SDK，用 `--list-runtimes` 确认可枚举 `Microsoft.WindowsDesktop.App 10.0.15`。Microsoft 当前 .NET 10 支持表未列 Windows 10 22H2，P3-02 用实际机器验证面板启动，交付支持范围在 P4 核对。[G2 版本记录](../P2-09/README.md#原型路线与评审依据) · [SDK 锁定](../../../global.json) · [.NET 10 支持清单](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

### P1-17 实测

独立项目 WSL 在三轮测量中持续运行。下表为三个窗口的三轮中位数，单位为 MiB。共享 VM 工作集先与同轮基线配对，括号内为三轮差值范围。[P1-17 测量记录](../P1-17/README.md#内存增量) · [逐轮统计](../P1-17/summary.csv)

| 窗口 | Windows 产品进程私有提交 | Linux 产品进程 PSS | 共享 VM 工作集较同轮基线 |
| --- | ---: | ---: | ---: |
| 在线空闲 | 133.83 | 0.71 | +104.82（+60.57 至 +216.80） |
| 固定合成负载 | 128.69 | 64.74 | +156.32（+112.07 至 +271.90） |
| 产品停止后 | 0 | 0 | +71.82（+35.44 至 +137.65） |

Windows 私有提交和 Linux PSS 分别报告。Linux PSS 解释共享 VM 内部构成，汇总时避免与 `vmmem` 重复计入。停止后仍有共享 VM 差值，归属受缓存、独立 WSL 和 VM 分配策略影响。固定合成负载用时 9.170–9.180 秒，含夹具固定节拍，磁盘读主要来自热缓存。共享 VM 已运行时，产品首次及两次重新启动到受管负载就绪用时 2.144 / 1.734 / 1.796 秒，到联网许可完成为 2.262 / 1.803 / 1.873 秒。[测量口径与时序](../P1-17/README.md#cpu磁盘与时序) · [三轮原始时序](../P1-17/runs.csv)

这些数据用于选择可独立退出的新增组件，并决定后续对照窗口。面板、终端显示和浏览器均未参加 P1-17。下列资源取舍基于进程结构与启动时机，候选的新增内存、吞吐和启动耗时仍需随实现采集。[性能任务定义](../../TASKS.md#p4-性能与个人交付)

## 选型与取舍

### 界面壳

**选 C#/.NET 10 WPF，作为已有 Windows 宿主管理进程的独立本地客户端。** 以原生控件实现状态、确认与目录选择，复用 C# 类型和管理接口的身份及操作校验。环境、联网、授权和失败状态由可信宿主返回。面板打开时才加载 WPF 客户端，最后一个界面窗口关闭后退出客户端。产品宿主继续管理仍在运行的任务，面板重新打开时读取当前状态。浏览器画面打开时复用 WPF 的位图呈现能力。[WPF 概览](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview) · [.NET Desktop Runtime](https://github.com/dotnet/core/blob/main/release-notes/10.0/install-windows.md) · [WPF 位图 API](https://learn.microsoft.com/en-us/dotnet/api/system.windows.media.imaging.writeablebitmap)

| 候选 | 取舍 |
| --- | --- |
| WPF 或 WinForms | 两者同属 .NET Desktop Runtime，均可实现退出即释放面板。选 WPF 统一状态绑定、布局与浏览器位图窗口。两者实际常驻差值待测。 |
| WinUI 3 | 原生 UI 可行，多一套 Windows App SDK 部署依赖。首版控件和窗口需求由已可枚举的 Desktop Runtime 覆盖。[Windows App SDK 部署](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/deploy-overview) |
| Electron 或以 WebView2 渲染整个面板 | Web UI 便于扩展，打开面板时会引入浏览器及渲染进程。首版采用原生面板以省去这层长期随面板运行的开销。[Electron 进程模型](https://www.electronjs.org/docs/latest/tutorial/process-model) · [WebView2 进程模型](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/process-model) |

### 交互终端

**选 Windows 原生控制台独立窗口，以系统 Console Host 的 VT 模式为基线，实际会话由受管 Linux PTY 承载。** 面板按需启动只做会话附着和输入输出的固定 Windows 客户端。它向当前 Windows 登录会话授权的宿主申请附着已核验的产品代次。可信 Linux 侧在该代次私有 `devpts` 中创建 PTY，校验从端归属和描述符，由守卫降权后启动终端 shell 及其子进程。宿主保留管理、业务、文件原有通道，终端附着使用独立的非 TTY 数据通道，限制为输入输出、窗口尺寸及可信退出结果。所有命令只交给 Linux PTY，附着失败则关闭通道并返回错误。[原生控制台窗口](https://learn.microsoft.com/en-us/windows/console/creation-of-a-console) · [Windows VT](https://learn.microsoft.com/en-us/windows/console/console-virtual-terminal-sequences) · [Linux PTY](https://man7.org/linux/man-pages/man7/pty.7.html) · [私有 devpts](https://www.kernel.org/doc/html/next/filesystems/devpts.html)

关闭终端窗时退出 Windows 附着客户端。仍有效的 Linux PTY 由环境监督侧持有，继续收取输出并保留有界的近期记录，重新附着时复核代次并恢复尺寸与状态。显式停止回收会话。终端输出按不可信数据处理，验证常用 VT、颜色、中文、全屏 TUI、调整大小和 Ctrl+C，拒绝由负载输出触发的宿主剪贴板、打开链接或执行请求。[P3-04 与 P3-09 验收](../../TASKS.md#p3-轻量工作台)

独立窗口复用系统渲染器，终端关闭时仅支付有任务需要的 PTY 和有限输出成本。Windows Terminal 有更成熟的窗口体验，作为首版依赖还要处理额外安装及配置。内嵌 xterm.js 与 WebView2 便于同窗交互，代价是引入 WebView2 进程组。首版采用独立原生窗口，验证 Claude Code 的实际 VT 交互后复核兼容性。[Windows Terminal 安装条件](https://learn.microsoft.com/en-us/windows/terminal/install) · [xterm.js 项目](https://github.com/xtermjs/xterm.js) · [WebView2 进程模型](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/process-model)

### 按需隔离浏览器

**选 Alpine x86-64 的 Firefox，使用 TigerVNC Xvnc 创建私有虚拟画面，Windows WPF 窗口经 RFB 显示。** 上游 v3.24 索引可核对 `firefox 160.0-r0` 和提供 `Xvnc` 的 `tigervnc 1.16.2-r0`。P3-07 固定实施时实际安装的包、版本和摘要，核对安全更新与所需依赖。启动限于单个浏览器会话和该会话的私有显示进程，软件渲染和画面传输开销只在打开期间产生。浏览器关闭后经正常退出保存资料，监督组件回收其子进程、Xvnc、图形通道和观看窗口。[Alpine Firefox x86-64 索引](https://pkgs.alpinelinux.org/packages?branch=v3.24&name=firefox) · [Alpine Firefox 构建配方](https://github.com/alpinelinux/aports/blob/3.24-stable/community/firefox/APKBUILD) · [Alpine TigerVNC 包](https://pkgs.alpinelinux.org/package/v3.24/community/x86_64/tigervnc)

- **画面与输入**采用 X11 私有本地套接字和 Xvnc 的私有 RFB Unix 套接字。可信中继只附着受保护的本会话端点，经宿主发起、绑定产品及代次的专用非 TTY 通道连接观看窗口。Windows 侧按受限 RFB 子集处理握手、增量画面和键鼠，限制消息、画面、缓冲区和刷新成本。两侧拒绝剪贴板与附加转发，TCP 监听关闭，窗体只显示像素，不解析网页或代开链接。浏览器地址栏和登录交互留在私有画面中。[Xvnc 套接字与剪贴板选项](https://tigervnc.org/doc/Xvnc.html) · [RFB 协议](https://datatracker.ietf.org/doc/html/rfc6143)
- **执行与资料**由可信启动器核验 Firefox 及其子进程的非 root 身份、能力、代次、seccomp 和隔离归属。浏览器使用产品 ext4 上独立的持久资料目录，选在项目导入导出及 Windows 共享范围之外。浏览器关闭和环境正常停止都保留资料。认证回调与开发预览限定在受管网络内，首选该代次私有回环，宿主侧无自动端口发布或外部协议代办。[G2 持久化证据](../P2-09/README.md#持久化) · [P3-07、P3-08 与 P3-10 验收](../../TASKS.md#p3-轻量工作台)
- **业务出口**采用现有私有 SOCKS5 和网关 DNS，Firefox 使用代理解析域名并关闭内置 DoH，本地预览只给同一私有网络明确的回环地址放行。出口限制由可信守卫、网络隔离和网关许可强制。P3-07 验证配置失效或代理设置被清空时外网直连被拒绝，再用多源合成 HTTPS 页面验证并行连接和 DNS。原型每条业务通道串行处理请求，若影响页面与登录，只在原通道的目标校验、手选节点和许可撤销约束下补足有界并发。[原型 SOCKS5 通道](../P1-10/README.md#实现和边界) · [网关 DNS](../P1-11/README.md) · [Firefox 代理策略](https://firefox-admin-docs.mozilla.org/reference/policies/proxy/) · [Firefox DoH 策略](https://firefox-admin-docs.mozilla.org/reference/policies/dnsoverhttps/)
- **浏览器自身沙箱**须在实际包上验证。G2 原型拒绝普通负载新建用户命名空间。Firefox 上游分别探测用户命名空间及 seccomp，在前者不可用时跳过依赖它的分支，仍有独立的内容沙箱路径。P3-07 在私有显示、软件渲染和实际业务配置下核验 Firefox 内容进程是否加载自身过滤器，同时维持 G2 的非 root、零能力、`NoNewPrivs` 与禁止创建或加入其他命名空间等条件。若二者无法同时满足，浏览器接入留在待验证，关闭沙箱、加权限及转交宿主浏览器均排除。[G2 负载权限证据](../P1-14/README.md) · [Firefox 沙箱能力探测](https://searchfox.org/firefox-main/source/security/sandbox/linux/SandboxInfo.cpp) · [Firefox 启动隔离](https://searchfox.org/firefox-main/source/security/sandbox/linux/launch/SandboxLaunch.cpp)

| 候选 | 取舍 |
| --- | --- |
| Firefox 与私有 Xvnc | 只在窗口开启期间承担浏览器、软件渲染和像素传输开销。需要实现并验收受限图形通道、焦点与登录交互。 |
| Chromium 与私有显示 | 同样可以按需呈现，Linux 的命名空间或 setuid 沙箱和现有降权约束有更直接的兼容风险。首选 Firefox 验证。[Chromium Linux 沙箱](https://chromium.googlesource.com/chromium/src/+/main/docs/linux/sandboxing.md) |
| 直接使用 WSLg | 可复用成熟窗口呈现，向发行版投影显示和音频端点，并带有剪贴板集成。直接接入需扩大当前受管负载可达的系统图形服务，选择会话私有画面。[WSLg 架构](https://github.com/microsoft/wslg#wslg-architecture-overview) |
| Windows 浏览器、宿主 WebView2 或完整 Linux 桌面 | Windows 渲染的业务进程与资料落在 G2 Linux 启动链之外，完整桌面会增加会话组件并超出首版范围。两者均排除。 |

## 验收与后续验证

本轮按 P3-01 完成交付核对，G2 前置通过，三项方案和取舍齐备，P1-17 数值已与归档 CSV 逐项对照，首版选择限定在轻量面板、单终端和按需浏览器。复核输入使用仓库证据、上游资料与本地只读版本查询。运行结果与新增资源开销归入下列原有任务。[任务表](../../TASKS.md#p3-轻量工作台)

| 任务 | 接入时验证 |
| --- | --- |
| P3-02、P3-03 | 当前 Windows 与 Desktop Runtime 上实际启动，状态来自管理端，启停及错误时核验代次与权限。 |
| P3-04、P3-09 | 普通用户与子进程的 PTY 归属、输入输出、行列与退出结果。重复附着、关窗后任务继续、终端通道丢失和定向停止覆盖正常及失败路径。 |
| P3-07、P3-08、P3-10、P3-12 | 先用合成站点验证浏览器内容沙箱、同一手选节点的业务和 DNS、多源加载、私有预览、故障关闭、受保护目标拒绝、观看通道权限与其他 WSL 正向对照，再验证真实 Claude 授权及两种项目的持久化流程。 |
| P4-01 至 P4-05 | 在其他 WSL 保持运行、同一节点、任务、组件版本和冷暖条件下配对测量。先记录面板、终端与浏览器开关前后的 Windows 私有提交、Linux PSS、共享 VM 工作集及停止后的进程回收。再看构建、测试、终端交互和浏览器开启时的 CPU 与任务耗时，最后分别测面板首帧、终端提示符、浏览器首个可操作画面及联网许可时间。真实项目和数值门槛按 P4-01 确定。 |
