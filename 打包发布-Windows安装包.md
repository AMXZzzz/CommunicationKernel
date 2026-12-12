# 打包发布 — Windows 安装包

面向现场交付：打成带向导的 `Setup.exe`，双击下一步就能装好。

**两个安装包，各自独立**：

| | Web 版 | 桌面版（WPF） |
|---|---|---|
| 界面 | 浏览器 / 手机访问 | Windows 桌面程序 |
| 打包命令 | `-App Web`（默认） | `-App Wpf` |
| 产物 | `CommunicationKernel.Web-Setup-<版本>.exe`（约 55 MB） | `CommunicationKernel-Desktop-Setup-<版本>.exe`（约 56 MB） |
| 装到 | `C:\CommunicationKernel.Web`（更名前装的留在 `C:\CommunicationKernel`，见[升级](#升级配置不会被冲掉)） | `C:\CommunicationKernel-Desktop` |
| 防火墙 | 放行 Web 口 64000（可不选） | **不放行任何端口** |
| 发布形态 | 单文件 | 文件夹（插件要从 exe 旁加载） |

两个可以装在同一台机器上：`AppId` 与目录各自独立，各有各的 `config\`。
各自单实例，互斥量互不相同（Web `Local\CommunicationKernel.UI.WebMaster`、桌面版 `Local\CommunicationKernel.UI.Wpf`）：
同一个再双击只是唤出已在运行的那份，不会多开。

通讯引擎全机一份（引擎互斥量 `Local\CommunicationKernel.Hosting.App`），两个同时开时**后开的连先开的**：
先开的那个带起引擎，后开的不再起一份，直接连过去共用。

- 引擎归先开的那个：它退出后，后开的那个显示「未就绪」，重启它即可自己带起引擎。
- Web 和桌面版各自内嵌的 gRPC 都仅监听本机回环专用端口。其他机器可用浏览器访问 Web 界面，远程 WPF / SDK 可连接独立部署的 Hosting.App。
- 两边的 gRPC 端口都要是默认的 5000（改过的话要改成一样），后开的才连得上。

Linux / 树莓派部署见 [部署-Linux与树莓派.md](部署-Linux与树莓派.md)，那边走的是发布目录 + systemd，不用安装包。

---

## 目录

- [一句话上手](#一句话上手)
- [准备：装一次 Inno Setup](#准备装一次-inno-setup)
- [打包](#打包)
- [Web 版安装包做了什么](#web-版安装包做了什么)
  - [安装目录为什么不是 Program Files](#安装目录为什么不是-program-files)
  - [三个可选项](#三个可选项)
  - [升级：配置不会被冲掉](#升级配置不会被冲掉)
  - [卸载：问你要不要留配置](#卸载问你要不要留配置)
- [桌面版（WPF）安装包做了什么](#桌面版wpf安装包做了什么)
  - [装完先看这四样](#装完先看这四样)
  - [桌面版的发布优化](#桌面版的发布优化)
  - [打包前的七道校验](#打包前的七道校验)
- [自包含还是框架依赖](#自包含还是框架依赖)
- [版本号：打包时刻](#版本号打包时刻)
- [文件清单](#文件清单)
- [排障](#排障)

---

## 一句话上手

仓库根目录执行。打 Web 版：

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

打桌面版（WPF）：

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -App Wpf
```

两个一起打，用**同一个**版本号：

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -App All
```

产出 `installer\output\CommunicationKernel.Web-Setup-V20260919_113528.exe` 这样的文件——版本号就是打包时刻，精确到秒（见[下文](#版本号打包时刻)）。可直接发给现场。

---

## 准备：装一次 Inno Setup

用的是 [Inno Setup 6](https://jrsoftware.org/isdl.php)（免费，约 5 MB）：

```bash
winget install JRSoftware.InnoSetup
```

两点注意：

- **必须 6.3 或更新**。脚本用了 `ArchitecturesAllowed=x64compatible`，6.0–6.2 不认这个值。
- 安装时**勾选简体中文语言包**，否则 `[Languages]` 段编译失败。

winget 默认装到 `%LOCALAPPDATA%\Programs\Inno Setup 6\`，构建脚本会自动找这个位置，不必配环境变量。

> 为什么选 Inno Setup 而不是 MSI/WiX：产出单个 exe、自带中文向导、脚本改起来快，
> 现场拷 U 盘就能装。如果你需要走域策略批量推送，那才值得换成 MSI（WiX），
> 代价是脚本复杂度上一个台阶。

---

## 打包

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

脚本干三件事：

1. **发布**：`dotnet publish` 自包含 win-x64 单文件产物（先清空上次的输出目录）
2. **校验**：主 exe 体积、插件数量、`wwwroot` 与 `appsettings.json` 是否齐全
3. **打包**：调 Inno Setup 编译成 `Setup.exe`

参数：

| 参数 | 用途 |
|---|---|
| `-App Web\|Wpf\|All` | 打哪个包。默认 `Web`。`All` 时两个包用同一个版本号 |
| `-SkipPublish` | 跳过发布，直接用现有产物打包。改 `.iss` 反复调试时用，省 1 分钟 |
| `-Version 1.2.0` | 钉一个纯数字版本号（正式发布用）。不传则用打包时刻，如 `V20260919_113528` |
| `-SelfContained $false` | 打框架依赖版，见[下文](#自包含还是框架依赖) |

`-App All` 时**先把两个都发布并校验完，再统一编译安装包**：任何一个产物有问题都在最前面失败，
不会出现「Web 包打好了、桌面版发布才报错」的半成品。

**那几步校验不是走过场。** 插件缺失、`wwwroot` 没跟上，安装包照样能编译、也能装完，
只有装到客户机上才发现界面没样式、或者一个协议都用不了。让它在你自己机器上就失败。

---

## Web 版安装包做了什么

### 安装目录为什么不是 Program Files

默认装到 **`C:\CommunicationKernel.Web`**，这是有意的。

本程序的配置——设备表、变量表、访问口令、穿透设置——存在 **exe 同目录的 `config\`** 下
（见 `Services/WebPaths.cs`，设计上就是「跟 exe 走，换机器拷贝整个目录即可」）。
装进 `Program Files` 会有两个后果：

- 普通用户对该目录只有读权限，**保存设备/变量会直接失败**；
- 内网穿透要求把 `frpc.exe` 放到 exe 旁边，每次都得管理员权限。

你仍然可以在向导里改成任意路径。安装包会给 `config\` 单独放开写权限
（`[Dirs]` 的 `users-modify`），所以即使装进 `Program Files`，配置也存得下去——
但 `frpc.exe` 仍需管理员才放得进去。

### 三个可选项

向导里三个复选框，都可以不选：

| 选项 | 默认 | 说明 |
|---|---|---|
| 创建桌面快捷方式 | 勾选 | — |
| 放行防火墙端口 64000 | 勾选 | 手机/局域网访问 Web 界面需要。只放行 Web 口 |
| 开机自动启动 | **不勾** | 写 `HKLM\...\Run`，任何账户登录都会起 |

**安装器只为 Web 界面添加入站规则。** WebMaster 内嵌 gRPC 只在回环专用端口提供服务。跨机 WPF / SDK 需要独立宿主，在 Kestrel 配置 HTTPS、客户端信任的服务端证书及宿主环境变量 `Hosting__RemoteAccessToken`。客户端设置目标 HTTPS 地址、相同源的 `CK_GRPC_SERVER` 和匹配的 `CK_GRPC_TOKEN`。[网关配置示例](部署-Linux与树莓派.md#第-2-步配置远程-https-和控制令牌)

开始菜单里除了主程序，还有一个「打开 Web 界面」的快捷方式，直接指向 `http://localhost:64000/`。

### 升级：配置不会被冲掉

直接用新版 `Setup.exe` 覆盖安装即可，不用先卸载。安装包会：

1. **先停掉正在运行的实例**（`taskkill /F /T`）。本程序是托盘常驻的，
   关掉浏览器不等于退出——不停掉的话文件被占用，Inno 会要求重启计算机才能完成升级。
2. 顺手收掉它托管的 `frpc`。WebMaster 被强杀时 `StopAsync` 不执行，
   frpc 会活下来继续占着服务器上的远端口。
3. 覆盖程序文件，**不碰 `config\`**（安装包根本不包含配置文件，只建空目录）。
4. **不碰 `frpc.exe`**。那是用户自己放的，不是我们装的。

**从更名前的版本升级**（2026-09-30 起 Web 版从 `CommunicationKernel` 改名为 `CommunicationKernel.Web`）：
`AppId` 没变，照样直接覆盖安装。

- 安装目录沿用上次的 `C:\CommunicationKernel`，程序与 `config\` 原地不动。只有全新安装才落到 `C:\CommunicationKernel.Web`。
- 按名字建的几样东西，安装包会先把旧名字的清掉，免得新旧两份并存：
  - 自启项 `HKLM\...\Run\CommunicationKernel`：留着的话开机会起两个实例。
  - 防火墙规则 `CommunicationKernel Web (64000)`：新规则叫 `CommunicationKernel.Web (64000)`。
  - 桌面与开始菜单里的旧快捷方式。
- 开始菜单的程序组沿用旧的「CommunicationKernel」，里面的快捷方式换成新名字。
- 每次安装都会先删同名防火墙规则再添加，重复升级不会累积出一模一样的多条规则。

> 已实测：升级前在 `config\` 里放一份设备配置、旁边放一个 `frpc.exe`，
> 升级后两者原样都在。

### 卸载：问你要不要留配置

卸载时弹一个确认框，**默认按钮是「否」= 保留配置**。

选「否」：程序文件全部删除，`config\` 原样保留，重装后接着用。
选「是」：连 `config\` 一起删干净。

`frpc.exe` 任何情况下都不删——它不是我们装的。

---

## 桌面版（WPF）安装包做了什么

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -App Wpf
```

产出 `installer\output\CommunicationKernel-Desktop-Setup-<版本>.exe`，约 56 MB。
脚本 `installer\CommunicationKernel.Wpf.iss` 是它的安装逻辑。

与 Web 版的四处关键不同：

| | 桌面版 | 为什么 |
|---|---|---|
| 装到 `C:\CommunicationKernel-Desktop` | 与 Web 版分开 | 两边各有一个 `config\`，文件名相同而格式不同（例如变量表字段不一样），放在一起会互相覆盖 |
| **不加任何防火墙规则** | 向导里连这个选项都没有 | 内嵌引擎只在回环 `127.0.0.1` / `::1` 提供 gRPC，桌面版连远程宿主使用出站 HTTPS |
| 文件夹式发布，不是单文件 | 四百多个文件 | 插件要从 exe 旁的 `plugins\` 加载；WPF + 内嵌 ASP.NET Core 做单文件还得处理原生库自解压，文件夹最稳 |
| 需要管理员 | `PrivilegesRequired=admin` | 要在 `C:\` 根下建目录、并给 `config\` 放开写权限 |

向导里两个复选框：

| 选项 | 默认 | 说明 |
|---|---|---|
| 创建桌面快捷方式 | 勾选 | — |
| 开机自动启动 | **不勾** | 写 `HKLM\...\Run`，任何账户登录都会起 |

> 开机自启时**工作目录是 `System32`**，不是程序目录。程序对此已有防备——内嵌引擎的内容根
> 固定取 exe 所在目录（`EmbeddedEngineHost.Build` 里的 `ContentRootPath = AppContext.BaseDirectory`）。
> 早期版本靠工作目录找 `appsettings.json`，自启时会静默起不来引擎。改动过那一段的话，
> 务必用「开机自启」实测一次，别只在开发机上双击验证。

升级与卸载的行为和 Web 版一致：

- **升级**：直接覆盖安装，不必先卸载。安装前先 `taskkill /F /IM CommunicationKernel.UI.Wpf.exe`
  并等 1.5 秒放掉文件句柄与 5000 端口；只覆盖程序文件，**不碰 `config\`**（安装包根本不含配置，只建空目录）。
- **卸载**：弹框问是否一并删除 `config\`（设备表、变量表、产线编排、寄存器模板、引擎地址），
  **默认按钮是「否」= 保留**，重装后接着用。

### 装完先看这四样

安装需要管理员权限（UAC），装完启动后按顺序确认：

1. **标题栏右上角**显示 `Host 已连接 localhost:5000` —— 内嵌引擎起来了。
2. **底部状态栏右下角**的版本号与安装包文件名里的一致（形如 `Host V20260924_001940-grpc-v3`）。
3. **设备管理页**的协议下拉非空 —— 插件从 `plugins\` 加载成功（6 个插件程序集 = 4 个协议程序集 + 2 个传输程序集，共 7 种协议）。
4. **安装目录下出现 `config\`** 并且能存东西 —— 随便改一项设置保存，看文件有没有写进去。

第 1 项不过，先看 5000 端口是不是被别的程序占了（见[排障](#排障)）。

### 桌面版的发布优化

发布参数写在 `CommunicationKernel.UI.Wpf.csproj` 里，`dotnet publish` 与安装包共用：

| 设置 | 效果 | 代价 |
|---|---|---|
| `SatelliteResourceLanguages=zh-Hans;en` | 产物 **188.0 → 173.5 MB**，文件数 648 → 444 | .NET 自己抛的异常消息只剩中文与英文 |
| `PublishReadyToRun=true` | 冷启动约 **0.60 s → 0.57 s**（开发机多次取中位数） | 产物 +2.7 MB |

两点说明：

- **只带中文资源**：自包含产物默认把运行时的 13 份语言资源全带上（cs/de/es/fr/it/ja/ko/pl/pt-BR/ru/tr/zh-Hans/zh-Hant），
  合计约 15 MB，而它们只影响 .NET 自身异常消息的语言。界面文字是写死在 XAML 里的中文，与此无关。
- **ReadyToRun 只在指定了 `-r` 时生效**（csproj 里有 `Condition="'$(RuntimeIdentifier)' != ''"`）。
  这个条件不能去掉：`PublishReadyToRun` 要求有 `RuntimeIdentifier`，不带 `-r` 的 `dotnet publish` 会直接报错。
  开发机上省下的那几十毫秒不算什么，现场工控机比开发机慢得多，JIT 省下的是人盯着屏幕等的时间。

**WinForms 的那 18 MB 去不掉，也不能删。** 产物里有 `System.Windows.Forms.dll`（12.9 MB）与
`System.Windows.Forms.Design.dll`（5.3 MB）。它们来自 Windows Desktop 运行时包，自包含发布是整包复制，
而 WPF 不支持裁剪（trimming）。而且桌面版的**托盘图标**用的就是 WinForms 的 `NotifyIcon`
（WPF 自身没有托盘 API），手工删掉这几个文件，托盘就起不来了。

**串口库由宿主提供。** 三个宿主（桌面版、Web 版、Hosting.App）都直接引用了 `System.IO.Ports`，
插件加载器对 `System.*` 一律优先用宿主那一份。此前宿主不带、只由串口插件自带时，同一个程序集
在两个加载上下文里各有一份，桌面版里枚举串口会抛 `FileLoadException` 而被静默吞掉——
现场表现是「串口号」下拉永远是空的。桌面版打包时会校验根目录有没有 `System.IO.Ports.dll`，
缺了直接中止（Web 版是单文件发布，这个库打进了 exe 里，查不到文件，靠同一个引用保证）。

### 打包前的七道校验

`build-installer.ps1` 在编译安装包**之前**逐项检查发布产物，任何一项不过就中止。
这几道不是走过场——下面每一条都对应一种「安装包能正常打出来、也能正常装完，
只有到了现场才发现不对」的故障：

| 校验 | 不过意味着 |
|---|---|
| 主 exe、`appsettings.json`、`plugins\`、`Hosting.App.dll` 齐全 | 少了哪样，装完就缺哪一块功能 |
| `appsettings.json` 里**不能有** `"Kestrel"` | 带出来的是 `Hosting.App` 那份，里面的 Kestrel 端点会让内嵌引擎双击启动时自己跟自己抢端口 |
| **不能**混进 `CommunicationKernel.Hosting.App.exe` | 它是框架依赖的 apphost，还会和本程序抢宿主互斥量 |
| `coreclr.dll`、`hostfxr.dll`、`PresentationFramework.dll`、`Kestrel.Core.dll` 都在 | 自包含没生效。装到没有 .NET 的机器上双击「什么都不发生」（WinExe 无控制台） |
| `plugins\` 中具备交付清单的全部 6 个插件 DLL | 插件缺失时程序不报错，只是一个协议都用不了 |
| 根目录有 `System.IO.Ports.dll` | 宿主没带串口库时，插件自带的那份会撞程序集身份，「串口号」下拉永远为空，只有配串口设备时才发现 |
| 安装包文件确实生成了 | Inno 编译中途失败也可能返回 0 |

---

## 自包含还是框架依赖

默认打**自包含**包：.NET 运行时打进产物，目标机器什么都不用装。

两个包都是这个规则，`-SelfContained $false` 对哪个都生效。

| | 自包含（默认） | 框架依赖 |
|---|---|---|
| 安装包体积 | ~55 MB（Web）/ ~56 MB（桌面版） | ~3 MB |
| 目标机器要求 | **无** | 需装 .NET 10 **桌面运行时** + **ASP.NET Core 运行时**（两个都要） |
| 适用 | 现场工控机（常年不联网、未必有管理员） | 内网统一装过运行时的环境 |

现场机器多半不联网，让安装包自带运行时最省事，55 MB 换掉一整类「装完打不开」的问题很划算。

**注意 `.pubxml` 会被 Visual Studio 改写。** 在 VS 的发布界面点一下，
`<SelfContained>` 就可能被改掉。所以构建脚本**显式**用命令行参数指定，不依赖那个文件里的值：

```powershell
dotnet publish ... -p:SelfContained=true
```

并且校验主 exe 体积：自包含产物必然 150 MB 以上，只有几 MB 就直接报错。
（桌面版是文件夹式发布，主 exe 只是个几百 KB 的启动器，体积判断不了自包含，
改为检查产物里有没有 `coreclr.dll` 等运行时本体。）
**这一步救的是最难查的那种故障**——自包含没生效时，安装包能正常打出来、能正常装完，
只有在没装 .NET 的目标机器上双击时「什么都不发生」（本程序是 WinExe，没有控制台，
不会弹任何提示）。

真要打框架依赖版：

```bash
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -SelfContained $false
```

此时安装包**不会**自动装运行时。目标机器需要先自行安装：

```bash
winget install Microsoft.DotNet.DesktopRuntime.8
```

```bash
winget install Microsoft.DotNet.AspNetCore.8
```

> 想要「检测到没装运行时就自动下载安装」的那种引导程序，Inno Setup 可以做
> （下载 + 静默安装 + 检查返回码），但那要处理断网、下载失败、需要重启等一堆分支。
> 既然自包含只多 50 MB 就完全绕开这些，默认就不做了。

---

## 版本号：打包时刻

**不用手改任何文件。** 每打一次包，版本号就是那一刻，精确到秒：

```
V20260919_113528      → 2026 年 9 月 19 日 11:35:28 打的包
```

现场装的是哪一包，看这个号就知道。它出现在四个地方，并且是同一个值：

| 在哪看 | 显示 |
|---|---|
| 安装包文件名 | `CommunicationKernel.Web-Setup-V20260919_113528.exe` |
| 控制面板 →「程序和功能」 | `V20260919_113528` |
| 程序底部状态栏 / 系统设置页 | `Host V20260919_113528-grpc-v3` |
| exe 右键 → 属性 →「产品版本」 | `V20260919_113528` |

同一个时刻还有一种纯数字写法 `2026.919.1135.28`（年 . 月日 . 时分 . 秒），
只出现在属性里的「文件版本」。原因是 Windows 与 .NET 的版本号只认纯数字、
最多四段、每段不超过 65535——带 `V` 和 `_` 的那种写法放不进去，
而 `yyyyMMddHHmmss` 拼成一段又会溢出，只能这么拆。两种写法都从同一次取时切出来，
不会差一秒。

`-grpc-v3` 是宿主与界面之间通讯契约的代号，与哪天打的包无关，只在 proto 不兼容地改动时才变。

**要给正式发布钉一个号**（比如 `1.2.0`）用 `-Version 1.2.0`，此时两种写法都是它。
只收纯数字，带 `-test` 之类的后缀会在发布之前就被拒绝——那样的号 Windows 版本资源放不下，
过去要等 Inno 编译到一半才报错，白跑一分多钟的 dotnet publish。

`Directory.Build.props` 里的 `<Version>1.0.0</Version>` 只管本机开发构建（VS 里 F5）。
别在那里写成取当前时间：每次编译版本都变，增量编译全部失效。

**直接在 Inno Setup 里打开 `.iss` 编译**也会按同样的规则取当前时刻，
但那条路不重新发布程序——安装包是新号，装进去的 exe 还是上次发布时的号。
要两边一致，走 `build-installer.ps1`。

同一秒内连打两次，版本号相同，后一次覆盖前一次的安装包。
`output\` 里旧的安装包不会自动清理，每个约 55 MB，攒多了手动删。

`.iss` 里的 `AppId` 是这个产品的唯一标识，**永远不要改**——
改了之后新版本会被 Windows 当成另一个软件，和旧版并存，出现两个卸载项。
不改 `AppId`，新包直接覆盖安装旧包，无论版本号怎么变。

---

## 文件清单

```
installer/
├── CommunicationKernel.iss         Web 版的安装逻辑
├── CommunicationKernel.Wpf.iss     桌面版（WPF）的安装逻辑
├── build-installer.ps1             发布 + 校验 + 打包（-App 决定打哪个）
└── output/                         产物，未纳入版本控制
```

两个 `.iss` 的 `AppId` 必须不同，现在是：

```
Web     {8F3A6C21-4B7D-4E29-9C15-2A6E8D7F4B90}   C:\CommunicationKernel.Web（更名前 C:\CommunicationKernel）
桌面版  {C4E1B9A7-2F53-4D86-A0B8-7E19D4C6F25A}   C:\CommunicationKernel-Desktop
```

两个 `AppId` 必须始终不同，否则装了其中一个会把另一个顶掉。它们也都不能改，
理由见[上一节](#版本号打包时刻)最后一段。

两个脚本都是 **UTF-8 带 BOM，CRLF 行尾**。

- **BOM 不能去掉**：Windows PowerShell 5.1 会把无 BOM 的 UTF-8 当 ANSI 读，
  中文注释被打散成乱码字符，报出一串跟真实原因毫无关系的语法错。
- **行尾是 CRLF**：由 `.gitattributes` 的默认规则保证（`*.sh` 才是 LF）。
  这两个文件只在 Windows 上执行，不受 LF 例外影响。

改完脚本可以这样自查，不必真跑一遍打包：

```powershell
# 前 3 字节应为 239 187 191（EF BB BF）
Get-Content installer\build-installer.ps1 -Encoding Byte -TotalCount 3
```

```powershell
# 语法检查：不执行脚本，只解析
$e=$null; [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path installer\build-installer.ps1), [ref]$null, [ref]$e); $e
```

安装包**不含**以下内容，都是刻意的：

| 不含 | 原因 |
|---|---|
| `*.pdb` | 调试符号，客户机上没用途 |
| `config\*` | 运行期配置，随包分发会冲掉现场数据 |
| `frpc.exe` | 穿透工具会被杀软误报，连累整个安装包。用户自行下载放入 |
| `CommunicationKernel.Hosting.App.exe` | 自包含发布时它是个孤儿——指向的 dll 已打进单文件，且它本身是框架依赖的，双击只会弹「必须安装 .NET」 |

---

## 发布阶段的两个 SDK 错误

这两个只在 **`dotnet publish` 自包含** 时出现，普通 `build` 一路绿灯，因此很容易在打包当天才第一次遇到。
两者的修复都已经写进 `CommunicationKernel.UI.WebMaster.csproj`，此处记录**为什么**，以免后来者当成冗余配置删掉。

### `NETSDK1150`：自包含项目引用了非自包含的可执行项目

WebMaster 自包含发布时会引用 `Hosting.App`（一个框架依赖的 exe 项目），SDK 直接拒绝。

在 Visual Studio 的发布界面里，这个错误**不会**显示成 `NETSDK1150`，而是显示成
「**未能找到元数据文件 …\Hosting.App.dll**」——一条指向完全错误方向的提示。
按字面去查"文件为什么没生成"会白费很多时间；真正的原因在输出窗口更靠上的位置。

```xml
<!-- 我们只需要 Hosting.App 的托管 dll，不需要它的 apphost。
     两者自包含性不一致是设计如此，不是配置疏漏。 -->
