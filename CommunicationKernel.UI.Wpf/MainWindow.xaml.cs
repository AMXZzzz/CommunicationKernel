#nullable disable

// -----------------------------------------------------------------------------
// 文件: MainWindow.xaml.cs
// 层级: UI 层 — WPF 主窗口 code-behind
// 作用: 管理 NavSidebar → Frame 导航；无边框窗口拖动/最大化/关闭；把会话状态画到顶栏。
// 调用链:
//   navSidebar.NavigateRequested → NavigateTo(pageType)
//     → DI.GetRequiredService(pageType) → MainFrame.Navigate(page)
//   HostingSessionService.Changed → OnSessionChanged → UpdateConnectionStatus
//
// 职责边界:
//   本类只做"把状态画出来"，不管连接生命周期。
//   健康轮询曾经就写在这里，导致连接节奏、取消逻辑与窗口生命周期绑死，
//   既无法脱离窗口测试，其他页面想知道 Host 在不在线也只能反向来问窗口。
//   现已移入 Services/HostingSessionService.cs，本类改为订阅它的 Changed 事件。
//
//   仍保留 IServiceProvider，但<b>仅</b>用于按 Type 解析导航目标页——
//   这是运行时才知道类型的场景，构造注入无法表达。
//   其余依赖一律走构造函数，不要再退回 GetService 取件。
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.Views.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace CommunicationKernel.UI.Wpf;

/// <summary>
/// 主窗口 code-behind：只负责纯 UI 行为（导航、窗口控制、状态灯渲染）。
/// 业务逻辑均在 ViewModel / Service 层。
/// </summary>
public partial class MainWindow : Window {

    // ============================================================================
    // 私有字段
    // ============================================================================

    /// <summary>
    /// DI 服务提供者。
    /// 仅用于 <see cref="NavigateTo"/> 按运行时 Type 解析页面实例，不作他用。
    /// </summary>
    private readonly IServiceProvider _services;

    /// <summary>Hosting.App 会话状态源，顶栏指示灯的唯一数据来源。</summary>
    private readonly HostingSessionService _session;

    /// <summary>应用配置，只用来解析标题栏上显示的宿主地址。</summary>
    private readonly Microsoft.Extensions.Configuration.IConfiguration _config;

    // ============================================================================
    // 构造函数
    // ============================================================================

    /// <param name="services">从 App DI 容器注入，用于按 Type 解析 Page 实例。</param>
    /// <param name="session">会话状态服务，提供在线状态与版本信息。</param>
    /// <param name="config">应用配置，用于显示宿主地址。</param>
    public MainWindow(
        IServiceProvider services,
        HostingSessionService session,
        Microsoft.Extensions.Configuration.IConfiguration config) {
        // DI 容器必填，导航目标页均从中解析
        _services = services ?? throw new ArgumentNullException(nameof(services));

        // 会话服务必填：顶栏状态灯没有它就没有数据来源
        _session = session ?? throw new ArgumentNullException(nameof(session));

        _config = config;

        InitializeComponent();

        // 小屏（笔记本高缩放）上窗口比工作区大、最大化时溢出屏幕，自绘标题栏会被挤到屏幕外。
        // 必须在显示之前挂上，见 WorkAreaFit
        Views.Shell.WorkAreaFit.Attach(this);

        // 将 NavSidebar 的导航事件绑定到本窗口的 NavigateTo 方法
        if (navSidebar != null)
            navSidebar.NavigateRequested += NavigateTo;

        // 订阅会话状态变化。注意方向：服务发布、视图订阅，
        // 服务本身不认识 MainWindow 这个类型。
        _session.Changed += OnSessionChanged;

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
    }

    /// <summary>窗口关闭：退订会话事件，避免服务持有已关闭窗口的引用。</summary>
    private void MainWindow_Closed(object sender, EventArgs e) {
        // 会话服务是单例，生命周期长于窗口；不退订会让窗口无法被回收
        _session.Changed -= OnSessionChanged;
    }

    // ============================================================================
    // 初始化
    // ============================================================================

