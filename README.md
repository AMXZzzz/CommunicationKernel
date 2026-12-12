# CommunicationKernel

企业级上位机通信内核（.NET 10）。协议解析与物理连接只发生在现场宿主，
UI 只持有 `route_id` 与 SDK DTO。

支持 Modbus（TCP / RTU / ASCII）、Panasonic MEWTOCOL、Siemens S7，
介质为 TCP 与串口，协议以 DLL 插件形式加载。单进程实测可支撑 120 台 PLC 满负荷并发。

## 文档

| 文件 | 内容 | 什么时候看 |
|------|------|---|
| 本 README | 怎么跑、怎么构建、分层一览 | 第一次接触这个仓库 |
| [`规范.md`](规范.md) | 金字塔红线、结构纪律、**事故档案**、易错语义、仓库约定 | **改代码前先读第一节与第七节** |
| [`架构.md`](架构.md) | 逐项目、逐类、逐方法的实现与调用链；端到端时序 | 要看懂某段代码在干什么 |
| [`部署-Linux与树莓派.md`](部署-Linux与树莓派.md) | 现场网关发布、监听、串口、systemd、公网中转 | 要把它装到现场 |
| [`打包发布-Windows安装包.md`](打包发布-Windows安装包.md) | Windows 安装向导：Web 版与桌面版两个包的打包、升级、卸载 | 要发给别人装 |
| [`tools/从站仿真器/README.md`](tools/从站仿真器/README.md) | 假 PLC：三个从站仿真器怎么构建、怎么跑 | 手头没有真设备要联调 |
| [`.github/copilot-instructions.md`](.github/copilot-instructions.md) | 助手硬约束（与结构纪律同源） | 让 AI 改这个仓库之前 |

## 金字塔（L0 → L7）

依赖只允许向下。唯一的反向流是 `EngineRuntime.RouteStatusChanged`（下层发布、上层订阅）。

```
L7  UI.Wpf / UI.WebMaster     渲染与编排；I/O 只经服务接口
L6  Hosting.Sdk / Hosting.App 唯一入口。Sdk 零工程引用；App 托管 Runtime + gRPC
L5  Core.EngineRuntime        路由生命周期、链路巡检、单次重连
L4  Core.EngineRouter         路由表 + 同键读合并；读写互斥在 RouteEntry
L3  Plugin.Context            ALC 隔离加载，只认 Core.Abstractions
L2  Plugins.Protocol.*        协议知识全部封在这里
L1  Core.Transport + 传输插件 字节级收发（Tcp / Serial）
L0  Core.Abstractions         契约根，零工程引用
```

## 运行形态

| | Web 版 | 桌面版 | 现场网关 |
|---|---|---|---|
| 谁持有引擎 | `UI.WebMaster` 同进程带上 `Hosting.App` | `UI.Wpf` 同进程带起引擎（地址是本机回环时） | 独立 `Hosting.App.exe` |
| 口 | Blazor `:64000`，gRPC 仅在专用回环端口 `:5000` | gRPC `127.0.0.1:5000`，**只绑回环** | 默认回环 h2c `:5000`；跨机使用 Kestrel HTTPS 和控制令牌 |
| UI 怎么连 | `HostingClient` → `127.0.0.1:5000` | `HostingClient` → 设置里的地址 | 远程 WPF / SDK 使用现场网关的 HTTPS 地址 |
| 适用 | 本机监控、手机同一 WiFi | 单机上位机 | 树莓派网关 + 办公室桌面版；多台上位机 |

本机同时只能有一份引擎，由全机唯一的宿主互斥量保证：
- **后开的连先开的**：Web 版、桌面版抢不到就不起自己的引擎，直接连已经在跑的那个（两份引擎对同一批 PLC 下发是危险的）；
  引擎归先开的那个程序，它退出后后开的那个显示「未就绪」，重启即自己带起；
- `Hosting.App.exe` 本身就是引擎，抢不到就拒绝启动；
- 桌面版的地址指向别的机器时也只连接、不在本机起。

