// -----------------------------------------------------------------------------
// 文件: Main.cs
// 层级: UI 层 — Blazor Server 应用程序入口
// 作用: 注册会话、日志、设备/变量持久化，配置中间件与组件路由。
//
// 无控制台运行:
//   本项目是 WinExe（见 csproj），直接运行 exe 不会弹控制台窗口。
//   代价是启动失败会变成"什么都不发生"——没有黑框也就没有任何错误输出。
//   因此整个启动流程被 try/catch 兜住，失败时写日志文件 + 弹消息框。
//   改动本文件时不要把那段兜底删掉，否则端口被占之类的问题会完全静默。
//
// 托盘驻留:
//   进程在右下角托盘。关闭浏览器不会退出；退出、打开界面、看日志都走托盘菜单。
//   再双击一次 exe 会通知已在跑的实例打开界面，而不是再起一份去抢端口。
//   从 VS / dotnet run 启动时会继承一个黑框，启动后立刻拆掉（HideAttachedConsole）。
//
// 通讯引擎: 后开的连先开的
//   本机没有引擎在跑时，本进程自己带起，gRPC 只绑定专用回环端口。
//   已经有了——桌面版先开了，或独立 Hosting.App 在跑——就不再起一份，连过去共用：
//   不注册引擎服务、不监听 gRPC 端口，HostingClient 连 127.0.0.1:<gRPC 端口>。
//   此前这种情况下直接拒绝启动，于是「先开桌面版、再开 Web 版」这个顺序根本用不了。
//   两个程序后台对账都只动自己配置里的设备，不会注销对方注册的路由，共用一个引擎是安全的。
//
//   代价：引擎归先开的那个程序。它退出，引擎就没了，本进程显示「未就绪」，要重启才会自己带起。
//   跨机 WPF / SDK 连接配置了 HTTPS 和控制令牌的独立宿主。
//
// 浏览器由谁打开:
//   由 LanAccess.OpenBrowser 负责，受配置项 Web:LaunchBrowser 控制（默认开）。
//   launchSettings.json 里的 launchBrowser 已相应改为 false——
//   两边都开会在 `dotnet run` 时弹出两个标签页。
//   launchSettings.json 是严格 JSON，**不能写注释**（写了会让整个 profile
//   静默失效，dotnet run 直接忽略其中的所有设置），所以这条说明只能放在这里。
// -----------------------------------------------------------------------------

using System.Runtime.InteropServices;
using CommunicationKernel.Hosting.App;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.WebMaster.Components;
using CommunicationKernel.UI.WebMaster.Services;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;

// 托盘程序不需要控制台。WinExe 双击本来没有；VS / dotnet run 会塞一个黑框过来。
HideAttachedConsole();

//! 互斥体
Mutex? instanceLock = null;
Mutex? hostingLock = null;
EventWaitHandle? showEvent = null;

