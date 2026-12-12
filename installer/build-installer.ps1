# =============================================================================
# 文件: installer/build-installer.ps1
# 作用: 一条命令完成「发布 → 打包」，产出可分发的安装程序。
#
# 用法（在仓库根目录）:
#     powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
#     powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -App Wpf
#     powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -App All
#
# 可选参数:
#     -App Web|Wpf|All  打哪个的包（默认 Web，与以往行为一致）
#                         Web  CommunicationKernel.Web-Setup-<版本>.exe      （CommunicationKernel.iss）
#                         Wpf  CommunicationKernel-Desktop-Setup-<版本>.exe  （CommunicationKernel.Wpf.iss）
#                         All  两个都打，用<b>同一个</b>版本号
#     -SkipPublish      跳过 dotnet publish，直接用现有发布产物打包
#     -Version 1.2.0    钉一个纯数字版本号（默认用打包时刻，形如 V20260919_113528）
#
# 前置条件: 已安装 Inno Setup 6（https://jrsoftware.org/isdl.php）
# =============================================================================

[CmdletBinding()]
param(
    [ValidateSet('Web', 'Wpf', 'All')]
    [string] $App = 'Web',

    [switch] $SkipPublish,
    [string] $Version,

    # 是否自包含（把 .NET 运行时打进产物）。
    #
    # 默认 true，且刻意在命令行显式传给 dotnet publish，不依赖 .pubxml 里的值——
    # 那个文件由 Visual Studio 的发布界面维护，勾一下就会被改写，
    # 而改成 false 之后打出的包在没装 .NET 10 的机器上直接起不来，
    # 且安装过程一切正常，只有双击图标时"什么都不发生"（两个程序都是 WinExe，无控制台）。
    # 现场工控机常年不联网、也未必有管理员，让安装包自带运行时最省事。
    [bool] $SelfContained = $true
)

$ErrorActionPreference = 'Stop'

# 脚本在 installer\ 下，仓库根目录是它的上一级
$Root   = Split-Path -Parent $PSScriptRoot
$OutDir = Join-Path $PSScriptRoot 'output'

# --- 版本号 -----------------------------------------------------------------
# 默认用<b>打包时刻</b>，精确到秒。每打一次就是一个新版本，
# 现场装的是哪一包，看版本号就知道，不必手改任何文件。
#
# 同一个时刻有两种写法，因为 Windows 只认纯数字的版本：
#
#   $Version     V20260919_113528   给人看：安装包文件名、「程序和功能」、
#                                   程序状态栏、文件属性里的「产品版本」
#   $NumVersion  2026.919.1135.28   给 Windows：文件属性里的「文件版本」、
#                                   .NET 程序集版本、Inno 的 VersionInfoVersion
#
# 第二种的格式是被限制逼出来的，别改成别的样子：
#   · 最多四段、每段 0–65535 的整数。yyyyMMddHHmmss 拼成一段会溢出；
#     「时分秒」合成一段最大 235959，也溢出；拆成 年 . 月日 . 时分 . 秒 才都放得下。
#   · 逐段比大小必须等于时间先后，升级才会被认作「更新」：
#     2026.919.1135.28 < 2026.919.1135.29 < 2026.1001.5.0。
#   · 不补前导零（9 月 19 日是 919、9:05 是 905）：版本资源存的是整数，
#     写成 0919 也会被读成 919，不如一开始就一致。
#
# 两种写法都从<b>同一次</b> Get-Date 切出来——分两次取时间，赶上秒进位时
# 两边会差一秒，对不上。-App All 时两个包也共用这一次取的时间。
#
# Directory.Build.props 里的 <Version> 从此只管本机开发构建（VS 里 F5）。
if ($Version) {
    # 手动指定时只收纯数字（例如给正式发布钉一个 1.2.0），两种写法用同一个值。
    # 在这里就挡下，否则 Inno 编译到一半才报 VersionInfoVersion 格式错误，
    # 而 dotnet publish 那一分多钟已经白跑了。
    if ($Version -notmatch '^\d+(\.\d+){0,3}$' -or
        ($Version.Split('.') | Where-Object { [int64]$_ -gt 65535 })) {
        throw "版本号 '$Version' 不可用：手动指定只能是 1–4 段数字、每段 0–65535（例如 1.2.0）。不指定则自动用打包时刻。"
    }
    $NumVersion = $Version
} else {
    $now = Get-Date
    $Version    = 'V' + $now.ToString('yyyyMMdd_HHmmss')
    $NumVersion = '{0}.{1}.{2}.{3}' -f $now.Year, ($now.Month * 100 + $now.Day),
                                          ($now.Hour * 100 + $now.Minute), $now.Second
}
Write-Host "版本号: $Version（文件版本 $NumVersion）" -ForegroundColor Cyan

