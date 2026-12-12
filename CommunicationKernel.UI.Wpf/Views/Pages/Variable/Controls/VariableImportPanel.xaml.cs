#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Variable/Controls/VariableImportPanel.xaml.cs
// 层级: UI 层 — 变量配置页 导入子面板 code-behind
// 作用: 导入变量弹层（JSON）：选文件、切范围、摆预检结果、执行导入。
//       解析、校验、去重、清空范围这些规则都在 VariableExchange，这里只调它。
//       服务由父页面注入（VariableService / DeviceList），
//       导入结果、清空确认、错误提示均通过事件回调委托给父页面展示。
// 调用链:
//   VariableConfigPage → importPanel.VariableService / DeviceList 注入
//   importPanel.Prepare(deviceId, deviceTitle) → 复位状态
//   用户点击 DropZone → PickFile → RunPreview → 显示预检结果
//   用户勾 / 取消「清空」、切范围 → RunPreview（清空与否会改变去重结果）
//   用户点击 BtnImport_Click → 有清空标志 → ConfirmClearRequested（页面弹 Warning）
//                           → 无清空标志 → ExecuteImport()
//   页面确认后调用 ExecuteImport() → VariableExchange.Apply → ImportSucceeded 事件
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.ViewModels;
using Microsoft.Win32;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Variable.Controls {

    /// <summary>
    /// 导入变量弹层（JSON 格式）。
    /// 清空确认 / 成功提示由页面通过事件用对话框展示。
    /// 服务由页面注入 <see cref="VariableService"/> / <see cref="DeviceList"/>。
    /// </summary>
    public partial class VariableImportPanel : UserControl {

        // -------------------------------------------------------------------------
        // 注入属性（由父页面赋值）
        // -------------------------------------------------------------------------

        /// <summary>变量管理服务，由 VariableConfigPage 在初始化后注入。</summary>
        public IVariableService VariableService { get; set; }

        /// <summary>设备列表，由 VariableConfigPage 在初始化后注入，供全局范围导入时校验 deviceId。</summary>
        public DeviceListModel DeviceList { get; set; }

        // -------------------------------------------------------------------------
        // 事件回调（委托给父页面处理 UI 层弹窗）
        // -------------------------------------------------------------------------

        /// <summary>请求关闭此面板（导入完成或点击关闭按钮时触发）。</summary>
        public event Action CloseRequested;

        /// <summary>
        /// 用户勾选了「清空已有变量」并点击导入时触发。
        /// 参数：(标题, 正文)；父页面弹出 Warning 对话框，用户确认后调用 <see cref="ExecuteImport"/>。
        /// </summary>
        public event Action<string, string> ConfirmClearRequested;

        /// <summary>导入成功时触发，参数为成功导入的条数。</summary>
        public event Action<int> ImportSucceeded;

        /// <summary>
        /// 需要弹出 Info / 错误消息时触发。
        /// 参数：(标题, 正文)。
        /// </summary>
        public event Action<string, string> InfoRequested;

        // -------------------------------------------------------------------------
        // 私有状态
        // -------------------------------------------------------------------------

        /// <summary>当前选中的目标设备 ID（当前设备模式使用）。</summary>
        private string _deviceId;

        /// <summary>true = 仅导入到当前设备；false = 按 JSON 中 deviceId 字段分配。</summary>
        private bool _scopeCurrent = true;

        /// <summary>已选文件的内容；未选或读失败时为 null。</summary>
        private string _json;

        /// <summary>最近一次预检的结果；未预检或条件不满足时为 null。</summary>
        private VariableImportPlan _plan;

        // -------------------------------------------------------------------------
        // 构造函数
        // -------------------------------------------------------------------------

        /// <summary>构造：加载 XAML 并把范围按钮刷成默认的「当前设备」。</summary>
        public VariableImportPanel() {
            InitializeComponent();
            // 初始化范围按钮样式（默认「当前设备」模式高亮）
            UpdateScopeButtons();
        }

        // -------------------------------------------------------------------------
        // 公开接口
        // -------------------------------------------------------------------------

        /// <summary>
        /// 复位面板状态，由父页面在弹出前调用。
        /// </summary>
        /// <param name="deviceId">当前选中设备的路由 ID，可为空（空则禁用「当前设备」模式）。</param>
        /// <param name="deviceTitle">当前设备显示名称，用于范围提示文字。</param>
        public void Prepare(string deviceId, string deviceTitle) {
            // 复位所有内部状态
            _deviceId = deviceId;
            _scopeCurrent = true;
            _json = null;
            _plan = null;

            // 复位 UI 控件
            UpdateScopeButtons();
            txtScopeHint.Text = string.IsNullOrEmpty(deviceTitle)
                ? ""
                : ("当前设备：" + deviceTitle);
            txtFileName.Text = "未选择文件";
            txtPreview.Text  = "请先选择 JSON 文件";
            txtPreview.Foreground =
                TryFindResource("SF.Brush.Text.Secondary") as System.Windows.Media.Brush;
            btnImport.IsEnabled = false;
            chkClear.IsChecked  = false;
        }

        /// <summary>
        /// 父页面确认清空后（或无需清空时）直接调用，执行实际的导入。
        /// </summary>
        /// <remarks>
        /// 按<b>此刻</b>的变量表重新预检一次再写：预览到点击之间，模板同步、别的页面
        /// 都可能改过变量表，拿旧结果写会漏掉新出现的重复。
        /// </remarks>
        public void ExecuteImport() {
            if (VariableService == null || _json == null)
                return;

            try {
                VariableImportPlan plan = PlanNow();
                if (!plan.CanImport) {
                    // 变量表变了、一条也导不进来了：刷新预检让人看到原因
                    RunPreview();
                    return;
                }

                int n = VariableExchange.Apply(VariableService, plan);

                // 关闭面板，通知父页面成功条数
                CloseRequested?.Invoke();
                ImportSucceeded?.Invoke(n);
            } catch (Exception ex) {
                // 写入异常通过 InfoRequested 委托给父页面弹窗
                InfoRequested?.Invoke("导入失败", ex.Message);
            }
        }

        // -------------------------------------------------------------------------
        // 事件处理
        // -------------------------------------------------------------------------

        /// <summary>
        /// 范围切换按钮点击（Tag="Current" 或 Tag="All"）。
        /// 切换后若已选文件则重新预检。
        /// </summary>
        private void BtnScope_Click(object sender, RoutedEventArgs e) {
            // 从 Tag 读取范围标记
            string tag = (sender as FrameworkElement)?.Tag as string;
            _scopeCurrent = (tag != "All");
            UpdateScopeButtons();

            // 已选文件时重新预检（范围变化会影响可导入条数）
            if (_json != null)
                RunPreview();
        }

        /// <summary>
        /// 勾 / 取消「清空已有变量」：重新预检。
        /// </summary>
        /// <remarks>
        /// 清空与否会改变去重结果：勾了清空时，将被清掉的旧行不再算「地址重复」。
        /// 挂在 Checked / Unchecked 上而不是 Click：键盘、辅助工具切换勾选不一定走 Click。
        /// <see cref="Prepare"/> 里代码复位也会触发一次，那时文件已清空，这里什么也不做。
        /// </remarks>
        private void ChkClear_Changed(object sender, RoutedEventArgs e) {
            if (_json != null)
                RunPreview();
        }

        /// <summary>点击文件拖放区域 → 弹出文件选择对话框。</summary>
        private void DropZone_Click(object sender, MouseButtonEventArgs e) => PickFile();

        /// <summary>
        /// 导入按钮点击。
        /// 若勾选了清空，先触发 ConfirmClearRequested 由父页面确认；
        /// 否则直接调用 ExecuteImport。
        /// </summary>
        private void BtnImport_Click(object sender, RoutedEventArgs e) {
            if (_plan == null || !_plan.CanImport || VariableService == null)
                return;

            if (_plan.ClearCount > 0) {
                // 委托父页面弹出确认对话框；确认后由父页面调用 ExecuteImport()
                ConfirmClearRequested?.Invoke(
                    "清空后导入",
                    "将先删除目标范围内已有的 " + _plan.ClearCount + " 条变量，再导入 "
                    + _plan.Items.Count + " 条。删除的不可恢复，请确认已备份。");
                return;
            }

            ExecuteImport();
        }

        /// <summary>关闭按钮：触发 CloseRequested。</summary>
        private void BtnClose_Click(object sender, RoutedEventArgs e) =>
            CloseRequested?.Invoke();

        /// <summary>
        /// 拦截面板根容器的鼠标点击事件，防止事件冒泡穿透到背景遮罩层。
        /// </summary>
        private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            e.Handled = true;

        // -------------------------------------------------------------------------
        // 私有实现
        // -------------------------------------------------------------------------

        /// <summary>打开 OpenFileDialog 让用户选择 JSON 文件，读入后预检。</summary>
        private void PickFile() {
            var dlg = new OpenFileDialog {
                Filter = "JSON (*.json)|*.json",
                CheckFileExists = true
            };

            // 以主窗口为 owner，防止对话框出现在主窗口后面
            Window owner = Window.GetWindow(this);
            bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            if (ok != true)
                return;

            txtFileName.Text = Path.GetFileName(dlg.FileName);
            try {
                _json = File.ReadAllText(dlg.FileName);
            } catch (Exception ex) {
                _json = null;
                _plan = null;
                btnImport.IsEnabled = false;
                txtPreview.Text = "读取失败：" + ex.Message;
                return;
            }

            RunPreview();
        }

        /// <summary>按当前范围、清空选项与变量表预检，把结果摆出来。</summary>
        private void RunPreview() {
            _plan = null;
            btnImport.IsEnabled = false;

            if (_json == null) {
                txtPreview.Text = "请先选择 JSON 文件";
                return;
            }

            // 当前设备模式要求左侧已选设备
            if (_scopeCurrent && string.IsNullOrEmpty(_deviceId)) {
                txtPreview.Text = "当前设备模式需要先在左侧选择设备";
                return;
            }

            _plan = PlanNow();
            txtPreview.Text = Describe(_plan);
            btnImport.IsEnabled = _plan.CanImport;
        }

        /// <summary>按此刻的状态预检一次。</summary>
        private VariableImportPlan PlanNow() =>
            VariableExchange.Plan(
                _json,
                _scopeCurrent ? _deviceId : null,
                chkClear.IsChecked == true,
                VariableService?.Variables ?? Array.Empty<VariableItem>(),
                DeviceList?.Devices.Where(d => d != null).Select(d => d.Id) ?? Enumerable.Empty<string>());

        /// <summary>预检结果 → 给人看的几行字。</summary>
        /// <param name="plan">预检结果。</param>
        /// <returns>文本。</returns>
        private static string Describe(VariableImportPlan plan) {
            if (plan.Problem.Length > 0)
                return plan.Problem;

            List<string> lines = new List<string> { "✓ 可导入 " + plan.Items.Count + " 条" };

            if (plan.Skipped > 0) {
                // 分开说：只给一个总数的话，人不知道是该补字段、建设备还是改地址
                List<string> why = new List<string>();
                if (plan.Raw > 0) why.Add("自由协议变量仅 Web 端支持 " + plan.Raw + " 条");
                if (plan.Invalid > 0) why.Add("缺名称或地址 " + plan.Invalid + " 条");
                if (plan.UnknownDevice > 0) why.Add("设备不存在 " + plan.UnknownDevice + " 条");
                if (plan.Duplicates > 0) why.Add("地址重复 " + plan.Duplicates + " 条");
                lines.Add("⚠ 跳过 " + plan.Skipped + " 条：" + string.Join("、", why));
            }

            if (plan.ClearCount > 0)
                lines.Add("⚠ 导入前将删除目标范围内已有的 " + plan.ClearCount + " 条变量");

            return string.Join("\n", lines);
        }

        /// <summary>更新范围切换按钮的高亮样式（当前/全局）。</summary>
        private void UpdateScopeButtons() {
            Style dark    = TryFindResource("SF.Style.DarkButton")    as Style;
            Style primary = TryFindResource("SF.Style.PrimaryButton") as Style;
            // 当前模式高亮当前按钮，全局模式高亮全局按钮
            btnScopeCurrent.Style = _scopeCurrent  ? primary : dark;
            btnScopeAll.Style     = !_scopeCurrent ? primary : dark;
        }
    }
}