try {

    // ============================================================================
    // 单实例：已经在托盘里跑时，再双击只是把界面唤出来
    // ============================================================================
    try {
        //! 尝试创建一个互斥体, 创建成功返回true ,  创建失败,即存在一个互斥体,则返回false
        instanceLock = new Mutex(initiallyOwned: true, TrayHost.MutexName, out bool createdNew);
        if (!createdNew) {
            //! 唤起互斥体寄生进程
            NotifyRunningInstance();
            return;
        }
    } catch (AbandonedMutexException) {
        // 上一份崩溃后互斥量被遗弃，本进程已经接手，继续启动
    } catch {
        // 没命名互斥量权限：不因此放弃启动
    }

    //! 创建事件句柄
    showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, TrayHost.ShowEventName);
    EventWaitHandle showSignal = showEvent;

    // 引擎互斥量（全机一份引擎）。抢到 = 本进程带起引擎并一直持有它，独立 exe 再开会被挡住；
    // 抢不到 = 桌面版或独立 Hosting.App 已经带起了引擎：后开的连先开的，本进程不再起一份
    bool engineShared = false;
    try {
        hostingLock = new Mutex(initiallyOwned: true, HostingComposition.InstanceMutexName, out bool hostingFree);
        if (!hostingFree) {
            hostingLock.Dispose();
            hostingLock = null;
            engineShared = true;
        }
    } catch (AbandonedMutexException) {
        // 上一份崩溃后互斥量被遗弃，本进程已经接手
    } catch {
        // 没权限不因此放弃；后面绑 gRPC 端口失败仍会接住
    }

    // ASPNETCORE_URLS 会压掉下面的双端口绑定
    string? inheritedUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
    if (!string.IsNullOrWhiteSpace(inheritedUrls)) {
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
    }

    //! 创建Web App工厂
    WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

    //! 枚举端口
    int listenPort = WebSettingsStore.ResolveListenPort(builder.Configuration, inheritedUrls);
    int grpcPort = builder.Configuration.GetValue("Hosting:GrpcPort", HostingComposition.DefaultGrpcPort);
    if (grpcPort is < 1024 or > 65535 || grpcPort == listenPort)
        grpcPort = HostingComposition.DefaultGrpcPort == listenPort ? 5001 : HostingComposition.DefaultGrpcPort;

    //! 配置协议
    builder.WebHost.ConfigureKestrel(options => {
        options.ListenAnyIP(listenPort, listen => listen.Protocols = HttpProtocols.Http1AndHttp2);
        // 共用别人的引擎时这个口是它在听，本进程再绑只会撞端口
        if (!engineShared)
            options.ListenLocalhost(grpcPort, HostingComposition.ListenGrpc);
    });

    // ============================================================================
    // 服务注册
    // ============================================================================

    // 操作员日志：先建 Store，再挂到 Logging，保证页面与 ILogger 共用一份缓冲
    AppLogStore logStore = new();
    builder.Services.AddSingleton(logStore);
    builder.Logging.AddProvider(new AppLogLoggerProvider(logStore));

    // Blazor Server 组件和交互支持
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    // 断线保留电路，避免操作员刷新前短暂掉线就把页面状态清掉
    builder.Services.Configure<CircuitOptions>(options => {
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3);
        options.DetailedErrors = builder.Environment.IsDevelopment();
    });

    // 本地持久化（设备 / 变量 / Web 端口）
    builder.Services.AddSingleton<WebSettingsStore>();
    builder.Services.AddSingleton<WebProxySettingsStore>();
    builder.Services.AddSingleton<WebAuthStore>();
    builder.Services.AddSingleton<WebTunnelSettingsStore>();

    // 把「实际」端口带给界面。设置页不能从浏览器地址栏推断——
    // 经反向代理访问时那是代理的端口，见 WebRuntimeInfo.cs 文件头。
    WebRuntimeInfo runtime = new(listenPort, grpcPort, engineShared);
    builder.Services.AddSingleton(runtime);

    // 内网穿透：frpc.exe 不随包分发，由用户自行放到 exe 旁边（见 WebTunnelSettings.cs）。
    // 单例既供设置页读状态，也作为 HostedService 托管子进程。
    WebTunnelSettings tunnelSettings = WebTunnelSettingsStore.Load();
    builder.Services.AddSingleton(sp =>
        new FrpcHost(tunnelSettings, listenPort, sp.GetRequiredService<AppLogStore>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<FrpcHost>());

    // ------------------------------------------------------------------------
    // 登录（仅在设了口令时才真正拦截）
    // ------------------------------------------------------------------------
    //
    // 认证服务无条件注册：设置页要能在运行时设/改口令，
    // 而中间件与端点策略是否生效由下面的 authEnabled 决定。
    // 全部按启动时的状态装配——刚设完口令要重启才拦得住，设置页已写明这点。
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options => {
            options.LoginPath = WebAuthEndpoints.LoginPath;
            options.LogoutPath = WebAuthEndpoints.LogoutPath;

            // 现场是长时间开着的看板，一天一登比较合适；滑动过期让活跃会话不被打断
            options.ExpireTimeSpan = TimeSpan.FromDays(1);
            options.SlidingExpiration = true;

            options.Cookie.Name = "ck_auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;

            // SameAsRequest 而非 Always：局域网是明文 http，
            // 写死 Always 会让 Cookie 在内网根本存不下来，表现为"登录后又跳回登录页"。
            // 经 HTTPS 反代时请求协议已被转发头改写成 https，这里自然会带上 Secure。
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
    builder.Services.AddAuthorization();

    // ------------------------------------------------------------------------
    // 强制 HTTPS 的参数（仅在设置里开了才会被用到，见下方中间件）
    // ------------------------------------------------------------------------
    builder.Services.AddHttpsRedirection(options => {
        // 307 而非默认的 302：307 保证浏览器<b>重发原方法与请求体</b>。
        // 用 302 的话，登录表单的 POST 会被降级成 GET 重发，
        // 口令直接丢失，用户看到的是"点了登录没反应"。
        options.RedirectStatusCode = StatusCodes.Status307TemporaryRedirect;

        // 跳到公网的 443，而不是本进程自己的端口。
        // 不指定时框架会去猜（找本进程的 https 侦听器），而这里根本没有，
        // 猜不出就<b>整个跳过重定向</b>——开关看着开了却毫无作用。
        options.HttpsPort = 443;
    });

    builder.Services.AddHsts(options => {
        // 30 天。不用常见的 365 天，也不开 IncludeSubDomains / Preload——
        // 这些都由浏览器缓存且无法远程撤销，以后要退回 http 时会很难收拾。
        options.MaxAge = TimeSpan.FromDays(30);
        options.IncludeSubDomains = false;
        options.Preload = false;
    });
    builder.Services.AddSingleton<WebDeviceStore>();
    builder.Services.AddSingleton<RawTerminalSettingsStore>();
    builder.Services.AddSingleton<WebVariableStore>();
    builder.Services.AddSingleton<WebTemplateStore>();
    builder.Services.AddSingleton<WebLineStore>();

    // MES 监控的数据来源：按 web-lines.json 的编排，对着变量表里的实时读值算。
    // 页面认的是 IMesDataSource，不认具体实现。
    // 报警记录的落盘位置在这里给：构造函数不自己去摸 WebPaths，
    // 否则测试一构造就会往真实的 config 目录里写记录
    builder.Services.AddSingleton<IMesDataSource>(sp => new MesDataSource(
        sp.GetRequiredService<WebLineStore>(),
        sp.GetRequiredService<WebVariableStore>(),
        sp.GetRequiredService<WebDeviceStore>(),
        sp.GetRequiredService<EngineSession>(),
        sp.GetRequiredService<AppLogStore>(),
        WebPaths.AlarmLogFile));

    // MES 的控制下发。与上面那个刻意分开：数据源只算不写，本服务只写不算。
    // 监控页每秒要取好几次快照，把写入混进那条路径上，
    // 任何一次误触发都会变成一串误触发。单例是必须的——
    // 它内部用一张表挡住同一点位上的脉冲重叠，每个电路一份就挡不住了。
    builder.Services.AddSingleton<IMesControlService, MesControlService>();

    // 本进程带上 Hosting.App：同一份组合根，UI 经 HostingClient 访问 gRPC 专用回环端口。
    // 共用别人的引擎时不注册：界面本来就只经 HostingClient 访问引擎，连哪个都一样
    if (!engineShared)
        HostingComposition.AddServices(builder.Services, builder.Configuration);
    string localGrpc = runtime.GrpcAddress;
    builder.Services.AddSingleton<HostingClient>(sp =>
        new HostingClient(localGrpc, sp.GetRequiredService<ILogger<HostingClient>>()));

    builder.Services.AddSingleton<IHostingClient>(sp => sp.GetRequiredService<HostingClient>());

    // 设备对账：持有「手动断开」与退避的那本账。必须是单例——
    // 会话的后台节拍与设备服务的人为操作记在同一本账上，两本账的后果是
    // 人点了「断开」的设备下一拍又被连回去
    builder.Services.AddSingleton<DeviceReconciler>();

    // 会话：单例即 HostedService。只观察（健康、状态流、路由清单），每个节拍驱动一次对账
    builder.Services.AddSingleton<EngineSession>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<EngineSession>());

    // 设备操作：页面唯一的设备改动入口，页面不得再直接持有 IHostingClient
    builder.Services.AddSingleton<IAddressHintService>(sp => sp.GetRequiredService<HostingClient>());
    builder.Services.AddSingleton<IRawChannelClient>(sp => sp.GetRequiredService<HostingClient>());
    builder.Services.AddSingleton<IWebDeviceService, WebDeviceService>();

    // 变量读写：页面与后台轮询器共用，保证字节序处理不再分叉。
    builder.Services.AddSingleton<IWebVariableService, WebVariableService>();

    // 变量表的改动入口（增改删、模板、导入、批量改地址）：变量页对变量表只读
    builder.Services.AddSingleton<IWebVariableEditor, WebVariableEditor>();

    // 变量轮询：Host 离线时跳过
    builder.Services.AddHostedService<VariablePoller>();

    // 托盘：关浏览器不等于退出
    builder.Services.AddSingleton(showSignal);
    builder.Services.AddHostedService<TrayHost>();

    // ============================================================================
    // 构建应用
    // ============================================================================

    // 反代设置要在装配中间件之前读出来。用静态方法读文件而非从 DI 取——
    // 此刻容器还没建好，而中间件管线的形状取决于这份配置。
    WebProxySettings proxySettings = WebProxySettingsStore.Load();

    // 是否设了口令。与反代设置同理：中间件管线在启动时装配，
    // 设完口令要重启才生效（设置页已写明）。
    //
    // 口令文件在、却读不出来时也要装：那是「锁定」，登录一律不放行，
    // 而不是退回不设防（理由见 WebAuthStore 文件头）。
    bool authEnabled = WebAuthStore.State() != WebAuthState.Off;

    // 锁定了要当场说出来：现场的人看到的只是「谁都登不进去」，得有地方写明为什么、怎么恢复
    if (WebAuthStore.LoadProblem() is string authProblem)
        logStore.Error("Auth", authProblem);

    WebApplication app = builder.Build();

    if (engineShared) {
        logStore.Info("Engine",
            "本机已有通讯引擎在运行（桌面版或 Hosting.App 先开了），本程序不再起一份，共用它：" + localGrpc
            + "。它退出后引擎就没了，重启本程序会自己带起");
    } else {
        var protocols = HostingComposition.Warmup(app);
        HostingComposition.MapEndpoints(app, grpcPort);
        if (protocols.Count == 0)
            logStore.Error("Engine", "未加载到任何协议插件，设备将无法选择协议");
        else
            logStore.Info("Engine", "已加载 " + protocols.Count + " 个协议；gRPC " + localGrpc);
    }

    // ========================================================================
    // 反向代理（公网中转）
    // ========================================================================
    //
    // 必须排在<b>所有</b>其它中间件之前：它的作用是把请求的协议与主机名
    // 改写成用户浏览器那一侧的真实值，排在后面的话，前面的组件已经
    // 按错误的协议做完决策了。
    //
    // 不启用时一行中间件都不装——本机与局域网直连场景没有代理，
    // 装上反而会因为信任了不存在的转发头而带来被伪造的风险。
    if (proxySettings.Enabled) {
        ForwardedHeadersOptions fho = new()
        {
            // 只认这两个：协议决定 Blazor 的 WebSocket 用 ws 还是 wss，
            // 主机名决定页面里生成的绝对地址。
            ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
        };

        // 默认只信任回环地址。经 frp 之类的隧道进来时来源不是回环，
        // 不清空这两个集合的话转发头会被直接丢弃，配了等于没配。
        // KnownIPNetworks 取代了 net10 起废弃的 KnownNetworks（ASPDEPR005），语义相同
        fho.KnownIPNetworks.Clear();
        fho.KnownProxies.Clear();

        if (proxySettings.TrustedProxies.Count > 0) {
            foreach (string ip in proxySettings.TrustedProxies) {
                if (System.Net.IPAddress.TryParse(ip, out System.Net.IPAddress? parsed))
                    fho.KnownProxies.Add(parsed);
                else
                    logStore.Warn("Proxy", "可信代理地址无法解析，已忽略: " + ip);
            }
        } else {
            // 未指定可信代理时，KnownProxies 为空即表示不校验来源。
            // 这是有意的取舍：现场往往拿不到隧道出口的固定 IP。
            // 代价是任何能直连本端口的人都能伪造协议头——所以这个端口
            // 本来就不该直接暴露在公网上，前面必须有反代。
            logStore.Warn("Proxy",
                "未配置可信代理 IP：将接受任意来源的转发头。请确保 Web 端口只对反向代理开放。");
        }

        //! 
        app.UseForwardedHeaders(fho);

        // ----------------------------------------------------------------
        // 强制 HTTPS
        // ----------------------------------------------------------------
        //
        // 必须紧跟在 UseForwardedHeaders 之后：判断依据是 Request.IsHttps，
        // 而那个值正是上一行刚从 X-Forwarded-Proto 改写出来的。
        // 排到它前面，每个请求看到的都还是明文 http，会无条件重定向 → 死循环。
        //
        // 证书在公网机上，本进程只监听明文 http：
        // 用户 --https--> 反代（终止 TLS）--http+XFP:https--> 本进程
        // 因此这里判定 IsHttps=true，不会再重定向；只有用户直接敲 http:// 时才跳。
        if (proxySettings.HttpsRedirectActive) {
            // HSTS：告诉浏览器今后一律用 https，连第一次的明文跳转都省掉。
            // 30 天而非常见的 1 年，也不带 includeSubDomains / preload——
            // 这三项都会被浏览器缓存且<b>无法远程撤销</b>，
            // 万一以后要退回 http，用户侧只能手动清 HSTS 记录，现场做不到。
            app.UseHsts();

            app.UseHttpsRedirection();

            logStore.Info("Proxy", "已启用强制 HTTPS（http 访问将 307 跳转，并下发 HSTS 30 天）");
        }

        // 反代到子路径（https://example.com/ck/）时才需要。
        // 直接反代到根路径时留空，装上反而会让所有路由多一层前缀而 404。
        if (proxySettings.PathBase.Length > 0)
            app.UsePathBase(proxySettings.PathBase);

        logStore.Info("Proxy",
            "已启用反向代理支持（子路径=" +
            (proxySettings.PathBase.Length == 0 ? "根" : proxySettings.PathBase) +
            "，可信代理=" +
            (proxySettings.TrustedProxies.Count == 0 ? "不限" : string.Join(",", proxySettings.TrustedProxies)) + "）");
    }

    // 生产环境：异常处理中间件（开发环境 Blazor 有内置错误 UI）
    if (!app.Environment.IsDevelopment())
        app.UseExceptionHandler("/Error", createScopeForErrors: true);

    // 静态文件（wwwroot 下的 CSS、图片、脚本）
    app.UseStaticFiles();

    // 防 CSRF（Blazor 表单组件需要）
    app.UseAntiforgery();

    // ========================================================================
    // 登录拦截
    // ========================================================================
    //
    // 只在设了口令（含口令文件坏了、锁定）时才装。没设口令＝本机/局域网直接用，不该平白多两层中间件，
    // 也不该让人在内网被一个自己没设过的登录页拦住。
    //
    // 必须排在 UseStaticFiles 之后：登录页要用 css/*.css，
    // 排在前面会让样式表也需要登录才能取，登录页于是变成一片白。
    if (authEnabled) {
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAuthEndpoints();
    }

    // Blazor 组件路由（含 Interactive Server）
    RazorComponentsEndpointConventionBuilder blazor = app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    // 认证<b>只加在 Blazor 端点上</b>，绝不用全局 FallbackPolicy。
    // gRPC 的 :5000 在同一个应用里，而 WPF 与本进程回环调用都不带 Cookie——
    // 一旦被全局策略覆盖，上位机会直接连不上引擎，且错误信息完全看不出是认证造成的。
    if (authEnabled)
        blazor.RequireAuthorization();

    // 监听就绪后再开浏览器、记下局域网地址。
    //
    // 必须挂在 ApplicationStarted 上而不是 Run 之前：端口尚未绑定时打开浏览器，
    // 用户看到的是"无法访问此网站"，然后手动刷新才好——那比不开还差。
    //
    // 地址从 IServerAddressesFeature 取实际绑定值，不写死端口：
    // appsettings 或命令行随时可能改端口，写死会打开一个空白页。
    app.Lifetime.ApplicationStarted.Register(() => {
        LogListenAddresses(app, runtime);
        if (builder.Configuration.GetValue("Web:LaunchBrowser", defaultValue: true))
            LanAccess.OpenBrowser(app.Services.GetService<IServer>());
    });

    // 阻塞监听，直到进程收到停止信号（托盘「退出」或系统关机）
    app.Run();

} catch (Exception ex) {
    // 无控制台时这是唯一的错误出口。最常见的两种：
    //   端口被占（上一次没退干净，或别的程序占了 5000/64000）
    //   appsettings.json 语法错误（改配置时漏了逗号或引号）
    ReportStartupFailure(ex);

    // 非 0 退出码便于脚本与看门狗识别启动失败
    Environment.ExitCode = 1;
} finally {
    showEvent?.Dispose();
    hostingLock?.Dispose();
    instanceLock?.Dispose();
}

