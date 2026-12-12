#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Variable/Controls/VariableToolBar.xaml.cs
// 层级: UI 层 — WPF Views
// 作用: 变量配置页工具条。导出 / 导入只发事件，业务由页面处理；
//       右侧计数自己订阅变量表的变化。
// -----------------------------------------------------------------------------

using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Variable.Controls {

    /// <summary>变量配置页工具条。</summary>
    public partial class VariableToolBar : UserControl {

        /// <summary>变量表；由页面注入。为 null 时右侧计数不显示。</summary>
        private IVariableService _vars;

        /// <summary>「导入」被点击。</summary>
        public event Action ImportClicked;

        /// <summary>「导出」被点击。</summary>
        public event Action ExportClicked;

        /// <summary>构造：解析 XAML，构建视觉树。</summary>
        public VariableToolBar () {
            InitializeComponent();

            // 变量表是单例、本控件随页面反复建：订阅必须成对进出
            Loaded += (_, __) => {
                if (_vars == null) return;
                _vars.VariablesChanged -= OnVariablesChanged;
                _vars.VariablesChanged += OnVariablesChanged;
                UpdateCount();
            };
            Unloaded += (_, __) => {
                if (_vars != null) _vars.VariablesChanged -= OnVariablesChanged;
            };
        }

        /// <summary>
        /// 变量表。页面在构造时注入，与左栏设备列表拿的是同一个。
        /// </summary>
        public IVariableService VariableService {
            get => _vars;
            set {
                if (_vars != null) _vars.VariablesChanged -= OnVariablesChanged;
                _vars = value;
                if (_vars != null && IsLoaded) _vars.VariablesChanged += OnVariablesChanged;
                UpdateCount();
            }
        }

        // ============================================================================
        // 计数
        // ============================================================================

        /// <summary>变量表变了。可能在任意线程触发，切回界面线程再更新。</summary>
        private void OnVariablesChanged () => Dispatcher.BeginInvoke(new Action(UpdateCount));

        /// <summary>刷新右侧「N 个变量」与「M 个在轮询」。</summary>
        private void UpdateCount () {
            if (_vars == null) {
                txtCount.Text = string.Empty;
                return;
            }

            var all = _vars.Variables;
            int polling = all.Count(v => v != null && v.CanRead && v.IsPollingEnabled);

            txtCount.Text = all.Count + " 个变量";

            // 没有在轮询的就整块不显示：显示「0 个在轮询」加一颗灰点是噪声
            Visibility vis = polling > 0 ? Visibility.Visible : Visibility.Collapsed;
            pollDot.Visibility = vis;
            txtPolling.Visibility = vis;
            txtPolling.Text = polling + " 个在轮询";
        }

        // ============================================================================
        // 按钮 → 事件
        // ============================================================================

        /// <summary>「导入」按钮。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnImport_Click (object sender, RoutedEventArgs e) => ImportClicked?.Invoke();

        /// <summary>「导出 JSON」按钮。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnExport_Click (object sender, RoutedEventArgs e) => ExportClicked?.Invoke();
    }
}
