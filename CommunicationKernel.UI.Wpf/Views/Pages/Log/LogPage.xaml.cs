#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Log/LogPage.xaml.cs
// 层级: UI 层 — 通讯日志页 code-behind
// 作用: 把 LogPageViewModel 挂到列表上，负责三件 ViewModel 做不了的事：
//         1) 自动滚动 —— 要碰 ListBox，只能在视图里做；
//         2) 导出文本 / 复制 —— 要弹保存框、碰剪贴板；
//         3) 级别分段 —— 五个 RadioButton 与 FilterLevel 字符串之间的对应。
//       新条目由 LogPageViewModel 通过 IAppLogger.EntryAdded 追加，本页不经手。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Controls;
using Microsoft.Win32;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Log {

    /// <summary>通讯日志页 code-behind。</summary>
    public partial class LogPage : Page {

        // -------------------------------------------------------------------------
        // 私有字段
        // -------------------------------------------------------------------------

        /// <summary>日志页 ViewModel（单例，页面每次导航新建）。</summary>
        private readonly LogPageViewModel _vm;

        // -------------------------------------------------------------------------
        // 构造函数
        // -------------------------------------------------------------------------

        /// <param name="viewModel">从 DI 容器注入的 LogPageViewModel。</param>
        public LogPage(LogPageViewModel viewModel) {
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            InitializeComponent();
            DataContext = _vm;

            listLog.ItemsSource = _vm.FilteredEntries;

            // ViewModel 是单例、页面不是：离开再回来，上次选的级别要还在。
            // 所以不在 XAML 里写死「ALL 选中」，而是照 ViewModel 当前值勾上对应那格
            foreach (object child in levelSeg.Children) {
                if (child is RadioButton rb && (rb.Tag as string) == _vm.FilterLevel)
                    rb.IsChecked = true;
            }

            // 订阅放在 Loaded / Unloaded 成对做：只在构造里订阅、Unloaded 里退订的话，
            // 同一个页面实例被 Frame 重新挂上时就再也收不到了
            Loaded += (_, __) => {
                _vm.FilteredEntries.CollectionChanged -= OnEntriesChanged;
                _vm.FilteredEntries.CollectionChanged += OnEntriesChanged;
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm.PropertyChanged += OnVmPropertyChanged;
                ScrollToEnd();
            };
            Unloaded += (_, __) => {
                _vm.FilteredEntries.CollectionChanged -= OnEntriesChanged;
                _vm.PropertyChanged -= OnVmPropertyChanged;
            };
        }

        // -------------------------------------------------------------------------
        // 滚动
        // -------------------------------------------------------------------------

        /// <summary>显示列表变化：开着自动滚动且没暂停，就滚到最新一条。</summary>
        /// <param name="sender">显示列表。</param>
        /// <param name="e">变化参数。</param>
        private void OnEntriesChanged(object sender, NotifyCollectionChangedEventArgs e) {
            // Reset（重筛）之后的 Add 会成批到来，只在 Add 时滚，一批只排一次也够用
            if (e.Action != NotifyCollectionChangedAction.Add)
                return;

            Dispatcher.BeginInvoke(new Action(ScrollToEnd));
        }

        /// <summary>刚把「自动滚动」打开：立刻跟到底，而不是等下一条日志来了才动。</summary>
        /// <param name="sender">ViewModel。</param>
        /// <param name="e">变化的属性。</param>
        private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(LogPageViewModel.AutoScroll))
                ScrollToEnd();
        }

        /// <summary>滚到最后一行；自动滚动关着或暂停中则不动。</summary>
        private void ScrollToEnd() {
            // 人关掉自动滚动，多半是正在往上翻着看某一条——此时再把他拽到底，比不滚还糟
            if (!_vm.AutoScroll || _vm.Paused)
                return;

            int n = _vm.FilteredEntries.Count;
            if (n > 0)
                listLog.ScrollIntoView(_vm.FilteredEntries[n - 1]);
        }

        // -------------------------------------------------------------------------
        // 筛选
        // -------------------------------------------------------------------------

        /// <summary>级别分段：选中哪格，就按那格的 Tag 筛。</summary>
        /// <param name="sender">被选中的 RadioButton。</param>
        /// <param name="e">事件参数。</param>
        private void Level_Checked(object sender, RoutedEventArgs e) {
            // InitializeComponent 期间 DataContext 尚未就绪也无妨：_vm 在它之前就赋好了
            if (sender is RadioButton rb && rb.Tag is string level)
                _vm.FilterLevel = level;
        }

        // -------------------------------------------------------------------------
        // 工具条
        // -------------------------------------------------------------------------

        /// <summary>导出文本：把当前显示的条目存成 .log 文本文件。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Export_Click(object sender, RoutedEventArgs e) {
            string text = _vm.ExportText();
            if (text.Length == 0) {
                AppDialog.Info(Window.GetWindow(this), "导出文本", "当前筛选下没有可导出的日志。");
                return;
            }

            SaveFileDialog dlg = new SaveFileDialog {
                Title = "导出通讯日志",
                Filter = "日志文本 (*.log)|*.log|文本文件 (*.txt)|*.txt",
                FileName = "ck-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log",
            };

            if (dlg.ShowDialog() != true) return;

            try {
                // 带 BOM：记事本以外的老工具（和部分现场电脑上的编辑器）没 BOM 会把中文认成乱码
                File.WriteAllText(dlg.FileName, text, new UTF8Encoding(true));
            } catch (Exception ex) {
                // 写不进去的原因人能处理（盘满、只读、没权限），原样说出来
                AppDialog.Error(Window.GetWindow(this), "导出文本", "导出失败。", ex.Message);
            }
        }

        /// <summary>复制：把当前显示的条目放进剪贴板。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Copy_Click(object sender, RoutedEventArgs e) {
            string text = _vm.ExportText();
            if (text.Length == 0) return;

            if (!TryCopyToClipboard(text, out string error))
                AppDialog.Warn(Window.GetWindow(this), "复制",
                    "剪贴板一直被其他程序占用（试了 " + ClipboardRetries + " 次）。"
                        + "关掉剪贴板管理器 / 远程桌面客户端，或稍等一下再点一次。",
                    error);
        }

        /// <summary>剪贴板重试次数。</summary>
        private const int ClipboardRetries = 10;

        /// <summary>
        /// 把文本放进剪贴板，占用时重试几次。
        /// </summary>
        /// <param name="text">要复制的文本。</param>
        /// <param name="error">失败原因；成功时为 null。</param>
        /// <returns>是否成功。</returns>
        /// <remarks>
        /// 剪贴板是全局独占资源：剪贴板管理器、输入法、远程桌面客户端随时可能
        /// 正好占着它，第一次 OpenClipboard 失败是常态而不是故障。
        /// 此前一次不成就弹框让人「稍后再试」，人的观感就是复制功能坏了。
        /// <para>
        /// 10 次 × 60ms，最坏 0.6 秒，短到人察觉不到；WPF 的 Clipboard 没有
        /// WinForms 那个带重试的重载，只能自己转。
        /// </para>
        /// </remarks>
        private static bool TryCopyToClipboard(string text, out string error) {
            error = null;

            for (int i = 0; i < ClipboardRetries; i++) {
                try {
                    Clipboard.SetDataObject(text, true);
                    return true;
                } catch (COMException ex) {
                    error = ex.Message;
                    System.Threading.Thread.Sleep(60);
                }
            }

            return false;
        }

        /// <summary>清空：先确认，再调用 ViewModel 的 ClearCommand。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnClear_Click(object sender, RoutedEventArgs e) {
            if (_vm.AllCount == 0) return;

            // 清空连带日志器里的缓冲一起清，删了就找不回来——问一句
            if (!AppDialog.Confirm(Window.GetWindow(this), "清空日志",
                    "清空全部 " + _vm.AllCount + " 条日志？此操作不可撤销。",
                    okText: "清空", danger: true)) return;

            if (_vm.ClearCommand?.CanExecute(null) == true)
                _vm.ClearCommand.Execute(null);
        }
    }
}
