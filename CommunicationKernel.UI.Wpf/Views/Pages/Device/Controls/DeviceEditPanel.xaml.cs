#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Device/Controls/DeviceEditPanel.xaml.cs
// 层级: UI 层 — WPF Views
// 作用: 设备新增 / 编辑面板：把 DeviceFormModel 画到控件上、把人的操作转给它；
//       另管串口清单、状态颜色与拖动这些纯界面的事。
//       协议 / 连接方式 / 字节序怎么联动、表单怎么变成 DeviceInfo，都在 DeviceFormModel。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Device {
    /// <summary>
    /// 设备新增 / 编辑面板。
    /// 只收集共性字段（含 StationNo）；不拼 unitId/station JSON，不解析协议语义。
    /// 协议名列表来自属性注入的 <see cref="ProtocolResolver"/>
    /// </summary>
    public partial class DeviceEditPanel : UserControl {
        /// <summary>请求收起面板，本次编辑不保存。</summary>
        public event Action CloseRequested;

        /// <summary>请求保存。面板本身不落盘，由页面取 <see cref="BuildDeviceInfo"/> 的结果去写。</summary>
        public event Action SaveRequested;

        /// <summary>请求删除当前编辑的设备。新增态下按钮不可用，不会触发。</summary>
        public event Action DeleteRequested;

        /// <summary>表单模型：协议 / 连接方式 / 字节序的状态与规则都在它那里。</summary>
        private readonly DeviceFormModel _form = new DeviceFormModel();

        /// <summary>
        /// 正在把模型画到控件上。
        /// </summary>
        /// <remarks>
        /// 程序改下拉框的选中项同样会触发 SelectionChanged；画的期间一律不当成人的操作，
        /// 否则「重建连接方式列表」会被记成「人选过连接方式」，下次换协议就不跟默认值走了。
        /// </remarks>
        private bool _rendering;

        /// <summary>上次画到协议下拉框里的清单；清单没换就不重建（重建会丢掉选中项与焦点）。</summary>
        private IReadOnlyList<ProtocolDescriptorDto> _renderedProtocols;

        /// <summary>是否正处于标题栏拖动中。</summary>
        private bool _dragging;

        /// <summary>拖动起点（屏幕坐标）。</summary>
        private Point _dragStart;

        /// <summary>拖动开始时的 X 偏移，用于累加而非从零重算。</summary>
        private double _originX;

        /// <summary>拖动开始时的 Y 偏移。</summary>
        private double _originY;

        /// <summary>
        /// 协议解析器（由 DevicePage 赋值）。用于填充协议下拉，不解析地址语义。
        /// </summary>
        public IProtocolResolver ProtocolResolver { get; set; }

        /// <summary>
        /// 串口清单提供者（由 DevicePage 赋值），可为 null。
        /// </summary>
        /// <remarks>
        /// 清单来自 <b>Hosting.App 所在的机器</b>。宿主跑在树莓派时，
        /// 操作员要选的是树莓派上的 /dev/ttyUSB0，而不是本机的 COM1。
        /// 为 null、宿主不可达或现场无串口时，下拉框留空但仍可手工输入。
        /// </remarks>
        public ISerialPortProvider SerialPortProvider { get; set; }

        /// <summary>构造：解析 XAML，构建视觉树。</summary>
        public DeviceEditPanel () {
            // 解析 XAML，构建视觉树
            InitializeComponent();

            // 字节序是固定四项，不来自宿主，因此可以在构造时一次填好。
            // 带中文说明是刻意的：只写 "CDAB" 现场根本判断不出该选哪个。
            _rendering = true;
            try {
                cmbByteOrder.ItemsSource = DeviceFormModel.ByteOrders.Select(o => o.Label).ToList();
                cmbByteOrder.SelectedIndex = 0;
            } finally {
                _rendering = false;
            }

            // 协议清单变了（引擎晚于面板就绪、宿主恢复后重新拉到）要重填下拉框。
            // 订阅挂在 Loaded / Unloaded 上：解析器是单例，面板随页面一次次新建，
            // 只订不退的话每进一次设备页就多泄漏一个面板，关掉的面板还在收事件。
            Loaded   += (_, __) => { if (ProtocolResolver != null) ProtocolResolver.ProtocolsChanged += OnProtocolsChanged; };
            Unloaded += (_, __) => { if (ProtocolResolver != null) ProtocolResolver.ProtocolsChanged -= OnProtocolsChanged; };
        }

        /// <summary>当前是否为「新增设备」，由页面决定标题与删除按钮的可用性。</summary>
        public bool IsNew => _form.IsNew;

        /// <summary>
        /// 协议清单变化：切回 UI 线程，交给模型决定选谁，再重画。
        /// </summary>
        /// <remarks>
        /// 事件可能在任意线程触发，见 IProtocolResolver。
        /// 已选的协议保持不变；编辑既有设备时清单晚到，选的是它存着的那个协议，
        /// 字节序也不被套成默认值（见 <see cref="DeviceFormModel.SetProtocols"/>）。
        /// </remarks>
        private void OnProtocolsChanged () => Dispatcher.InvokeAsync(() => {
            _form.SetProtocols(ProtocolResolver?.GetProtocols());
            Render();
        });

        // ============================================================================
        // 串口清单
        // ============================================================================

        /// <summary>
        /// 向宿主拉取串口清单并填入下拉框，保留调用前已有的文本值。
        /// </summary>
        /// <param name="currentValue">当前已选/已输入的串口名，拉取后需原样保留。</param>
        /// <remarks>
        /// 全程不抛异常：拿不到清单时下拉框为空，操作员仍可手工输入。
        /// 串口配不出来会让整台设备不可用，绝不能因为一次查询失败就卡住配置流程。
        /// </remarks>
        private async System.Threading.Tasks.Task LoadSerialPortsAsync (string currentValue) {
            if (cmbSerialPort == null || SerialPortProvider == null)
                return;

            IReadOnlyList<SerialPortDto> ports;
            try {
                // 需回到 UI 线程操作控件
                ports = await SerialPortProvider
                    .GetPortsAsync(System.Threading.CancellationToken.None)
                    .ConfigureAwait(true);
            } catch (Exception ex) {
                // 查不到清单不影响手工输入，但必须说出来：
                // 空着的下拉框看起来就是「这一项填不了」
                ShowSerialHint("读不到宿主的串口清单（" + ex.Message + "）。可直接输入设备名，如 COM3");
                return;
            }

            if (cmbSerialPort == null) return;   // 面板可能已在等待期间关闭

            cmbSerialPort.Items.Clear();
            foreach (SerialPortDto port in ports) {
                cmbSerialPort.Items.Add(new ComboBoxItem {
                    Content = port.Display,
                    // Tag 存纯设备名：Content 可能带 by-id 说明，
                    // 直接拿 Content 去注册会得到一个不存在的设备名
                    Tag     = port.PortName
                });
            }

            // 一个口都没有：多半是 USB 转串口没插、或者引擎跑在别的机器上
            ShowSerialHint(ports.Count > 0
                ? null
                : "运行引擎的这台机器上没有检测到串口。插上 USB 转串口后点「刷新」重开本窗口，"
                  + "或直接输入设备名，如 COM3");

            // 清单刷新会清空 Text，这里恢复原值——
            // 编辑既有设备时它必须留在框里，哪怕宿主清单里已经没有这个口
            //（设备暂时拔了线不代表配置该被抹掉）。
            cmbSerialPort.Text = currentValue ?? "";
        }

        /// <summary>
        /// 在面板底部显示一行错误，或清掉它。
        /// </summary>
        /// <param name="message">错误文字；null 或空表示清掉。</param>
        /// <remarks>保存被页面挡下来时用：面板留在原地，人改一个字段就能再点保存。</remarks>
        public void ShowError (string message) {
            if (txtPanelError == null) return;

            txtPanelError.Text = message ?? "";
            txtPanelError.Visibility = string.IsNullOrWhiteSpace(message)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        /// <summary>显示或收起串口清单下面那行说明。</summary>
        /// <param name="text">说明文字；null 表示收起。</param>
        private void ShowSerialHint (string text) {
            if (txtSerialHint == null) return;

            txtSerialHint.Text = text ?? "";
            txtSerialHint.Visibility = string.IsNullOrEmpty(text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        /// <summary>下拉选中某个串口时，把纯设备名写回文本框。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void OnSerialPortSelected (object sender, SelectionChangedEventArgs e) {
            if (cmbSerialPort?.SelectedItem is ComboBoxItem item && item.Tag is string portName)
                cmbSerialPort.Text = portName;
        }

        // ============================================================================
        // 人的操作 → 模型
        // ============================================================================

        /// <summary>人换了协议：交给模型（它会换字节序默认值、决定连接方式跟不跟），再重画。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void CmbProtocol_SelectionChanged (object sender, SelectionChangedEventArgs e) {
            if (_rendering) return;

            // Tag 是 ProtocolId（服务端匹配键），不是展示名
            _form.ChangeProtocol((cmbProtocol.SelectedItem as ComboBoxItem)?.Tag as string);
            Render();
        }

        /// <summary>人选了连接方式：记下来（换协议时据此决定留不留），再重画表单。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void CmbTransport_SelectionChanged (object sender, SelectionChangedEventArgs e) {
            if (_rendering) return;

            _form.PickTransport((cmbTransport.SelectedItem as ComboBoxItem)?.Tag as string);
            Render();
        }

        /// <summary>人选了字节序。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void CmbByteOrder_SelectionChanged (object sender, SelectionChangedEventArgs e) {
            if (_rendering) return;

            _form.PickByteOrder(cmbByteOrder.SelectedItem as string);
        }

        // ============================================================================
        // 模型 → 控件
        // ============================================================================

        /// <summary>把模型的协议、连接方式、字节序与布局画到控件上。</summary>
        private void Render () {
            _rendering = true;
            try {
                RenderProtocols();

                // 连接方式：每次按当前协议重建
                cmbTransport.Items.Clear();
                foreach (string kind in _form.Transports) {
                    cmbTransport.Items.Add(new ComboBoxItem {
                        Content = DeviceFormModel.DescribeTransport(kind),
                        Tag     = kind
                    });
                }
                cmbTransport.SelectedIndex = IndexOfTag(cmbTransport, _form.Transport);

                cmbByteOrder.SelectedIndex = DeviceFormModel.ByteOrderIndex(_form.ByteOrder);

                DeviceFormLayout layout = _form.Layout;

                // 只有一种介质时无需让操作员选择
                panelTransport.Visibility = Show(layout.ShowTransportPicker);
                panelTcp.Visibility       = Show(!layout.IsSerial);
                panelSerial.Visibility    = Show(layout.IsSerial);

                // 站号：仅在协议确实需要时展示；不需要时给出明确说明，而不是留下一片空白让人以为功能缺失
                panelStation.Visibility            = Show(layout.NeedStation);
                txtStationNotApplicable.Visibility = Show(!layout.NeedStation);
                runStationHint.Text = layout.StationHint.Length > 0 ? "  " + layout.StationHint : "";

                // 告知操作员当前配置需要填哪些字段，切换时字段变化便不再突兀
                txtTransportHint.Text = layout.TransportHint;
            } finally {
                _rendering = false;
            }
        }

        /// <summary>协议下拉：清单换了才重建，然后选中模型选的那个。</summary>
        private void RenderProtocols () {
            if (!ReferenceEquals(_renderedProtocols, _form.Protocols)) {
                cmbProtocol.Items.Clear();
                foreach (ProtocolDescriptorDto p in _form.Protocols) {
                    // Content 给人看，Tag 给程序用
                    cmbProtocol.Items.Add(new ComboBoxItem {
                        Content = string.IsNullOrWhiteSpace(p.DisplayName) ? p.ProtocolId : p.DisplayName,
                        Tag     = p.ProtocolId
                    });
                }
                _renderedProtocols = _form.Protocols;
            }

            cmbProtocol.SelectedIndex = IndexOfTag(cmbProtocol, _form.Protocol?.ProtocolId);
        }

        /// <summary>下拉框里 Tag 等于 <paramref name="tag"/>（忽略大小写）的那一项；没有为 -1。</summary>
        private static int IndexOfTag (ComboBox box, string tag) {
            for (int i = 0; i < box.Items.Count; i++) {
                if (box.Items[i] is ComboBoxItem item
                    && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        /// <summary>布尔 → 可见性。</summary>
        private static Visibility Show (bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

        // ============================================================================
        // 载入 / 构建
        // ============================================================================

        /// <summary>载入设备到表单。</summary>
        /// <param name="info">要编辑的设备；为 null 时按空白新增处理。</param>
        /// <param name="isNew">true 表示新增（忽略 info.Id），false 表示编辑既有设备。</param>
        public void LoadData (DeviceInfo info, bool isNew) {
            ResetPosition();
            info ??= new DeviceInfo();

            // 面板复用：上一次的报错不算数；模型每次 Load 都从头来
            ShowError(null);
            _form.Load(info, isNew, ProtocolResolver?.GetProtocols());
            Render();

            // 手上的清单不是实时的（来自离线缓存，或压根没拿到）：借打开面板这一下再拉一次。
            // 拉到之后经 ProtocolsChanged 重填（见 OnProtocolsChanged），不用关掉面板重开
            if (ProtocolResolver != null && ProtocolResolver.SourceState != ProtocolSourceState.Live)
                _ = ProtocolResolver.RefreshAsync(CancellationToken.None);

            DeviceFormText text = DeviceFormModel.TextOf(info);
            txtName.Text      = text.Name;
            txtModel.Text     = text.Model;
            txtIp.Text        = text.Ip;
            txtPort.Text      = text.Port;
            cmbBaudRate.Text  = text.BaudRate;
            cmbParity.ItemsSource = new[] { "None", "Even", "Odd", "Mark", "Space" };
            cmbDataBits.ItemsSource = new[] { 5, 6, 7, 8 };
            cmbStopBits.ItemsSource = new[] { "1", "1.5", "2" };
            cmbParity.SelectedItem = text.Parity;
            cmbDataBits.SelectedItem = text.DataBits;
            cmbStopBits.SelectedItem = text.StopBits;
            txtMinIo.Text     = text.MinIoIntervalMs;
            txtStationNo.Text = text.StationNo;

            // 串口：先把已保存的值填上，再异步拉清单——顺序不能反：
            // 拉取要走一趟 RPC，等它回来再回填的话，
            // 面板会先空着一段时间，编辑既有设备时看起来像配置丢了。
            cmbSerialPort.Text = text.SerialPort;
            _ = LoadSerialPortsAsync(cmbSerialPort.Text);

            // 路由 ID 只读：新增时还没有，写明它是保存时自动分配的
            txtRouteId.Text = isNew ? "（保存后自动分配）" : (info.Id ?? "");

            // 标题与删除按钮按「新增 / 编辑」切换（与 Web 端一致）。
            // 此前标题一律是「编辑设备」，新增时还摆着一个「删除设备」——
            // 删一台还没存下来的设备没有意义，点了只会报一句莫名其妙的错
            txtTitle.Text = isNew ? "添加设备" : "编辑设备";
            btnDelete.Visibility = Show(!isNew);

            txtStatus.Text = info.StatusText ?? "离线";
            ApplyStatusColor(info.StatusType);
        }

        /// <summary>从表单构建 DeviceInfo；缺省值与规范化见 <see cref="DeviceFormModel.Build"/>。</summary>
        /// <returns>可直接落盘/注册路由的设备对象。编辑态保留原 Id，新增态由存储层分配。</returns>
        public DeviceInfo BuildDeviceInfo () =>
            _form.Build(new DeviceFormText {
                Name            = txtName.Text,
                Model           = txtModel.Text,
                Ip              = txtIp.Text,
                Port            = txtPort.Text,
                // 取 Text 而非 SelectedItem——下拉框是可编辑的，手工输入的设备名同样要保留
                SerialPort      = cmbSerialPort.Text,
                BaudRate        = cmbBaudRate.Text,
                Parity          = (string)cmbParity.SelectedItem ?? "None",
                DataBits        = cmbDataBits.SelectedItem is int bits ? bits : 8,
                StopBits        = (string)cmbStopBits.SelectedItem ?? "1",
                MinIoIntervalMs = txtMinIo.Text,
                StationNo       = txtStationNo.Text,
            });

        /// <summary>按状态给状态文字上色，颜色取自主题资源。</summary>
        /// <param name="type">设备状态。未列出的状态回落到次要文本色。</param>
        private void ApplyStatusColor (DeviceStatusType type) {
            if (txtStatus == null)
                return;

            string key = "SF.Brush.Text.Secondary";
            switch (type) {
                case DeviceStatusType.Success:
                    key = "SF.Brush.Status.Success";
                    break;
                case DeviceStatusType.Connecting:
                case DeviceStatusType.Warning:
                    key = "SF.Brush.Status.Warning";
                    break;
                case DeviceStatusType.Error:
                    key = "SF.Brush.Status.Error";
                    break;
            }

            try {
                System.Windows.Media.Brush brush = (System.Windows.Media.Brush)FindResource(key);
                txtStatus.Foreground = brush;

                // 圆点也要跟着变。它此前钉死在绿色上：设备离线时，
                // 面板上是一个绿点配「离线」两个字，颜色比文字先被看到，读出来是反的
                if (statusDot != null)
                    statusDot.Fill = brush;
            } catch {
                // 主题资源缺失时保持默认前景色
            }
        }

        /// <summary>右上角关闭按钮。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnClose_Click (object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

        /// <summary>点击遮罩区域关闭。与上面同名但签名不同，供 XAML 的鼠标事件绑定。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnClose_Click (object sender, MouseButtonEventArgs e) => CloseRequested?.Invoke();

        /// <summary>「保存」按钮。面板只发事件，落盘由页面完成。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnSave_Click (object sender, RoutedEventArgs e) => SaveRequested?.Invoke();

        /// <summary>「删除」按钮。二次确认由页面弹，面板不自行判断。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnDelete_Click (object sender, RoutedEventArgs e) => DeleteRequested?.Invoke();

        // ============================================================================
        // 拖动
        // ============================================================================

        /// <summary>打开弹窗时复位拖动偏移（回到遮罩居中）。</summary>
        public void ResetPosition () {
            if (panelTranslate != null) {
                panelTranslate.X = 0;
                panelTranslate.Y = 0;
            }
            _dragging = false;
        }

        /// <summary>标题栏按下：整条色块开始拖动（关闭按钮已被独立命中）。</summary>
        /// <remarks>
        /// 向上遍历视觉树排除按钮：不排除的话，按住关闭按钮轻微移动就会变成拖窗口，
        /// 松手时点击丢失，表现为「关不掉」。
        /// </remarks>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void TitleBar_MouseLeftButtonDown (object sender, MouseButtonEventArgs e) {
            if (e.ChangedButton != MouseButton.Left)
                return;
            // 点在关闭按钮上不拖
            DependencyObject src = e.OriginalSource as DependencyObject;
            while (src != null) {
                if (src is Button)
                    return;
                src = VisualTreeHelper.GetParent(src);
            }

            _dragging = true;
            _dragStart = e.GetPosition(null);
            _originX = panelTranslate != null ? panelTranslate.X : 0;
            _originY = panelTranslate != null ? panelTranslate.Y : 0;
            titleBar.CaptureMouse();
            e.Handled = true;
        }

        /// <summary>拖动中：按位移更新平移量。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void TitleBar_MouseMove (object sender, MouseEventArgs e) {
            // 未进入拖动或已松开左键则忽略
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
                return;
            Point p = e.GetPosition(null);
            if (panelTranslate != null) {
                panelTranslate.X = _originX + (p.X - _dragStart.X);
                panelTranslate.Y = _originY + (p.Y - _dragStart.Y);
            }
        }

        /// <summary>松开左键：结束拖动。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void TitleBar_MouseLeftButtonUp (object sender, MouseButtonEventArgs e) {
            StopDrag();
        }

        /// <summary>
        /// 鼠标捕获丢失：同样结束拖动。
        /// </summary>
        /// <remarks>
        /// 光标被拖出窗口或系统抢走捕获时不会触发 MouseUp，
        /// 只处理 MouseUp 的话面板会一直粘在光标上。
        /// </remarks>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void TitleBar_LostMouseCapture (object sender, MouseEventArgs e) {
            StopDrag();
        }

        /// <summary>结束拖动并释放鼠标捕获。可重复调用。</summary>
        private void StopDrag () {
            // 未在拖动中无需释放捕获
            if (!_dragging)
                return;
            _dragging = false;
            if (titleBar != null && titleBar.IsMouseCaptured)
                titleBar.ReleaseMouseCapture();
        }

    }
}
