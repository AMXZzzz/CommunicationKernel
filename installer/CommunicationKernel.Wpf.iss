; =============================================================================
; 文件: installer/CommunicationKernel.Wpf.iss
; 作用: WPF 桌面上位机的 Windows 安装包（Inno Setup 6）。
;
; 编译方式见同目录 build-installer.ps1（-App Wpf），或：
;   ISCC.exe installer\CommunicationKernel.Wpf.iss
;
; 输入：CommunicationKernel.UI.Wpf\bin\Release\net8.0-windows\publish\win-x64
;      （必须先 dotnet publish，见 build-installer.ps1）
; 输出：installer\output\CommunicationKernel-Desktop-Setup-<版本>.exe
;
; 与 Web 版安装包（CommunicationKernel.iss）的区别：
;   · 桌面版在本进程内带起通讯引擎，引擎只监听本机回环——不开任何防火墙端口；
;   · 目录与 AppId 各自独立，两个可以装在同一台机器上。先启动的那个带起引擎，
;     后启动的连过去共用（见 EmbeddedEngineHost）；
;   · 不是单文件发布：WPF + 内嵌 ASP.NET Core 做单文件要处理原生库自解压，
;     而插件要从 exe 旁的 plugins 目录加载，文件夹式部署最稳。
; =============================================================================

#define AppName        "CommunicationKernel 桌面版"
#define AppShortName   "CommunicationKernel-Desktop"
#define AppPublisher   "CommunicationKernel"

; 版本号规则与 Web 版完全相同，说明见 CommunicationKernel.iss 与 build-installer.ps1
#ifndef AppVersion
  #define Stamp          GetDateTimeString('yyyymmddhhnnss', '', '')
  #define AppVersion     'V' + Copy(Stamp, 1, 8) + '_' + Copy(Stamp, 9, 6)
  #define AppVersionNum  Copy(Stamp, 1, 4) + '.' + Str(Int(Copy(Stamp, 5, 4))) + '.' + Str(Int(Copy(Stamp, 9, 4))) + '.' + Str(Int(Copy(Stamp, 13, 2)))
#endif
#ifndef AppVersionNum
  #error 传了 AppVersion 却没传 AppVersionNum（Setup.exe 的纯数字文件版本）。请用 build-installer.ps1 打包。
#endif
#define AppExeName     "CommunicationKernel.UI.Wpf.exe"
#define SrcDir         "..\CommunicationKernel.UI.Wpf\bin\Release\net8.0-windows\publish\win-x64"

[Setup]
; 与 Web 版不同的 AppId：两者是独立安装、独立卸载的两个程序
AppId={{C4E1B9A7-2F53-4D86-A0B8-7E19D4C6F25A}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersionNum}
VersionInfoProductTextVersion={#AppVersion}

; ---------------------------------------------------------------------------
; 安装目录：刻意不用 Program Files，理由与 Web 版相同——
; 配置（设备、变量、产线、模板、地址）存放在「exe 同目录\config\」，
; 见 Services/WpfPaths.cs。Program Files 对普通用户只读，保存会直接失败。
;
; 也刻意不与 Web 版共用目录：两者各有一个 config\，文件名相同而格式不同
; （例如 Web 的变量表与桌面版的变量表字段不一样），放在一起会互相覆盖。
; ---------------------------------------------------------------------------
DefaultDirName=C:\{#AppShortName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; 需要管理员：要写 C:\ 根下的目录、改 config 目录的 ACL
PrivilegesRequired=admin

; 文件夹式自包含产物约 190 MB、四百多个文件，固实压缩收益大
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4

OutputDir=output
OutputBaseFilename={#AppShortName}-Setup-{#AppVersion}
SetupIconFile=..\CommunicationKernel.UI.Wpf\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}

; 仅 64 位：自包含产物是 win-x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

WizardStyle=modern
ShowLanguageDialog=no

[Languages]
Name: "chs"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon";  Description: "创建桌面快捷方式"; GroupDescription: "快捷方式:"
Name: "autostart";    Description: "开机自动启动"; GroupDescription: "启动:"; Flags: unchecked

[Files]
; 整目录打包，只排除不该发的（理由同 Web 版：逐类列举会漏掉原生运行时 DLL）。
;   *.pdb / *.xml       调试符号与文档注释，客户机上没有用途
;   dotnet-tools.json   仓库的本地工具清单，被 SDK 顺手带进了发布目录
;   createdump.exe      运行时崩溃转储工具，现场用不到
;   config\*            运行期配置，绝不能随包分发，否则升级会覆盖现场配好的设备
Source: "{#SrcDir}\*"; DestDir: "{app}"; \
    Flags: ignoreversion recursesubdirs createallsubdirs; \
    Excludes: "*.pdb,*.xml,dotnet-tools.json,createdump.exe,\config\*"

[Dirs]
; config 目录由安装包建好并放开写权限：程序首次启动时要在这里写设备表与变量表
Name: "{app}\config"; Permissions: users-modify

[Icons]
; WorkingDir 显式给成程序目录。引擎的监听地址已经不再受工作目录影响，
; 但在同一个目录里启动，现场排查（看日志、看配置）时少一层困惑
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; 开机自启。注意这样启动时工作目录是 System32——程序对此已有防备
; （内嵌引擎的内容根固定在 exe 目录，见 EmbeddedEngineHost.Build）
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "{#AppShortName}"; ValueData: """{app}\{#AppExeName}"""; \
    Flags: uninsdeletevalue; Tasks: autostart

[Run]
; 不加防火墙规则：内嵌引擎只监听本机回环 127.0.0.1 / ::1，局域网连不进来，
; 也不该连进来——这个 gRPC 口没有认证，能连上就能写 PLC
Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppName}"; \
    WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]

{ ===========================================================================
  升级 / 卸载前先停掉正在运行的实例。

  主 exe 与几百个 DLL 被占用时文件替换失败，Inno 会要求重启计算机才能完成升级。
  内嵌引擎随进程一起退出，不会留下子进程。
  =========================================================================== }
procedure StopRunningInstance();
var
  ResultCode: Integer;
begin
  { /F 强制。找不到进程时返回非 0，忽略即可 }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F /IM {#AppExeName}',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  { 给文件句柄与 5000 端口一点释放时间，否则紧接着的复制仍可能撞上占用 }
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

  config\ 里是设备表、变量表、产线编排、寄存器模板——现场一条条录进去的，
  地址更是对着图纸逐个填的。默认保留：重装后原样还在；确实要清干净再选删除。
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
                '配置包括：设备表、变量表、产线编排、寄存器模板、引擎地址。' + #13#10 +
                '（位置：' + ConfigDir + '）' + #13#10 + #13#10 +
                '选「否」将保留配置，重新安装后可继续使用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(ConfigDir, True, True, True);
    end;
  end;
end;
