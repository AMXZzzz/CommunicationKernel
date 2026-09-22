#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/MesMonitor/DataMonitorPage.xaml.cs
// 层级: UI 层 — MES 监控页 code-behind
// 作用: 接受 MesMonitorViewModel 注入，设置 DataContext，并持有刷新定时器。
// 调用链:
//   App.xaml.cs → DI → DataMonitorPage(MesMonitorViewModel)
//     → DataContext = vm
//       → Loaded  → 起定时器，每秒 vm.Refresh()
//       → Unloaded → 停定时器
//
// 定时器为什么在这里而不在 ViewModel 里：
//   DispatcherTimer 要 Dispatcher，放进 ViewModel 会让那个类在测试里跑不起来。
//   而本页离开可视树之后必须停表——这一页是转场页，反复进出，
//   每进一次多起一个定时器的话，跑上一天就是几十个定时器同时在算快照。
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Controls;

namespace CommunicationKernel.UI.Wpf.Views.Pages.MesMonitor {

    /// <summary>
    /// MES 监控页 code-behind。
    /// </summary>
    /// <remarks>
    /// 本页上的每一个数字都来自 <see cref="MesMonitorViewModel"/> 的快照，
    /// 没有任何写死的值。
    /// <para>
    /// 上一版这里托管着一整条虚构的 SMT 线——轨道宽度、报警条目、设备 IP
    /// 都是编的，而屏幕上没有任何线索表明它是假的。那些控件已随本次改造移除。
    /// </para>
    /// </remarks>
    public partial class DataMonitorPage : Page {

        // ---------------------------------------------------------------------
        // 私有字段
        // ---------------------------------------------------------------------

        /// <summary>页面 ViewModel。</summary>
        private readonly MesMonitorViewModel _vm;

        /// <summary>刷新定时器。</summary>
        private readonly DispatcherTimer _timer;

        /// <summary>
        /// 刷新间隔。
        /// </summary>
        /// <remarks>
        /// 一秒。快照本身只是读内存里的变量表，不发 I/O——真正的采集节奏由
        /// 每条变量自己的 ScanRateMs 决定，所以这里再快也不会增加通讯负载。
        /// 但再快也没有意义：人眼分辨不出，而每次刷新都要重算整条线的状态。
        /// </remarks>
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

        // ---------------------------------------------------------------------
        // 构造函数
        // ---------------------------------------------------------------------

        /// <param name="viewModel">由 DI 注入的监控 ViewModel。</param>
        /// <param name="solo">「添加 / 编辑离散设备」弹窗的 ViewModel。</param>
        public DataMonitorPage (MesMonitorViewModel viewModel, SoloEditorViewModel solo) {
            // 保存 ViewModel 引用
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            if (solo == null) throw new ArgumentNullException(nameof(solo));

            // 初始化 XAML 视觉树
            InitializeComponent();

            // 挂上 DataContext，驱动全部绑定
            DataContext = _vm;

            // 启动 / 复位下发前的确认框由页面提供：ViewModel 自己弹窗就没法测了。
            // 停止不经过这里——挡住让设备动起来的那两个，绝不给「停」加一道门
            _vm.Confirm = ask => CommandConfirmDialog.Confirm(Window.GetWindow(this), ask);

            // 离散设备的弹窗同理由页面提供；改动写进产线配置，保存后 ViewModel 立即重算
            _vm.OpenSoloEditor = (lineId, routeId) => SoloDeviceDialog.Edit(Window.GetWindow(this), solo, lineId, routeId);

            // 定时器只建一次，随页面进出起停
            _timer = new DispatcherTimer { Interval = Interval };
            _timer.Tick += (_, __) => _vm.Refresh();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // ---------------------------------------------------------------------
        // 生命周期
        // ---------------------------------------------------------------------

        /// <summary>进入可视树：先刷一次再起表。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 先刷一次是必要的：不刷的话，进页面后要空等一秒才看到内容，
        /// 那一秒里整线状态显示的是上次离开时的样子——而那可能是一分钟前的。
        /// </remarks>
        private void OnLoaded (object sender, RoutedEventArgs e) {
            _vm.Refresh();
            _timer.Start();
        }

        /// <summary>离开可视树：停表。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 不停的话，切到别的页之后这一页还在每秒算一次整线快照，
        /// 而算出来的东西没有任何人看。页面反复进出时更糟——
        /// 每进一次多一个定时器。
        /// </remarks>
        private void OnUnloaded (object sender, RoutedEventArgs e) {
            _timer.Stop();
        }

        // ---------------------------------------------------------------------
        // 交互
        // ---------------------------------------------------------------------

        /// <summary>
        /// 「3 站未连接，去连接设备 ›」这类提示被点了：去对应的那一页。
        /// </summary>
        /// <param name="sender">被点的提示。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 三类原因三个去处：没配点位去产线配置，只读去变量配置，没连上去设备管理。
        /// 一律指向产线配置的话，后两种点进去会发现那一页什么都不缺。
        /// </remarks>
        private void Why_Click (object sender, RoutedEventArgs e) {
            if (!(sender is FrameworkElement fe) || !(fe.DataContext is LineBlock line)) return;
            if (!(Application.Current?.MainWindow is MainWindow mw)) return;

            switch (line.WhyGoto) {
                case WhyGoto.Variables: mw.GoTo(typeof(Variable.VariableConfigPage)); break;
                case WhyGoto.Devices: mw.GoTo(typeof(Device.DevicePage)); break;
                case WhyGoto.Lines: mw.GoTo(typeof(Line.LineConfigPage)); break;
            }
        }

        /// <summary>打开报警弹窗。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void OpenAlarms_Click (object sender, RoutedEventArgs e) {
            // 每次打开都从列表开始，不停在上一次看的那条详情上——
            // 那条报警这会儿可能已经清除了
            _vm.Detail = null;

            alarmPopup.PlacementTarget = Window.GetWindow(this);
            alarmPopup.IsOpen = true;
        }

        /// <summary>关闭报警弹窗。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void CloseAlarms_Click (object sender, RoutedEventArgs e) {
            alarmPopup.IsOpen = false;
        }

        /// <summary>展开某条报警的详情。</summary>
        /// <param name="sender">被点的「详情」按钮。</param>
        /// <param name="e">事件参数。</param>
        private void ShowDetail_Click (object sender, RoutedEventArgs e) {
            if (sender is FrameworkElement fe && fe.DataContext is AlarmTile a)
                _vm.Detail = a;
        }

        /// <summary>没有产线时，引导去配置页。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void GoToLineConfig_Click (object sender, RoutedEventArgs e) {
            // 走主窗口的 GoTo 而不是 NavigationService.Navigate：
            // 后者会让侧栏高亮停在「MES监控」上，界面显示的是配置页，
            // 而侧栏说当前在监控页
            if (Application.Current?.MainWindow is MainWindow mw)
                mw.GoTo(typeof(Line.LineConfigPage));
        }
    }
}