# --- 定位 Inno Setup --------------------------------------------------------
# 含用户目录：winget 默认把 Inno Setup 装到 %LOCALAPPDATA%\Programs，
# 只找 Program Files 会误判成"没装"。
$IsccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$Iscc = $IsccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $Iscc) {
    throw @"
未找到 Inno Setup 6。

请先安装（约 5 MB，免费，需 6.3 或更新版本）:
  https://jrsoftware.org/isdl.php
或用 winget:
  winget install JRSoftware.InnoSetup

两点注意：
  · 安装时勾选简体中文语言包，否则 [Languages] 段会编译失败；
  · 需要 6.3+：脚本用了 ArchitecturesAllowed=x64compatible，
    6.0-6.2 不认这个值。
"@
}
Write-Host "Inno Setup: $Iscc" -ForegroundColor Cyan

$scArg = if ($SelfContained) { 'true' } else { 'false' }

# 版本号必须显式传给 publish。此前这里不传，程序集版本一律是 props 里的 1.0.0——
# 用 -Version 打出来的包，安装包是新号，装进去的程序却还报 1.0.0。
# 全局属性会传到所有被引用的项目，内嵌的 Hosting.App 因此是同一个号。
#
#   Version               纯数字那一种，程序集版本与文件版本都从它来
#   InformationalVersion  给人看的那一种；程序状态栏显示的就是它
#   IncludeSourceRevision… 关掉。.NET 10 默认把四十位 git 提交号拼在
#                         InformationalVersion 后面，文件属性里的「产品版本」
#                         就成了 V20260919_113528+384d431… 一长串
$VersionArgs = @(
    "-p:Version=$NumVersion",
    "-p:InformationalVersion=$Version",
    '-p:IncludeSourceRevisionInInformationalVersion=false'
)

# =============================================================================
# 发布前后的检查，每个程序各一份
# =============================================================================

<#
.SYNOPSIS
  按宿主交付清单逐项检查协议和传输插件。