// ============================================================================
// 启动后打开浏览器
// ============================================================================

/// <summary>
/// 把实际监听地址和手机可访问的局域网 URL 打到日志。
/// </summary>
/// <remarks>
/// 默认绑 <c>0.0.0.0</c> 之后，操作员最常问的就是「手机打开哪个地址」。
/// 启动时直接写出来，避免再去跑 ipconfig。
/// </remarks>
static void LogListenAddresses (WebApplication app, WebRuntimeInfo runtime) {
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Web.Endpoint");
    ICollection<string>? addresses = app.Services
        .GetService<IServer>()?
        .Features.Get<IServerAddressesFeature>()?
        .Addresses;

    if (addresses is null || addresses.Count == 0) {
        logger.LogWarning("无法获取实际监听地址。");
        return;
    }

    foreach (string address in addresses)
        logger.LogInformation("Web 监听 {Address}", address);

    if (runtime.EngineShared)
        logger.LogInformation("gRPC 不在本进程：共用本机已在运行的引擎 127.0.0.1:{Port}", runtime.GrpcPort);
    else
        logger.LogInformation("gRPC 仅监听本机回环端口 {Port}", runtime.GrpcPort);

    int port = runtime.ListenPort;
    foreach (string ip in LanAccess.EnumerateIPv4())
        logger.LogInformation("同网段设备访问：http://{Address}:{Port}", ip, port);
}

