#nullable disable

// -----------------------------------------------------------------------------
// 文件: App.xaml.cs
// 层级: UI 层 — WPF 应用程序启动入口（组合根 Composition Root）
// 作用: 构建 IHost + DI 容器，注册所有服务、ViewModel、Page；
//       从 settings.json / 本项目 appsettings.json 读取宿主地址，按需在本进程带起通讯引擎；
//       启动主机后预加载设备列表、起后台循环，显示主窗口并挂托盘。
// 启动顺序（详见 架构.md §8.1，每一步的先后都有理由，写在各步注释里）:
//   Application_Startup
//     → SingleInstance.TryAcquire()：已有一份在跑就唤出它的主界面，本进程退出
//     → IHostBuilder.Build()：设备 / 变量 / 产线 / MES / 模板 各服务与 ViewModel、七个页面、MainWindow
//     → host.StartAsync()
//     → EmbeddedEngineHost.StartAsync()：地址是本机回环且没有别的引擎在跑时，本进程起一份
//     → DeviceListModel 先建，再 IDeviceService.Load() 后台对账
//     → VariableLiveValueModel 先建，再 VariablePollingService.Start()
//     → HostingSessionService.Start()：每 10 秒健康检查
//     → DeviceAutoConnector.Start()：每 5 秒把本地有、宿主没有的设备注册回去
//     → 显示 MainWindow，挂托盘（关窗口收进托盘，不退出）
//     → 开始等「再双击 exe」的唤起信号
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.Services.Devices;
using CommunicationKernel.UI.Wpf.Services.Mes;
using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Controls;
using CommunicationKernel.UI.Wpf.Views.Pages.Device;
using CommunicationKernel.UI.Wpf.Views.Pages.Line;
using CommunicationKernel.UI.Wpf.Views.Pages.Log;
using CommunicationKernel.UI.Wpf.Views.Pages.MesMonitor;
using CommunicationKernel.UI.Wpf.Views.Pages.Settings;
using CommunicationKernel.UI.Wpf.Views.Pages.Template;
using CommunicationKernel.UI.Wpf.Views.Pages.Variable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CommunicationKernel.UI.Wpf;

/// <summary>
/// WPF 应用程序类，持有 IHost 生命周期。
/// 唯一知晓所有具体类型的地方（组合根）。
/// </summary>
public partial class App : Application {

    // -------------------------------------------------------------------------
    // 私有字段
    // -------------------------------------------------------------------------

    /// <summary>.NET 泛型主机，持有 DI 容器和生命周期。</summary>
    private IHost _host;

    /// <summary>
    /// 本进程内的通讯引擎。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="_host"/> 是两个独立的宿主：那个装界面的服务，
    /// 这个装 Kestrel + gRPC 端点。不合成一个，是为了让引擎起不来时
    /// 界面仍能打开——合成一个的话，引擎启动失败会连带界面一起起不来。
    /// </remarks>
    private EmbeddedEngineHost _engine;

    /// <summary>
    /// 托盘图标。关主窗口时收进托盘而不是退出——后台的轮询与保持还得接着跑。
    /// </summary>
    private Views.Shell.WpfTrayIcon _tray;

    /// <summary>
    /// 单实例持有者（每个登录会话只跑一份桌面版）。程序退出的最后才放，见 SingleInstance。
    /// </summary>
    private Views.Shell.SingleInstance _single;

    // =========================================================================
    // 启动
    // =========================================================================

