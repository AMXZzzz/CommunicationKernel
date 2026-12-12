using System;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using CommunicationKernel.Hosting.App;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging;

// -----------------------------------------------------------------------------
// 文件: AppMain.cs
// 层级: Hosting.App / Entry
// 作用: 组合根 —— 装配依赖、映射 gRPC 端点、启动宿主。
// 说明:
// 1) Host 作为多 UI 统一中枢入口，仅暴露服务，不承载 UI 逻辑。
// 2) 这里是唯一知晓具体实现类型的位置：其余各层一律只依赖接口。
// 3) 并发控制在 Router 层与 RouteEntry 门控，本文件不涉及。
// 4) 监听地址由配置决定（appsettings.json 的 Kestrel:Endpoints:Grpc:Url），
//    默认 http://localhost:5000 与 WPF 客户端默认地址一致。
//    跨机部署使用带服务端证书的 Kestrel HTTPS 端点和 Hosting__RemoteAccessToken。
// 5) Protocols 必须是 Http2，不能是 Http1AndHttp2：
//    gRPC 只跑在 HTTP/2 上，而明文端点没有 TLS ALPN 可供协议协商——
//    Kestrel 在明文上同时配两种协议时无法区分，会退回纯 HTTP/1.1，
//    此时所有 gRPC 调用被服务端以 HTTP_1_1_REQUIRED 直接拒绝。
// 6) launchSettings.json 里 launchBrowser 必须为 false，且不要写 applicationUrl：
//    · 默认回环端点使用 h2c，浏览器不做明文 HTTP/2，
//      弹出来只会显示 "An HTTP/1.x request was sent to an HTTP/2 only endpoint."；
//    · applicationUrl（即 ASPNETCORE_URLS）优先级低于上面第 4 条的
//      Kestrel:Endpoints，写了也不生效，只会与实际绑定不符、误导排查。
//    另注：launchSettings.json 不接受注释——加了整个 profile 会静默失效
//    （dotnet run 报 "'/' is an invalid start of a property name"），
//    所以相关说明只能写在这里。
// -----------------------------------------------------------------------------

// ============================================================================
// 单实例：双击 exe 时如果已经有一个宿主在跑，第二个会因 :5000 被占立刻退出。
// Explorer 下控制台随进程关掉，操作员只看到「一闪而过」，以为没启动。
// 互斥量在绑端口之前拦截，并弹框说明。拿不到互斥量时不阻断，后面的绑定失败仍会接住。
// ============================================================================
Mutex? instanceLock = null;
try
{
    instanceLock = new Mutex(initiallyOwned: true, HostingComposition.InstanceMutexName, out bool createdNew);
    if (!createdNew)
    {
        ReportDuplicateInstance();
        return;
    }
}
catch (AbandonedMutexException)
{
    // 上一个进程崩溃后互斥量被遗弃，本进程已经接手，继续启动
}
catch
{
    // 无命名互斥量权限等：不因此放弃启动
}