<ValidateExecutableReferencesMatchSelfContained>false</ValidateExecutableReferencesMatchSelfContained>
```

### `NETSDK1152`：发布输出里出现重复文件

放开上一条之后，`Hosting.App` 会把自己的 `appsettings.json` 和 apphost 也带进发布目录，
与 WebMaster 自己的同名文件撞车。

**不要用 `ErrorOnDuplicatePublishOutputFiles=false` 把它关掉**——那是把检查整个关闭，
以后任何真正的重复（比如两个插件带了同名依赖）都不会再报，而重复文件谁覆盖谁是不确定的。
正确做法是精确移除那几项：

```xml
<Target Name="RemoveReferencedAppHostFromPublish" AfterTargets="ComputeResolvedFilesToPublishList">
  <ItemGroup>
    <!-- 只删来自 Hosting.App 的 apphost 与 appsettings，别的重复照旧报错 -->
    <ResolvedFileToPublish Remove="@(ResolvedFileToPublish)"
                           Condition="…" />
  </ItemGroup>
</Target>
```

以 csproj 里的实际内容为准，这里只说明取舍。

---

## 排障

| 现象 | 原因 |
|---|---|
| `未找到 Inno Setup 6` | 没装，或装在别处。`winget install JRSoftware.InnoSetup` |
| 桌面版：`发布产物里的 appsettings.json 是 Hosting.App 那份` | csproj 里 `appsettings.json` 的 `None` 项被改坏了。别硬改校验，那份配置带 Kestrel 端点，装到现场会端口自撞 |
| 桌面版：`混进了 CommunicationKernel.Hosting.App.exe` | csproj 的 `DropHostAppHost` 目标没生效 |
| 桌面版：`自包含发布未生效：缺少运行时文件` | `-r win-x64` 或 `-p:SelfContained=true` 没传到。文件夹式发布不能像 Web 那样靠 exe 体积判断 |
| 桌面版：`PublishReadyToRun 要求 RuntimeIdentifier` | 手工 `dotnet publish` 没带 `-r win-x64`。走 `build-installer.ps1` 不会遇到 |
| 桌面版：启动后一直「Host 未连接」 | 5000 端口被别的程序占了（本机开着 Web 版不算：那时桌面版会共用它的引擎）。结束占用者；或在「系统设置」里把宿主地址改成另一个本机端口（如 `http://localhost:5001`）后重启桌面版——内嵌引擎的端口取自这个地址。设置页会说明这次引擎是「本进程自带 / 共用已有 / 远端 / 没起来」中的哪一种 |
| 桌面版：开机自启起不来引擎 | 自启的工作目录是 `System32`。当前版本已固定内容根，若改过那段需用自启实测 |
| VS 报`未能找到元数据文件 Hosting.App.dll` | 实为 `NETSDK1150`，见上一节。别去找那个 dll |
| `Unknown value "x64compatible"` | Inno Setup 版本低于 6.3，升级即可 |
| `Unknown filename or [Languages] error` | 装 Inno Setup 时没勾简体中文语言包 |
| 打出的包只有 2–3 MB | 自包含没生效。脚本已有体积校验会拦下，若手工调 ISCC 则不会 |
| 装完双击没反应 | 框架依赖包装到了没有 .NET 10 的机器上。本程序是 WinExe，无控制台不报错 |
| 界面能开但没样式 | `wwwroot` 没打进去。脚本的校验会拦，手工打包才可能出现 |
| 协议列表是空的 | `plugins` 没打进去，或共享契约泄漏进了 plugins 目录 |
| 升级时提示需要重启计算机 | 旧实例没停掉。正常路径下 `PrepareToInstall` 会先 taskkill |
