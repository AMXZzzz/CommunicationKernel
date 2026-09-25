#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/SettingsViewModel.cs
// 层级: UI 层 — WPF 系统设置页 ViewModel
// 作用: 通讯引擎状态、宿主地址（校验 / 测试 / 保存）、关于。
// 调用链:
//   SettingsPage → TestCommand → 临时 HostingClient.HealthAsync
//                → SaveCommand → WpfAppSettings.TryNormalize → config/settings.json
//   HostingSessionService.Changed ─→ 引擎节的在线 / 版本 / 路由
//   EngineStatus（App 启动时填）──→ 引擎节的「引擎从哪来」
//
// 与 Web 端的关系：
//   版式对应 WebMaster 的 SettingsPage.razor——左栏设置项（每项右侧一颗状态胶囊），
//   右侧一次只显示一节。Web 的「本机 Web 地址 / 访问口令 / 反向代理 / 内网穿透」
//   四节管的是 Web 服务端，桌面端没有这些东西，不照搬。
//
// 此前这一页的「本地模式 / 远端优先」单选是一个假开关：
//   选中哪个都不落盘、也没有任何代码读它，唯一的作用是把地址框藏起来或露出来；
//   而它描述的「本机插件直连 PLC」「不可达自动回退本地」两条路径在 WPF 里
//   早已不存在。真正决定走向的是地址本身——回环地址本进程自带引擎，
//   别的地址只连接——现在地址框下面直接把这件事说出来。
// -----------------------------------------------------------------------------

using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.ViewModels;

// ============================================================================
// 左栏一项
// ============================================================================

/// <summary>设置页左栏的一项：标题、副标题、右侧状态胶囊。</summary>
public sealed class SettingsSection : ViewModelBase {

    /// <summary><see cref="Pill"/> 的后备字段。</summary>
    private string _pill = string.Empty;

    /// <summary><see cref="PillKind"/> 的后备字段。</summary>
    private string _pillKind = "off";

    /// <param name="id">节标识。</param>
    /// <param name="title">节名。</param>
    /// <param name="sub">副标题，写这一节管什么。</param>
    public SettingsSection(string id, string title, string sub) {
        Id = id;
        Title = title;
        Sub = sub;
    }

    /// <summary>节标识：engine / address / about。</summary>
    public string Id { get; }

    /// <summary>节名。</summary>
    public string Title { get; }

    /// <summary>副标题。</summary>
    public string Sub { get; }

    /// <summary>胶囊文字，即该节此刻的状态；空串时整颗不显示。</summary>
    public string Pill {
        get => _pill;
        set => SetField(ref _pill, value ?? string.Empty);
    }

    /// <summary>胶囊配色：on 绿 / off 灰 / warn 琥珀。</summary>
    public string PillKind {
        get => _pillKind;
        set => SetField(ref _pillKind, value ?? "off");
    }
}

// ============================================================================
// 设置页 ViewModel
// ============================================================================

/// <summary>系统设置页 ViewModel。</summary>
public sealed class SettingsViewModel : ViewModelBase {

    // ============================================================================
    // 常量与字段
    // ============================================================================

    /// <summary>测试连接超时（秒）。</summary>
    private const int TestTimeoutSeconds = 5;

    /// <summary>健康状态来源。</summary>
    private readonly HostingSessionService _session;

    /// <summary>本次启动时引擎的来源与在连的地址。</summary>
    private readonly EngineStatus _engine;

    /// <summary>地址落盘的文件。</summary>
    private readonly string _settingsFile;

    /// <summary>探测一个地址：返回 (是否在线, 版本, 路由数)。</summary>
    private readonly Func<string, CancellationToken, Task<(bool Ok, string Version, int Routes)>> _probe;

    /// <summary>把工作排到 UI 线程；会话事件在后台线程上触发。</summary>
    private readonly Action<Action> _post;

    /// <summary><see cref="Selected"/> 的后备字段。</summary>
    private SettingsSection _selected;