    /// <summary>窗口加载完成后：导航到默认首页，并按当前会话状态刷新一次顶栏。</summary>
    private void MainWindow_Loaded(object sender, RoutedEventArgs e) {
        // 默认显示 MES 监控页（与 NavSidebar 默认选中项一致）
        NavigateTo(typeof(Views.Pages.MesMonitor.DataMonitorPage));

        // 主动渲染一次：轮询可能早于窗口加载完成，
        // 那次 Changed 事件本窗口没赶上，不补这一下顶栏会一直停在初始值
        OnSessionChanged();
    }

    // ============================================================================
    // 会话状态渲染
    // ============================================================================

    /// <summary>
    /// 会话状态变化时刷新顶栏。
    /// </summary>
    /// <remarks>
    /// 本方法可能在<b>后台线程</b>上被调用——<see cref="HostingSessionService"/>
    /// 刻意不引用 Dispatcher，切回 UI 线程是订阅方的责任。
    /// <see cref="UpdateConnectionStatus"/> 内部已经用 InvokeAsync 包好了。
    /// </remarks>
    private void OnSessionChanged() {
        // 在线时把版本交给状态栏右侧，离线时留空由下游填默认文案
        string info = _session.Online
            ? "Host " + _session.HostVersion
            : string.Empty;

        UpdateConnectionStatus(_session.Online, info);
    }

    // ============================================================================
    // 导航
    // ============================================================================

    /// <summary>
    /// 从 DI 容器解析 Page 实例并让 Frame 导航到该页。
    /// 支持构造注入（DevicePage、LogPage 等有 ViewModel 注入）。
    /// </summary>
    /// <param name="pageType">目标页面 Type，必须继承 Page 并在 DI 中注册。</param>
    private void NavigateTo(Type pageType) {
        // Frame 未就绪或类型为空则无法导航
        if (MainFrame == null || pageType == null) return;

        // 只接受 Page 子类
        if (!typeof(Page).IsAssignableFrom(pageType)) return;

        try {
            // 从 DI 容器解析页面（支持构造注入）
            object resolved = _services.GetRequiredService(pageType);
            Page page = resolved as Page;
            if (page != null) {
                MainFrame.Navigate(page);

                // 标题栏跟着显示当前页名，取的是侧栏上那一项的文字——
                // 两处各写一份的话，改了菜单名标题栏还是旧的
                txtPage.Text = navSidebar?.LabelOf(pageType) ?? "";
            }
        } catch (Exception ex) {
            // 导航失败显示错误对话框，不崩溃整个应用
            AppDialog.Error(this, "导航错误", "打开页面失败。", ex.Message);
        }
    }

    /// <summary>
    /// 供页面内部的跳转链接使用：切到另一个页面，并让侧栏高亮跟着走。
    /// </summary>
    /// <param name="pageType">目标页面 Type。</param>
    /// <remarks>
    /// 页面自己调 <c>NavigationService.Navigate</c> 是不行的：那样侧栏的高亮
    /// 会停在原来那一项上，界面显示的是 A 页，而侧栏说当前在 B 页。
    /// <para>
    /// 这里走侧栏的 Select，导航沿着与手点完全相同的路径走，不另开一条。
    /// 侧栏里没有对应项时（将来若有不进菜单的页）再退回直接导航。
    /// </para>
    /// </remarks>
    public void GoTo(Type pageType) {
        if (navSidebar != null && navSidebar.Select(pageType)) return;

        NavigateTo(pageType);
    }

    /// <summary>
    /// 每次导航完成后清空返回栈。
    /// 本应用页面注册为 Transient，导航即新建实例；若保留日志，
    /// Frame 会持有全部历史页面实例导致无限累积（页面又持有 ViewModel 订阅）。
    /// 界面本身也没有前进/后退入口，日志无使用价值。
    /// </summary>
    private void MainFrame_Navigated(object sender, System.Windows.Navigation.NavigationEventArgs e) {
        if (MainFrame == null) return;

        // 清空返回/前进栈，释放对历史 Page 实例的引用
        while (MainFrame.CanGoBack)
            MainFrame.RemoveBackEntry();
    }

