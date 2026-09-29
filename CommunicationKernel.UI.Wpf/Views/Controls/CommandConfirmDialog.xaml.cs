#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/CommandConfirmDialog.xaml.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 把一份 CommandAsk 摆成确认框，返回操作员是否确认。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using CommunicationKernel.UI.Wpf.Services.Mes;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.UI.Wpf.Views.Controls {

    /// <summary>启动 / 复位下发前的确认框。</summary>
    public partial class CommandConfirmDialog : Window {

        /// <summary>构造：解析 XAML。</summary>
        private CommandConfirmDialog () {
            InitializeComponent();

            // 焦点落在「取消」上，理由见 Confirm 的说明
            Loaded += (_, __) => btnCancel.Focus();
        }

        /// <summary>
        /// 弹出确认框。
        /// </summary>
        /// <param name="owner">所属窗口；确认框居中压在它上面。</param>
        /// <param name="ask">要确认的内容。</param>
        /// <returns>操作员点了确认返回 true。</returns>
        /// <remarks>
        /// 默认焦点在<b>取消</b>上，回车不会直接下发。这个框按下去 PLC 真的会动，
        /// 连敲两下回车就把一条线启动了是不能接受的。
        /// </remarks>
        public static bool Confirm (Window owner, CommandAsk ask) {
            CommandConfirmDialog dlg = new CommandConfirmDialog { Owner = owner };
            dlg.Fill(ask);
            return dlg.ShowDialog() == true;
        }

        /// <summary>把内容摆进框里。</summary>
        /// <param name="ask">要确认的内容。</param>
        private void Fill (CommandAsk ask) {
            bool start = ask.Command == MesCommand.Start;

            // 启动绿、复位琥珀：颜色放在标题色条上，与其它弹窗表达性质的方式一致
            frame.Title = ask.Title;
            frame.Accent = (Brush)FindResource(start ? "SF.Brush.Status.Success" : "SF.Brush.Status.Warning");

            AddRow("对象", ask.Target, mono: false);
            AddRow("将执行", ask.Detail, mono: true);

            // 整线一次会让好几台设备同时动。只说「向 3 个工站下发」不够——
            // 现场要确认的是哪三台周围有没有人，数字回答不了这个问题
            if (!string.IsNullOrEmpty(ask.Stations))
                AddRow("涉及", ask.Stations, mono: false);

            warnings.ItemsSource = ask.Warnings;

            btnOk.Content = start ? "确认启动" : "确认复位";

            // 复位不是「推荐操作」，不该长得像主按钮。对齐 Web 的 .btn.danger-fill
            if (!start)
                btnOk.Style = (Style)FindResource("SF.Style.ResetButton");
        }

        /// <summary>加一行「键 / 值」。</summary>
        /// <param name="key">键。</param>
        /// <param name="value">值。</param>
        /// <param name="mono">值是否用等宽字。</param>
        private void AddRow (string key, string value, bool mono) {
            int r = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            TextBlock k = new TextBlock {
                Text = key,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 10),
                Foreground = (Brush)FindResource("SF.Brush.Text.Dim"),
            };
            Grid.SetRow(k, r);
            rows.Children.Add(k);

            TextBlock v = new TextBlock {
                Text = value,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 10),
                Foreground = (Brush)FindResource("SF.Brush.Text.Primary"),
            };
            if (mono) v.FontFamily = (FontFamily)FindResource("SF.Font.Mono");
            Grid.SetRow(v, r);
            Grid.SetColumn(v, 1);
            rows.Children.Add(v);
        }

        /// <summary>确认。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Ok_Click (object sender, RoutedEventArgs e) {
            DialogResult = true;
        }

        /// <summary>取消（含右上角 ×）。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Cancel_Click (object sender, RoutedEventArgs e) {
            DialogResult = false;
        }
    }
}