    /// <summary><see cref="HostAddress"/> 的后备字段。</summary>
    private string _hostAddress = string.Empty;

    /// <summary>最近一次成功保存（或启动时读到）的规范化地址，即「下次启动用哪个」。</summary>
    private string _savedAddress;

    /// <summary><see cref="TestText"/> 的后备字段。</summary>
    private string _testText = string.Empty;

    /// <summary><see cref="TestLevel"/> 的后备字段。</summary>
    private string _testLevel = "info";

    /// <summary><see cref="SaveText"/> 的后备字段。</summary>
    private string _saveText = string.Empty;

    /// <summary><see cref="SaveLevel"/> 的后备字段。</summary>
    private string _saveLevel = "info";

    /// <summary><see cref="IsTesting"/> 的后备字段。</summary>
    private bool _isTesting;

    // ============================================================================
    // 构造函数
    // ============================================================================

    /// <param name="session">宿主健康轮询。</param>
    /// <param name="engine">本次启动时引擎的状况。</param>
    public SettingsViewModel(HostingSessionService session, EngineStatus engine)
        : this(session, engine, WpfAppSettings.SettingsFile, ProbeAsync, PostToUi) {
    }

    /// <param name="session">宿主健康轮询。</param>
    /// <param name="engine">本次启动时引擎的状况。</param>
    /// <param name="settingsFile">地址落盘的文件。</param>
    /// <param name="probe">探测地址的方式；测试里换成假的，免得真去连网。</param>
    /// <param name="post">把工作排到 UI 线程的方式；测试里传 <c>a =&gt; a()</c>。</param>
    public SettingsViewModel(
        HostingSessionService session,
        EngineStatus engine,
        string settingsFile,
        Func<string, CancellationToken, Task<(bool Ok, string Version, int Routes)>> probe,
        Action<Action> post) {

        _session = session ?? throw new ArgumentNullException(nameof(session));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settingsFile = settingsFile ?? throw new ArgumentNullException(nameof(settingsFile));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _post = post ?? throw new ArgumentNullException(nameof(post));

        Sections = new ObservableCollection<SettingsSection> {
            new SettingsSection("engine", "通讯引擎", "Hosting.App · gRPC"),
            new SettingsSection("address", "引擎地址", "连哪台机器的引擎"),
            new SettingsSection("about", "关于", "版本与目录"),
        };
        _selected = Sections[0];

        // 输入框的初值是「下次启动会用的地址」：文件里存了合法的就用它，
        // 否则就是这次正在用的——两者不同，说明改过但还没重启
        _savedAddress = WpfAppSettings.TryNormalize(WpfAppSettings.TryReadSavedHostAddress(_settingsFile), out string saved, out _)
            ? saved
            : _engine.Address;
        _hostAddress = _savedAddress;

        TestCommand = new RelayCommand(() => _ = TestAsync(), () => !_isTesting);
        SaveCommand = new RelayCommand(Save);
        ResetCommand = new RelayCommand(() => HostAddress = WpfAppSettings.FallbackAddress);

        _session.Changed += () => _post(RaiseEngine);
        RaiseEngine();
    }

    // ============================================================================
    // 导航
    // ============================================================================

    /// <summary>左栏各节。</summary>
    public ObservableCollection<SettingsSection> Sections { get; }

    /// <summary>当前显示的节。</summary>
    public SettingsSection Selected {
        get => _selected;
        set {
            if (value == null || !SetField(ref _selected, value)) return;

            OnPropertyChanged(nameof(ShowEngine));
            OnPropertyChanged(nameof(ShowAddress));
            OnPropertyChanged(nameof(ShowAbout));
        }
    }

    /// <summary>是否显示「通讯引擎」节。</summary>
    public bool ShowEngine => _selected?.Id == "engine";

    /// <summary>是否显示「引擎地址」节。</summary>
    public bool ShowAddress => _selected?.Id == "address";

    /// <summary>是否显示「关于」节。</summary>
    public bool ShowAbout => _selected?.Id == "about";

    // ============================================================================
    // 通讯引擎
    // ============================================================================

