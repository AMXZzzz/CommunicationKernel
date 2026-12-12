# 部署到 Linux / 树莓派

本文覆盖两种部署形态。先确定你属于哪一种，再往下读对应章节——两者的产物、
依赖和排障方式都不同。

> **最常见的场景直接看这里** → [实战走查：树莓派当现场网关，远端电脑当上位机](#实战走查树莓派当现场网关远端电脑当上位机)
> 那一节是从发布到验证的完整六步，把散在下面各章的配置串成了一条线。

---

## 目录

- [两种形态对照](#两种形态对照)
  - [怎么选](#怎么选)
- [形态 A：把内核当 SDK 嵌进上位机](#形态-a把内核当-sdk-嵌进上位机)
  - [发布](#发布)
- [形态 B：独立宿主 Hosting.App](#形态-b独立宿主-hostingapp)
  - [产物结构](#产物结构)
- [实战走查：树莓派当现场网关，远端电脑当上位机](#实战走查树莓派当现场网关远端电脑当上位机)
  - [第 1 步：发布、传输、安装到树莓派](#第-1-步发布传输安装到树莓派)
  - [第 2 步：配置远程 HTTPS 和控制令牌](#第-2-步配置远程-https-和控制令牌)
  - [第 3 步：放行防火墙并确认网络可达](#第-3-步放行防火墙并确认网络可达)
  - [第 4 步：装成 systemd 服务](#第-4-步装成-systemd-服务)
  - [第 5 步：PC 侧指向树莓派](#第-5-步pc-侧指向树莓派)
  - [第 6 步：配设备时注意「串口是谁的串口」](#第-6-步配设备时注意串口是谁的串口)
  - [验证清单](#验证清单)
  - [这个场景专属的坑](#这个场景专属的坑)
- [串口权限](#串口权限)
  - [树莓派板载串口的额外两步](#树莓派板载串口的额外两步)
  - [设备名稳定性](#设备名稳定性)
- [监听地址与暴露面](#监听地址与暴露面)
- [systemd 服务](#systemd-服务)
- [升级与回滚](#升级与回滚)
  - [升级](#升级)
  - [回滚](#回滚)
  - [设备配置去哪了](#设备配置去哪了)
  - [卸载](#卸载)
- [公网中转：全国访问 Web](#公网中转全国访问-web)
  - [拓扑](#拓扑)
  - [第 1 步：车间照常跑 WebMaster](#第-1-步车间照常跑-webmaster)
  - [第 2 步：公网机只留一套面板](#第-2-步公网机只留一套面板)
  - [第 3 步：公网机装 frps（隧道的服务器那半边）](#第-3-步公网机装-frps隧道的服务器那半边)
  - [第 4 步：车间侧开启内网穿透（WebMaster 直接托管 frpc）](#第-4-步车间侧开启内网穿透webmaster-直接托管-frpc)
  - [第 5 步：1Panel / 宝塔反代 HTTPS](#第-5-步1panel--宝塔反代-https)
  - [第 6 步：在 WebMaster 里开启反代支持（最容易漏）](#第-6-步在-webmaster-里开启反代支持最容易漏)
  - [必须加上的两件事](#必须加上的两件事)
- [管理面板 ck](#管理面板-ck)
  - [安装](#安装)
  - [界面](#界面)
  - [几个值得先用的](#几个值得先用的)
  - [两条设计约定](#两条设计约定)
- [从 Windows 传文件到 Linux：行尾](#从-windows-传文件到-linux行尾)
- [排障速查](#排障速查)

---

## 两种形态对照

| | 形态 A：SDK 嵌入 | 形态 B：独立宿主 |
|---|---|---|
| 上位机在哪 | 与 PLC 通讯的同一台机器 | 另一台机器 |
| 进程数 | 1（Web 版 / 桌面版自带引擎，或自有程序直连） | 2（上位机 + Hosting.App） |
| 通讯方式 | 进程内 Runtime，或 Web 版 / 桌面版的回环 gRPC | HTTPS 上的 HTTP/2 gRPC，使用控制令牌 |
| 插件目录 | 嵌入 SDK 时不需要；Web 版 / 桌面版需要 | 需要 |
| 协议解析发生在 | 上位机进程内 | **Hosting.App 所在机器** |
| 典型场景 | 树莓派上跑控制程序直连 PLC | 现场网关 + 远端上位机 |

### 怎么选

用一句话判断：**跑界面的那台机器，是不是就是接 PLC 那台？**

- **是** → 形态 A。Windows 本机监控用 Web 版（`UI.WebMaster`）或桌面版（`UI.Wpf`），两者都已内嵌宿主。
  树莓派上自有控制程序直连 PLC 则引用 `Core.EngineRuntime`，不需要 gRPC。
- **不是** → 形态 B，直接看 [实战走查](#实战走查树莓派当现场网关远端电脑当上位机)。
  最典型的就是「树莓派在车间接 PLC，人在办公室用电脑看」。

多台上位机同时访问同一批 PLC 时只能用形态 B——
形态 A 里每个进程各自持有串口/socket，两个进程会直接抢同一个句柄。
（同一台 Windows 上同时开 Web 版和桌面版不算：后开的那个发现本机已有引擎，就共用它，不会再起一份。）

---

## 形态 A：把内核当 SDK 嵌进上位机

有界面的本机监控走 Web 版 `UI.WebMaster` 或桌面版 `UI.Wpf`（同进程带起引擎，不必再开 Hosting.App.exe）。

下面是**无界面程序**直连 PLC 的写法：不经过 gRPC，编译期交出工厂。
树莓派控制程序属于这一类。

```xml
<ItemGroup>
  <ProjectReference Include="../CommunicationKernel.Core.EngineRuntime/CommunicationKernel.Core.EngineRuntime.csproj" />
  <ProjectReference Include="../CommunicationKernel.Plugins.Protocol.Modbus/CommunicationKernel.Plugins.Protocol.Modbus.csproj" />
  <ProjectReference Include="../CommunicationKernel.Plugins.Transport.SerialPort/CommunicationKernel.Plugins.Transport.SerialPort.csproj" />
</ItemGroup>
```

```csharp
// 工厂由调用方直接提供，全程不触碰文件系统
var assembly = new StaticRouteAssemblyService(
    transportFactories: new ITransportFactory[] { new SerialPortTransportFactory() },
    protocolFactories:  new IProtocolDriverFactory[] { new ModbusRtuProtocolDriverFactory() });

await using var engine = new EngineRuntime(
    assembly,
    new RouterOrchestrator(new ConnectionRouter(), new ReadCoordinator()));

await engine.RegisterRouteAsync(new RegisterRouteCommand {
    RouteId       = "plc-1",
    ProtocolId    = "modbus-rtu",
    TransportKind = "Serial",
    SerialPort    = "/dev/ttyUSB0",
    BaudRate      = 9600,
    Station       = "1"
}, ct);

var read = await engine.ReadByRouteIdAsync("plc-1", "40001", 2, ct);
```

这条路径没有插件目录，因此也就没有插件目录带来的一整类故障：
共享契约泄漏、工作目录漂移、目录权限。协议集合在编译期就定死了，
换协议要重新编译——这是刻意的取舍。

需要不重新编译就扩展协议时，改用 `PluginRouteAssemblyService`（形态 B 用的那个），
两者实现同一个 `IRouteAssemblyService`，可直接替换。

### 发布

```bash
dotnet publish YourApp.csproj -c Release -r linux-arm64 --self-contained true -o ./out
```

树莓派 64 位系统用 `linux-arm64`；32 位（含 Raspberry Pi OS 的 32 位版）用 `linux-arm`。
搞错 RID 时程序会直接起不来，报的是 exec 格式错误，不指向 RID。

---

## 形态 B：独立宿主 Hosting.App

```bash
dotnet publish CommunicationKernel.Hosting.App/CommunicationKernel.Hosting.App.csproj \
  -c Release -r linux-arm64 --self-contained true -o ./publish/linux-arm64
```

`--self-contained true` 让产物自带运行时，目标机不必预装 .NET。
代价是体积约 100 MB。

### 产物结构

```
publish/linux-arm64/
├── CommunicationKernel.Hosting.App          # 可执行 apphost
├── appsettings.json
├── CommunicationKernel.Core.Abstractions.dll        ┐
├── CommunicationKernel.Core.Protocol.dll   │ 四个共享契约
├── CommunicationKernel.Core.Transport.dll  │ 必须在这一层
├── CommunicationKernel.Plugin.Context.dll           ┘
└── plugins/
    ├── CommunicationKernel.Plugins.Protocol.Modbus.dll        # TCP / RTU / ASCII 三个变体同处一个程序集
    ├── CommunicationKernel.Plugins.Protocol.Panasonic.dll     # MEWTOCOL，TCP 与串口共用 ProtocolId
    ├── CommunicationKernel.Plugins.Protocol.FreeProtocol.dll # raw-tcp 自由协议
    ├── CommunicationKernel.Plugins.Protocol.Siemens.S7.dll    # S7-1200 + S7-200Smart 两个工厂
    ├── CommunicationKernel.Plugins.Transport.Tcp.dll
    ├── CommunicationKernel.Plugins.Transport.SerialPort.dll
    └── runtimes/linux-arm64/native/libSystem.IO.Ports.Native.so
```

**四个共享契约绝不能出现在 `plugins/` 下。** 插件用独立 `AssemblyLoadContext`
加载，`AssemblyDependencyResolver` 优先在插件目录内解析依赖；契约一旦在那里
出现，插件就会加载到自己那一份类型，它的 `IProtocolDriverFactory` 与宿主的
将是两个不同类型，`IsAssignableFrom` 判定失败——**所有插件静默注册不上，
不抛任何异常**，表现为「协议列表是空的」。CI 有专门的作业守这条。

---

## 实战走查：树莓派当现场网关，远端电脑当上位机

这是形态 B 最常见的落法，也是唯一一种「PLC 在车间、人在办公室」的做法。
先看清两边各跑什么：

```
   车间（树莓派）                          办公室 / 中控室（Windows PC）
┌───────────────────────────┐          ┌──────────────────────────────┐
│ Hosting.App               │          │ UI.Wpf 或使用 Hosting.Sdk 的程序 │
│  ├─ plugins/ 协议与传输   │◄────────►│  └─ Hosting.Sdk (HostingClient)    │
│  └─ Kestrel :5000 (TLS)   │  gRPC    │                              │
└──────────┬────────────────┘  HTTP/2  └──────────────────────────────┘
           │ 串口 / 以太网
      ┌────▼────┐
      │  PLC 群 │
      └─────────┘
```

**分工要点：树莓派离 PLC 近，PC 上不需要任何插件。** 协议解析全部发生在树莓派上，
PC 侧只有 `Hosting.Sdk`，收发的是 `route_id` 和字节，不认识任何协议。
这也意味着 PC 换成 Mac、平板或另一台树莓派都不影响——它们都只是 gRPC 客户端。

### 第 1 步：发布、传输、安装到树莓派

分三小步：在**开发机**上发布 → 把整个文件夹传到树莓派 → 装到 `/opt`。

> **安装目录统一用 `/opt/communication-kernel`。**
> 下面的 systemd 单元、升级脚本、排障命令全部以它为准。
> 装到 `~/ck` 之类的家目录也能跑，但 systemd 的 `User=` 一换就会因权限问题起不来，
> 而且家目录在有些镜像上是加密的，开机时 systemd 比解密更早启动，直接找不到文件。

#### 1.1 发布（在开发机上，不是在树莓派上编译）

VS 里：右键 `CommunicationKernel.Hosting.App` → 发布 → 选「树莓派-linux-arm64」→ 发布。
32 位系统改选「树莓派-linux-arm」（`Properties/PublishProfiles/` 里两份都有）。

命令行等价写法：

```bash
dotnet publish CommunicationKernel.Hosting.App/CommunicationKernel.Hosting.App.csproj -c Release -r linux-arm64 --self-contained true
```

产物在 `CommunicationKernel.Hosting.App\bin\Release\net10.0\linux-arm64\publish\`,
约 107 MB（自包含运行时占绝大部分）。

**传之前先确认插件在**，这一步漏了的表现是「协议列表是空的」：

```bash
ls CommunicationKernel.Hosting.App/bin/Release/net10.0/linux-arm64/publish/plugins/
```

应当看到交付清单中的 6 个插件 DLL（Modbus / Panasonic / FreeProtocol / Siemens.S7 / Tcp / SerialPort）。同时确认**四个共享契约在主目录、不在 `plugins/` 下**——
`Core.Abstractions`、`Core.Protocol`、`Core.Transport`、`Plugin.Context`。
原因见[产物结构](#产物结构)。

> 目录里的 `.pdb` 和 `createdump` 不用删。加起来不到 300 KB，
> 省不下什么，而留着 `.pdb` 能让崩溃堆栈带上行号——现场排查时这个很值。

#### 1.2 传到树莓派

**方式一：PowerShell 里直接 scp**（Windows 10/11 自带 OpenSSH 客户端，无需装任何东西）

```powershell
scp -r "CommunicationKernel.Hosting.App\bin\Release\net10.0\linux-arm64\publish\*" pi@192.168.1.50:/tmp/ck-new
```

传之前先在树莓派上建好中转目录：

```bash
mkdir -p /tmp/ck-new
```

**方式二：WinSCP / FileZilla**，协议选 SFTP，拖进 `/tmp/ck-new` 即可。

**方式三：U 盘**。现场没网时用这个：把 `publish` 整个目录拷进 U 盘，插到树莓派上，
然后 `cp -r /media/pi/<U盘名>/publish/* /tmp/ck-new/`。

#### 1.3 安装到 /opt

```bash
sudo mkdir -p /opt/communication-kernel
sudo cp -r /tmp/ck-new/* /opt/communication-kernel/
sudo chown -R pi:pi /opt/communication-kernel
sudo chmod +x /opt/communication-kernel/CommunicationKernel.Hosting.App
rm -rf /tmp/ck-new
```

`chmod +x` 不能漏——Windows 文件系统不带 Unix 执行位，
经 scp/U 盘过来的可执行文件默认是不可执行的，
直接跑会报 `Permission denied`,而这个错看不出是权限位的问题。

要用串口的话再加一步（**改完必须重新登录才生效**）：

```bash
sudo usermod -aG dialout pi
```

#### 1.4 先手动跑一次，确认能起来

装成服务之前先前台跑一次，有问题时错误直接打在屏幕上：

```bash
cd /opt/communication-kernel && ./CommunicationKernel.Hosting.App
```

看到 `Now listening on:` 和 `已加载 N 个协议` 就说明装对了，`Ctrl+C` 停掉，继续第 2 步。

> **RID 选错的表现在这一步暴露**：报 `cannot execute binary file: Exec format error`。
> 64 位系统（`uname -m` 为 `aarch64`）用 `linux-arm64`,
> 32 位（`armv7l`）用 `linux-arm`。错误信息本身不会提示你 RID 不对。

### 第 2 步：配置远程 HTTPS 和控制令牌

独立宿主默认在本机使用 `http://localhost:5000`。跨机示例使用 `https://plc-gateway.example.internal:5000`。将这个示例名称换成客户端可以解析、且在服务端证书 SAN 中的主机名。

在树莓派准备包含服务端私钥的 PFX，并授予运行服务的账号读取权限。让客户端信任签发该证书的 CA。创建服务配置文件：

```bash
sudo install -d -m 0750 /etc/communication-kernel
sudo touch /etc/communication-kernel/hosting.env
sudo chmod 0600 /etc/communication-kernel/hosting.env
sudoedit /etc/communication-kernel/hosting.env
```

填入以下内容。证书路径、PFX 密码和高随机度控制令牌均替换为现场实际值。通过安全渠道将同一控制令牌交给获准连接的客户端。

```ini
Kestrel__Endpoints__Grpc__Url=https://0.0.0.0:5000
Kestrel__Endpoints__Grpc__Protocols=Http2
Kestrel__Endpoints__Grpc__Certificate__Path=/etc/communication-kernel/gateway.pfx
Kestrel__Endpoints__Grpc__Certificate__Password=<PFX 密码>
Hosting__RemoteAccessToken=<现场控制令牌>
```

下方 systemd 单元通过 `EnvironmentFile` 加载该文件。更新证书或令牌后重启宿主。

### 第 3 步：放行防火墙并确认网络可达

```bash
sudo ufw allow from 192.168.1.0/24 to any port 5000 proto tcp
```

把示例网段换成获准访问的客户端网段。防火墙控制可达范围，宿主逐次校验远程 gRPC 请求的 TLS 连接和 Bearer 令牌。

在 PC 上确认能通（先确认网络层，再谈应用层）：

```bash
ping <树莓派IP>
```

### 第 4 步：装成 systemd 服务

现场设备会断电重启，手动 `./CommunicationKernel.Hosting.App` 起的进程活不过一次停电。
服务单元见下面「systemd 服务」一节，装完：

```bash
sudo systemctl enable --now communication-kernel
```

```bash
systemctl status communication-kernel
```

### 第 5 步：PC 侧指向树莓派

在 Windows 用户环境变量中设置下列两项，然后重新启动 WPF 或使用 SDK 的应用：

| 环境变量 | 现场值 |
|---|---|
| `CK_GRPC_SERVER` | `https://plc-gateway.example.internal:5000` |
| `CK_GRPC_TOKEN` | 与树莓派 `Hosting__RemoteAccessToken` 一致的控制令牌 |

在 WPF 的「系统设置」把 Host 地址填为同一个 HTTPS 地址，点「测试连接」，保存后重启。SDK 程序将该地址传给 `HostingClient`。只有当 HTTPS 目标的主机和端口与 `CK_GRPC_SERVER` 匹配时，SDK 才会发送令牌。客户端校验证书链与主机名。

WPF 优先使用 exe 旁 `config/settings.json` 中保存的地址。也可以在首次启动前将 `appsettings.json` 的 `Hosting.App:Address` 设为该 HTTPS 地址。切回 `http://localhost:5000` 并重启即可使用本机引擎。

WebMaster 始终经专用回环端口访问本机引擎。其他电脑可使用浏览器访问其 Web 界面。树莓派独立网关供远程 WPF 和 SDK 程序连接。

### 第 6 步：配设备时注意「串口是谁的串口」

设备管理页的串口下拉框列出的是**树莓派上的串口**，不是你这台 PC 的。

| 你在 PC 上看到 | 实际含义 |
|---|---|
| `/dev/ttyUSB0` | 树莓派上插的 USB 转串口 |
| `/dev/ttyAMA0` | 树莓派板载串口（需先关掉板载蓝牙，见下文） |
| 下拉框是空的 | 树莓派上没有串口设备，或当前用户不在 `dialout` 组 |

**不会**出现 `COM1` / `COM3`——那是你 PC 的串口，而通讯发生在树莓派上。
多个 USB 串口同时插着时，用 `/dev/serial/by-id/...` 的稳定路径，
别用 `ttyUSB0`：重启后编号会随枚举顺序对调。

设备管理页「添加」只把配置写到上位机本地，**不会**立刻连 PLC。
连不上电的设备也能先配好。真正建链走卡片上的「连接」
（内部是 `RegisterRoute`，失败则宿主路由表里不会有这一条）。

### 验证清单

按顺序排查，每一步都确认了再往下：

| 检查 | 命令 / 位置 | 期望 |
|---|---|---|
| 1. 服务活着 | 树莓派 `systemctl status communication-kernel` | `active (running)` |
| 2. 端口在听 | 树莓派 `ss -tlnp \| grep 5000` | 显示配置的非回环监听地址，如 `0.0.0.0:5000` |
| 3. 插件加载了 | 树莓派 `journalctl -u communication-kernel \| grep 已加载` | 七种协议，含 modbus-*、panasonic-mewtocol、raw-tcp 和 siemens-s7-* |
| 4. 网络可达 | PC `ping <树莓派IP>` | 有回包 |
| 5. gRPC 可达 | 上位机「系统设置 → 测试连接」 | 显示版本号与路由数 |
| 6. 设备能连 | 设备卡片点「连接」 | 状态灯变绿 |

### 这个场景专属的坑

| 现象 | 原因 | 处理 |
|---|---|---|
| 测试连接一直无响应，但 ping 通 | 还在绑 `localhost` | 第 2 步没做，或改完没重启服务 |
| WPF 测试连接失败，宿主返回 401 | TLS 或控制令牌条件未满足 | 核对宿主令牌、客户端两个环境变量和 HTTPS 目标，重启相应进程 |
| 客户端报 TLS 证书错误 | 名称、有效期或证书链校验失败 | 使用证书覆盖的网关名称并将签发 CA 安装到客户端信任库 |
| 协议下拉框是空的 | 插件没加载 | 查验证清单第 3 步；多半是四个共享契约被误拷进了 `plugins/` |
| 串口下拉框是空的 | 用户不在 `dialout` 组 | `sudo usermod -aG dialout $USER` 后**重新登录**（不重登不生效） |
| 连接报 `TransportIoError` | 树莓派到 PLC 这一段不通 | 在树莓派上直接 ping PLC，问题不在 PC 与树莓派之间 |
| 宿主重启后设备灯全灭 | 路由是宿主内存态，重启即空表 | 设备配置在上位机本地。Web 与 WPF 都每 5 秒自动对账补注册（手动「断开」过的除外） |
| 上位机重装后设备都不见了 | 配置在上位机 exe 旁 `config/`，不在树莓派 | 备份该 exe 目录下的 `config/`（`settings.json`、`devices.json` / `web-devices.json`、变量表） |

> **别把上位机装到树莓派上再远程桌面过去。** 那等于让树莓派同时跑
> 桌面环境、浏览器和通讯宿主，CPU 与内存都吃紧，通讯时序首先受影响。
> 树莓派只跑 Hosting.App，界面留在 PC 上——这正是形态 B 的意义。


## 串口权限

Linux 上串口设备属于 `dialout` 组，普通用户默认无权打开。
缺权限时的报错是 `Access to the port '/dev/ttyUSB0' is denied`，
不会提示是组的问题。

```bash
sudo usermod -aG dialout $USER
```

**改完必须重新登录**（或 `newgrp dialout`）才生效——组成员身份在会话建立时
就确定了，`usermod` 不影响已有会话。这是最常见的「照做了还是不行」。

确认设备：

```bash
ls -l /dev/ttyUSB* /dev/ttyAMA* /dev/serial0
dmesg | grep -i tty        # 插拔 USB 串口线后看内核认到了什么
```

### 树莓派板载串口的额外两步

树莓派的 GPIO 串口默认被系统占用，直接用会读到登录提示符而不是 PLC 响应。

1. **关掉串口控制台**：`sudo raspi-config` → Interface Options → Serial Port
   → 「login shell over serial」选 **No**，「serial port hardware」选 **Yes**。
2. **认准设备名**：`/dev/serial0` 是指向当前主串口的符号链接，比直接写
   `/dev/ttyAMA0` 或 `/dev/ttyS0` 稳妥——后两者指向哪个硬件会随
   树莓派型号和蓝牙是否启用而变。

USB 转串口适配器（CH340/CP2102/FTDI 等）不受以上影响，直接是 `/dev/ttyUSB0`。

### 设备名稳定性

多个 USB 串口同时插着时，`/dev/ttyUSB0` 和 `ttyUSB1` 的编号取决于枚举顺序，
重启后可能对调——接错 PLC 的后果比读不到数据严重得多。用 by-id 路径固定：

```bash
ls -l /dev/serial/by-id/
# usb-FTDI_FT232R_USB_UART_A50285BI-if00-port0 -> ../../ttyUSB0
```

配置里直接填 `/dev/serial/by-id/usb-FTDI_...-port0`。

---

## 监听地址与暴露面

| 连接 | 实际配置 |
|---|---|
| WebMaster 内嵌宿主 | gRPC 只监听本机回环专用端口，默认 `:5000`。浏览器访问 Web 口，默认 `:64000`。 |
| 独立宿主供本机应用使用 | 默认 `http://localhost:5000`，协议为 `Http2`。本机回环使用 h2c。 |
| 独立宿主接受远程 WPF / SDK | Kestrel 使用 HTTPS 和可信服务端证书，宿主设置 `Hosting__RemoteAccessToken`。客户端使用匹配的 HTTPS 地址、`CK_GRPC_SERVER` 和 `CK_GRPC_TOKEN`。 |

远程控制校验依据实际 TLS 连接。VPN、Web 登录和反向代理转发的 HTTPS 请求头均不能代替宿主的 TLS 与令牌配置。参数和证书路径见上方[第 2 步](#第-2-步配置远程-https-和控制令牌)。


---

## systemd 服务

`/etc/systemd/system/communication-kernel.service`：

```ini
[Unit]
Description=CommunicationKernel Hosting.App
# network-online 而非 network：仅 network 只保证网络栈起来了，
# 不保证拿到地址，绑定固定 IP 时会启动失败
After=network-online.target
Wants=network-online.target

[Service]
# simple 而非 notify：宿主未引入 Microsoft.Extensions.Hosting.Systemd，
# 不会发送就绪通知，用 notify 会让 systemd 一直等到超时判定启动失败
Type=simple
WorkingDirectory=/opt/communication-kernel
ExecStart=/opt/communication-kernel/CommunicationKernel.Hosting.App
Restart=always
RestartSec=5

# 必须属于 dialout，否则打不开串口。镜像用户不是 pi 时改成实际用户名
User=pi
SupplementaryGroups=dialout

Environment=DOTNET_ENVIRONMENT=Production
EnvironmentFile=-/etc/communication-kernel/hosting.env
# 日志直接进 journald，不用自己切割文件
StandardOutput=journal
StandardError=journal
SyslogIdentifier=comm-kernel

[Install]
WantedBy=multi-user.target
```

想升级成 `Type=notify`（让 systemd 准确知道服务何时真正就绪，
依赖它的其他单元才不会启动过早），需要给宿主加上：

```xml
<PackageReference Include="Microsoft.Extensions.Hosting.Systemd" Version="8.0.*" />
```

并在 `AppMain.cs` 里 `builder.Host.UseSystemd();`。两者缺一，`notify` 都会
让 systemd 等到超时。

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now communication-kernel
journalctl -u communication-kernel -f
```

---

## 升级与回滚

现场设备装完不是终点——改了配置、换了插件、修了 bug 都要重新部署。
关键是**升级失败时能立刻退回去**，产线不等人。

### 升级

思路：新版本先落到旁边，停服务 → 换目录 → 起服务。
停机窗口只有换目录那一瞬间。

```bash
sudo systemctl stop communication-kernel
sudo mv /opt/communication-kernel /opt/communication-kernel.bak
sudo mkdir -p /opt/communication-kernel
sudo cp -r /tmp/ck-new/* /opt/communication-kernel/
sudo chown -R pi:pi /opt/communication-kernel
sudo chmod +x /opt/communication-kernel/CommunicationKernel.Hosting.App
sudo systemctl start communication-kernel
```

**`appsettings.json` 会被新版本覆盖。** 里面有你改过的监听地址，
升级前先备份、升级后再放回去：

```bash
sudo cp /opt/communication-kernel.bak/appsettings.json /opt/communication-kernel/appsettings.json
sudo systemctl restart communication-kernel
```

> 更省事的做法：不改 `appsettings.json`,将远程端点、证书和令牌保存在 `/etc/communication-kernel/hosting.env`，由 [systemd 单元](#systemd-服务) 读取。
> 这样更新发布目录时会保留连接配置。

### 回滚

升级后起不来，一条命令退回上一版：

```bash
sudo systemctl stop communication-kernel && sudo rm -rf /opt/communication-kernel && sudo mv /opt/communication-kernel.bak /opt/communication-kernel && sudo systemctl start communication-kernel
```

确认新版本稳定运行几天后，再删掉备份：

```bash
sudo rm -rf /opt/communication-kernel.bak
```

### 设备配置去哪了

**不在树莓派上。** 设备清单、变量表、字节序这些都存在**上位机**本地
（该 exe 旁边的 `config/` 目录），
树莓派上的 Hosting.App 只持有内存态的路由表。

因此：

- 重装/升级树莓派**不会丢任何设备配置**
- 宿主重启后路由表是空的。Web 与 WPF 上位机都会每 5 秒自动对账，把设备重新 `RegisterRoute`
  （人手动「断开」过的设备除外，要等人点「连接」）。
  `RegisterRoute` 会真正建连接——PLC 当时不通，这条会失败并记日志，配置仍保留，按 10 → 20 → 40 → 60 秒退避重试。
- 反过来，重装上位机所在的电脑**会**丢配置——那台才需要备份
  该 exe 旁边的 `config/` 目录。

### 卸载

```bash
sudo systemctl disable --now communication-kernel
sudo rm /etc/systemd/system/communication-kernel.service
sudo systemctl daemon-reload
sudo rm -rf /opt/communication-kernel
```

---

## 公网中转：全国访问 Web

引擎和 PLC 仍在车间。公网服务器（1Panel / 宝塔）只做 **HTTPS 门口**：
把浏览器请求转到车间 WebMaster 的 `:64000`。`:5000` gRPC **不要**映射到公网。

```
手机 / 外地电脑
    │  https://你的域名
    ▼
公网机 Nginx（证书 + 反代）
    │  本机 127.0.0.1:16400   ← frps 从车间顶上来的口
    ▼
车间 WebMaster :64000（内嵌 gRPC 只监听回环，PLC 在旁边）
```

### 拓扑

| 机器 | 做什么 |
|---|---|
| 车间 Windows / 工控机 | 照常双击 `UI.WebMaster.exe`，防火墙放行本机 64000 给 frpc 即可 |
| 公网（1Panel 或宝塔，只留一套） | frps + Nginx HTTPS 反代 |
| 外地浏览器 | 打开域名，和连车间 WiFi 看到的是同一套界面 |

跨机 WPF 连接独立宿主的 HTTPS gRPC 地址，按第 2、5 步配置证书和控制令牌。WebMaster 的回环 gRPC 供本机使用。

### 第 1 步：车间照常跑 WebMaster

不改代码、不改端口。确认本机浏览器 `http://localhost:64000` 正常。
托盘常驻，关浏览器不会停引擎。

### 第 2 步：公网机只留一套面板

1Panel 和宝塔都会占 80/443。**只留一个当网站入口**，另一个改掉网站端口或卸掉。
域名 A 记录指到这台公网 IP，面板里给站点签发 Let's Encrypt。

### 第 3 步：公网机装 frps（隧道的服务器那半边）

隧道**必须两头都有**：车间侧 frpc 主动拨出去，公网侧 frps 接住。
WebMaster 只托管车间那半边，服务器这半边要自己装一次，装完基本不用再动。

**装法一：面板应用商店（推荐）**

1Panel 应用商店搜 `frp`，宝塔软件商店也有 frp 插件。装完在应用配置里填 `bindPort` 和 `auth.token` 即可，跳到本步末尾的验证。

> **面板装的 frps，端口未必是 7000。** 1Panel 会给应用分配自己的端口，
> 在应用的「参数」里显示为「服务端口」（Dashboard 端口是另一个，别填错）。
> 本文后面一律用 7000 举例，你要换成面板上实际显示的那个值——
> WebMaster 里填错端口的表现是隧道一直停在「已启动，连接中」，
> 日志里也不会有明确报错，只是连不上。
>
> 同样地，**安全组要放行的是那个实际端口**，不是 7000。

**装法二：自己下、自己跑 systemd**

```bash
# 按公网机架构选：amd64 常见，ARM 云主机用 arm64
FRP_VER=0.61.1
cd /tmp
wget https://github.com/fatedier/frp/releases/download/v${FRP_VER}/frp_${FRP_VER}_linux_amd64.tar.gz
tar -xzf frp_${FRP_VER}_linux_amd64.tar.gz
sudo mkdir -p /opt/frp
sudo cp frp_${FRP_VER}_linux_amd64/frps /opt/frp/
sudo chmod +x /opt/frp/frps
```

生成一个足够长的随机 token —— **这串东西是隧道的唯一凭据，别用弱口令**：

```bash
openssl rand -hex 24
```

写 `/opt/frp/frps.toml`：

```toml
bindPort = 7000

# 鉴权：车间 WebMaster 里必须填一模一样的一串
auth.method = "token"
auth.token = "把上面 openssl 生成的那串贴进来"

# 只允许车间那一个端口，别人拿到 token 也开不出别的隧道
allowPorts = [{ start = 16400, end = 16400 }]

# 隧道端口只绑回环，公网够不着。Nginx 在同一台机上，连 127.0.0.1 不受影响
proxyBindAddr = "127.0.0.1"
```

`allowPorts` 不是可选项：不写的话，任何知道 token 的人都能把**自己机器上的任意服务**顶到你这台公网机的任意端口上，等于白送一个跳板。

`proxyBindAddr` 同样不是可选项，而且比安全组可靠。**frps 默认把 remotePort 绑在 `0.0.0.0`**——
隧道一建立，16400 立刻出现在公网上，那是明文 HTTP，绕过了 Nginx 上的 HTTPS 与 Basic Auth，
拿到端口号就能直接操作 PLC。

只靠「安全组不放行 16400」来挡是脆弱的：安全组里任何一条宽松规则
（尤其是 `ALL/ALL 允许` 这种图省事加的）都会让它瞬间失效，而且失效时毫无征兆。
绑定回环是在源头上杜绝，不依赖任何外部配置保持正确。

装成开机自启：

```bash
sudo tee /etc/systemd/system/frps.service > /dev/null <<'EOF'
[Unit]
Description=frp server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=/opt/frp/frps -c /opt/frp/frps.toml
Restart=always
RestartSec=5
# 不需要 root：只监听 7000 和 16400，都在 1024 以上
User=nobody

[Install]
WantedBy=multi-user.target
EOF

sudo systemctl daemon-reload
sudo systemctl enable --now frps
```

**验证 frps 起来了：**

```bash
systemctl status frps --no-pager        # 应为 active (running)
ss -lntp | grep 7000                    # 应看到 7000 在监听
```

**安全组只放行 80 / 443 / 7000。**`16400` 千万不要对外开——它是明文 HTTP，
放开就等于绕过了 Nginx 上的 HTTPS 和 Basic Auth，直接裸奔。只让本机 Nginx 连它。

### 第 4 步：车间侧开启内网穿透（WebMaster 直接托管 frpc）

车间这半边不用自己写配置、不用自己开机自启 —— WebMaster 会生成 `frpc.toml`、
拉起进程、崩了自动重启、输出并入日志页，并在下次启动时清掉上次残留的 frpc 进程。

#### 为什么发布包里没有 frpc.exe

内网穿透工具被国内杀软报毒是常态。**一旦打进发布包，落地那一刻就会被扫**——
放在哪个目录、跑不跑都一样，杀软扫的是磁盘上的文件，不是运行中的进程。
严重时会连累整个 WebMaster 一起被拦掉。

所以产物里不含任何穿透工具：需要的人自己放一个进去，那是你自己电脑上的文件，
放不放行由你自己决定，跟本软件无关。**文件不在，功能就不存在**，这也是最彻底的默认关闭。

#### 放置

到 <https://github.com/fatedier/frp/releases> 下 Windows 版，
把里面的 `frpc.exe` 放到 **`UI.WebMaster.exe` 同一个目录**，然后重启 WebMaster。

只要这个文件不在，设置页会显示下载指引而不是开关，程序其它部分完全不受影响。

#### 填写

`http://localhost:64000` → **系统设置 → 内网穿透（frpc）**：

| 项 | 填什么 |
|---|---|
| 启用内网穿透 | 勾上 |
| 服务器地址 | 公网机的 IP 或域名 |
| 服务器端口 | `7000`，和 frps 的 `bindPort` 一致 |
| Token | 和 frps 的 `auth.token` **完全一致** |
| 远端端口 | `16400`，Nginx 反代就指它 |

保存后**退出 WebMaster 再打开**——和反代设置一样，隧道在启动时装配。

> Token 只写进 `config/web-tunnel.json`，**不会进日志**。日志页任何登录用户都能看，
> 所以那里只记服务器地址和端口。

本机 `localPort` 不用填：WebMaster 自己知道监听在哪个端口，会直接写进生成的配置。
生成的 `config/frpc.toml` 每次启动都重写，手工改它没有意义——要改去设置页。

#### 验证隧道通了

车间侧看日志页（顶栏 → 通讯日志），筛 `Tunnel` / `frpc`：

| 日志 | 含义 |
|---|---|
| `frpc 已启动，目标 ...:7000，远端口 16400` | 进程拉起来了 |
| `login to server success` | **token 对、网络通，隧道已建立** |
| `start proxy success` | 端口映射成功，可以往下走了 |

公网机上确认端口真的被顶上来了：

```bash
ss -lntp | grep 16400        # frps 应在监听 16400
curl -I http://127.0.0.1:16400/    # 应返回 HTTP 200，这时已经打到车间那台机器了
```

`curl` 这一条通了，就说明隧道整条链路是好的，后面出问题只可能在 Nginx。

常见失败，都能在日志页直接看出来：

| 日志里出现 | 原因 |
|---|---|
| `token in login doesn't match` | 两边 token 不一致（注意别把引号或空格一起复制了）|
| `port already used` | 服务器上 16400 被占——多半是上一份 frpc 还活着 |
| `connect: connection refused` | frps 没起来，或安全组没放行 7000 |
| 反复「已退出 → 已启动」 | 看紧挨着的错误行，重启间隔 5 秒是故意的，防止刷屏 |

#### 想自己管 frpc 也可以

托管是可选的。已经用 1Panel 的 frpc、或自己写了 systemd/计划任务的，
**别勾**「启用内网穿透」即可，两者互不干扰——
WebMaster 只在启动时清理**自己目录下**那一个 frpc，不会碰机器上别人的 frpc 进程。

### 第 5 步：1Panel / 宝塔反代 HTTPS

站点根反代到 `http://127.0.0.1:16400`。Blazor Server 靠 WebSocket，必须加上：

```nginx
location / {
    proxy_pass http://127.0.0.1:16400;
    proxy_http_version 1.1;

    # ① 身份与协议：应用靠这几个头判断"用户那一侧其实是 https"
    proxy_set_header Host              $host;
    proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Forwarded-Host  $host;

    # ② WebSocket 升级：Blazor Server 的界面全靠这条长连接
    proxy_set_header Upgrade    $http_upgrade;
    proxy_set_header Connection "upgrade";

    # ③ 长超时：默认 60s 会让线路每分钟断一次，界面隔一会儿就"卡住"
    proxy_read_timeout 3600s;
    proxy_send_timeout 3600s;
}
```

三组缺一不可，各自对应一种故障：

| 漏了哪组 | 现象 |
|---|---|
| ① `X-Forwarded-Proto` | 页面能打开，**所有按钮没反应**，过一会儿弹「未处理异常」 |
| ② `Upgrade` / `Connection` | 同上——线路根本建不起来 |
| ③ 长超时 | 能用，但每分钟断一次，反复重连 |

宝塔：网站 → 反向代理 → 目标 `http://127.0.0.1:16400`，然后在配置里核对上面这几行。
1Panel：网站 → 创建反向代理，目标相同。

### 第 6 步：在 WebMaster 里开启反代支持（最容易漏）

**上面的 Nginx 配置只是把头送过去，应用默认并不采信。** 必须在车间这台机器上：

打开 `http://localhost:64000` → **系统设置 → 外地访问（反向代理）**：

| 项 | 填什么 |
|---|---|
| 启用反向代理支持 | 勾上 |
| 强制 HTTPS | 勾上（公网机有证书时）|
| 子路径 | 反代到域名根目录就留空；反代到 `https://域名/ck/` 才填 `/ck` |
| 可信代理 IP | 可留空。留空表示不校验来源，此时务必保证 64000 只对 frpc 开放 |

**改完必须退出 WebMaster 再打开**——中间件在启动时装配。

> 不做这一步的表现，正是上表里 ① 那一行：页面打得开、按钮全都没反应。
> 因为 Blazor 会按"当前请求是明文 http"去生成 `ws://` 回连地址，
> 而页面本身是 https，浏览器按混合内容直接拦掉。
> 这个症状看不出跟反代有关，很容易往界面 bug 的方向查。

「强制 HTTPS」勾上后，用户敲 `http://域名` 会被 307 跳到 https，并下发 30 天的 HSTS。
它**依赖**「启用反向代理支持」——单独勾不生效（应用自身不监听 HTTPS，
单独生效会导致无限重定向且再也打不开设置页，因此代码里做了硬联锁）。

手机开 `https://你的域名` 即车间那套 MES。底栏适配走的是浏览器宽度，和在局域网打开一样。

### 必须加上的两件事

**1. 两层访问控制，叠加使用。**

内层——**先设访问口令**：系统设置 → 访问口令。没设的话任何拿到网址的人都能改 PLC。
口令以 PBKDF2 加盐哈希存在 `config/web-auth.json`，忘了就删掉该文件重启即可恢复免登录。
这个文件若被改坏（手改多敲了字符、磁盘出错），登录会**锁定**——任何口令都进不来，登录页写明原因；
恢复办法同样是删掉它，进来后重新设口令。不会因为文件坏了就悄悄变成不设防。

外层——**面板上再加一层 HTTP Basic**：

```bash
htpasswd -c /etc/nginx/ck.htpasswd operator
```

```nginx
auth_basic           "CommunicationKernel";
auth_basic_user_file /etc/nginx/ck.htpasswd;
```

宝塔：网站设置 → 密码访问。1Panel：网站 → 高级 → 密码访问。

两层不是二选一：外层挡住绝大多数扫描器与爬虫，内层保证即使反代配置改错也不是完全裸奔。
条件允许时再加来源 IP 白名单，或干脆只在 VPN（Tailscale / WireGuard）内开放。

**2. 浏览器中转只转发 Web 端口。** WebMaster 的 gRPC 专用端口仅在回环监听。外地 WPF 通过车间内网或 VPN 连接独立宿主，使用 HTTPS 和匹配的控制令牌。

车间断网或 WebMaster 没开：域名打不开，PLC 不受影响。

---

## 管理面板 ck

以下介绍现场已安装的旧版管理面板。当前发布树中没有随附 `ck-panel.sh`。新部署请使用前文的 systemd 单元和 `hosting.env`。

### 安装

把脚本传到树莓派（和发布产物同一趟传即可），然后：

```bash
sudo cp ck-panel.sh /usr/local/bin/ck && sudo chmod +x /usr/local/bin/ck
```

之后在任意目录敲：

```bash
sudo ck
```

> 改配置、启停服务都要 root，所以直接用 `sudo ck`。
> 不加 sudo 也能打开，只读的诊断项照常可用，需要权限的会提示。

### 界面

顶部常驻当前状态，选编号执行：

```
================== CommunicationKernel 管理面板 ==================
  服务状态: 运行中      开机自启: 已启用
  监听地址: http://localhost:5000
  安装目录: /opt/communication-kernel
==================================================================

-- 服务 --
  (1)  启动服务                    (4)  查看服务状态
  (2)  停止服务                    (5)  设置开机自启
  (3)  重启服务                    (6)  取消开机自启

-- 配置 --
  (10) 修改监听 IP 与端口          (13) 手工编辑 appsettings.json
  (11) 只改端口                    (14) 恢复备份的配置
  (12) 查看当前完整配置

-- 诊断 --
  (20) 实时日志                    (24) 检查插件加载情况
  (21) 最近 50 条错误              (25) 串口设备与权限检查
  (22) 端口监听检查                (26) 一键体检
  (23) 防火墙状态

-- 部署 --
  (30) 安装/重装 systemd 服务      (32) 回滚到上一版本
  (31) 升级（从 /tmp/ck-new）       (33) 卸载

  (0)  退出
```

### 几个值得先用的

**(26) 一键体检** —— 装完先跑这个。九项逐条检查并直接给出修复命令：
安装目录、执行权限、systemd 单元、服务运行、开机自启、监听地址、
端口监听、插件目录、**共享契约有没有泄漏进 `plugins/`**。
最后那项是「协议列表是空的」的头号原因，而它不抛任何异常，肉眼极难发现。

**(10) 修改监听 IP 与端口**可用于旧版面板的本机回环配置。跨机连接请按第 2 步设置 `hosting.env` 中的 HTTPS 端点、证书和令牌，再重启 systemd 服务。

**(22) 端口监听检查** —— 「远端连不上但 ping 得通」时先看这个。
它会明确指出「只绑在 127.0.0.1」这种情况，而这正是最常见的原因。

**(31) 升级 / (32) 回滚** —— 升级会自动备份旧版本、**保留你改过的
`appsettings.json`**、启动失败时当场问你要不要回滚。

### 两条设计约定

**只依赖 bash + coreutils + systemd。** 不要求 python3 / jq / curl——
现场机器常是最小化安装，多一个依赖就多一个装不上的理由。

**改 `appsettings.json` 用定点行替换，不做「解析→回写」。**
这一条踩过两次：该文件带 `//` 注释（.NET 配置系统接受，但绝大多数 JSON
解析器不接受），解析器会直接报语法错误；就算解析得动，整体回写会把注释
全部抹掉——而那些注释写着「Protocols 必须是 Http2」这类关键约束，
丢了下一个人就会踩坑。定点替换只动 `"Url"` 那一行，
注释、缩进、其余字段原样保留。

每次改配置前自动备份为 `appsettings.json.bak.<时间戳>`,`(14)` 可随时回退。


## 从 Windows 传文件到 Linux：行尾

从旧版部署保留的 `ck-panel.sh` 等 shell 脚本**必须是 LF 行尾**，这是功能要求不是风格偏好。

带 CRLF 的脚本传到树莓派上会这样失败：

```
$ ./ck-panel.sh
-bash: ./ck-panel.sh: /usr/bin/env^M: bad interpreter: No such file or directory
```

原因是 shebang 那一行的结尾多了 `\r`，内核拿到的解释器名字变成 `env\r`（或 `bash\r`），
系统里当然没有这个程序。**报错说的是"找不到"，但文件明明就在那里**——这一点让它格外难查。

本仓库已由 `.gitattributes` 强制：

```gitattributes
*.sh   text eol=lf
*.bash text eol=lf
```

正常 `git clone` 出来的脚本一定是对的。会出问题的是这几种绕过 git 的传法：

- 在 Windows 记事本里打开脚本改一行再保存（记事本会按原样保留，但很多编辑器会转成 CRLF）；
- 从网页或聊天工具复制脚本内容，粘贴进 Windows 编辑器另存；
- 用某些 FTP 客户端的「ASCII 模式」传输（它会主动转换行尾）。

传输一律用二进制模式（`scp` / `rsync` 默认就是）。已经传坏的可以就地修：

```bash
sed -i 's/\r$//' ck-panel.sh
```

或者先确认是不是这个问题：

```bash
head -c 40 ck-panel.sh | od -c | head -2
```

输出里出现 `\r  \n` 就是 CRLF，只有 `\n` 才是对的。

> `appsettings.json` 等配置文件不受影响——JSON 解析器不在乎行尾。
> 只有被当作**可执行文件**读取的脚本才会因此失效。

---

## 排障速查

启动日志里必然有这一行，先看它：

```
info: Hosting.App.Startup[0]
      已加载 7 个协议：modbus-ascii, modbus-rtu, modbus-tcp, panasonic-mewtocol, raw-tcp, siemens-s7-1200, siemens-s7-200smart
```

插件在启动时即完成加载（而非等到第一次调用），所以这行缺失或数量不对，
在有人操作之前就能发现。

| 现象 | 原因 |
|---|---|
| 协议列表是空的，无任何报错 | 共享契约泄漏进了 `plugins/`，插件静默注册不上 |
| 脚本报 `bad interpreter: No such file or directory` | **行尾是 CRLF**，见下节。文件明明存在，报的却是"找不到" |
| gRPC 调用报 `HTTP_1_1_REQUIRED` | 端点 `Protocols` 不是 `Http2` |
| `Access to the port is denied` | 用户不在 `dialout` 组，或改完组没重新登录 |
| 串口打开就抛 `PlatformNotSupportedException` | `libSystem.IO.Ports.Native.so` 没随行 |
| 串口读回登录提示符 | 树莓派串口控制台没关 |
| 上位机连不上宿主 | 宿主还绑在 `localhost` |
| 进程起不来，exec 格式错误 | RID 搞错了（32 位系统用了 `linux-arm64`） |
| 重启后接到了错误的 PLC | 用了 `/dev/ttyUSB0` 而非 by-id 路径 |
| 设置页没有内网穿透的开关，只有下载指引 | `frpc.exe` 没放到 exe 同目录，或放完没重启 |
| 隧道日志反复「已启动 → 已退出」 | 看紧邻的错误行：`token ... doesn't match` 是 token 不一致，`port already used` 是远端口被占 |
| 域名能打开但按钮全都没反应 | 反代支持没开，或 Nginx 少了 `X-Forwarded-Proto` / `Upgrade` |