/// <summary>
/// 已有实例在跑：唤出它的界面，本进程直接退出。
/// </summary>
static void NotifyRunningInstance () {
    try {
        using EventWaitHandle show = EventWaitHandle.OpenExisting(TrayHost.ShowEventName);
        show.Set();
        return;
    } catch {
        // 事件还没建好或没有权限：退回到弹框
    }

    try {
        _ = MessageBoxW(
            IntPtr.Zero,
            "CommunicationKernel Web 上位机已经在运行。\n请看右下角托盘图标，右键可打开界面或退出。",
            "CommunicationKernel Web",
            0x00000040 | 0x00040000);
    } catch {
        // 无桌面会话
    }
}

// ============================================================================
// 启动失败的可见化
// ============================================================================

/// <summary>
/// 把启动失败写进日志文件，并在 Windows 上弹一个消息框。
/// </summary>
/// <remarks>
/// 本方法自身绝不能抛异常——它是最后一道出口，
/// 在这里再抛一次会让进程带着一个更没头绪的异常退出。
/// </remarks>
static void ReportStartupFailure (Exception ex) {
    string extra = string.Empty;
    if (ex.Message.Contains(":5000", StringComparison.Ordinal)
        || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Address already in use", StringComparison.OrdinalIgnoreCase)) {
        extra =
            "端口被占用。本程序同时听 Web 口（默认 64000）和 gRPC 口（默认 5000）。\n" +
            "关掉独立的 Hosting.App.exe，或结束上一份没退干净的 WebMaster。\n\n";
    }

    string message =
        "CommunicationKernel Web 上位机启动失败。\n\n" +
        extra +
        ex.Message + "\n\n" +
        "常见原因：\n" +
        "· 端口被占用——上一次没退干净，或独立 Hosting.App.exe 还在听 5000\n" +
        "· appsettings.json 语法错误\n\n" +
        "详细信息见日志文件。";

    // 先落盘：弹框可能因为会话隔离等原因显示不出来，日志是更可靠的那一条路
    string logPath = string.Empty;
    try {
        logPath = Path.Combine(AppContext.BaseDirectory, "startup-error.log");
        File.WriteAllText(
            logPath,
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
            ex + Environment.NewLine);
    } catch {
        // 目录只读或磁盘满：还有弹框这条路，不因写日志失败而中断
    }

    try {
        if (OperatingSystem.IsWindows()) {
            // 直接 P/Invoke user32，避免启动失败路径再依赖 WinForms 消息循环
            // 0x00000010 = MB_ICONERROR，0x00040000 = MB_TOPMOST（保证不被浏览器盖住）
            _ = MessageBoxW(
                IntPtr.Zero,
                message + (logPath.Length == 0 ? string.Empty : "\n" + logPath),
                "CommunicationKernel 启动失败",
                0x00000010 | 0x00040000);
        } else {
            Console.Error.WriteLine(message);
            Console.Error.WriteLine(ex);
        }
    } catch {
        // 无桌面会话（服务模式）时弹框会失败，此时日志文件已经写好了
    }
}

/// <summary>Win32 消息框，仅用于启动失败 / 重复启动提示。</summary>
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern int MessageBoxW (IntPtr hWnd, string text, string caption, uint type);

/// <summary>本进程自己的控制台窗口句柄（Windows Terminal / conhost）。</summary>
[DllImport("kernel32.dll")]
static extern IntPtr GetConsoleWindow ();

/// <summary>拆掉本进程的控制台窗口。</summary>
[DllImport("kernel32.dll")]
static extern bool FreeConsole ();

[DllImport("user32.dll")]
static extern bool ShowWindow (IntPtr hWnd, int nCmdShow);

/// <summary>
/// 隐藏本进程挂着的控制台。WinExe 双击本来没有；
/// 若仍被 VS / 旧 Web SDK 塞了一个黑框，先藏再拆。
/// </summary>
static void HideAttachedConsole () {
    if (!OperatingSystem.IsWindows())
        return;
    try {
        IntPtr hwnd = GetConsoleWindow();
        if (hwnd != IntPtr.Zero)
            ShowWindow(hwnd, 0);
        FreeConsole();
    } catch {
        // 没有控制台时失败是正常的
    }
}