    /// <summary>引擎是否在线。</summary>
    public bool Online => _session.Online;

    /// <summary>状态字。</summary>
    public string StatusText => _session.Online ? "在线" : _engine.Mode == EngineMode.Failed ? "启动失败" : "未连接";

    /// <summary>引擎版本；离线时为「—」。</summary>
    public string VersionText => string.IsNullOrEmpty(_session.HostVersion) ? "—" : _session.HostVersion;

    /// <summary>引擎登记的路由数。</summary>
    public int RouteCount => _session.RouteCount;

    /// <summary>有没有装配中的路由（建连还没完成）。</summary>
    public bool HasPendingRoutes => _session.Online && _session.PendingRouteCount > 0;

    /// <summary>路由数下面那行小字，形如「另有 2 条装配中」；没有时为空。</summary>
    public string PendingRouteText => HasPendingRoutes ? "另有 " + _session.PendingRouteCount + " 条装配中" : "";

    /// <summary>这次在连的地址，去掉协议头，形如 <c>localhost:5000</c>。</summary>
    public string ConnectedText => Short(_engine.Address);

    /// <summary>引擎来源，一个短词。</summary>
    public string ModeText {
        get {
            switch (_engine.Mode) {
                case EngineMode.Embedded: return "本进程内嵌";
                case EngineMode.Remote: return "远端引擎";
                case EngineMode.Shared: return "共用本机引擎";
                case EngineMode.Failed: return "启动失败";
                default: return "—";
            }
        }
    }

    /// <summary>引擎来源的说明，写明为什么是这样。</summary>
    public string ModeNote => _engine.Note;

    /// <summary>引擎来源是否属于要人处理的情况（起失败）。</summary>
    public bool ModeIsProblem => _engine.Mode == EngineMode.Failed;

    /// <summary>已加载的协议。</summary>
    /// <remarks>
    /// 只有本进程自起时才知道：连远端或共用时，协议由对端加载，
    /// 这里写「由对端加载」而不是写 0——写 0 会让人以为插件没装上。
    /// </remarks>
    public string ProtocolsText =>
        _engine.Mode == EngineMode.Embedded
            ? (_engine.Protocols.Count == 0
                ? "一个也没有——plugins 目录是空的，或插件加载失败（见通讯日志）"
                : _engine.Protocols.Count + " 个：" + string.Join("、", _engine.Protocols))
            : "由对端引擎加载，本程序看不到";

    /// <summary>工具条右侧：「Engine 版本」。</summary>
    public string EngineBadge => "Engine " + VersionText;

    // ============================================================================
    // 引擎地址
    // ============================================================================

    /// <summary>地址输入框。</summary>
    public string HostAddress {
        get => _hostAddress;
        set {
            if (!SetField(ref _hostAddress, value ?? string.Empty)) return;

            // 输入变了，上一次的测试结果就不再对应这个地址
            TestText = string.Empty;
            RaiseAddress();
        }
    }

    /// <summary>输入是否是一个可用的地址。</summary>
    public bool AddressValid => WpfAppSettings.TryNormalize(_hostAddress, out _, out _);

    /// <summary>
    /// 地址框下面那句话：这个地址保存后会发生什么，或者它错在哪。
    /// </summary>
    public string AddressHint {
        get {
            if (!WpfAppSettings.TryNormalize(_hostAddress, out string addr, out string error))
                return error;

            return WpfAppSettings.TryGetLoopbackPort(addr, out int port)
                ? "本机地址：本程序启动时会在 " + port + " 端口上自己带起引擎（本机已有 WebMaster 在跑则共用它）"
                : "远端地址：本程序只连接 " + Short(addr) + " 上的引擎，不在本机起引擎。对端要开放这个端口";
        }
    }

