; =============================================================================
; 文件: installer/CommunicationKernel.iss
; 作用: WebMaster 的 Windows 安装包（Inno Setup 6）。
;
; 编译方式见同目录 build-installer.ps1，或：
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\CommunicationKernel.iss
;
; 输入：CommunicationKernel.UI.WebMaster\bin\Release\net8.0-windows\publish\win-x64
;      （必须先 dotnet publish，见 build-installer.ps1）
; 输出：installer\output\CommunicationKernel.Web-Setup-<版本>.exe
; =============================================================================

#define AppName        "CommunicationKernel.Web"
#define AppShortName   "CommunicationKernel.Web"
#define AppPublisher   "CommunicationKernel"

; 更名前的名字（2026-09-30 之前的包叫 CommunicationKernel）。
; AppId 没变，覆盖升级认得出旧版；但自启项、防火墙规则、快捷方式都是按名字建的，
; 不清掉的话升级后新旧两份并存——开机起两个实例（后一个抢不到宿主互斥量）、
; 桌面上两个图标。见下方 [InstallDelete] / [Registry] / [Run]。
#define LegacyName     "CommunicationKernel"

; 版本号 = 打包时刻，精确到秒。同一时刻两种写法：
;   AppVersion     V20260919_113528   给人看：安装包文件名、「程序和功能」、产品版本
;   AppVersionNum  2026.919.1135.28   给 Windows：Setup.exe 的文件版本（只认纯数字）
; 为什么是这个拆法见 build-installer.ps1。
;
; 正常由 build-installer.ps1 用 /DAppVersion= /DAppVersionNum= 传入——它把
; 同一个时刻也交给了 dotnet publish，程序自己报的版本和安装包是同一个。
; 必须用 ifndef 包住：无条件 #define 会把命令行传进来的值覆盖掉。
;
; 直接在 Inno Setup 里打开本文件编译时没人传值，这里按同样的规则现算。
; 注意那条路径<b>不重新发布程序</b>：安装包是新号，装进去的 exe 还是上次 publish
; 时的号。要两边一致，走 build-installer.ps1。
;
; 只取一次时间再切：分两次取，赶上秒进位时两种写法会差一秒。
; mmdd / hhnn / ss 切出来带前导零（"0919"），过一遍 Int 去掉，与脚本算出来的一致。
; 格式串里 mm 紧跟 yyyy 是「月」，nn 才是「分」——Delphi 的 mm 紧跟 hh 时会被当成分。
#ifndef AppVersion
  #define Stamp          GetDateTimeString('yyyymmddhhnnss', '', '')
  #define AppVersion     'V' + Copy(Stamp, 1, 8) + '_' + Copy(Stamp, 9, 6)
  #define AppVersionNum  Copy(Stamp, 1, 4) + '.' + Str(Int(Copy(Stamp, 5, 4))) + '.' + Str(Int(Copy(Stamp, 9, 4))) + '.' + Str(Int(Copy(Stamp, 13, 2)))
#endif
; 只传了 AppVersion 没传 AppVersionNum：Setup.exe 的文件版本无从得知，
; 与其悄悄填一个 0.0.0.0，不如当场报错。
#ifndef AppVersionNum
  #error 传了 AppVersion 却没传 AppVersionNum（Setup.exe 的纯数字文件版本）。请用 build-installer.ps1 打包。
#endif
#define AppExeName     "CommunicationKernel.UI.WebMaster.exe"
#define SrcDir         "..\CommunicationKernel.UI.WebMaster\bin\Release\net8.0-windows\publish\win-x64"

; 默认端口。与 appsettings.json 的 Web:ListenPort / Hosting:GrpcPort 保持一致；
; 操作员改过端口后防火墙规则需要自行调整，安装包不跟踪运行期改动。
#define WebPort        "64000"
#define GrpcPort       "5000"

