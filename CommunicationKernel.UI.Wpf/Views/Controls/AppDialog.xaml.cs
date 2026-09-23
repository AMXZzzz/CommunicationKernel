#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/AppDialog.xaml.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 通用提示 / 确认框的逻辑与静态入口，替代 System.Windows.MessageBox。
//
// 用法（都在 UI 线程上调用，都是模态）:
//     AppDialog.Info(owner, "导出文本", "已导出 128 条。");
//     AppDialog.Error(owner, "导出失败", "写文件时出错。", ex.Message);
//     if (AppDialog.Confirm(owner, "清空日志", "清空后不可恢复。", okText: "清空", danger: true)) …
//     switch (AppDialog.Choose(owner, "导入模板", "同名模板已存在。", "替换", "合并")) …
//
// owner 允许为 null（居中于屏幕），但能给就给：给了才会压在主窗口正中，
// 也才会随主窗口一起最小化。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CommunicationKernel.UI.Wpf.Views.Controls {

    /// <summary>三选一弹框的结果。</summary>
    public enum AppDialogChoice {

        /// <summary>选了第一个动作（主按钮）。</summary>
        Yes,

        /// <summary>选了第二个动作。</summary>
        No,

        /// <summary>取消，或直接关掉了窗口。</summary>
        Cancel
    }

    /// <summary>提示框的性质，决定标题左侧色带的颜色。</summary>
    public enum AppDialogKind {

        /// <summary>一般信息。</summary>
        Info,

        /// <summary>警告：能继续，但要留意。</summary>
        Warning,

        /// <summary>出错了。</summary>
        Error
    }

    /// <summary>通用提示 / 确认框。</summary>
    public partial class AppDialog : Window {

        /// <summary>三选一时的结果；单按钮与确认框不看它。</summary>
        private AppDialogChoice _choice = AppDialogChoice.Cancel;

        /// <summary>构造。外部请用静态方法。</summary>
        private AppDialog () {
            InitializeComponent();

            // 无边框窗口，按住空白处拖动
            MouseLeftButtonDown += (_, e) => {
                if (e.ButtonState == MouseButtonState.Pressed) DragMove();
            };
        }

        // ============================================================================
        // 静态入口
        // ============================================================================

        /// <summary>一句提示，只有「确定」。</summary>
        /// <param name="owner">所属窗口，可为 null。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">可选的细节（异常信息、路径），等宽显示。</param>
        public static void Info (Window owner, string title, string message, string detail = null)
            => Show(owner, AppDialogKind.Info, title, message, detail);

        /// <summary>一句警告，只有「确定」。</summary>
        /// <param name="owner">所属窗口，可为 null。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">可选的细节。</param>
        public static void Warn (Window owner, string title, string message, string detail = null)
            => Show(owner, AppDialogKind.Warning, title, message, detail);

        /// <summary>一句错误，只有「确定」。</summary>
        /// <param name="owner">所属窗口，可为 null。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">可选的细节。</param>
        public static void Error (Window owner, string title, string message, string detail = null)
            => Show(owner, AppDialogKind.Error, title, message, detail);

        /// <summary>
        /// 问一句「要不要」。
        /// </summary>
        /// <param name="owner">所属窗口，可为 null。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">可选的细节。</param>
        /// <param name="okText">主按钮文字。写清楚要发生什么，别用「确定」。</param>
        /// <param name="danger">主按钮是不是危险动作（删除 / 清空），是则红色。</param>
        /// <returns>点了主按钮为 true。</returns>
        /// <remarks>
        /// 焦点默认给「取消」：这类框按下去多半是不可逆的，连敲两下回车不该把事做了。
        /// </remarks>
        public static bool Confirm (Window owner, string title, string message,
                                    string detail = null, string okText = "确定", bool danger = false) {
            AppDialog dlg = Create(owner, danger ? AppDialogKind.Warning : AppDialogKind.Info,
                                   title, message, detail);

            dlg.btnOk.Content = okText;
            if (danger) dlg.btnOk.Style = (Style)dlg.FindResource("SF.Style.DangerButton");

            dlg.btnCancel.Visibility = Visibility.Visible;
            dlg.Loaded += (_, __) => dlg.btnCancel.Focus();

            return dlg.ShowDialog() == true;
        }

        /// <summary>
        /// 三选一：两个具体动作 + 取消。
        /// </summary>
        /// <param name="owner">所属窗口，可为 null。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="yesText">第一个动作（主按钮）。</param>
        /// <param name="noText">第二个动作。</param>
        /// <param name="detail">可选的细节。</param>
        /// <returns>选了哪个；关窗口等同取消。</returns>
        public static AppDialogChoice Choose (Window owner, string title, string message,
                                              string yesText, string noText, string detail = null) {
            AppDialog dlg = Create(owner, AppDialogKind.Info, title, message, detail);

            dlg.btnOk.Content = yesText;
            dlg.btnNo.Content = noText;
            dlg.btnNo.Visibility = Visibility.Visible;
            dlg.btnCancel.Visibility = Visibility.Visible;
            dlg.Loaded += (_, __) => dlg.btnCancel.Focus();

            dlg.ShowDialog();
            return dlg._choice;
        }

        // ============================================================================
        // 内部
        // ============================================================================

        /// <summary>只有「确定」的那几种。</summary>
        /// <param name="owner">所属窗口。</param>
        /// <param name="kind">性质。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">细节。</param>
        private static void Show (Window owner, AppDialogKind kind,
                                  string title, string message, string detail) {
            AppDialog dlg = Create(owner, kind, title, message, detail);
            dlg.Loaded += (_, __) => dlg.btnOk.Focus();
            dlg.ShowDialog();
        }

        /// <summary>建窗口并填内容，不显示。</summary>
        /// <param name="owner">所属窗口；已加载时才挂上去（否则 WPF 会抛）。</param>
        /// <param name="kind">性质。</param>
        /// <param name="title">标题。</param>
        /// <param name="message">正文。</param>
        /// <param name="detail">细节。</param>
        /// <returns>填好内容的窗口。</returns>
        private static AppDialog Create (Window owner, AppDialogKind kind,
                                         string title, string message, string detail) {
            AppDialog dlg = new AppDialog();

            if (owner != null && owner.IsLoaded) dlg.Owner = owner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dlg.txtTitle.Text = string.IsNullOrWhiteSpace(title) ? "提示" : title;
            dlg.txtMessage.Text = message ?? "";

            if (!string.IsNullOrWhiteSpace(detail)) {
                dlg.txtDetail.Text = detail;
                dlg.detailBox.Visibility = Visibility.Visible;
            }

            dlg.kindBar.Background = dlg.KindBrush(kind);
            return dlg;
        }

        /// <summary>性质对应的色带画刷；主题里缺资源时回落到强调色。</summary>
        /// <param name="kind">性质。</param>
        /// <returns>画刷。</returns>
        private Brush KindBrush (AppDialogKind kind) {
            string key = kind switch {
                AppDialogKind.Warning => "SF.Brush.Status.Warning",
                AppDialogKind.Error   => "SF.Brush.Status.Error",
                _                     => "SF.Brush.Accent.Default"
            };

            try {
                return (Brush)FindResource(key);
            } catch {
                return (Brush)FindResource("SF.Brush.Accent.Default");
            }
        }

        /// <summary>主按钮。</summary>
        private void Ok_Click (object sender, RoutedEventArgs e) {
            _choice = AppDialogChoice.Yes;
            DialogResult = true;
        }

        /// <summary>第二个动作。</summary>
        private void No_Click (object sender, RoutedEventArgs e) {
            _choice = AppDialogChoice.No;
            DialogResult = false;
        }

        /// <summary>取消。</summary>
        private void Cancel_Click (object sender, RoutedEventArgs e) {
            _choice = AppDialogChoice.Cancel;
            DialogResult = false;
        }
    }
}