    /// <summary>已保存、但还没重启生效。</summary>
    public bool PendingRestart =>
        !string.Equals(_savedAddress, _engine.Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>「这次在用 / 下次启动用」的对照；未改动时为空串。</summary>
    public string PendingText =>
        PendingRestart
            ? "这次连的是 " + Short(_engine.Address) + "，重启后改连 " + Short(_savedAddress)
            : string.Empty;

    /// <summary>测试结果。</summary>
    public string TestText {
        get => _testText;
        private set => SetField(ref _testText, value ?? string.Empty);
    }

    /// <summary>测试结果的配色：info / ok / err。</summary>
    public string TestLevel {
        get => _testLevel;
        private set => SetField(ref _testLevel, value);
    }

    /// <summary>保存结果。</summary>
    public string SaveText {
        get => _saveText;
        private set => SetField(ref _saveText, value ?? string.Empty);
    }

    /// <summary>保存结果的配色：info / ok / err。</summary>
    public string SaveLevel {
        get => _saveLevel;
        private set => SetField(ref _saveLevel, value);
    }

    /// <summary>是否正在测试连接。</summary>
    public bool IsTesting {
        get => _isTesting;
        private set {
            if (!SetField(ref _isTesting, value)) return;
            ((RelayCommand)TestCommand).RaiseCanExecuteChanged();
        }
    }

    // ============================================================================
    // 关于
    // ============================================================================

    /// <summary>配置目录的完整路径。</summary>
    public string ConfigDir => System.IO.Path.GetDirectoryName(_settingsFile);

    /// <summary>协议插件目录的完整路径。</summary>
    public string PluginsDir => WpfPaths.PluginsDir;

    // ============================================================================
    // 命令
    // ============================================================================

    /// <summary>测试输入框里的地址通不通。</summary>
    public RelayCommand TestCommand { get; }

    /// <summary>保存地址；重启后生效。</summary>
    public RelayCommand SaveCommand { get; }

    /// <summary>把输入框填回出厂地址（不保存）。</summary>
    public RelayCommand ResetCommand { get; }

    // ============================================================================
    // 命令实现
    // ============================================================================

    /// <summary>
    /// 测试连接：对输入框里的地址现场建一个临时客户端探一次。
    /// </summary>
    /// <returns>测试任务。</returns>
    /// <remarks>
    /// 不用注入的 HostingClient：那个指向<b>这次</b>在用的地址，
    /// 而要验的是操作员刚改出来的<b>新</b>地址，用旧的测永远发现不了新地址写错。
    /// </remarks>
    public async Task TestAsync() {
        if (_isTesting) return;

        if (!WpfAppSettings.TryNormalize(_hostAddress, out string addr, out string error)) {
            TestText = error;
            TestLevel = "err";
            return;
        }

        IsTesting = true;
        TestText = "正在连接 " + Short(addr) + " …";
        TestLevel = "info";

        try {
            using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
            (bool ok, string ver, int routes) = await _probe(addr, cts.Token).ConfigureAwait(true);

            if (ok) {
                TestText = "连通：引擎 " + ver + "，" + routes + " 条路由";
                TestLevel = "ok";
            } else {
                // 本机地址连不上时，最可能的原因是「引擎要等保存并重启后才会起」，
                // 直接说出来，不然人会以为这个地址填错了
                TestText = WpfAppSettings.TryGetLoopbackPort(addr, out _) && PendingRestart
                    ? "现在连不上——本机引擎要等保存并重启后才会在这个端口上起来"
                    : "连不上 " + Short(addr) + "：对端没有引擎在跑，或端口被防火墙挡住";
                TestLevel = "err";
            }
        } catch (Exception ex) {
            TestText = "连不上 " + Short(addr) + "：" + ex.Message;
            TestLevel = "err";
        } finally {
            IsTesting = false;
        }
    }

    /// <summary>保存：校验、规范化、原子落盘。</summary>
    public void Save() {
        if (!WpfAppSettings.TryNormalize(_hostAddress, out string addr, out string error)) {
            // 不写坏地址：写进去的话下次启动 gRPC 客户端建不起来，
            // 程序打不开，连回来改的机会都没有（读取侧虽有兜底，但那会悄悄回落到默认地址）
            SaveText = "没保存：" + error;
            SaveLevel = "err";
            return;
        }

        // 经 JsonFileStore 落盘，而不是 File.WriteAllText：后者先截断再写，
        // 两步之间断电会留下空的 settings.json。JsonFileStore 写临时文件再原子替换
        if (!JsonFileStore.SaveObject(_settingsFile, new AppSettings { HostAddress = addr }, out string ioError)) {
            SaveText = "保存失败：" + ioError;
            SaveLevel = "err";
            return;
        }

        _savedAddress = addr;
        _hostAddress = addr;
        OnPropertyChanged(nameof(HostAddress));

        if (PendingRestart) {
            SaveText = "已保存。重启本程序后改连 " + Short(addr);
            SaveLevel = "ok";
        } else {
            SaveText = "已保存，与当前在用的地址相同，无需重启";
            SaveLevel = "ok";
        }

        RaiseAddress();
    }

    // ============================================================================
    // 私有
    // ============================================================================

    /// <summary>引擎相关属性与左栏胶囊一起刷新。</summary>
    private void RaiseEngine() {
        OnPropertyChanged(nameof(Online));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(RouteCount));
        OnPropertyChanged(nameof(HasPendingRoutes));
        OnPropertyChanged(nameof(PendingRouteText));
        OnPropertyChanged(nameof(EngineBadge));

        SettingsSection engine = Sections[0];
        engine.Pill = StatusText;
        engine.PillKind = _session.Online ? "on" : "warn";

        RaiseAddress();
    }

