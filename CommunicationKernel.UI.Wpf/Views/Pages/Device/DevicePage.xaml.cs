#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Device/DevicePage.xaml.cs
// 层级: UI 层 — WPF Views
// 作用: 设备管理页 code-behind。业务在 DevicePageViewModel；本页只管：
//         1) 卡片宽度随窗口自适应（对齐 Web 的 grid auto-fill minmax(280px, 1fr)）；
//         2) 编辑面板 / 消息框 / 删除确认这些弹层。
//       工具条与卡片按钮直接绑 ViewModel 命令，不经本页转发。
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Controls;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Device {

    /// <summary>设备管理页。</summary>
    public partial class DevicePage : Page {

        // -------------------------------------------------------------------------
        // 卡片尺寸
        // -------------------------------------------------------------------------

        /// <summary>卡片最小宽度，与 Web 的 --card-min 一致。</summary>
        private const double CardMinWidth = 280;

        /// <summary>卡片间距（每张卡右、下外边距），与 Web 的 gap 一致。</summary>
        private const double CardGap = 14;

        /// <summary>卡片宽度：按可用宽度算出能放几列，再把剩余宽度平分给每一列。</summary>
        public static readonly DependencyProperty CardWidthProperty =
            DependencyProperty.Register(nameof(CardWidth), typeof(double), typeof(DevicePage),
                new PropertyMetadata(CardMinWidth));

        /// <summary>当前卡片宽度；模板里的卡片绑它。</summary>
        public double CardWidth {
            get => (double)GetValue(CardWidthProperty);
            set => SetValue(CardWidthProperty, value);
        }

        // -------------------------------------------------------------------------
        // 字段
        // -------------------------------------------------------------------------

        /// <summary>页面 ViewModel，单例——切页不重建，订阅必须成对进出。</summary>
        private readonly DevicePageViewModel _vm;

        /// <summary>是否已订阅单例 ViewModel 的事件，保证订阅/退订幂等。</summary>
        private bool _vmWired;

        /// <param name="vm">页面 ViewModel，必填。</param>
        /// <param name="protocols">协议清单解析器；协议名一律取自引擎已加载的插件。</param>
        /// <param name="serialPorts">
        /// 串口清单提供者，可为 null（此时编辑面板退化为手工输入串口名）。
        /// </param>
        public DevicePage (DevicePageViewModel vm, IProtocolResolver protocols, ISerialPortProvider serialPorts = null) {
            _vm = vm ?? throw new ArgumentNullException(nameof(vm));

            InitializeComponent();
            DataContext = _vm;

            editPanel.ProtocolResolver   = protocols;
            editPanel.SerialPortProvider = serialPorts;
            WireEditPanel();
            WireMessageDialog();

            // Loaded / Unloaded 成对管理单例 ViewModel 的订阅：
            // 页面重新进入可视树时恢复订阅，离开时立即退订，杜绝重复处理器累积
            Loaded   += (_, __) => WireViewModel();
            Unloaded += (_, __) => UnwireViewModel();
        }

        // ============================================================================
        // 卡片宽度
        // ============================================================================

        /// <summary>视口宽度变了（窗口缩放、侧栏折叠）：重算卡片宽度。</summary>
        private void DeviceScroll_SizeChanged (object sender, SizeChangedEventArgs e) => UpdateCardWidth();

        /// <summary>
        /// 滚动条出现或消失时视口宽度也会变：重算。
        /// </summary>
        /// <remarks>只看 ViewportWidthChange——纯滚动时不必重排。</remarks>
        private void DeviceScroll_ScrollChanged (object sender, ScrollChangedEventArgs e) {
            if (e.ViewportWidthChange != 0) UpdateCardWidth();
        }

        /// <summary>
        /// 能放下几张最小宽度的卡就放几列，余下的宽度平分——等价于 CSS 的
        /// <c>repeat(auto-fill, minmax(280px, 1fr))</c>。
        /// </summary>
        /// <remarks>
        /// 此前卡片是固定宽度：窗口宽一点右边空一大块，窄一点就提前换行，
        /// 一行三张和一行四张之间没有过渡。
        /// </remarks>
        private void UpdateCardWidth () {
            double avail = deviceScroll.ViewportWidth;
            if (double.IsNaN(avail) || avail <= 0) return;

            // 每张卡连同右侧间距占 width + gap
            int cols = Math.Max(1, (int)Math.Floor((avail + CardGap) / (CardMinWidth + CardGap)));

            // 取整并留 1px 余量：浮点误差让最后一张多出零点几个像素就会被挤到下一行
            double width = Math.Floor(avail / cols - CardGap) - 1;
            CardWidth = Math.Max(160, width);
        }

        // ============================================================================
        // ViewModel 订阅（单例必须成对退订）
        // ============================================================================

        /// <summary>订阅 ViewModel 事件。幂等。</summary>
        /// <remarks>
        /// ViewModel 是单例而本页是瞬态（每次导航新建实例）。
        /// 只订阅不退订的话，来回切页 N 次后单例会持有 N 个页面实例，
        /// 一次 RequestShowError 会弹出 N 个对话框。
        /// </remarks>
        private void WireViewModel () {
            if (_vmWired) return;
            _vmWired = true;

            _vm.RequestOpenAdd   += OnRequestOpenAdd;
            _vm.RequestOpenEdit  += OnRequestOpenEdit;
            _vm.RequestShowError += OnRequestShowError;
            _vm.ConfirmRemove     = AskRemove;

            UpdateCardWidth();
        }

        /// <summary>退订 ViewModel 事件。幂等。</summary>
        private void UnwireViewModel () {
            if (!_vmWired) return;
            _vmWired = false;

            _vm.RequestOpenAdd   -= OnRequestOpenAdd;
            _vm.RequestOpenEdit  -= OnRequestOpenEdit;
            _vm.RequestShowError -= OnRequestShowError;

            // 只摘掉自己挂上去的那个：切页时新页面的 Loaded 可能先于旧页面的 Unloaded
            if (_vm.ConfirmRemove == (Func<RemoveDeviceAsk, (bool, bool)>)AskRemove)
                _vm.ConfirmRemove = null;
        }

        /// <summary>ViewModel 请求打开新增面板。</summary>
        private void OnRequestOpenAdd () => ShowEditPanel(true, null);

        /// <summary>ViewModel 请求打开编辑面板并回填。</summary>
        /// <param name="info">要编辑的设备。</param>
        private void OnRequestOpenEdit (DeviceInfo info) => ShowEditPanel(false, info);

        /// <summary>ViewModel 请求显示错误。</summary>
        /// <param name="msg">错误文字。</param>
        private void OnRequestShowError (string msg) => ShowWarning("提示", msg ?? "");

        /// <summary>删除确认：弹出确认框，问清要不要连带删变量。</summary>
        /// <param name="ask">设备与它名下的变量条数。</param>
        /// <returns>(是否删, 是否连带删变量)。</returns>
        private (bool, bool) AskRemove (RemoveDeviceAsk ask) {
            DeviceInfo d = ask?.Device;
            if (d == null) return (false, false);

            bool ok = RemoveDeviceDialog.Ask(
                Window.GetWindow(this), d.Name, d.Id, onEngine: true, ask.VariableCount, out bool alsoVars);

            return (ok, alsoVars);
        }

        // ============================================================================
        // 编辑面板
        // ============================================================================

        /// <summary>订阅编辑面板的保存 / 删除 / 关闭事件。面板与本页同生共死，无需退订。</summary>
        private void WireEditPanel () {
            editPanel.CloseRequested += CloseEditPanel;
            editPanel.SaveRequested += () => {
                DeviceInfo info = editPanel.BuildDeviceInfo();

                // 没过校验就把面板留在原地：收起来等于把人刚填的一屏参数丢掉
                string error = _vm.SaveDevice(info, editPanel.IsNew);
                if (error != null) {
                    editPanel.ShowError(error);
                    return;
                }

                CloseEditPanel();
            };

            // 面板里的「删除」与卡片上的走同一条确认——不能一个问变量、一个不问
            editPanel.DeleteRequested += () => {
                DeviceInfo info = editPanel.IsNew ? null : editPanel.BuildDeviceInfo();
                CloseEditPanel();

                if (info == null || string.IsNullOrEmpty(info.Id)) return;

                (bool ok, bool alsoVars) = AskRemove(_vm.BuildRemoveAsk(info));
                if (ok) _vm.RemoveDevice(info.Id, alsoVars);
            };
        }

        /// <summary>展开编辑面板。</summary>
        /// <param name="isNew">true 为新增，false 为编辑。</param>
        /// <param name="info">编辑模式下用于回填的设备；新增时为 null。</param>
        private void ShowEditPanel (bool isNew, DeviceInfo info) {
            HideMessageDialogOnly();

            editPanel.LoadData(isNew ? new DeviceInfo() : info, isNew);
            editPanel.Visibility = Visibility.Visible;
            editOverlay.Visibility = Visibility.Visible;
        }

        /// <summary>收起编辑面板，并在没有其它弹层时一并收起遮罩。</summary>
        private void CloseEditPanel () {
            editPanel.Visibility = Visibility.Collapsed;
            HideOverlayIfIdle();
        }

        // ============================================================================
        // 消息框
        // ============================================================================

        /// <summary>订阅通用消息框的按钮事件。</summary>
        private void WireMessageDialog () {
            msgDialog.CloseRequested     += CloseMessageDialog;
            msgDialog.PrimaryRequested   += CloseMessageDialog;
            msgDialog.SecondaryRequested += CloseMessageDialog;
        }

        /// <summary>弹出警告消息框。</summary>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        private void ShowWarning (string title, string message) {
            // 先收起编辑面板，再显示消息，与变量页一致
            editPanel.Visibility = Visibility.Collapsed;

            msgDialog.Setup(
                AppMessageKind.Warning,
                title,
                message,
                detail: null,
                primaryText: "确定",
                secondaryText: null,
                showSecondary: false);

            msgDialog.Visibility = Visibility.Visible;
            editOverlay.Visibility = Visibility.Visible;
        }

        /// <summary>关闭消息框并收起遮罩。</summary>
        private void CloseMessageDialog () {
            HideMessageDialogOnly();
            HideOverlayIfIdle();
        }

        /// <summary>只收起消息框，保留遮罩——编辑面板可能还开着。</summary>
        private void HideMessageDialogOnly () => msgDialog.Visibility = Visibility.Collapsed;

        /// <summary>仅当编辑面板与消息框都已收起时才隐藏遮罩。</summary>
        /// <remarks>无条件隐藏会在两个弹层交替时闪一下露出底下的卡片列表。</remarks>
        private void HideOverlayIfIdle () {
            bool busy = editPanel.Visibility == Visibility.Visible
                     || msgDialog.Visibility == Visibility.Visible;

            if (!busy) editOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>点击遮罩空白处：收起编辑面板与消息框。</summary>
        private void EditOverlay_MouseLeftButtonDown (object sender, MouseButtonEventArgs e) {
            editPanel.Visibility = Visibility.Collapsed;
            HideMessageDialogOnly();
            editOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>吞掉面板内的点击，避免冒泡到遮罩把面板关掉。</summary>
        private void Panel_MouseLeftButtonDown (object sender, MouseButtonEventArgs e) => e.Handled = true;
    }
}
