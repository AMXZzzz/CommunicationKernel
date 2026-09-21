#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Line/LineConfigPage.xaml.cs
// 层级: UI 层 — 产线配置页 code-behind
// 作用: 接受 LineConfigViewModel 注入，设置 DataContext；
//       把界面上的编辑动作转成 ViewModel 的一次 Touch()，并承担两处确认弹窗。
// 调用链:
//   App.xaml.cs → DI → LineConfigPage(LineConfigViewModel)
//     → DataContext = vm
//       → XAML 双向绑定直接写回 LineInfo / StationInfo / PointRef
//         → Edit_Committed / Edit_Changed → vm.Touch() → 摘要与卡片重算
//
// 为什么编辑要额外回调一次：
//   LineInfo 这一族是序列化模型，不实现 INotifyPropertyChanged。
//   双向绑定能把值写回去，但「5 工站 · 2 处未选择」这类派生文本不会自己更新。
//   详见 LineConfigViewModel 头部的「关于绑定」。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Tools;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Line {

    /// <summary>
    /// 产线配置页 code-behind。
    /// </summary>
    /// <remarks>
    /// 这里<b>不放业务规则</b>：能不能加这个工站、换了变量之后比较方式还成不成立，
    /// 全在 ViewModel 里。本文件只做三件事——设 DataContext、把编辑动作回传、
    /// 两处删除前问一句。
    /// </remarks>
    public partial class LineConfigPage : Page {

        // ---------------------------------------------------------------------
        // 私有字段
        // ---------------------------------------------------------------------

        /// <summary>页面 ViewModel。</summary>
        private readonly LineConfigViewModel _vm;

        // ---------------------------------------------------------------------
        // 构造函数
        // ---------------------------------------------------------------------

        /// <param name="viewModel">由 DI 注入的产线配置 ViewModel。</param>
        public LineConfigPage (LineConfigViewModel viewModel) {
            // 保存 ViewModel 引用
            _vm = viewModel ?? throw new System.ArgumentNullException(nameof(viewModel));

            // 初始化 XAML 视觉树
            InitializeComponent();

            // 挂上 DataContext，驱动全部绑定
            DataContext = _vm;
        }

        // ---------------------------------------------------------------------
        // 编辑回传
        // ---------------------------------------------------------------------

        /// <summary>
        /// 某个输入框失焦，或某个勾选被点了：把这次编辑记成一次修改。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 挂在 LostFocus 而不是 TextChanged 上是有意的。
        /// TextChanged 每敲一个字就触发一次，而 Touch() 会重建工站卡片——
        /// 卡片本身不接受键盘输入，重建无妨，但每个字都跑一遍全线重算属于白费。
        /// 更要紧的是绑定本身：这些 TextBox 用的是 UpdateSourceTrigger=LostFocus，
        /// 在 TextChanged 时刻值还没写回模型，这时重算读到的是旧值。
        /// </remarks>
        private void Edit_Committed (object sender, RoutedEventArgs e) {
            _vm.Touch();
        }

        /// <summary>
        /// 某个下拉换了选项。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 下拉没有「提交」这一说，选中即生效，因此直接回传。
        /// <para>
        /// 这里要挡掉冒泡：ComboBox 内部的 Selector.SelectionChanged 会一路冒到
        /// 外层控件上，而本页的产线列表也是个 Selector——不挡的话，
        /// 换一条产线会被当成一次「配置被改了」，页面立刻变成有未保存修改。
        /// </para>
        /// </remarks>
        private void Edit_Changed (object sender, SelectionChangedEventArgs e) {
            e.Handled = true;

            // 一行刚建出来时，下拉框按绑定选中初值也会触发一次——那不是人改的。
            // 不挡的话一打开页面就显示「有未保存的修改」，见 SelectorEdits
            if (!SelectorEdits.IsUserChange(sender)) return;

            _vm.Touch();
        }

        /// <summary>
        /// 线主控换了。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 与普通编辑不同，换线主控要<b>重建</b>变量下拉与产线级报警项——
        /// 它们过滤的是旧那台设备的变量。不重建的话，下拉里列的还是上一台
        /// 设备的点位，选下去就是往另一台 PLC 上写，而界面看不出异常。
        /// </remarks>
        private void Controller_Changed (object sender, SelectionChangedEventArgs e) {
            e.Handled = true;

            // 下拉按绑定选中初值时也会触发一次，那不是人换的，见 SelectorEdits
            if (!SelectorEdits.IsUserChange(sender)) return;

            _vm.ChangeController();
        }

        // ---------------------------------------------------------------------
        // 确认弹窗
        // ---------------------------------------------------------------------

        /// <summary>
        /// 删除产线前问一句。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 一条线是现场一个工站一个点位配出来的，配一条要十几分钟，
        /// 而这个按钮就在「复制产线」旁边。没有撤销，所以必须拦一道。
        /// </remarks>
        private void RemoveLine_Click (object sender, RoutedEventArgs e) {
            if (_vm.SelectedLine == null) return;

            string name = _vm.SelectedLine.Name.Length > 0
                ? _vm.SelectedLine.Name
                : _vm.SelectedLine.Id;

            MessageBoxResult r = MessageBox.Show(
                "删除产线「" + name + "」？\n\n"
                    + "这条线上 " + _vm.SelectedLine.Stations.Count + " 个工站的点位、状态映射、"
                    + "报警规则与参数指定会一并删除，且无法撤销。\n\n"
                    + "设备本身不受影响，仍留在设备管理里。",
                "删除产线",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);

            if (r != MessageBoxResult.OK) return;

            _vm.RemoveLineCommand.Execute(null);
        }

        /// <summary>
        /// 移除工站前问一句。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 比删产线轻，但同样没有撤销：这一站的四个点位是一条条选出来的。
        /// </remarks>
        private void RemoveStation_Click (object sender, RoutedEventArgs e) {
            if (_vm.SelectedStation == null) return;

            MessageBoxResult r = MessageBox.Show(
                "把第 " + (_vm.SelectedStationIndex + 1) + " 站移出这条产线？\n\n"
                    + "该站的四个点位、报警规则与参数指定会一并删除。\n"
                    + "设备本身不受影响，仍留在设备管理里，之后可以重新加回来。",
                "移除工站",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);

            if (r != MessageBoxResult.OK) return;

            _vm.RemoveStationCommand.Execute(null);
        }

        /// <summary>
        /// 重新载入前问一句。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 没有未保存修改时直接载入，不打扰。有修改时才拦——
        /// 这个按钮紧挨着「保存」，点错一次就是刚配完的十几分钟全没。
        /// </remarks>
        private void Reload_Click (object sender, RoutedEventArgs e) {
            if (_vm.Dirty) {
                MessageBoxResult r = MessageBox.Show(
                    "放弃尚未保存的修改，从磁盘重新读取？",
                    "重新载入",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning);

                if (r != MessageBoxResult.OK) return;
            }

            _vm.ReloadCommand.Execute(null);
        }
    }
}