    /// <summary>
    /// App.xaml 中 Startup="Application_Startup" 绑定的启动方法。
    /// 不使用 StartupUri，避免 XAML 解析器绕开 DI 调用无参构造函数。
    /// </summary>
    private async void Application_Startup(object sender, StartupEventArgs e) {
      try {
        // 0. 先挂全局异常兜底，确保启动阶段的异常也能被捕获并展示
        InstallGlobalExceptionHandlers();

        // 0.5 单实例：已有一份在跑（多半收在托盘里）时，把它的主界面唤出来，本进程直接退出。
        //     必须在建主机、起引擎之前：第二份一旦往下走，就已经在读写同一份 config\、
        //     往同一个引擎上注册设备、跑第二套轮询与 MES 保持了
        _single = Views.Shell.SingleInstance.TryAcquire();
        if (_single is null) {
            Views.Shell.SingleInstance.NotifyRunningInstance();
            Shutdown(0);
            return;
        }

        // 1. 构建主机（含 DI 容器）：注册服务、配置日志
        //
        // 必须写全 Microsoft.Extensions.Hosting.Host，不能只写 Host：
        // 本文件位于 CommunicationKernel.UI.Wpf 命名空间，编译器解析 Host
        // 时会先逐级向外找。以前工程叫 Host.Sdk / Host.App 时会命中
        // CommunicationKernel.Host，根本轮不到 using 里那个类。
        // 现已改名为 Hosting.*，冲突没了，但仍写全名，避免以后再踩。
        _host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureServices(ConfigureServices)
            .ConfigureLogging(logging => {
                // 保留控制台和调试输出（开发期有用）
                logging.AddConsole();
                logging.AddDebug();
                // 最低级别：Debug（捕获所有层的日志）
                logging.SetMinimumLevel(LogLevel.Debug);

                // 警告与错误再转一份到「通讯日志」页。
                // 本程序是 WinExe，没有控制台，现场也不会挂调试器——
                // 不转的话，SDK 与引擎记下的失败原因谁也看不到，
                // 界面上只剩一个「没有数据」的结果（见 AppLogLoggerProvider 文件头）
                logging.Services.AddSingleton<ILoggerProvider>(sp =>
                    new Services.Logging.AppLogLoggerProvider(sp.GetRequiredService<IAppLogger>()));
            })
            .Build();

        // 2. 启动主机（初始化 Hosted Services）
        await _host.StartAsync().ConfigureAwait(true);

        // 2.5 在本进程带起通讯引擎。
        //
        //     必须<b>早于</b>第 3 步：IDeviceService.Load() 会立刻发一次 QueryRoutes，
        //     引擎还没监听的话那一次直接失败，界面上全部设备显示离线，
        //     要等操作员手动点一次「刷新」才对账。
        //
        //     地址指向别的机器、或本机已有引擎在跑时，这里什么也不起，
        //     界面照常连过去——详见 EmbeddedEngineHost.StartAsync。
        string hostAddress = WpfAppSettings.ReadAddress(_host.Services.GetRequiredService<IConfiguration>());
        _engine = await EmbeddedEngineHost.StartAsync(
            hostAddress, _host.Services.GetRequiredService<IAppLogger>()).ConfigureAwait(true);

        // 启动结果交给容器里的 EngineStatus，设置页据此说明「引擎从哪来、这次连的是哪」
        _host.Services.GetRequiredService<EngineStatus>()
            .Set(_engine.Mode, _engine.Note, _engine.Protocols, hostAddress);

        // 3. 预加载设备列表：后台 QueryRoutes，完成后刷新 DevicePage。
        //
        //    MES 监控页不走这条事件链——它每秒自己取一份快照，
        //    而快照里的设备在线状态直接来自 IDeviceService.Snapshot()。
        //    所以预载晚到一点，那一页最多是头一两秒显示离线，会自己纠正。
        //
        //    必须先把 DeviceListModel 建出来再调 Load()，顺序不能反。
        //    Load 是即发即忘的：它在后台线程拿到路由后<b>发一次事件就结束</b>，
        //    不缓存结果。此刻若订阅者还没实例化（DeviceListModel 要等第 6 步
        //    建主窗口时才被 DI 顺带解析），这次刷新就静默丢失——
        //    界面上只剩本地配置，全部显示离线，要等操作员手动点一次「刷新」才对账。
        _ = _host.Services.GetRequiredService<DeviceListModel>();
        _host.Services.GetRequiredService<IDeviceService>().Load();

        // 4. 启动变量轮询：对 IsPollingEnabled=true 的变量按 ScanRateMs 周期 ReadAsync。
        //
        //    与第 3 步同一个道理：ValueUpdated 是即发即忘的，没有订阅者时
        //    那一轮读到的值直接丢弃。订阅者必须先于 Start() 存在，
        //    否则界面上的变量值会空到第一次事件被接住为止。
        _ = _host.Services.GetRequiredService<VariableLiveValueModel>();
        _host.Services.GetRequiredService<VariablePollingService>().Start();

        // 5. 启动 Hosting.App 健康轮询。
        //    刻意早于窗口创建：窗口构造时就能拿到已知状态，
        //    且轮询不再依附窗口生命周期（这正是它从 MainWindow 里搬出来的原因）。
        HostingSessionService session = _host.Services.GetRequiredService<HostingSessionService>();

        // 引擎一上线、而协议清单还不是实时的，就重拉一次。
        // 协议清单此前只在解析器构造时拉一次：引擎比界面晚就绪（连的是别处后起的引擎、
        // 宿主重启）时，这一整次运行里协议下拉都停在旧缓存甚至是空的。
        // 拉到之后经 ProtocolsChanged 通知设备编辑面板重填下拉框。
        IProtocolResolver protocols = _host.Services.GetRequiredService<IProtocolResolver>();
        session.Changed += () => {
            if (session.Online && protocols.SourceState != ProtocolSourceState.Live)
                _ = protocols.RefreshAsync(System.Threading.CancellationToken.None);
        };
        session.Start();

        // 5.5 后台自动连接：每 5 秒把「本地有配置、宿主上没有」的设备注册回去，
        //     连不上的按 10 → 20 → 40 → 60 秒退避；人手动断开的不碰。
        //     与 Web 端 EngineSession 的对账同一套规则——配好之后打开就能用，
        //     开机时还没上电的 PLC 上电之后自己会接上，不必有人去设备页点「连接」。
        //
        //     排在第 5 步之后：宿主在线与否取自健康轮询，离线的节拍直接跳过
        //     （那时 QueryRoutes 会返回空清单，看着像宿主上什么都没有）。
        //
        //     先把设备列表建起来再起循环：列表订阅设备服务的事件，设备服务再订阅
        //     自动连接与状态流的事件。循环若先跑，第一拍注册上的设备与挂上的状态流
        //     发出的事件没人接，卡片要等下一次状态变化才会亮。
        _host.Services.GetRequiredService<DeviceListModel>();
        _host.Services.GetRequiredService<DeviceAutoConnector>().Start(() => session.Online);

        // 6. 从 DI 取主窗口并显示（必须在 UI 线程）
        MainWindow mainWindow = _host.Services.GetRequiredService<MainWindow>();
        mainWindow.Show();

        // 7. 挂托盘。必须在窗口显示<b>之后</b>：它要接管窗口的 Closing 事件，
        //    而这之前窗口可能还没准备好接事件。托盘建不起来不影响使用，
        //    只是关窗口即退出（见 WpfTrayIcon.Attach）
        _tray = new Views.Shell.WpfTrayIcon(_host.Services.GetService<IAppLogger>());
        _tray.Attach(mainWindow);

        // 8. 开始等「请把主界面打开」：再双击 exe 的那一份置位信号后就退出了，这里把主界面唤出来。
        //    放在窗口与托盘都就绪之后；启动期间到的信号留在事件上，一开始等就会收到
        _single.ListenForShow(() => Dispatcher.InvokeAsync(() => Views.Shell.WpfTrayIcon.BringToFront(mainWindow)));
      } catch (Exception ex) {
        // Application_Startup 是 async void：首个 await 之后抛出的异常
        // 会被 post 回同步上下文成为未处理异常，直接闪退且不留任何提示。
        // 启动失败必须让用户看到原因（最常见的是 Hosting.App 地址不可达）。
        //
        // 这一处<b>刻意</b>仍用系统 MessageBox，不用 AppDialog：走到这里说明启动
        // 已经失败，主题资源、主窗口都未必就绪，再去构造一个自绘窗口可能二次抛异常，
        // 那样连这条原因都看不到了。其余地方一律用 AppDialog（全局异常处理里 AppDialog
        // 自己弹不出来时，同样退回系统 MessageBox）。
        MessageBox.Show(
            "应用启动失败：\n\n" + ex.Message,
            "启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
        // 非 0 退出码便于脚本/看门狗识别启动失败
        Shutdown(1);
      }
    }

    /// <summary>
    /// 安装全局未处理异常兜底。
    /// </summary>
    /// <remarks>
    /// 覆盖三个来源：UI 线程（<see cref="Application.DispatcherUnhandledException"/>）、
    /// 后台任务（<see cref="TaskScheduler.UnobservedTaskException"/>）、
    /// 以及其余 AppDomain 级异常。没有兜底时，后台轮询或状态流里的任何
    /// 意外异常都会让进程静默退出，现场无从排查。
    /// </remarks>
    private void InstallGlobalExceptionHandlers() {
        // UI 线程异常：弹框提示并标记已处理，避免单个界面异常拖垮整个进程
        DispatcherUnhandledException += (_, args) => {
            TryLog("UI", args.Exception);
            try {
                AppDialog.Error(MainWindow, "错误", "发生未处理的界面异常。", args.Exception.Message);
            } catch (Exception dialogEx) {
                // 弹窗自己坏了（例如弹窗样式加载失败）：原异常很可能就是它，再用它报错只会在这里
                // 二次抛出、进程直接退出。退回系统 MessageBox，至少让人看到原因
                TryLog("UI", dialogEx);
                MessageBox.Show("发生未处理的界面异常：\n\n" + args.Exception.Message,
                    "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            args.Handled = true;
        };

        // 后台 Task 未观测异常：标记已观测，防止进程因此终止
        TaskScheduler.UnobservedTaskException += (_, args) => {
            TryLog("Task", args.Exception);
            args.SetObserved();
        };

        // AppDomain 级致命异常：只能记日志，无法再恢复
        AppDomain.CurrentDomain.UnhandledException += (_, args) => {
            if (args.ExceptionObject is Exception ex)
                TryLog("AppDomain", ex);
        };
    }

    /// <summary>尽力把异常写入应用日志；日志器不可用时静默忽略。</summary>
    private void TryLog(string category, Exception ex) {
        try {
            // 启动早期 _host 可能尚未就绪，GetService 会返回 null
            _host?.Services.GetService<IAppLogger>()?.Error(category, "未处理异常: " + ex.Message, ex);
        } catch {
            // 兜底处理器自身绝不能再抛异常
        }
    }

    // =========================================================================
    // DI 服务注册
    // =========================================================================

    /// <summary>向 DI 容器注册所有服务。单例生命周期贯穿整个应用。</summary>
    private static void ConfigureServices(IServiceCollection services) {

        // =====================================================================
        // gRPC 客户端（单例）
        // =====================================================================

        // 从 exe 旁 config/settings.json 读取 HostAddress；没有则用本项目 appsettings.json
        services.AddSingleton<HostingClient>(sp => {
            ILogger<HostingClient> logger =
                sp.GetRequiredService<ILogger<HostingClient>>();
            string address = WpfAppSettings.ReadAddress(sp.GetRequiredService<IConfiguration>());
            return new HostingClient(address, logger);
        });

        // =====================================================================
        // 应用日志（单例）
        // =====================================================================

        // MemoryAppLogger 维护内存中的日志缓冲，LogPage 订阅其 EntryAdded 事件
        services.AddSingleton<IAppLogger, MemoryAppLogger>();

        // =====================================================================
        // 业务服务（单例）
        // =====================================================================

        // 设备配置磁盘镜像。必须是单例：设备服务、变量写入、变量轮询三处都要读它，
        // 各自 new 一个会得到三份内存镜像抢同一个 devices.json。
        services.AddSingleton<DeviceConfigStore>(sp =>
            new DeviceConfigStore(sp.GetRequiredService<IAppLogger>()));

        // 设备三件套，全是单例，且彼此共享：
        //   · 状态流登记表：每台设备至多一条 WatchRouteStatus 流；
        //   · 自动连接：后台对账 + 变量轮询 / MES 的按需重注册，持有「手动断开」与退避的那本账；
        //   · 设备服务：增删改与人点的连接 / 断开，记在同一本账上。
        // 任何一个出现两份，账就会分成两本——变量轮询会把人刚断开的设备连回去，
        // 同一台设备也会挂上两条状态流、争着推状态。
        services.AddSingleton<RouteStatusWatcher>(sp =>
            new RouteStatusWatcher(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<DeviceConfigStore>(),
                sp.GetRequiredService<IAppLogger>()));

        services.AddSingleton<DeviceAutoConnector>(sp =>
            new DeviceAutoConnector(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<DeviceConfigStore>(),
                sp.GetRequiredService<RouteStatusWatcher>(),
                sp.GetRequiredService<IAppLogger>()));
        services.AddSingleton<IRouteReconciler>(sp => sp.GetRequiredService<DeviceAutoConnector>());

        services.AddSingleton<IDeviceService>(sp =>
            new GrpcDeviceService(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<DeviceConfigStore>(),
                sp.GetRequiredService<DeviceAutoConnector>(),
                sp.GetRequiredService<RouteStatusWatcher>(),
                sp.GetRequiredService<IAppLogger>()));

        // 供界面绑定的设备集合：订阅 IDeviceService 的事件并切回 UI 线程。
        //
        // 必须是单例——设备页、MES 监控页、变量页共享同一份列表。
        // 各自建一份的话，同一台设备会在三个页面上显示成三种状态。
        services.AddSingleton<DeviceListModel>(sp =>
            new DeviceListModel(sp.GetRequiredService<IDeviceService>()));

        // 内存变量表；写入走 gRPC WriteAsync。
        //
        // 注册具体类型而不只是接口：模板页要用的 ApplyTemplate 不在 IVariableService
        // 上——那个接口是「读写一条变量」，批量按模板对齐是另一回事，
        // 塞进去会让每个实现者都得实现一份它用不到的方法。
        services.AddSingleton<LocalVariableStore>(sp =>
            new LocalVariableStore(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<DeviceConfigStore>(),
                log: sp.GetRequiredService<IAppLogger>()));

        // 同一单例再按接口取出：两份实例会各自抢同一个 variables.json，
        // 后写的一份把先写的整个盖掉
        services.AddSingleton<IVariableService>(sp =>
            sp.GetRequiredService<LocalVariableStore>());

        // 协议清单一律来自 Hosting.App 已加载的插件，UI 不内置协议名
        services.AddSingleton<IProtocolResolver>(sp =>
            new GrpcProtocolResolver(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<IAppLogger>()));

        // 串口清单来自宿主所在机器（树莓派上是 /dev/ttyUSB0，不是本机 COM1）
        services.AddSingleton<ISerialPortProvider>(sp =>
            new GrpcSerialPortProvider(
                sp.GetRequiredService<HostingClient>(),
                sp.GetService<IAppLogger>()));

        // Hosting.App 会话状态（在线与否、版本、路由数）。
        // 健康轮询曾经写在 MainWindow.xaml.cs 里，属于把连接生命周期放进了视图层；
        // 现独立成服务，与 Web 端的 EngineSession 职责一致。
        services.AddSingleton<HostingSessionService>(sp =>
            new HostingSessionService(
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<IAppLogger>()));

        // =====================================================================
        // MES 产线层
        // =====================================================================

        // 产线编排（工站、点位、状态映射、报警规则、下发参数）。
        //
        // 必须是单例，理由和 DeviceConfigStore 一样：多份实例会各自抢同一个
        // lines.json，后写的一份把先写的整个盖掉。
        services.AddSingleton<LineConfigStore>(sp =>
            new LineConfigStore(sp.GetRequiredService<IAppLogger>()));

        // 监控快照：把变量表的原始值翻成「这一站在跑还是停了、有没有报警」。只读。
        services.AddSingleton<IMesDataSource>(sp =>
            new MesDataSource(
                sp.GetRequiredService<LineConfigStore>(),
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<IDeviceService>(),
                // 报警记录的落盘位置在这里给：数据源自己去摸 WpfPaths 的话，
                // 测试一构造就会往真实的 config 目录里写记录
                WpfPaths.AlarmLogFile,
                sp.GetRequiredService<IAppLogger>()));

        // 控制下发与指令保持。
        //
        // 单例是硬要求，不只是省内存：保持表 _holds 就在这个实例里。
        // 有第二份实例，就有第二套保持循环对着同一批点位写同一条产线——
        // 撤销保持只会撤掉其中一套，另一套继续发。
        services.AddSingleton<IMesControlService>(sp =>
            new MesControlService(
                sp.GetRequiredService<LineConfigStore>(),
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<IDeviceService>(),
                sp.GetRequiredService<IRouteReconciler>(),
                sp.GetRequiredService<IMesDataSource>(),
                sp.GetRequiredService<IAppLogger>()));

        // =====================================================================
        // 页面级 ViewModel（单例）
        // =====================================================================

        // 设备列表、增删改查、连接/断开
        services.AddSingleton<DevicePageViewModel>(sp =>
            new DevicePageViewModel(
                sp.GetRequiredService<IDeviceService>(),
                sp.GetRequiredService<DeviceListModel>(),
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<IAppLogger>()));

        // 日志过滤与清空
        services.AddSingleton<LogPageViewModel>(sp =>
            new LogPageViewModel(sp.GetRequiredService<IAppLogger>()));

        // 寄存器模板库。单例：模板库是全局状态，多份实例会各自抢同一个 templates.json
        services.AddSingleton<TemplateStore>(sp =>
            new TemplateStore(sp.GetRequiredService<IAppLogger>()));

        // 寄存器模板页
        services.AddSingleton<TemplatePageViewModel>(sp =>
            new TemplatePageViewModel(
                sp.GetRequiredService<TemplateStore>(),
                sp.GetRequiredService<LocalVariableStore>(),
                sp.GetRequiredService<IDeviceService>(),
                sp.GetRequiredService<IAppLogger>()));

        // 产线编排。
        //
        // 单例：产线配置是全局状态，本页改完之后 MES 监控页看的必须是同一份。
        // 各自一份的话，配好的工站要重启程序才会出现在监控页上
        services.AddSingleton<LineConfigViewModel>(sp =>
            new LineConfigViewModel(
                sp.GetRequiredService<LineConfigStore>(),
                sp.GetRequiredService<IDeviceService>(),
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<IAppLogger>()));

        // 变量 CRUD、协议写入与单次读取
        services.AddSingleton<VariablePageViewModel>(sp =>
            new VariablePageViewModel(
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<DeviceListModel>(),
                sp.GetRequiredService<IAppLogger>(),
                sp.GetRequiredService<VariablePollingService>()));

        // MES 监控：按产线编排显示工站状态，并提供启停与参数下发。
        //
        // 单例：这一页是转场页，反复进出；每次新建一份会把产线选择
        // 和报警确认状态一起丢掉
        services.AddSingleton<MesMonitorViewModel>(sp =>
            new MesMonitorViewModel(
                sp.GetRequiredService<IMesDataSource>(),
                sp.GetRequiredService<IMesControlService>(),
                sp.GetRequiredService<IAppLogger>()));

        // 本次启动时引擎的来源与在连的地址；App 启动引擎后填写
        services.AddSingleton<EngineStatus>();

        // 引擎状态、地址配置、连接测试、设置持久化
        // 不注入 HostingClient：测试连接要验的是输入框里的新地址，
        // 由 ViewModel 现场建临时客户端，见 SettingsViewModel.TestAsync。
        services.AddSingleton<SettingsViewModel>(sp =>
            new SettingsViewModel(
                sp.GetRequiredService<HostingSessionService>(),
                sp.GetRequiredService<EngineStatus>()));

        // =====================================================================
        // 页面（Transient：每次导航新建，避免 Frame 缓存）
        // =====================================================================

        // MES 监控页：工站卡片由产线编排驱动，页面自己持有每秒刷新的定时器
        // 「添加 / 编辑离散设备」弹窗：每次打开 Begin 一遍，状态不跨次保留，瞬态即可
        services.AddTransient<SoloEditorViewModel>(sp =>
            new SoloEditorViewModel(
                sp.GetRequiredService<LineConfigStore>(),
                sp.GetRequiredService<IDeviceService>(),
                sp.GetRequiredService<IVariableService>()));

        services.AddTransient<DataMonitorPage>(sp =>
            new DataMonitorPage(
                sp.GetRequiredService<MesMonitorViewModel>(),
                sp.GetRequiredService<SoloEditorViewModel>()));

        // 设备管理页：编辑面板需要协议清单与宿主侧串口清单
        services.AddTransient<DevicePage>(sp =>
            new DevicePage(
                sp.GetRequiredService<DevicePageViewModel>(),
                sp.GetRequiredService<IProtocolResolver>(),
                sp.GetRequiredService<ISerialPortProvider>()));

        // 变量配置页
        services.AddTransient<VariableConfigPage>(sp =>
            new VariableConfigPage(sp.GetRequiredService<VariablePageViewModel>(), sp.GetRequiredService<HostingClient>()));

        // 产线配置页
        services.AddTransient<LineConfigPage>(sp =>
            new LineConfigPage(sp.GetRequiredService<LineConfigViewModel>()));

        // 寄存器模板页
        services.AddTransient<TemplatePage>(sp =>
            new TemplatePage(sp.GetRequiredService<TemplatePageViewModel>()));

        // 运行日志页
        services.AddTransient<LogPage>(sp =>
            new LogPage(sp.GetRequiredService<LogPageViewModel>()));

        // 系统设置页
        services.AddTransient<SettingsPage>(sp =>
            new SettingsPage(sp.GetRequiredService<SettingsViewModel>()));

        // =====================================================================
        // 变量轮询 + 主窗口
        // =====================================================================

        // 对 IsPollingEnabled 的变量按 ScanRateMs 后台 ReadAsync。
        // 它只发布 ValueUpdated 事件，不碰界面——落到 VariableItem 由下面那个负责。
        services.AddSingleton<VariablePollingService>(sp =>
            new VariablePollingService(
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<HostingClient>(),
                sp.GetRequiredService<DeviceConfigStore>(),
                sp.GetRequiredService<IRouteReconciler>()));

        // 把轮询结果写回界面绑定的 VariableItem，负责切回 UI 线程。
        // 与设备侧的 DeviceListModel 对称，是变量侧唯一允许用 Dispatcher 的地方。
        services.AddSingleton<VariableLiveValueModel>(sp =>
            new VariableLiveValueModel(
                sp.GetRequiredService<IVariableService>(),
                sp.GetRequiredService<VariablePollingService>()));

        // 主窗口注入 IServiceProvider，按导航懒解析页面
        services.AddSingleton<MainWindow>();
    }

    // =========================================================================
    // 退出
    // =========================================================================

    /// <summary>
    /// 应用退出：先停止变量轮询服务（取消所有 ReadAsync 循环），
    /// 再停止并异步释放 IHost（释放 gRPC 通道、DI 容器）。
    /// </summary>
    /// <remarks>
    /// 必须使用 <see cref="IAsyncDisposable.DisposeAsync"/> 而非同步 Dispose：
    /// HostingClient 只实现了 IAsyncDisposable，
    /// 对这类单例调用 ServiceProvider.Dispose() 会抛
    /// InvalidOperationException（"type only implements IAsyncDisposable"），
    /// 在 async void 中即表现为退出时的未处理异常崩溃。
    /// </remarks>
    protected override async void OnExit(ExitEventArgs e) {
        // 不再响应「再双击 exe」的唤起：主窗口正在关，再去显示它只会抛异常。
        // 互斥量本身留到最后才放（见本方法末尾）
        _single?.StopListening();

        // 托盘图标最先撤掉：它是个 Win32 通知区图标，进程结束时若没主动移除，
        // 会在托盘里留下一个点不动的「幽灵图标」，直到鼠标扫过去才消失
        _tray?.Dispose();

        // 先把变量表排队中的落盘写完，而且必须<b>同步</b>等、放在第一个 await 之前：
        // 本方法是 async void，一遇到 await 就把控制权交回 WPF，进程随即可能退出，
        // 后台那次写盘被腰斩——关窗前最后改的那几条变量，下次打开就没了。
        // 落盘内部全程 ConfigureAwait(false)，在 UI 线程上 Wait 不会死锁。
        try {
            _host?.Services.GetService<LocalVariableStore>()?.FlushAsync().Wait(TimeSpan.FromSeconds(3));
        } catch {
            // 写不完也不能挡住退出
        }

        if (_host is not null) {
            // 先 Dispose 轮询服务，取消所有后台 ReadAsync 任务
            // 防止 gRPC 通道关闭后仍有任务尝试发起 RPC
            try {
                _host.Services.GetService<VariablePollingService>()?.Dispose();
            } catch {
                // Dispose 阶段静默处理异常，不阻塞退出流程
            }

            try {
                // 给 Hosted Services 最多 5 秒优雅停止时间
                await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                // 优先异步释放，兼容仅实现 IAsyncDisposable 的单例服务
                if (_host is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else
                    _host.Dispose();
            } catch {
                // 退出阶段的异常不应弹出崩溃对话框，静默吞掉
            }
        }

        // 最后停引擎：界面那边的轮询与状态流都已经收口，这时再撤 gRPC 端点
        // 才不会让它们在关闭途中撞上一个正在拆除的服务端。
        //
        // 不停的话 Kestrel 还占着端口，而「关掉再开一次」是现场排障的第一反应——
        // 第二次会起不来，且提示是「端口被占用」，看不出占用者就是上一个自己。
        if (_engine is not null) {
            try {
                await _engine.DisposeAsync().ConfigureAwait(false);
            } catch {
                // 同上，退出阶段静默
            }
        }

        // 单实例互斥量最后才放：停引擎要几秒，这期间再双击，
        // 不该让新的一份起来去连一个正在拆的引擎
        _single?.Dispose();

        // 交给 WPF 基类完成其余关闭流程
        base.OnExit(e);
    }
}