    // ============================================================================
    // 顶栏状态更新（公开，供外部服务调用）
    // ============================================================================

    /// <summary>更新顶栏连接指示灯和状态文字。</summary>
    /// <param name="connected">是否在线。</param>
    /// <param name="info">状态补充文字（版本号或离线原因）。</param>
    public void UpdateConnectionStatus(bool connected, string info = "") {
        // 必须在 UI 线程执行，允许从后台健康轮询调用
        Dispatcher.InvokeAsync(() => {
            // 指示灯颜色一律取主题画刷。此前在线色写死成 #4EC9B0，
            // 换主题之后这盏灯还是旧的青绿色，和页面上别处的「在线」对不上
            statusIndicator.Fill = (Brush)FindResource(
                connected ? "SF.Brush.Status.Success" : "SF.Brush.Text.Dim");

            txtStatus.Text = connected ? "Host 已连接" : "Host 未连接";
            txtAddr.Text = HostEndpoint();

            // 状态栏：与 Web 的 .statusbar 同一句式
            txtReady.Text = connected
                ? "就绪 · " + _session.RouteCount + " 条路由"
                : "引擎未连接 · 读写会一直失败";
            txtCurrentDevice.Text = string.IsNullOrEmpty(info) ? "Host 离线" : info;
        });
    }

    /// <summary>
    /// 标题栏上显示的宿主地址，形如 <c>127.0.0.1:5000</c>。
    /// </summary>
    /// <returns>去掉协议头的「主机:端口」；地址写坏时原样返回。</returns>
    /// <remarks>
    /// 与 App 启动时取地址走同一个函数（<see cref="WpfAppSettings.ReadAddress"/>），
    /// 标题栏上看到的就是界面实际在连的那个——两处各读各的话，
    /// 操作员在设置里改了地址、没重启，标题栏会先显示新地址，而连接还在旧的上面。
    /// </remarks>
    private string HostEndpoint() {
        if (_hostEndpoint != null) return _hostEndpoint;

        string address = WpfAppSettings.ReadAddress(_config);

        _hostEndpoint = Uri.TryCreate(address, UriKind.Absolute, out Uri uri)
            ? uri.Host + ":" + uri.Port
            : address;

        return _hostEndpoint;
    }

    /// <summary>缓存的宿主地址；进程内不会变，改地址要重启才生效。</summary>
    private string _hostEndpoint;

    // ============================================================================
    // 无边框窗口控制
    // ============================================================================

    /// <summary>标题栏拖动：鼠标左键拖拽移动无边框窗口。</summary>
    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
        // 按住鼠标移动窗口
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    /// <summary>
    /// 标题栏上的项目地址：用系统默认浏览器打开。
    /// </summary>
    /// <remarks>
    /// Hyperlink 在普通窗口里不会自己打开浏览器（那只在 NavigationWindow / Frame 里生效），
    /// 必须经 Shell 打开。打不开（没有默认浏览器、被组策略拦了）时说一声并给出地址，
    /// 不能点了没反应——那看起来像链接坏了。
    /// </remarks>
    private void LnkGithub_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e) {
        e.Handled = true;
        try {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        } catch (Exception ex) {
            AppDialog.Warn(this, "打开链接", "没能打开浏览器，可手动访问：" + e.Uri.AbsoluteUri, ex.Message);
        }
    }

    /// <summary>最小化按钮。</summary>
    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    /// <summary>最大化/还原按钮。</summary>
    private void BtnMaximize_Click(object sender, RoutedEventArgs e) {
        // 当前最大化 → 还原；当前正常 → 最大化
        if (WindowState == WindowState.Maximized) {
            WindowState = WindowState.Normal;
            btnMaximize.Content = "□";
        } else {
            WindowState = WindowState.Maximized;
            btnMaximize.Content = "❐";
        }
    }

    /// <summary>关闭按钮。</summary>
    private void BtnClose_Click(object sender, RoutedEventArgs e)
        => Close();
}
