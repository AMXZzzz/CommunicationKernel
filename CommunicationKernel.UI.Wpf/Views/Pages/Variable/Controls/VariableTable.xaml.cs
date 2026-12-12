#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Variable/Controls/VariableTable.xaml.cs
// 层级: UI 层 — WPF Views
// 作用: 变量表：筛选、搜索、计数、轮询开关、单次读、写入；颜色由 XAML DataTrigger 负责。
//
// 页签与列按 Web 版对齐（两端代码独立，对齐的是行为）：
//   页签  全部 / 轮询中 / 有错误
//   列    名称 地址 类型 字节 当前值 刷新 写入 轮询 操作
// -----------------------------------------------------------------------------

using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.ViewModels;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Variable.Controls {
    /// <summary>
    /// 变量表：筛选与计数；颜色由 XAML DataTrigger 负责。
    /// </summary>
    public partial class VariableTable : UserControl {
        /// <summary>
        /// 读值超过这个秒数就算陈旧。与 Web 版同值。
        /// </summary>
        /// <remarks>
        /// 值正确但已是十几秒前的，和读失败一样不能当现场实况用，
        /// 而前者不会标红——只能靠「刷新」列和这个判据把它暴露出来。
        /// </remarks>
        private const int StaleSeconds = 10;

        /// <summary>年龄列的刷新间隔。秒级即可，再快只是徒增重绘。</summary>
        private static readonly TimeSpan AgeTick = TimeSpan.FromSeconds(1);

        /// <summary>由页面注入。</summary>
        public IVariableService VariableService { get; set; }

        /// <summary>请求页面确认删除该变量。</summary>
        public event Action<VariableItem> DeleteRequested;
        /// <summary>请求打开编辑弹层。本控件只发事件，不认识弹层类型。</summary>
        public event Action<VariableItem> EditRequested;
        /// <summary>请求写入：参数为（变量 Id，输入框文本）。解析与下发由页面负责。</summary>
        public event Action<string, string> WriteRequested;
        /// <summary>请求单次读取：参数为变量 Id。下发由页面负责。</summary>
        internal Func<string, Task<bool>> ReadVariable { get; set; }
        internal Func<string, VariableWriteState> WriteStateFor { get; set; }
        private readonly List<Row> _deviceRows = new();
        private bool _readingBatch;

        /// <summary>
        /// 当前显示的行。
        /// </summary>
        /// <remarks>
        /// 每个 Row 都订阅了源 VariableItem 的 PropertyChanged，
        /// 清空或重建前必须先 <see cref="DetachAllRows"/>，否则已移除的行仍会被轮询刷新。
        /// </remarks>
        private readonly ObservableCollection<Row> _rows = new ObservableCollection<Row>();
        /// <summary>当前显示的设备 Id；筛选与删除都只作用于这台。</summary>
        private string _deviceId;
        /// <summary>当前筛选页签：All / Polling / Error。</summary>
        private string _filterTag = "All";
        /// <summary>搜索关键字，按名称或地址匹配，不区分大小写。</summary>
        private string _search = "";

        /// <summary>
        /// 驱动「刷新」列的计时器。
        /// </summary>
        /// <remarks>
        /// 年龄是算出来的而不是读来的：没有新读值时它也必须继续走，
        /// 否则一条停了轮询的变量会把最后一次的「0.3s」一直显示下去，
        /// 看着像还在刷新。
        /// </remarks>
        private readonly DispatcherTimer _ageTimer;

        /// <summary>解析 XAML、绑定行集合，并挂上卸载时的退订钩子。</summary>
        public VariableTable () {
            // 解析 XAML，绑定行集合；卸载时断开 PropertyChanged 避免泄漏
            InitializeComponent();
            listRows.ItemsSource = _rows;

            _ageTimer = new DispatcherTimer { Interval = AgeTick };
            _ageTimer.Tick += (s, e) => RefreshAges();

            // 控件不在视野里就停表：后台页签没必要每秒重算一遍年龄
            Loaded += (s, e) => { Rebuild(); _ageTimer.Start(); };
            Unloaded += (s, e) => { _ageTimer.Stop(); DetachAllRows(); };
        }

        /// <summary>
        /// 退订所有行对源变量的 PropertyChanged。
        /// </summary>
        /// <remarks>
        /// 源 VariableItem 的生命周期由存储持有，远长于本控件的行对象。
        /// 漏退订会让已被移除的行继续收到轮询回填的读值，
        /// 表现为内存泄漏加上「删掉的变量还在更新」。
        /// </remarks>
        private void DetachAllRows () {
            // 控件卸载或重建前先退订 LastValue，避免已销毁行仍被轮询刷新
            foreach (Row r in _deviceRows) r.Detach();
            _deviceRows.Clear();
        }

        /// <summary>逐行重算「刷新」列。只动年龄，不碰值与写入框。</summary>
        private void RefreshAges () {
            foreach (Row r in _rows)
                r.RefreshAge();
        }

        // ============================================================================
        // 筛选 / 重建
        // ============================================================================

        /// <summary>切换到指定设备并重建表格。</summary>
        /// <param name="deviceId">设备 Id；为空时表格清空。</param>
        public void Load (string deviceId) {
            // 记住当前设备，后续筛选/删除都只作用于这台
            _deviceId = deviceId;
            // 按当前页签筛选重建行
            Rebuild();
        }

        /// <summary>筛选页签切换：按 RadioButton 的 Tag 重建行。</summary>
        private void Filter_Checked (object sender, RoutedEventArgs e) {
            var rb = sender as RadioButton;
            // 非筛选页签来源忽略
            if (rb == null || rb.Tag == null) return;
            // Tag：All / Polling / Error
            _filterTag = rb.Tag.ToString();
            RefreshProjection();
        }

        /// <summary>搜索框输入：即时过滤，不等回车。</summary>
        private void Search_TextChanged (object sender, TextChangedEventArgs e) {
            var box = sender as TextBox;
            // 控件尚未加载完成时忽略
            if (box == null) return;
            _search = box.Text ?? "";
            RefreshProjection();
        }

        // ============================================================================
        // 行操作
        // ============================================================================

        /// <summary>
        /// 轮询按钮：翻转该变量的轮询开关，
        /// VariablePollingService 收到 VariablesChanged 后重建轮询任务集合。
        /// </summary>
        /// <remarks>
        /// 只写点位的按钮在 XAML 里已经 IsEnabled=false，正常点不到；
        /// 这里仍然判一次 CanRead，挡住键盘回车等绕过路径——
        /// 让只写点位进轮询会得到一列恒零的假数据。
        /// </remarks>
        private void BtnPoll_Click (object sender, RoutedEventArgs e) {
            string id = (sender as FrameworkElement)?.Tag as string;
            // 无 Id 或服务未就绪时无法改轮询
            if (string.IsNullOrEmpty(id) || VariableService == null) return;

            VariableItem item = FindVariable(id);
            // 行已被删或已切设备时不再写回
            if (item == null) return;
            // 只写点位不参与轮询
            if (!item.CanRead) return;

            // 翻转轮询标志，然后通知服务层重建轮询集合
            item.IsPollingEnabled = !item.IsPollingEnabled;
            VariableService.Update(item);
        }

        /// <summary>单次读取按钮：把变量 Id 交给页面下发一次 Read。</summary>
        /// <remarks>
        /// 轮询之外必须留一个手动入口：调试点位时常常只想确认一次当前值，
        /// 为此开轮询会在总线上留下一条持续的周期流量。
        /// </remarks>
        private async void BtnRead_Click (object sender, RoutedEventArgs e) {
            string id = (sender as FrameworkElement)?.Tag as string;
            // 无 Id 时无从读起
            if (string.IsNullOrEmpty(id)) return;
            if (ReadVariable != null) await ReadVariable(id);
        }

        private async void BtnReadVisible_Click(object sender, RoutedEventArgs e) {
            if (_readingBatch || ReadVariable == null) return;
            var ids = _rows.Where(row => row.CanRead).Select(row => row.Id).ToArray();
            if (ids.Length == 0) return;
            string scope = DeviceTitle;
            int completed = 0, succeeded = 0;
            _readingBatch = true;
            UpdateBatchButton();
            try {
                foreach (string id in ids) {
                    txtBatchResult.Text = $"{scope} · 正在读取 {completed + 1}/{ids.Length}";
                    if (await ReadVariable(id)) succeeded++;
                    completed++;
                }
                txtBatchResult.Text = $"{scope} · 读取成功 {succeeded}/{ids.Length}";
                int failed = ids.Length - succeeded;
                if (failed > 0) txtBatchResult.Text += $"，失败 {failed}";
            } finally {
                _readingBatch = false;
                UpdateBatchButton();
            }
        }

        internal string DeviceTitle { get; set; } = "";

        private void UpdateBatchButton() {
            if (btnReadVisible != null)
                btnReadVisible.IsEnabled = !_readingBatch && ReadVariable != null && _rows.Any(r => r.CanRead);
        }

        /// <summary>折叠/展开底栏提示条。</summary>
        private void BtnHint_Click (object sender, RoutedEventArgs e) {
            // 底栏提示条可折叠，控件未生成时直接忽略
            if (hintBar == null) return;
            hintBar.Visibility = hintBar.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>编辑按钮：找到对应变量后转交页面打开弹层。</summary>
        private void BtnEdit_Click (object sender, RoutedEventArgs e) {
            string id = (sender as FrameworkElement)?.Tag as string;
            VariableItem item = FindVariable(id);
            // 转交页面打开编辑弹层
            if (item != null) EditRequested?.Invoke(item);
        }

        /// <summary>删除按钮将源变量交给页面确认。</summary>
        private void BtnDelete_Click (object sender, RoutedEventArgs e) {
            if (sender is FrameworkElement { DataContext: Row row } && row.CanDelete)
                DeleteRequested?.Invoke(row.Source);
        }

        /// <summary>提交本行草稿，由页面记录回执。</summary>
        private void BtnWrite_Click (object sender, RoutedEventArgs e) {
            if (sender is FrameworkElement { DataContext: Row row } && row.CanWrite && row.Write.CanSubmit)
                WriteRequested?.Invoke(row.Id, row.Write.Draft);
        }

        private void WriteTextBox_PreviewKeyDown (object sender, System.Windows.Input.KeyEventArgs e) {
            // 只拦截 Enter，当作点「写」；其它键交给文本框
            if (e == null || e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            if (!e.IsRepeat) BtnWrite_Click(sender, e);
        }

        /// <summary>
        /// 按当前设备、页签与搜索词重建整张表，同时刷新 Tab 角标与底栏计数。
        /// </summary>
        /// <remarks>
        /// 计数统计<b>不</b>受筛选影响——Tab 上的数字要反映各类别的全量，
        /// 否则点进「轮询中」后其它页签的角标会全变成 0。
        /// </remarks>
        private void Rebuild () {
            // 先退订旧行再清空，避免残留订阅刷到已移除的行
            DetachAllRows();
            _rows.Clear();
            if (!string.IsNullOrEmpty(_deviceId) && VariableService != null) {
                foreach (var item in VariableService.Variables.Where(v => v.DeviceId == _deviceId)) {
                    var write = WriteStateFor?.Invoke(item.Id) ?? new VariableWriteState();
                    _deviceRows.Add(Row.From(item, StaleSeconds, write, RefreshProjection));
                }
            }
            RefreshProjection();
        }

        private void RefreshProjection() {
            if (txtEmpty == null) return;
            var visible = _deviceRows.Where(row => PassFilter(row.Source)).ToList();
            var keep = visible.ToHashSet();
            for (int i = _rows.Count - 1; i >= 0; i--)
                if (!keep.Contains(_rows[i])) _rows.RemoveAt(i);
            for (int i = 0; i < visible.Count; i++)
                if (i >= _rows.Count || _rows[i] != visible[i]) _rows.Insert(i, visible[i]);

            int all = _deviceRows.Count;
            int polling = _deviceRows.Count(row => row.CanRead && row.Source.IsPollingEnabled);
            int errors = _deviceRows.Count(row => !string.IsNullOrEmpty(row.Source.LastError));
            UpdateTabCounts(all, polling, errors);
            UpdateFooter(all, polling, errors);
            txtEmpty.Text = all == 0 ? "该设备暂无变量" : "当前筛选没有匹配的变量";
            txtEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateBatchButton();
        }

        private bool PassFilter (VariableItem v) {
            // 搜索词先过：两个字段任一命中即可
            if (!string.IsNullOrEmpty(_search)) {
                string k = _search.Trim();
                if (k.Length > 0) {
                    bool hit =
                        (v.Name != null && v.Name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)
                        || (v.Address != null && v.Address.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hit) return false;
                }
            }

            // 「全部」或未选页签：不再过滤
            if (string.IsNullOrEmpty(_filterTag) || _filterTag == "All") return true;
            switch (_filterTag) {
                case "Polling": return v.IsPollingEnabled && v.CanRead;
                case "Error": return !string.IsNullOrEmpty(v.LastError);
                default: return true;
            }
        }

        /// <summary>刷新三个页签的角标数字。</summary>
        /// <remarks>逐个判空：本方法可能在 XAML 尚未完全加载时被调用。</remarks>
        private void UpdateTabCounts (int all, int polling, int error) {
            // 控件可能尚未加载，逐个判空后再改 Content
            if (tabAll != null) tabAll.Content = string.Format("全部 ({0})", all);
            if (tabPolling != null) tabPolling.Content = string.Format("轮询中 ({0})", polling);
            if (tabError != null) tabError.Content = string.Format("有错误 ({0})", error);
        }

        /// <summary>刷新底栏统计。与页签角标共用同一套数字，避免两处对不上。</summary>
        private void UpdateFooter (int all, int polling, int error) {
            // 底栏与 Tab 使用同一套统计，避免筛选后数字对不上
            if (txtFtAll != null) txtFtAll.Text = string.Format("共 {0} 个变量", all);
            if (txtFtPoll != null) txtFtPoll.Text = string.Format("轮询 {0}", polling);
            if (txtFtErr != null) txtFtErr.Text = string.Format("错误 {0}", error);
        }

        /// <summary>按 Id 在服务的变量列表里找源对象；找不到返回 null。</summary>
        private VariableItem FindVariable (string id) {
            // 无 Id 或服务未注入时查不到
            if (string.IsNullOrEmpty(id) || VariableService == null) return null;
            // 在当前服务的变量列表里按 Id 找源对象
            foreach (VariableItem v in VariableService.Variables)
                if (v != null && v.Id == id) return v;
            return null;
        }

        // ============================================================================
        // 行视图模型
        // ============================================================================

        /// <summary>
        /// 行视图模型：订阅 VariableItem 的读值与错误，轮询读回后刷新界面。
        /// </summary>
        private sealed class Row : INotifyPropertyChanged {
            /// <summary>属性变更通知，供 WPF 绑定刷新单元格。</summary>
            public event PropertyChangedEventHandler PropertyChanged;

            /// <summary>源变量。本行订阅它的 PropertyChanged，退订见 <see cref="Detach"/>。</summary>
            private VariableItem _source;
            /// <summary>陈旧判据（秒），由控件传入，两端取同一个值。</summary>
            private int _staleSeconds;
            private string _valueText;
            private string _valueState;
            private string _valueToolTip;
            private string _ageText = "—";
            private bool _ageIsStale;
            public VariableWriteState Write { get; private set; }
            public VariableItem Source => _source;
            private Action _filterChanged;
            private string _pollText;
            private bool _pollOn;
            private string _pollToolTip;
            /// <summary>变量 Id，按钮 Tag 与查找都用它。</summary>
            public string Id { get; set; }
            /// <summary>变量名。</summary>
            public string Name { get; set; }
            /// <summary>设备地址原文，本层不解析其格式。</summary>
            public string Address { get; set; }
            /// <summary>数据类型的显示文本。</summary>
            public string DataType { get; set; }
            /// <summary>读取字节数。解释读回字节的前提，错了整条值都是错的。</summary>
            public string LengthText { get; set; }
            /// <summary>工程单位，跟在数值后面；无单位时隐藏。</summary>
            public string UnitSuffix { get; set; }
            /// <summary>单位是否显示。</summary>
            public Visibility UnitVisibility { get; set; }
            /// <summary>备注，鼠标悬停时显示。</summary>
            public string Description { get; set; }
            /// <summary>备注 tooltip 是否可见；无备注时隐藏，避免弹出空气泡。</summary>
            public Visibility DescToolTipVisibility { get; set; }
            /// <summary>类型徽章旁的小数位标记，如「.1」；没配小数位时为空串。</summary>
            public string DecimalsText { get; set; }
            /// <summary>小数位标记的悬停说明（整数点位写明「设备里存 ×10」）。</summary>
            public string DecimalsHint { get; set; }
            /// <summary>小数位标记是否可见。</summary>
            public Visibility DecimalsVisibility { get; set; }
            /// <summary>能否读取；决定「读」按钮与轮询按钮是否可用。</summary>
            public bool CanRead { get; set; }
            /// <summary>能否写入；决定写入框与「写」按钮是否可用。</summary>
            public bool CanWrite { get; set; }
            /// <summary>能否单条删除；模板生成的行不行。</summary>
            public bool CanDelete { get; set; }
            /// <summary>模板徽标文字；非模板行为空。</summary>
            public string TemplateBadge { get; set; }
            /// <summary>模板徽标是否可见。</summary>
            public Visibility TemplateBadgeVisibility { get; set; }
            /// <summary>模板徽标的悬停说明。</summary>
            public string TemplateBadgeHint { get; set; }
            /// <summary>「读」按钮的悬停说明。</summary>
            public string ReadToolTip { get; set; }
            /// <summary>「写」按钮的悬停说明。</summary>
            public string WriteToolTip { get; set; }
            /// <summary>「删」按钮的悬停说明。</summary>
            public string DeleteToolTip { get; set; }
            /// <summary>「刷新」列的悬停说明。</summary>
            public string AgeToolTip { get; set; }
            /// <summary>
            /// 写入框的占位提示。
            /// </summary>
            /// <remarks>
            /// 配了小数位时写明「值 · 1 位小数」：这一格填的是工程量（50.4），
            /// 照着 PLC 手册上的原始整数（504）填进来，写下去的就是 5040——读回之前完全看不出来。
            /// </remarks>
            public string WritePlaceholder { get; set; }

            /// <summary>轮询按钮文字：周期毫秒数；只写点位显短横。</summary>
            public string PollText {
                get { return _pollText; }
                set { if (_pollText == value) return; _pollText = value; Raise(nameof(PollText)); }
            }

            /// <summary>轮询是否开启。为 true 时按钮转绿。</summary>
            public bool PollOn {
                get { return _pollOn; }
                set { if (_pollOn == value) return; _pollOn = value; Raise(nameof(PollOn)); }
            }

            /// <summary>轮询按钮的悬停说明。</summary>
            public string PollToolTip {
                get { return _pollToolTip; }
                set { if (_pollToolTip == value) return; _pollToolTip = value; Raise(nameof(PollToolTip)); }
            }

            /// <summary>轮询读回的当前值文本。相同值不发通知，减轻高频刷新下的绑定开销。</summary>
            public string ValueText {
                get { return _valueText; }
                set {
                    // 轮询高频刷新，相同文本不通知，减轻绑定开销
                    if (_valueText == value) return;
                    _valueText = value;
                    Raise(nameof(ValueText));
                }
            }

            /// <summary>值单元格的状态：err / stale / 空串（正常）。驱动 XAML 配色。</summary>
            public string ValueState {
                get { return _valueState; }
                set { if (_valueState == value) return; _valueState = value; Raise(nameof(ValueState)); }
            }

            /// <summary>值单元格的悬停说明，错误时携带完整错误文本。</summary>
            public string ValueToolTip {
                get { return _valueToolTip; }
                set { if (_valueToolTip == value) return; _valueToolTip = value; Raise(nameof(ValueToolTip)); }
            }

            /// <summary>「刷新」列文本：距上次读取多久。</summary>
            public string AgeText {
                get { return _ageText; }
                set { if (_ageText == value) return; _ageText = value; Raise(nameof(AgeText)); }
            }

            /// <summary>年龄是否已超过陈旧判据。为 true 时「刷新」列变色。</summary>
            public bool AgeIsStale {
                get { return _ageIsStale; }
                set { if (_ageIsStale == value) return; _ageIsStale = value; Raise(nameof(AgeIsStale)); }
            }

            /// <summary>同步本行轮询按钮。</summary>
            public void ApplyPolling (bool enabled) {
                PollOn = enabled;
                PollText = BuildPollText(CanRead, enabled, _source != null ? _source.ScanRateMs : 0);
                PollToolTip = BuildPollToolTip(CanRead, enabled);
            }

            /// <summary>重算「刷新」列。由控件的秒级计时器驱动。</summary>
            public void RefreshAge () {
                VariableItem v = _source;
                // 已 Detach 的行不再参与刷新
                if (v == null) return;
                AgeText = BuildAgeText(v, CanRead);
                AgeIsStale = IsStale(v, _staleSeconds);
            }

            /// <summary>
            /// 退订源变量，切断「轮询 → 本行」的刷新链路。幂等。
            /// </summary>
            /// <remarks>
            /// 置空 _source 而不只是退订：<see cref="OnSourcePropertyChanged"/> 会把刷新
            /// 封送到 Dispatcher，退订那一刻可能已有一次封送在途，靠判空拦住它。
            /// </remarks>
            public void Detach () {
                // 退订源对象，切断轮询 → UI 的刷新链路
                if (_source != null) {
                    _source.PropertyChanged -= OnSourcePropertyChanged;
                    _source = null;
                }
            }

            /// <summary>
            /// 由源变量构造一行，并订阅其读值变化。
            /// </summary>
            /// <param name="v">源变量。</param>
            /// <param name="staleSeconds">陈旧判据（秒）。</param>
            /// <remarks>
            /// 构造时就订阅，因此每个 Row 都必须配对调用 <see cref="Detach"/>——
            /// 见 <see cref="DetachAllRows"/>。
            /// </remarks>
            public static Row From (VariableItem v, int staleSeconds, VariableWriteState write, Action filterChanged) {
                bool canRead = v.CanRead;
                bool canWrite = v.CanWrite;
                bool fromTemplate = !string.IsNullOrEmpty(v.TemplateId);
                string desc = v.Description ?? "";
                bool scaled = VariableScale.IsActive(v.DataType, v.Decimals);
                string unit = v.Unit ?? "";

                var row = new Row {
                    Id = v.Id,
                    Name = v.Name ?? "",
                    Address = v.Address ?? "",
                    DataType = v.DataType.ToString(),
                    LengthText = v.Length.ToString(),
                    UnitSuffix = unit,
                    UnitVisibility = string.IsNullOrWhiteSpace(unit)
                        ? Visibility.Collapsed : Visibility.Visible,
                    Description = desc,
                    DescToolTipVisibility = string.IsNullOrWhiteSpace(desc)
                        ? Visibility.Collapsed : Visibility.Visible,
                    DecimalsText = scaled ? "." + v.Decimals : "",
                    DecimalsHint = VariableScale.Hint(v.DataType, v.Decimals),
                    DecimalsVisibility = scaled ? Visibility.Visible : Visibility.Collapsed,
                    WritePlaceholder = !canWrite
                        ? "只读"
                        : (scaled ? "值 · " + v.Decimals + " 位小数" : "值"),
                    CanRead = canRead,
                    CanWrite = canWrite,
                    CanDelete = !fromTemplate,
                    TemplateBadge = fromTemplate ? "模板" : "",
                    TemplateBadgeVisibility = fromTemplate ? Visibility.Visible : Visibility.Collapsed,
                    TemplateBadgeHint = fromTemplate
                        ? "来自模板，不能单条删除；要删请在模板库里改" : "",
                    ReadToolTip = canRead ? "读取一次" : "该变量为只写，读不出有效值",
                    WriteToolTip = canWrite ? "写入" : "该变量为只读，不能写入",
                    DeleteToolTip = fromTemplate ? "模板生成的变量不能单条删除" : "删除",
                    AgeToolTip = "距上次读取的时间；超过 " + staleSeconds + " 秒即视为陈旧",
                };

                row._staleSeconds = staleSeconds;
                row._source = v;
                row.Write = write;
                row._filterChanged = filterChanged;
                row.ApplyValue(v);
                row.ApplyPolling(v.IsPollingEnabled);
                row.RefreshAge();

                // 订阅读值与错误，轮询读回后刷新本行
                v.PropertyChanged += row.OnSourcePropertyChanged;
                return row;
            }

            /// <summary>把源变量的读值与错误态投影到本行。</summary>
            /// <remarks>
            /// 三态要分得开：读失败(红) / 从未读或已陈旧(灰) / 正常(亮)。
            /// 陈旧与正常都是「有值」，但陈旧的那个不能当作现场实况用。
            /// </remarks>
            private void ApplyValue (VariableItem v) {
                bool isError = !string.IsNullOrEmpty(v.LastError);

                if (isError) {
                    ValueText = v.LastError == VariablePollingService.RawChannelInUse ? v.LastError : "读失败";
                    ValueState = "err";
                    ValueToolTip = v.LastError;
                    return;
                }

                bool hasValue = v.LastValue != null;
                ValueText = hasValue ? v.LastValue.ToString() : "--";
                ValueState = (!hasValue || v.LastReadAt == null || IsStale(v, _staleSeconds))
                    ? "stale" : "";
                ValueToolTip = v.LastReadAt.HasValue
                    ? "最近读取 " + v.LastReadAt.Value.ToString("HH:mm:ss")
                    : "尚未读取";
            }

            /// <summary>距上次读取是否已超过陈旧判据。</summary>
            private static bool IsStale (VariableItem v, int staleSeconds) {
                if (v.LastReadAt == null) return true;
                return (DateTime.Now - v.LastReadAt.Value).TotalSeconds > staleSeconds;
            }

            /// <summary>
            /// 刷新年龄文本。
            /// </summary>
            /// <remarks>
            /// 1 分钟内给一位小数（能看出轮询周期对不对），超过则退到分钟——
            /// 那时精确到零点几秒已无意义，只需要知道「很久没动了」。
            /// <para>
            /// 只写点位不参与轮询，它这一格的时间只会一路涨下去。涨到「32.2s」时
            /// 看着像通讯停了，而那只是上一次手动读的时刻——从来就没有人在替它刷新。
            /// 给短横，别让它冒充一个在走的时钟。
            /// </para>
            /// </remarks>
            private static string BuildAgeText (VariableItem v, bool canRead) {
                if (v.LastReadAt == null) return "—";
                if (!canRead) return "—";

                double s = (DateTime.Now - v.LastReadAt.Value).TotalSeconds;
                // 系统对时回拨
                if (s < 0) return "0.0s";
                if (s < 60) return s.ToString("0.0") + "s";
                if (s < 3600) return ((int)(s / 60)) + "m";
                return ((int)(s / 3600)) + "h";
            }

            /// <summary>轮询按钮文字：显示周期而不是开关状态。</summary>
            private static string BuildPollText (bool canRead, bool enabled, int scanRateMs) {
                // 只写点位不参与轮询，给短横而不是一个会误导人的数字
                if (!canRead) return "—";
                return scanRateMs > 0 ? scanRateMs.ToString() : "200";
            }

            /// <summary>轮询按钮的悬停说明。</summary>
            private static string BuildPollToolTip (bool canRead, bool enabled) {
                if (!canRead) return "只写点位无法轮询：回读恒为 0，开了只会得到一列假数据";
                return enabled ? "轮询中，点击停止" : "已停止，点击开始";
            }

            /// <summary>
            /// 源变量读值或错误变化时刷新本行。
            /// </summary>
            /// <remarks>
            /// <para>
            /// <b>只关心读值相关字段。</b>名称、地址、类型的变更走整表 Rebuild，
            /// 逐行刷新那些字段既无必要也容易与筛选状态不一致。
            /// </para>
            /// <para>
            /// <b>必须封送到 Dispatcher。</b>轮询在后台线程回填读值，
            /// 直接改绑定属性会抛跨线程访问异常。
            /// </para>
            /// </remarks>
            private void OnSourcePropertyChanged (object sender, PropertyChangedEventArgs e) {
                if (e == null) return;

                string p = e.PropertyName;
                bool interested = p == nameof(VariableItem.LastValue)
                               || p == nameof(VariableItem.LastError)
                               || p == nameof(VariableItem.LastReadAt)
                               || p == nameof(VariableItem.IsPollingEnabled);
                if (!interested) return;

                VariableItem v = _source;
                // 已 Detach 则不再更新
                if (v == null) return;

                Action apply = () => {
                    if (_source != v) return;
                    bool hadError = ValueState == "err";
                    bool wasPolling = PollOn;
                    ApplyValue(v);
                    RefreshAge();
                    if (p == nameof(VariableItem.IsPollingEnabled)) ApplyPolling(v.IsPollingEnabled);
                    if (hadError != (ValueState == "err") || wasPolling != PollOn)
                        _filterChanged();
                };

                // 轮询线程可能非 UI 线程，必须封送到 Dispatcher
                var d = Application.Current != null ? Application.Current.Dispatcher : null;
                if (d != null && !d.CheckAccess())
                    d.BeginInvoke(apply);
                else
                    apply();
            }

            /// <summary>触发属性变更通知；无订阅者时不构造 EventArgs。</summary>
            private void Raise (string name) {
                PropertyChangedEventHandler h = PropertyChanged;
                // 无订阅者时不构造 EventArgs
                if (h != null)
                    h(this, new PropertyChangedEventArgs(name));
            }
        }
    }
}
