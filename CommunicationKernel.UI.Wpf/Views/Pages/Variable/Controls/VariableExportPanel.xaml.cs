#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Variable/Controls/VariableExportPanel.xaml.cs
// 层级: UI 层 — WPF Views
// 作用: 导出变量弹层（一期仅 JSON）：选范围、勾字段、弹保存框、写文件；成功路径通过事件交给页面展示。
//       JSON 怎么写（字段、转义）在 VariableExchange，这里只把勾选框换成字段集合。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services;
using Microsoft.Win32;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Variable.Controls {
    /// <summary>
    /// 导出变量弹层（一期仅 JSON）。
    /// 成功后通过 <see cref="ExportSucceeded"/> 通知页面弹主题成功框
    /// 服务由页面注入 <see cref="VariableService"/>
    /// </summary>
    public partial class VariableExportPanel : UserControl {
        /// <summary>由页面注入。</summary>
        public IVariableService VariableService { get; set; }

        /// <summary>请求关闭本面板。</summary>
        public event Action CloseRequested;

        /// <summary>导出成功：(完整路径, 条数)。</summary>
        public event Action<string, int> ExportSucceeded;

        /// <summary>需页面用主题框提示：(标题, 正文)。</summary>
        public event Action<string, string> InfoRequested;

        /// <summary>当前选中的设备 Id，「当前设备」范围据此过滤。</summary>
        private string _deviceId;

        /// <summary>导出范围：true = 仅当前设备，false = 全部设备。</summary>
        private bool _scopeCurrent = true;

        /// <summary>构造：加载 XAML 并同步范围/格式按钮高亮。</summary>
        public VariableExportPanel () {
            // 解析 XAML 并同步范围/格式按钮高亮
            InitializeComponent();
            // 默认「当前设备」+ JSON 高亮，与 Prepare 的初始状态一致
            UpdateScopeButtons();
            UpdateFormatButtons();
        }

        // ============================================================================
        // 打开 / 范围
        // ============================================================================

        /// <summary>打开前注入当前设备信息。</summary>
        /// <param name="deviceId">当前设备 Id。</param>
        /// <param name="deviceTitle">当前设备显示名，用于提示条与默认文件名。</param>
        /// <param name="variableCount">该设备下的变量数，仅用于提示条。</param>
        public void Prepare (string deviceId, string deviceTitle, int variableCount) {
            // 记住当前设备，默认范围切回「当前设备」
            _deviceId = deviceId;
            _scopeCurrent = true;
            UpdateScopeButtons();

            // 提示条展示设备名和变量数，未选设备时留空
            txtScopeHint.Text = string.IsNullOrEmpty(deviceTitle)
                ? ""
                : ("当前设备：" + deviceTitle + " · " + variableCount + " 个变量");

            // 默认文件名：设备名_变量_日期；非法字符先替换，避免保存对话框报错
            string safe = SanitizeFileName(
                string.IsNullOrEmpty(deviceTitle) ? "变量" : deviceTitle.Split('·')[0].Trim());
            txtFileName.Text = safe + "_变量_" + DateTime.Now.ToString("yyyyMMdd");
        }

        /// <summary>导出范围切换，目标范围由按钮 Tag 携带。</summary>
        /// <param name="sender">事件源，Tag 为 <c>All</c> 表示全部设备，其余表示当前设备。</param>
        /// <param name="e">事件参数。</param>
        private void BtnScope_Click (object sender, RoutedEventArgs e) {
            // Tag=All 导出全部设备，否则只导当前设备
            string tag = (sender as FrameworkElement)?.Tag as string;
            _scopeCurrent = tag != "All";
            UpdateScopeButtons();
        }

        /// <summary>格式切换。一期只有 JSON，点了也只是刷新高亮。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnFormat_Click (object sender, RoutedEventArgs e) =>
            UpdateFormatButtons();

        /// <summary>把两个范围按钮刷成当前选择的样式。</summary>
        private void UpdateScopeButtons () {
            // 选中项用 Primary，未选中用 Dark，和变量页其它切换按钮一致
            Style dark = TryFindResource("SF.Style.DarkButton") as Style;
            Style primary = TryFindResource("SF.Style.PrimaryButton") as Style;
            btnScopeCurrent.Style = _scopeCurrent ? primary : dark;
            btnScopeAll.Style = !_scopeCurrent ? primary : dark;
        }

        /// <summary>刷新格式按钮高亮。一期恒为 JSON。</summary>
        private void UpdateFormatButtons () {
            // 一期仅 JSON，始终高亮 JSON 按钮
            Style primary = TryFindResource("SF.Style.PrimaryButton") as Style;
            if (btnFmtJson != null)
                btnFmtJson.Style = primary;
        }

        /// <summary>「关闭」按钮：交给页面收起导出弹层，不写文件。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnClose_Click (object sender, RoutedEventArgs e) =>
            CloseRequested?.Invoke();

        // ============================================================================
        // 导出
        // ============================================================================

        /// <summary>
        /// 「导出」按钮：按范围取变量、弹保存框、写文件。
        /// </summary>
        /// <remarks>
        /// 成功后<b>先关弹层再报成功</b>：顺序反过来的话，成功框会被弹层遮住一部分，
        /// 而成功框里带「打开目录」，点不到就等于没有。
        /// 失败则保持弹层打开，方便改个文件名直接重试。
        /// </remarks>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void BtnExport_Click (object sender, RoutedEventArgs e) {
            // 服务未注入时无法取变量列表
            if (VariableService == null)
                return;

            // 当前设备模式必须已选设备
            if (_scopeCurrent && string.IsNullOrEmpty(_deviceId)) {
                InfoRequested?.Invoke("提示", "请先选择设备");
                return;
            }

            IReadOnlyList<VariableItem> list = VariableExchange.Select(
                VariableService.Variables, _scopeCurrent ? _deviceId : null);
            // 范围内没有变量时不弹出保存框
            if (list.Count == 0) {
                InfoRequested?.Invoke("提示", "没有可导出的变量");
                return;
            }

            string name = (txtFileName.Text ?? "").Trim();
            // 文件名为空时给默认名，并强制 .json 后缀
            if (string.IsNullOrEmpty(name))
                name = "variables_export";
            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                name += ".json";

            var dlg = new SaveFileDialog
            {
                Filter = "JSON (*.json)|*.json",
                FileName = name,
                AddExtension = true,
                DefaultExt = ".json"
            };

            // 以主窗口为 owner，防止对话框落到主窗口后面
            Window owner = Window.GetWindow(this);
            bool? ok = owner != null
                ? dlg.ShowDialog(owner)
                : dlg.ShowDialog();

            // 取消保存则保持弹层打开
            if (ok != true)
                return;

            try {
                // 写出无 BOM 的 UTF-8 JSON
                string json = VariableExchange.ToJson(list, SelectedFields());
                File.WriteAllText(dlg.FileName, json, new UTF8Encoding(false));
                // 先关弹层，再让页面弹成功框（含「打开目录」）
                CloseRequested?.Invoke();
                ExportSucceeded?.Invoke(dlg.FileName, list.Count);
            } catch (Exception ex) {
                // 磁盘权限/占用等失败走主题提示，不关弹层方便重试
                InfoRequested?.Invoke("导出失败", ex.Message);
            }
        }

        /// <summary>勾选框 → 要写的字段。写法与转义规则在 <see cref="VariableExchange.ToJson"/>。</summary>
        /// <returns>字段集合；设备 Id 不在其中，总是写。</returns>
        private VariableExportFields SelectedFields () {
            VariableExportFields f = VariableExportFields.None;
            if (chkName.IsChecked == true) f |= VariableExportFields.Name;
            if (chkAddress.IsChecked == true) f |= VariableExportFields.Address;
            if (chkType.IsChecked == true) f |= VariableExportFields.Type;
            if (chkAccess.IsChecked == true) f |= VariableExportFields.Access;
            if (chkUnit.IsChecked == true) f |= VariableExportFields.Unit;
            if (chkCategory.IsChecked == true) f |= VariableExportFields.Category;
            if (chkDesc.IsChecked == true) f |= VariableExportFields.Description;
            if (chkPolling.IsChecked == true) f |= VariableExportFields.Polling;
            return f;
        }

        /// <summary>把设备名清洗成合法文件名。</summary>
        /// <param name="name">原始名称。设备名常含 <c>·</c>、<c>/</c>、<c>:</c> 等。</param>
        /// <returns>非法字符替换为下划线后的名称；清洗后为空时返回 <c>"export"</c>。</returns>
        private static string SanitizeFileName (string name) {
            // 设备名可能含 · / : 等，替换成下划线以免保存失败
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "export" : name.Trim();
        }
    }
}