#>
function Assert-Plugins([string] $PublishIn) {
    $manifestPath = Join-Path $Root 'CommunicationKernel.Hosting.App/build/PluginDeployment.targets'
    $manifest = [xml](Get-Content -Raw -LiteralPath $manifestPath)
    $expected = @($manifest.SelectNodes('//PluginProject') | ForEach-Object {
        [IO.Path]::GetFileNameWithoutExtension($_.GetAttribute('Include').Replace('\', '/')) + '.dll'
    })
    if ($expected.Count -eq 0) { throw "插件交付清单为空：$manifestPath" }
    $pluginDir = Join-Path $PublishIn 'plugins'
    $missing = @($expected | Where-Object { -not (Test-Path -LiteralPath (Join-Path $pluginDir $_) -PathType Leaf) })
    if ($missing.Count) { throw "发布目录缺少插件：$($missing -join ', ')" }
    return $expected.Count
}

<#
.SYNOPSIS
  发布 WebMaster（单文件）并检查产物。
#>
function Publish-Web {
    $project   = Join-Path $Root 'CommunicationKernel.UI.WebMaster'
    $publishIn = Join-Path $project 'bin\Release\net10.0-windows\publish\win-x64'

    if (-not $SkipPublish) {
        Write-Host "`n[Web] 发布自包含单文件产物（首次约 1 分钟）…" -ForegroundColor Yellow

        # 先清掉上一次的产物：publish 不会删除已不再需要的文件，
        # 改过名或删掉的文件会一直留在目录里，被安装包原样打进去。
        if (Test-Path $publishIn) { Remove-Item $publishIn -Recurse -Force }

        & dotnet publish $project -c Release -p:PublishProfile=FolderProfile -p:SelfContained=$scArg @VersionArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish（Web）失败（退出码 $LASTEXITCODE）" }
    }

    # 打包前确认关键文件都在。缺了照样能编译出安装包，
    # 但装到客户机上才会发现界面没样式或一个协议都加载不出来。
    foreach ($p in @('CommunicationKernel.UI.WebMaster.exe', 'appsettings.json', 'wwwroot', 'plugins')) {
        if (-not (Test-Path (Join-Path $publishIn $p))) { throw "Web 发布产物缺少: $p" }
    }
    $plugins = Assert-Plugins $publishIn

    # 自包含单文件产物的主 exe 必然上百 MB（.NET 运行时都在里面）。
    # 只有几 MB 说明 SelfContained 实际没生效——多半是 .pubxml 里的值压过了命令行。
    # 漏过去的话安装包能正常打出来、能正常装完，只有在没装 .NET 的目标机器上
    # 双击时"什么都不发生"，排查代价极高。
    $exeMB = [math]::Round((Get-Item (Join-Path $publishIn 'CommunicationKernel.UI.WebMaster.exe')).Length / 1MB, 1)
    if ($SelfContained -and $exeMB -lt 50) {
        throw @"
Web 自包含发布未生效：主 exe 只有 $exeMB MB（自包含应为 150 MB 以上）。

请检查 $project\Properties\PublishProfiles\FolderProfile.pubxml
里的 <SelfContained>。Visual Studio 的发布界面会改写该文件。
"@
    }
    if (-not $SelfContained -and $exeMB -gt 50) {
        throw "指定了 -SelfContained `$false，但 Web 主 exe 有 $exeMB MB，看起来仍是自包含产物。"
    }

    Write-Host "[Web] 产物校验通过：插件 $plugins 个，主 exe $exeMB MB" -ForegroundColor Green
}

<#
.SYNOPSIS
  发布 WPF 桌面版（文件夹式）并检查产物。
.DESCRIPTION
  不做单文件：WPF + 内嵌 ASP.NET Core 做单文件要处理原生库自解压，
  而插件要从 exe 旁的 plugins 目录加载——文件夹式部署最稳。
  发布参数全部在命令行给出，本项目没有 .pubxml，不会被 VS 的发布界面改写。
#>
function Publish-Wpf {
    $project   = Join-Path $Root 'CommunicationKernel.UI.Wpf'
    $publishIn = Join-Path $project 'bin\Release\net10.0-windows\publish\win-x64'

    if (-not $SkipPublish) {
        Write-Host "`n[Wpf] 发布自包含文件夹产物（首次约 1 分钟）…" -ForegroundColor Yellow
        if (Test-Path $publishIn) { Remove-Item $publishIn -Recurse -Force }

        # 输出目录用 -o 而不是 -p:PublishDir=…\：以反斜杠结尾的参数传给原生程序时，
        # 路径里一旦有空格被加上引号，结尾的 \" 会被当成转义的引号，整条参数就错位了
        & dotnet publish $project -c Release -r win-x64 -p:SelfContained=$scArg -p:PublishSingleFile=false `
            -o $publishIn @VersionArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish（Wpf）失败（退出码 $LASTEXITCODE）" }
    }

    foreach ($p in @('CommunicationKernel.UI.Wpf.exe', 'appsettings.json', 'plugins',
                     'CommunicationKernel.Hosting.App.dll')) {
        if (-not (Test-Path (Join-Path $publishIn $p))) { throw "Wpf 发布产物缺少: $p" }
    }

    # 串口库必须由宿主提供（在根目录），而不只是插件自带那一份。
    # 缺了它，插件自带的那份会与宿主撞程序集身份，枚举串口时抛异常，
    # 现场表现是「串口号」下拉永远为空——安装、启动都正常，只有配串口设备时才发现
    if (-not (Test-Path (Join-Path $publishIn 'System.IO.Ports.dll'))) {
        throw "Wpf 发布产物根目录缺少 System.IO.Ports.dll：宿主必须自带串口库，见 PluginLoadContext 与 UI.Wpf.csproj 的同名引用。"
    }
    $plugins = Assert-Plugins $publishIn

    # 带出来的 appsettings.json 必须是本项目那份。此前它被随项目引用带来的
    # Hosting.App 那份顶替，里面的 Kestrel 端点让内嵌引擎双击启动时自己跟自己抢端口
    if (Select-String -Path (Join-Path $publishIn 'appsettings.json') -Pattern '"Kestrel"' -Quiet) {
        throw "Wpf 发布产物里的 appsettings.json 是 Hosting.App 那份（含 Kestrel 端点），应为 UI.Wpf 自己的。检查 csproj 里 appsettings.json 的 None 项。"
    }

    # 被引用项目的 apphost 不能混进来：它是框架依赖的，还会和本程序抢宿主互斥量
    if (Test-Path (Join-Path $publishIn 'CommunicationKernel.Hosting.App.exe')) {
        throw "Wpf 发布产物里混进了 CommunicationKernel.Hosting.App.exe，检查 csproj 的 DropHostAppHost 目标。"
    }

    # 文件夹式发布的主 exe 只是个几百 KB 的启动器，不能像 Web 那样看大小判断自包含。
    # 改看运行时本体：自包含产物里一定有 coreclr.dll 与 WPF 的 PresentationFramework.dll
    $runtimeFiles = @('coreclr.dll', 'hostfxr.dll', 'PresentationFramework.dll', 'Microsoft.AspNetCore.Server.Kestrel.Core.dll')
    $missing = $runtimeFiles | Where-Object { -not (Test-Path (Join-Path $publishIn $_)) }
    if ($SelfContained -and $missing) {
        throw "Wpf 自包含发布未生效：产物里缺少运行时文件 $($missing -join ', ')。"
    }
    if (-not $SelfContained -and (Test-Path (Join-Path $publishIn 'coreclr.dll'))) {
        throw "指定了 -SelfContained `$false，但 Wpf 产物里有 coreclr.dll，看起来仍是自包含产物。"
    }

    $sizeMB = [math]::Round(((Get-ChildItem $publishIn -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 0)
    Write-Host "[Wpf] 产物校验通过：插件 $plugins 个，目录共 $sizeMB MB" -ForegroundColor Green
}

<#
.SYNOPSIS
  用 Inno Setup 编译一个安装包，并确认产物确实生成了。
#>
function Build-Setup([string] $IssName, [string] $SetupPrefix, [string] $Label) {
    Write-Host "`n[$Label] 生成安装包（LZMA2 压缩，约 1-2 分钟）…" -ForegroundColor Yellow
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

    # 编译输出直接给控制台（Out-Host）：不然会混进本函数的返回值里
    & $Iscc "/DAppVersion=$Version" "/DAppVersionNum=$NumVersion" (Join-Path $PSScriptRoot $IssName) | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup 编译 $IssName 失败（退出码 $LASTEXITCODE）" }

    $setup = Join-Path $OutDir "$SetupPrefix-Setup-$Version.exe"
    if (-not (Test-Path $setup)) { throw "未生成预期的安装包: $setup" }

    $mb = [math]::Round((Get-Item $setup).Length / 1MB, 1)
    Write-Host "[$Label] 完成: $setup ($mb MB)" -ForegroundColor Green
    return $setup
}

# =============================================================================
# 执行
# =============================================================================

$Mode = if ($SelfContained) { '自包含（目标机无需安装 .NET）' }
        else { '框架依赖（目标机需 .NET 10 桌面运行时 + ASP.NET Core 运行时）' }
Write-Host "打包: $App，$Mode" -ForegroundColor Cyan
if ($SkipPublish) { Write-Host "已跳过发布（-SkipPublish），直接用现有产物" -ForegroundColor DarkGray }

# 先把要打的都发布并校验完，再统一编译安装包：
# 任何一个产物有问题都在最前面失败，不会出现「Web 包打好了、Wpf 发布才报错」的半成品
if ($App -in 'Web', 'All') { Publish-Web }
if ($App -in 'Wpf', 'All') { Publish-Wpf }

$made = @()
if ($App -in 'Web', 'All') { $made += Build-Setup 'CommunicationKernel.iss'     'CommunicationKernel.Web'     'Web' }
if ($App -in 'Wpf', 'All') { $made += Build-Setup 'CommunicationKernel.Wpf.iss' 'CommunicationKernel-Desktop' 'Wpf' }

Write-Host "`n全部完成：" -ForegroundColor Green
$made | ForEach-Object { Write-Host "  $_" -ForegroundColor Green }