    /// <summary>地址相关属性与左栏胶囊一起刷新。</summary>
    private void RaiseAddress() {
        OnPropertyChanged(nameof(AddressValid));
        OnPropertyChanged(nameof(AddressHint));
        OnPropertyChanged(nameof(PendingRestart));
        OnPropertyChanged(nameof(PendingText));

        // 胶囊只写最短的那部分：本机写端口「:5000」，远端写「远端」。
        // 写整个 localhost:5000 的话胶囊比副标题还宽，把「连哪台机器的引擎」挤成半截
        SettingsSection address = Sections[1];
        address.Pill = PendingRestart ? "待重启"
            : WpfAppSettings.TryGetLoopbackPort(_engine.Address, out int port) ? ":" + port
            : "远端";
        address.PillKind = PendingRestart ? "warn" : "off";
    }

    /// <summary>去掉协议头：<c>http://localhost:5000</c> → <c>localhost:5000</c>。</summary>
    /// <param name="address">地址。</param>
    /// <returns>主机:端口；解析不了则原样。</returns>
    private static string Short(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out Uri uri) ? uri.Authority : address;

    /// <summary>默认的探测方式：现场建临时客户端调一次 Health。</summary>
    /// <param name="address">规范化后的地址。</param>
    /// <param name="ct">超时令牌。</param>
    /// <returns>(是否在线, 版本, 路由数)。</returns>
    private static async Task<(bool Ok, string Version, int Routes)> ProbeAsync(string address, CancellationToken ct) {
        // 必须 await using：HostingClient 持有一个 GrpcChannel，即一整个 HTTP/2 连接池。
        // 不释放的话每点一次「测试连接」漏一个——而这个按钮恰恰是连不上时被反复点的那个
        await using HostingClient client = new HostingClient(address);
        HealthResultDto health = await client.HealthAsync(ct).ConfigureAwait(false);
        return (health.Ok, health.HostVersion, health.RouteCount);
    }

    /// <summary>默认的派发方式：排到 WPF 的 UI 线程；应用退出中则丢弃。</summary>
    /// <param name="work">要在 UI 线程执行的工作。</param>
    private static void PostToUi(Action work) {
        Application app = Application.Current;
        if (app == null) return;

        app.Dispatcher.InvokeAsync(work);
    }

    /// <summary>settings.json 的形状：只存 HostAddress。</summary>
    private sealed class AppSettings {
        /// <summary>Hosting.App gRPC 服务地址。</summary>
        public string HostAddress { get; set; } = WpfAppSettings.FallbackAddress;
    }
}