跨机连接独立宿主时，Kestrel 需配置客户端信任的服务端证书，并设置宿主环境变量 `Hosting__RemoteAccessToken`。在 WPF 设置或 SDK 构造参数中填网关的 HTTPS 地址，客户端环境变量 `CK_GRPC_SERVER` 填同一 HTTPS 源（协议、主机和端口），`CK_GRPC_TOKEN` 填匹配的令牌。配置步骤见[Linux 网关远程连接](部署-Linux与树莓派.md#第-2-步配置远程-https-和控制令牌)。

两个上位机即使与引擎同进程，也一律经 gRPC 回环访问它，不直接调引擎类型。
第三方嵌入直连 `EngineRuntime`（`StaticRouteAssemblyService`）见部署文档形态 A。

## 怎么跑

```bash
# 本机上位机（托盘 + 浏览器 :64000，内嵌 gRPC 仅监听回环）
dotnet run --project CommunicationKernel.UI.WebMaster

# 桌面版：单独开时自带引擎；本机已开着 Web 版时共用它的引擎（默认地址 http://localhost:5000）
dotnet run --project CommunicationKernel.UI.Wpf

# 无界面现场网关（不要和 WebMaster 同时开）
dotnet run --project CommunicationKernel.Hosting.App
```

Web：`http://localhost:64000`，同一 WiFi 手机 `http://<电脑IP>:64000`。
不要把 Web 口改成 `5000`。配置在各 exe 旁 `config/`，互不影响。
全国访问 Web：车间照常跑 WebMaster，公网 1Panel/宝塔只做 HTTPS 中转，步骤见 [部署文档 · 公网中转](部署-Linux与树莓派.md#公网中转全国访问-web)。

**配好就会自动连，断开会一直断着。** Web 与 WPF 同一套规则（两端各自实现，退避与保持各由自己的 `RouteAutoConnectTracker` 记账）：

- 设备配置保存后，后台每 5 秒对账一次，把「本地有配置、宿主上没有」的设备注册上去；
  连不上按 10 → 20 → 40 → 60 秒退避，PLC 上电后自己接上，不必逐台点「连接」。
  桌面版「添加」还会当场注册一次；Web 新设备可选「保存，后台自动连接」或「保存并立即连接」。编辑宿主上已有的路由时，「保存并重连」使新参数立即生效。
- 「断开」会从宿主**注销**路由（真的松开串口与 socket），配置保留。当前版本宿主统一记录人工暂停，重启后仍生效。点「连接」或「一键连接」恢复；连接旧版宿主时，本端暂停仅在当前运行期间有效。
- 「一键断开」连同正在后台重试的设备一起保持住——检修、换线时上位机不会再去抢串口。

## 协议（对照用，UI 禁止硬编码此表）

清单运行时来自 `QueryProtocols`。

| ProtocolId | 介质 | 默认端口 | 站号 |
|---|---|---|---|
| `raw-tcp` | Tcp | 按设备填写 | 无 |
| `modbus-tcp` | Tcp | 502 | 要 |
| `modbus-rtu` / `modbus-ascii` | Serial / Tcp | — | 要 |
| `panasonic-mewtocol` | Serial / Tcp | 9094 | 要（1–99） |
| `siemens-s7-1200` / `siemens-s7-200smart` | Tcp | 102 | 不要 |

Panasonic **没有** `-tcp` / `-serial` 后缀。地址格式见 [`规范.md` 第五节](规范.md#五协议地址)。
传输字面量只有 **`Tcp` / `Serial`**。

串口三层命名：引擎 `SerialPortInfo` · gRPC `SerialPortDescriptor` · SDK `SerialPortDto`。

protobuf 只有一份：[`Protos/V1/hosting.proto`](Protos/V1/hosting.proto)。

## 插件

协议与传输都是插件，从 exe 旁的 `plugins/` 目录经 `AssemblyLoadContext` 隔离加载，**重启生效**。

> **共享契约的四个 DLL 永远不能出现在 `plugins/` 里。**
> ALC 会为它们造出第二份类型，插件实现的 `IProtocolDriverFactory` 与宿主认识的不是同一个接口，
> 于是**所有插件静默注册失败**——没有异常、没有日志，只是协议列表变空。
> 启动日志里的「已加载 N 个协议」为 0 时先查这个。

## 构建与测试

```bash
dotnet build CommunicationKernel.slnx -c Release
dotnet test CommunicationKernel.slnx -c Release
```

三套测试：

| 工程 | 覆盖 | 目标框架 |
|---|---|---|
| `CommunicationKernel.Tests` | 引擎、路由、插件、SDK、公共 API 基线 | `net10.0` |
| `CommunicationKernel.Tests.WebMaster` | Web 版的服务与存储（可见 WebMaster 的 internal 成员） | `net10.0-windows` |
| `CommunicationKernel.Tests.Wpf` | 桌面版的服务、存储、ViewModel 与表单模型（不含 XAML 视图） | `net10.0-windows` |

`TreatWarningsAsErrors=true`——未使用的 using、未使用的参数、不可达代码都会让构建失败。
两个上位机（Web 版带 WinForms 托盘）与它们的测试工程都是 `net10.0-windows`，只能在 Windows 构建；
引擎、插件、SDK 与 `Hosting.App` 是 `net10.0`，可在 Linux / 树莓派上构建运行。

改 `Hosting.Sdk` / `Core.EngineRuntime` 公共 API 须同步 `Tests/ApiBaselines/`：

```bash
UPDATE_API_BASELINE=1 dotnet test CommunicationKernel.Tests -c Release --filter PublicApiSurface
```

PowerShell 里写作 `$env:UPDATE_API_BASELINE='1'; dotnet test …`。

> 视图层（XAML、Razor 页面）没有自动化测试。改了界面之后要在真程序上走一遍：
> 桌面版用 UIAutomation 脚本点控件、读文字、截图；Web 版用浏览器；需要设备时用 `tools/从站仿真器/` 里的假 PLC。

## 仓库约定

- **行尾由 `.gitattributes` 强制**：默认 CRLF；`*.sh` / `*.yml` / `ApiBaselines/*.txt` 为 LF。
  `.sh` 带 CRLF 会让树莓派上的脚本报 `bad interpreter` 而无法执行。
  改 `.gitattributes` 必须同步改 `.editorconfig`。
- 源文件为 UTF-8。含中文的文件已在 `.gitattributes` 里显式声明为 `text`，避免被 git 的二进制启发式误判后损坏内容。
- 代码风格由 `.editorconfig` + `EnforceCodeStyleInBuild` 约束，违规在构建期可见。

远程：`https://github.com/AMXZzzz/CommunicationKernel.git`
