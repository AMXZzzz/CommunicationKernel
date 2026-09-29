#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/RemoveDeviceDialog.xaml.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 删除设备的确认框；返回是否确认，以及是否连带删除变量。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Input;

namespace CommunicationKernel.UI.Wpf.Views.Controls {

    /// <summary>删除设备前的确认框。</summary>
    public partial class RemoveDeviceDialog : Window {

        /// <summary>构造。外部请用 <see cref="Ask"/>。</summary>
        private RemoveDeviceDialog () {
            InitializeComponent();

            // 默认焦点给「取消」：回车不该直接删掉一台设备
            Loaded += (_, __) => btnCancel.Focus();

            // 无边框窗口，按住任意空白处拖动
            MouseLeftButtonDown += (_, e) => {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };
        }

        /// <summary>
        /// 问一句要不要删。
        /// </summary>
        /// <param name="owner">所属窗口；为 null 时居中于屏幕。</param>
        /// <param name="name">设备名，放在标题里。</param>
        /// <param name="routeId">设备 RouteId。</param>
        /// <param name="onEngine">引擎上是否已有这条路由（已连接过）。</param>
        /// <param name="variableCount">名下变量条数。</param>
        /// <param name="alsoVariables">确认时：是否连带删除变量。</param>
        /// <returns>确认删除为 true。</returns>
        public static bool Ask (Window owner, string name, string routeId, bool onEngine,
                                int variableCount, out bool alsoVariables) {
            RemoveDeviceDialog dlg = new RemoveDeviceDialog();
            if (owner != null && owner.IsLoaded) dlg.Owner = owner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dlg.frame.Title = string.IsNullOrWhiteSpace(name) ? "删除设备" : "删除设备「" + name + "」";
            dlg.runRoute.Text = routeId ?? string.Empty;
            dlg.runWhat.Text = onEngine
                ? " 的本地配置，并从引擎注销该路由。"
                : " 的本地配置。";

            if (variableCount > 0) {
                dlg.pnlVars.Visibility = Visibility.Visible;
                dlg.runVarCount.Text = variableCount.ToString();
                dlg.UpdateVarsHint();
            }

            bool ok = dlg.ShowDialog() == true;
            alsoVariables = ok && variableCount > 0 && dlg.chkVars.IsChecked == true;
            return ok;
        }

        /// <summary>勾选变化时换说明句。</summary>
        private void Vars_Changed (object sender, RoutedEventArgs e) => UpdateVarsHint();

        /// <summary>按勾选状态写出两种后果。</summary>
        private void UpdateVarsHint () {
            if (txtVarsHint == null) return;

            txtVarsHint.Text = chkVars.IsChecked == true
                ? "变量会一并删除。地址是逐条填的，删掉无法恢复。"
                : "变量会保留，但届时挂在一条已不存在的路由下——变量页会把它列成一个残留设备。";
        }

        /// <summary>确认。</summary>
        private void Ok_Click (object sender, RoutedEventArgs e) => DialogResult = true;

        /// <summary>取消（含右上角 ×）。</summary>
        private void Cancel_Click (object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
