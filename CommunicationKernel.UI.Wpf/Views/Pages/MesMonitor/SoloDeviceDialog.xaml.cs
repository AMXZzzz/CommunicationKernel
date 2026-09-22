#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/MesMonitor/SoloDeviceDialog.xaml.cs
// 层级: UI 层 — MES 监控页
// 作用: 「添加 / 编辑离散设备」弹窗的外壳：打开、按钮、错误提示。业务在 SoloEditorViewModel。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Input;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.UI.Wpf.Views.Pages.MesMonitor {

    /// <summary>「添加 / 编辑离散设备」弹窗。</summary>
    public partial class SoloDeviceDialog : Window {

        /// <summary>弹窗 ViewModel。</summary>
        private readonly SoloEditorViewModel _vm;

        /// <summary>构造。外部请用 <see cref="Edit"/>。</summary>
        /// <param name="vm">已 Begin 过的编辑器。</param>
        private SoloDeviceDialog (SoloEditorViewModel vm) {
            _vm = vm;
            InitializeComponent();
            DataContext = _vm;

            btnOk.Content = _vm.IsEditing ? "保存" : "添加";

            // 新增时把焦点给设备下拉：那是第一件要做的事
            Loaded += (_, __) => {
                if (_vm.CanChangeDevice) cmbDevice.Focus();
                else btnCancel.Focus();
            };

            // 无边框窗口，按住空白处拖动
            MouseLeftButtonDown += (_, e) => {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };
        }

        /// <summary>
        /// 打开弹窗。
        /// </summary>
        /// <param name="owner">所属窗口；为 null 时居中于屏幕。</param>
        /// <param name="vm">编辑器（单例也可，每次 Begin 会重置状态）。</param>
        /// <param name="lineId">产线 Id。</param>
        /// <param name="routeId">要编辑的设备 RouteId；null 表示新增。</param>
        /// <returns>保存或移除了为 true；取消为 false。</returns>
        public static bool Edit (Window owner, SoloEditorViewModel vm, string lineId, string routeId) {
            vm.Begin(lineId, routeId);

            SoloDeviceDialog dlg = new SoloDeviceDialog(vm);
            if (owner != null && owner.IsLoaded) dlg.Owner = owner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            return dlg.ShowDialog() == true;
        }

        /// <summary>添加 / 保存。</summary>
        private void Ok_Click (object sender, RoutedEventArgs e) => Finish(_vm.Save());

        /// <summary>移出本线：先问一句——移出后卡片上配的四个字段也就没了。</summary>
        private void Remove_Click (object sender, RoutedEventArgs e) {
            MessageBoxResult ok = MessageBox.Show(this,
                "把这台设备移出本线？\n\n设备本身、它的变量与轮询都不受影响，只是 MES 页上不再显示这张卡。",
                "移除离散设备", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);

            if (ok == MessageBoxResult.OK) Finish(_vm.Remove());
        }

        /// <summary>取消。</summary>
        private void Cancel_Click (object sender, RoutedEventArgs e) => DialogResult = false;

        /// <summary>成功就关；失败把原因写在弹窗里，不关——人还要看着它改。</summary>
        /// <param name="error">null 表示成功。</param>
        private void Finish (string error) {
            if (error == null) {
                DialogResult = true;
                return;
            }

            txtError.Text = error;
            txtError.Visibility = Visibility.Visible;
        }
    }
}