try
{

// ============================================================================
// 创建宿主
// ============================================================================

// 读取 appsettings / 环境变量，准备 DI 与 Kestrel 配置
var builder = WebApplication.CreateBuilder(args);

// ============================================================================
// 服务注册
// ============================================================================

HostingComposition.AddServices(builder.Services, builder.Configuration);

// ============================================================================
// 构建应用
// ============================================================================

// 冻结服务容器，生成可运行的 WebApplication
var app = builder.Build();

// 立刻构造引擎并预热插件
_ = HostingComposition.Warmup(app);

// 映射 gRPC 服务端点（Health / 路由 / 读写均走 HostingGrpcService）
HostingComposition.MapEndpoints(app);

// 辅助根路由：浏览器直连时给出引导，避免空白 404
app.MapGet("/", () => "CommunicationKernel.Hosting.App is running. Use a gRPC client to call endpoints./ [引导文]: CommunicationKernel.Hosting.App 服务端初始化Done ");

// ============================================================================
// 运行时记录实际绑定地址，便于现场核对 TLS 端点与端口。
app.Lifetime.ApplicationStarted.Register(() => {
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Hosting.App.Endpoint");
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
    if (addresses != null)
        foreach (string address in addresses)
            logger.LogInformation("gRPC 监听 {Address}；跨机控制要求 HTTPS 和已配置的访问令牌。", address);
});

// ============================================================================
// 运行
// ============================================================================
// 阻塞运行，直至进程收到停止信号。
//
// 单独接住绑定失败：端口被占用时 Kestrel 抛 IOException，
// 不接的话调试器直接断在 app.Run()，命令行下则是一整屏堆栈，
// 而真正有用的信息只有一句「端口被占了」。
// 树莓派上更要紧——systemd 配了 Restart=always，
// 一个没说清楚的绑定失败会变成无限重启，日志里全是同一份堆栈。
try
{
    app.Run();
}
catch (Exception ex) when (IsAddressInUse(ex))
{
    // 这里<b>不能</b>再用 app.Services 取 ILogger：
    // app.Run() 抛出时宿主已经把 DI 容器释放了，
    // GetRequiredService 会再抛一个 ObjectDisposedException，
    // 把真正有用的「端口被占了」盖成一句莫名其妙的「Cannot access a disposed object」。
    ReportStartupFailure(
        "监听地址已被占用，宿主无法启动。\n\n" +
        "多半是已经有一个 Hosting.App 在跑了（任务管理器里看 CommunicationKernel.Hosting.App）。\n" +
        "关掉网页不会停宿主；要停掉请关这个黑窗口，或结束该进程。\n\n" +
        "原始错误：" + ex.Message);
    Environment.Exit(1);
}
catch (Exception ex)
{
    ReportStartupFailure("宿主启动失败。\n\n" + ex.Message);
    Environment.Exit(1);
}

GC.KeepAlive(instanceLock);

}
catch (Exception ex)
{
    // CreateBuilder / 插件预热阶段的失败同样会让双击「一闪而过」
    ReportStartupFailure("宿主启动失败。\n\n" + ex.Message);
    Environment.Exit(1);
}

// ============================================================================
// 启动失败时让操作员看得见
// ============================================================================

/// <summary>已经有一个宿主进程时的提示（双击第二份 exe）。</summary>
static void ReportDuplicateInstance()
{
    const string message =
        "CommunicationKernel.Hosting.App 已经在运行，不必再开一份。\n\n" +
        "本机只能有一份宿主。WebMaster 会把本宿主带进自己的进程，两者不能同时开。\n" +
        "真要重启：任务管理器结束 CommunicationKernel.Hosting.App 或 WebMaster，再双击本程序。";
    Console.Error.WriteLine();
    Console.Error.WriteLine("[启动失败] " + message);
    ShowStartupDialog(message);
    HoldForOperator();
}

/// <summary>把启动失败写到 stderr；Windows 双击时再弹框，避免窗口一闪而过。</summary>
static void ReportStartupFailure(string message)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine("[启动失败] " + message);
    Console.Error.WriteLine();
    ShowStartupDialog(message);
    HoldForOperator();
}

/// <summary>Windows 桌面会话弹消息框；无桌面 / Linux 只靠 stderr（systemd 进 journal）。</summary>
static void ShowStartupDialog(string message)
{
    if (!OperatingSystem.IsWindows())
        return;
    try
    {
        // 0x00000010 = MB_ICONERROR，0x00040000 = MB_TOPMOST
        _ = MessageBoxW(
            IntPtr.Zero,
            message,
            "CommunicationKernel 宿主启动失败",
            0x00000010 | 0x00040000);
    }
    catch
    {
        // 服务模式、无桌面：弹框失败是正常的
    }
}

/// <summary>无消息框可弹时（Linux 终端、重定向失败）停一下，让人看清 stderr。</summary>
static void HoldForOperator()
{
    if (OperatingSystem.IsWindows())
        return;
    if (!Environment.UserInteractive || Console.IsInputRedirected)
        return;
    Console.Error.WriteLine("按任意键关闭...");
    try { Console.ReadKey(intercept: true); } catch { }
}

/// <summary>
/// 端口占用。Windows 中文系统的 SocketException 文案不含 "address already in use"，
/// 只认英文会接不住，双击仍然一闪而过。
/// </summary>
static bool IsAddressInUse(Exception ex)
{
    for (Exception? e = ex; e is not null; e = e.InnerException)
    {
        if (e is AddressInUseException)
            return true;
        if (e is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse)
            return true;
        if (e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
            return true;
        if (e.Message.Contains("只允许使用一次", StringComparison.Ordinal))
            return true;
    }
    return false;
}

/// <summary>Win32 消息框，仅用于启动失败提示。</summary>
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