[Setup]
AppId={{8F3A6C21-4B7D-4E29-9C15-2A6E8D7F4B90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
; 文件版本只收纯数字，用 AppVersionNum；「产品版本」是文本，显示 V20260919_113528，
; 与程序 exe 的产品版本一致——右键看属性时两个文件对得上。
VersionInfoVersion={#AppVersionNum}
VersionInfoProductTextVersion={#AppVersion}

; ---------------------------------------------------------------------------
; 安装目录：刻意不用 Program Files。
;
; 本程序的配置（设备表、变量表、访问口令、穿透设置）存放在
; 「exe 同目录\config\」——见 Services/WebPaths.cs，设计上就是「跟 exe 走，
; 换机器拷贝整个目录即可」。装进 Program Files 会有两个后果：
;   · 普通用户对该目录只有读权限，保存设备/变量会直接失败；
;   · 内网穿透要求把 frpc.exe 放到 exe 旁边，每次都得管理员权限。
; 因此默认装到 C:\CommunicationKernel.Web。
;
; 更名前默认是 C:\CommunicationKernel。覆盖升级时 Inno 沿用上次的安装目录
; （UsePreviousAppDir 默认开），程序与 config\ 原地不动，不会被「搬家」；
; 只有全新安装才落到新目录。
;
; 若你确实要装进 Program Files，下面的 GrantConfigWritePermission 会给
; config\ 目录单独放开写权限，但 frpc.exe 仍需管理员才能放进去。
; ---------------------------------------------------------------------------
DefaultDirName=C:\{#AppShortName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; 需要管理员：要写 C:\ 根下的目录、加防火墙规则、改 ACL
PrivilegesRequired=admin

; 自包含单文件 exe 约 180 MB，压缩耗时较长但能把安装包压到 ~70 MB
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4

OutputDir=output
OutputBaseFilename={#AppShortName}-Setup-{#AppVersion}
SetupIconFile=..\CommunicationKernel.UI.WebMaster\wwwroot\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}

; 仅 64 位。自包含产物是 win-x64，装到 32 位系统上跑不起来
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

WizardStyle=modern
ShowLanguageDialog=no

[Languages]
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon";  Description: "创建桌面快捷方式"; GroupDescription: "快捷方式:"
Name: "firewall";     Description: "放行防火墙端口 {#WebPort}（局域网/手机访问 Web 界面需要）"; GroupDescription: "网络:"
Name: "autostart";    Description: "开机自动启动"; GroupDescription: "启动:"; Flags: unchecked

[Files]
; ---------------------------------------------------------------------------
; 主程序与静态资源。
;
; 排除项说明：
;   *.pdb        调试符号，客户机上没有用途，白占体积
;   config\*     运行期配置。绝不能随包分发——见下方 [Dirs] 与升级说明
;   frpc.exe     内网穿透工具，刻意不分发（会被杀软误报，连累整个包）
;                需要的用户自行下载放入，详见「部署-Linux与树莓派.md」
; ---------------------------------------------------------------------------
; 整目录打包，只排除不该发的。
;
; 刻意不逐类列举（*.exe / *.dll / *.json …）：自包含产物里还有一批原生
; 运行时 DLL，将来换 SDK 版本可能增减。漏掉一个的表现是装完直接闪退，
; 而安装包本身编译得好好的，事后极难定位。整目录 + 排除清单不会漏。
Source: "{#SrcDir}\*"; DestDir: "{app}"; \
    Flags: ignoreversion recursesubdirs createallsubdirs; \
    Excludes: "*.pdb,*.xml,dotnet-tools.json,\config\*,frpc.exe,frpc.toml"

[InstallDelete]
; 更名前的快捷方式。覆盖升级时开始菜单沿用旧的程序组，不删就和新名字的并排两份。
; 「卸载 %1」是中文语言包里 UninstallProgram 的写法
Type: files; Name: "{group}\{#LegacyName}.lnk"
Type: files; Name: "{group}\卸载 {#LegacyName}.lnk"
Type: files; Name: "{autodesktop}\{#LegacyName}.lnk"

[Dirs]
; config 目录由安装包建好并放开写权限。
; 不建的话，程序首次启动时 WebPaths.Root 会去 CreateDirectory，
; 在无写权限的目录下抛异常，而那是个属性 getter，异常点离病因很远。
Name: "{app}\config"; Permissions: users-modify

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\打开 Web 界面"; Filename: "http://localhost:{#WebPort}/"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; 更名前的自启项（值名 CommunicationKernel）先删掉，不论这次选没选自启：
; 留着的话开机会起两个实例，后起的那个抢不到宿主互斥量、弹框报重复启动
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: none; ValueName: "{#LegacyName}"; Flags: deletevalue

; 开机自启。用 HKLM\...\Run：本程序是现场工具，通常希望任何账户登录都起来。
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "{#AppShortName}"; ValueData: """{app}\{#AppExeName}"""; \
    Flags: uninsdeletevalue; Tasks: autostart

[Run]
; 防火墙：只放行 Web 端口。
; gRPC（{#GrpcPort}）刻意不放行——它没有任何认证，能连上就能写 PLC，
; 只应在本机回环使用。WPF 上位机跨机连接请走 VPN / 内网，不要图省事开这个口。
;
; 添加前先删同名规则：netsh 允许重名，每覆盖升级一次就多一条一模一样的。
; 更名前的规则叫「CommunicationKernel Web (64000)」，一并删掉，不论这次选没选放行。
; 规则不存在时 netsh 返回非 0，不影响安装。
Filename: "{sys}\netsh.exe"; \
    Parameters: "advfirewall firewall delete rule name=""{#LegacyName} Web ({#WebPort})"""; \
    Flags: runhidden
Filename: "{sys}\netsh.exe"; \
    Parameters: "advfirewall firewall delete rule name=""{#AppShortName} ({#WebPort})"""; \
    Flags: runhidden
Filename: "{sys}\netsh.exe"; \
    Parameters: "advfirewall firewall add rule name=""{#AppShortName} ({#WebPort})"" dir=in action=allow protocol=TCP localport={#WebPort}"; \
    Flags: runhidden; Tasks: firewall; StatusMsg: "正在添加防火墙规则…"

Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppName}"; \
    Flags: nowait postinstall skipifsilent

[UninstallRun]
; 卸载前先删防火墙规则。删失败不阻断卸载（规则可能已被手工删掉）。
; RunOnceId 与更名前的 "DelFirewallRule" 不同：覆盖升级后卸载日志里新旧两条都在，
; 同名的只执行一条，万一执行的是旧那条（删旧规则名），新规则就留下了
Filename: "{sys}\netsh.exe"; \
    Parameters: "advfirewall firewall delete rule name=""{#AppShortName} ({#WebPort})"""; \
    Flags: runhidden; RunOnceId: "DelFirewallRuleWeb"

[Code]

{ ===========================================================================
  升级/卸载前必须先停掉正在运行的实例。

  两个原因：
    · 主 exe 被占用时文件替换失败，Inno 会要求重启计算机才能完成升级；
    · 本程序是托盘常驻的，关掉浏览器不等于退出，用户往往以为它没在跑。

  同时要收掉它托管的 frpc：WebMaster 被强杀时 StopAsync 不执行，
  frpc 会活下来继续占着服务器上的远端口。程序自身的 KillOrphans 只在
  「下次启动」时清理，卸载后就再也没有下次了。
  =========================================================================== }
procedure StopRunningInstance();
var
  ResultCode: Integer;
begin
  { /F 强制、/T 连同子进程。找不到进程时返回非 0，忽略即可 }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F /T /IM CommunicationKernel.UI.WebMaster.exe',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  { 只杀装在本目录下的那一个 frpc：机器上可能还跑着用户自己的 frpc 干别的事 }
  Exec(ExpandConstant('{cmd}'),
       ExpandConstant('/C taskkill /F /IM frpc.exe /FI "IMAGENAME eq frpc.exe" 2>nul'),
       ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);

  { 给文件句柄一点释放时间，否则紧接着的复制仍可能撞上占用 }
  Sleep(1500);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningInstance();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningInstance();
  Result := True;
end;

{ ===========================================================================
  卸载时询问是否保留配置。

  config\ 里是设备表、变量表、访问口令、穿透设置——现场可能是花了很久
  一条条录进去的。默认保留：重装后原样还在；确实要清干净再选删除。

  注意 frpc.exe 一律不动：它不是我们装的，也不是我们的东西。
  =========================================================================== }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ConfigDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    ConfigDir := ExpandConstant('{app}\config');
    if DirExists(ConfigDir) then
    begin
      if MsgBox('是否一并删除配置数据？' + #13#10 + #13#10 +
                '配置包括：设备表、变量表、访问口令、内网穿透设置。' + #13#10 +
                '（位置：' + ConfigDir + '）' + #13#10 + #13#10 +
                '选「否」将保留配置，重新安装后可继续使用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(ConfigDir, True, True, True);
    end;
  end;
end;
