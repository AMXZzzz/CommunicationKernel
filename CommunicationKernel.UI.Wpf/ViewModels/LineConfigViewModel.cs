#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/LineConfigViewModel.cs
// 层级: UI 层 — WPF 产线配置页 ViewModel
// 作用: 编排产线——哪些设备组成一条线、排第几站、各自的点位、状态映射、
//       报警规则与可下发参数。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Components/Pages/LinesPage.razor。
//   两端各一份实现，规则逐条一致。
//
// 这一页<b>只写配置，不发任何 I/O</b>。按配置去读写 PLC 是 MesDataSource 与
// MesControlService 的事。设备与变量的下拉都取自真实的设备表与变量表。
//
// 关于绑定：
//   LineInfo / StationInfo / PointRef 是序列化模型，<b>不实现 INotifyPropertyChanged</b>，
//   也不该实现——它们同时被 LineConfigStore 和测试使用，给它们挂上通知会把
//   配置模型和界面框架绑死。
//   因此这里的做法与 Web 端 LinesPage 的 Set(Action) 一致：
//   TwoWay 绑定负责把用户输入写回 POCO，写完之后调一次 Touch()（轻量刷新），
//   由 ViewModel 统一重算那些派生出来的摘要文本。
//   结构变了（增删工站 / 增删报警 / 换设备）走 Rebuild()，它会连同报警项与
//   变量下拉一起重建——而 Touch() 刻意不重建，否则每敲一个字就把正在编辑的
//   输入框换掉，光标当场丢失。
//   漏调 Touch() 的症状是「改了点位，但卡片上的『未选择』计数不动」。
//
// 关于草稿：
//   本页改的是 LineEditSession 里的草稿，不是存储里那份。MES 监控与下发读的是
//   已保存的配置——此前两边是同一批对象，没保存的点位在 MES 页按「启动」时就已经在用，
//   下发的保持循环（后台线程）遍历工站列表时界面线程在增删，会抛「集合已修改」。
//   保存只提交改过的几条；编辑期间被别处保存过的（MES 页改了离散设备）不覆盖，如实报冲突。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>右侧详情面板当前在配哪一层。</summary>
public enum LinePanel {
    /// <summary>整线：线主控、整线状态点位、状态映射、参数登记、产线级报警。</summary>
    Line,

    /// <summary>某一个工站。</summary>
    Station,

    /// <summary>添加工站。</summary>
    AddStation,
}

/// <summary>
/// 产线配置页 ViewModel。
/// </summary>
/// <remarks>
/// 单例。产线编排是全局状态，监控页和本页看的必须是同一份。
/// </remarks>
public sealed class LineConfigViewModel : ViewModelBase, IDisposable {

    // =========================================================================
    // 依赖
    // =========================================================================

    /// <summary>产线编排的持久化存储。</summary>
    private readonly LineConfigStore _store;

    /// <summary>本页的编辑会话：全部产线的草稿。页面上看到、改到的都是它。</summary>
    private LineEditSession _edit;

    /// <summary>设备表，供「这一站是哪台设备」的下拉使用。</summary>
    private readonly IDeviceService _devices;

    /// <summary>变量表，供点位下拉使用。</summary>
    private readonly IVariableService _vars;

    /// <summary>应用日志。</summary>
    private readonly IAppLogger _log;

    /// <summary>日志分类名。</summary>
    private const string Cat = "产线配置";

    /// <summary>是否已释放；退订只做一次。</summary>
    private bool _disposed;

    /// <param name="store">产线编排存储。</param>
    /// <param name="devices">设备表。</param>
    /// <param name="vars">变量表。</param>
    /// <param name="log">应用日志。</param>
    public LineConfigViewModel(
        LineConfigStore store,
        IDeviceService devices,
        IVariableService vars,
        IAppLogger log = null) {

        _store = store;
        _devices = devices;
        _vars = vars;
        _log = log;

        AddLineCommand = new RelayCommand(AddLine);
        DuplicateLineCommand = new RelayCommand(DuplicateLine, () => SelectedLine != null);
        RemoveLineCommand = new RelayCommand(RemoveLine, () => SelectedLine != null);
        SaveCommand = new RelayCommand(Save);
        ReloadCommand = new RelayCommand(Reload);

        ShowLinePanelCommand = new RelayCommand(() => Panel = LinePanel.Line);
        ShowAddStationCommand = new RelayCommand(() => Panel = LinePanel.AddStation);
        SelectStationCommand = new RelayCommand<StationCardItem>(SelectStation);

        AddStationCommand = new RelayCommand(AddStation, CanAddStation);
        RemoveStationCommand = new RelayCommand(RemoveStation, () => SelectedStation != null);
        MoveStationUpCommand = new RelayCommand(() => MoveStation(-1), () => SelectedStationIndex > 0);
        MoveStationDownCommand = new RelayCommand(
            () => MoveStation(+1),
            () => SelectedLine != null
                && SelectedStationIndex >= 0
                && SelectedStationIndex < SelectedLine.Stations.Count - 1);

        AddParamCommand = new RelayCommand(AddParam, () => SelectedLine != null);
        RemoveParamCommand = new RelayCommand<LineParam>(RemoveParam);

        AddLineAlarmCommand = new RelayCommand(AddLineAlarm, () => HasController);
        AddStationAlarmCommand = new RelayCommand(AddStationAlarm, () => SelectedStation != null);
        RemoveAlarmCommand = new RelayCommand<AlarmRule>(RemoveAlarm);

        // 设备增删、变量增删都会影响本页所有下拉的可选项。
        // 不订阅的话，刚在设备页加的设备要退出本页再进来才看得见
        _store.Changed += OnStoreChanged;
        _devices.DevicesChanged += OnDevicesChanged;
        _devices.DeviceUpserted += OnDeviceUpserted;
        _devices.DeviceRemoved += OnDeviceRemoved;
        _vars.VariablesChanged += OnVariablesChanged;

        _edit = _store.BeginEdit();
        ReloadLines();
        ReloadDevices();
    }

    // =========================================================================
    // 产线列表
    // =========================================================================

    /// <summary>全部产线，左栏列表绑定这里。</summary>
    public ObservableCollection<LineInfo> Lines { get; } = new ObservableCollection<LineInfo>();

    /// <summary>当前选中的产线。</summary>
    private LineInfo _selectedLine;

    /// <summary>当前选中的产线；未选时为 null。</summary>
    public LineInfo SelectedLine {
        get => _selectedLine;
        set {
            if (!SetProperty(ref _selectedLine, value)) return;

            // 换线之后旧的工站序号一定失效：第 3 站在另一条线上可能根本不存在。
            // 不归零的话，右侧面板会对着一条越界索引画，或者更糟——
            // 画出另一条线上恰好同号的那一站，而标题写的是新线的名字
            _selectedStationIndex = -1;
            Panel = LinePanel.Line;

            RefreshAll();
        }
    }

    /// <summary>有没有产线。空列表时整页显示引导文案而不是空白。</summary>
    public bool HasLines => Lines.Count > 0;

    /// <summary>没有产线时显示引导区。</summary>
    public Visibility EmptyVisibility => HasLines ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>有产线时才显示主体。</summary>
    public Visibility BodyVisibility => HasLines ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 右侧面板
    // =========================================================================

    /// <summary>当前面板。</summary>
    private LinePanel _panel = LinePanel.Line;

    /// <summary>右侧详情面板当前在配哪一层。</summary>
    public LinePanel Panel {
        get => _panel;
        set {
            if (!SetProperty(ref _panel, value)) return;
            OnPropertyChanged(nameof(LinePanelVisibility));
            OnPropertyChanged(nameof(StationPanelVisibility));
            OnPropertyChanged(nameof(AddStationPanelVisibility));
        }
    }

    /// <summary>整线面板可见性。</summary>
    public Visibility LinePanelVisibility =>
        Panel == LinePanel.Line && SelectedLine != null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>工站面板可见性。</summary>
    public Visibility StationPanelVisibility =>
        Panel == LinePanel.Station && SelectedStation != null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>添加工站面板可见性。</summary>
    public Visibility AddStationPanelVisibility =>
        Panel == LinePanel.AddStation && SelectedLine != null ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 工站
    // =========================================================================

    /// <summary>当前工站序号；-1 表示未选。</summary>
    private int _selectedStationIndex = -1;

    /// <summary>当前工站序号；-1 表示未选。</summary>
    public int SelectedStationIndex {
        get => _selectedStationIndex;
        set {
            if (!SetProperty(ref _selectedStationIndex, value)) return;

            if (value >= 0) Panel = LinePanel.Station;
            RefreshStation();
        }
    }

    /// <summary>当前工站；未选或越界时为 null。</summary>
    public StationInfo SelectedStation {
        get {
            LineInfo line = SelectedLine;
            if (line == null) return null;

            int i = _selectedStationIndex;
            return i >= 0 && i < line.Stations.Count ? line.Stations[i] : null;
        }
    }

    /// <summary>工艺流预览卡片。</summary>
    /// <remarks>
    /// 卡片是<b>只读</b>的：点一下选中，编辑在右侧面板里做。
    /// 让每张卡片都能就地编辑，意味着每张卡片都要带上该站设备的变量下拉——
    /// 十个工站就是十份下拉列表，每次变量表一变全部重建。
    /// </remarks>
    public ObservableCollection<StationCardItem> StationCards { get; } =
        new ObservableCollection<StationCardItem>();

    // =========================================================================
    // 下拉数据源
    // =========================================================================

    /// <summary>全部设备，供「线主控」「添加工站」的下拉使用。</summary>
    public ObservableCollection<DeviceChoice> Devices { get; } =
        new ObservableCollection<DeviceChoice>();

    /// <summary>
    /// 当前工站所属设备的变量，供该站四个点位的下拉使用。
    /// </summary>
    /// <remarks>
    /// 按 RouteId 过滤是必须的，不是为了列表短一点：
    /// 把别台设备的变量选进来，下发时会写到另一台 PLC 上去，
    /// 而界面上看不出任何异常——点位显示「已选」，颜色也是正常的。
    /// </remarks>
    public ObservableCollection<VariableChoice> StationVariables { get; } =
        new ObservableCollection<VariableChoice>();

    /// <summary>线主控设备的变量，供整线状态点位与产线级报警使用。</summary>
    public ObservableCollection<VariableChoice> ControllerVariables { get; } =
        new ObservableCollection<VariableChoice>();

    /// <summary>当前产线的产线级报警规则（已包成可绑定项）。</summary>
    public ObservableCollection<AlarmRuleItem> LineAlarms { get; } =
        new ObservableCollection<AlarmRuleItem>();

    /// <summary>
    /// 当前产线登记的可下发参数。
    /// </summary>
    /// <remarks>
    /// 界面<b>必须</b>绑这里，不能直接绑 <c>SelectedLine.Params</c>：那是一个
    /// 普通 List，往里加一条不会发任何通知；就算补发 SelectedLine 的属性变更，
    /// WPF 取到的仍是同一个 List 实例，ItemsControl 认为没变化、原样不动。
    /// 现场的症状是「点了『登记参数』什么反应都没有」，人连点几次，
    /// 切一趟产线回来一口气冒出四五条空参数。报警那两个集合也是同一个道理。
    /// </remarks>
    public ObservableCollection<LineParam> LineParams { get; } =
        new ObservableCollection<LineParam>();

    /// <summary>当前产线登记了几个参数（标题右侧的计数）。</summary>
    public int ParamCount => SelectedLine?.Params.Count ?? 0;

    /// <summary>参数表头：有参数时才显示。</summary>
    public Visibility ParamHeaderVisibility => ParamCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 有参数一个工站都没选变量时，在「添加参数」旁边提示一句。
    /// </summary>
    /// <remarks>
    /// 与 Web 端同一条提示。这种参数在 MES 页上照样有输入框、照样能点「下发」，
    /// 只是一个工站都写不到——不提示的话，人会以为下发成功了。
    /// </remarks>
    public Visibility ParamUnboundVisibility {
        get {
            LineInfo line = SelectedLine;
            if (line == null || line.Params.Count == 0) return Visibility.Collapsed;

            bool anyUnbound = line.Params.Any(p =>
                !line.Stations.Any(st => !string.IsNullOrEmpty(st.ParamVariableId(p.Id))));
            return anyUnbound ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>当前工站的报警规则（已包成可绑定项）。</summary>
    public ObservableCollection<AlarmRuleItem> StationAlarms { get; } =
        new ObservableCollection<AlarmRuleItem>();

    /// <summary>添加工站时选中的设备 RouteId。</summary>
    private string _addRouteId = "";

    /// <summary>添加工站时选中的设备 RouteId。</summary>
    public string AddRouteId {
        get => _addRouteId;
        set {
            if (SetProperty(ref _addRouteId, value)) RaiseCanExecuteChanged();
        }
    }

    // =========================================================================
    // 摘要文本
    // =========================================================================

    /// <summary>产线标题行的摘要，形如「5 工站 · 2 处未选择 · 3 条报警」。</summary>
    public string LineSummary {
        get {
            LineInfo l = SelectedLine;
            if (l == null) return "";

            string bound = l.UnboundCount > 0
                ? l.UnboundCount + " 处未选择"
                : "点位已选全";

            return l.Stations.Count + " 工站 · " + bound + " · " + l.AlarmCount + " 条报警";
        }
    }

    /// <summary>
    /// 未选点位的具体提示；全部选好时为空串。
    /// </summary>
    /// <remarks>
    /// 只报总数是不够的。「2 处未选择」看完还是得一张张卡片翻过去，
    /// 而现场配线的人手上往往还拿着别的东西。这里直接说是哪一站缺什么。
    /// </remarks>
    public string UnboundWarning {
        get {
            LineInfo l = SelectedLine;
            if (l == null || l.UnboundCount == 0) return "";

            List<string> parts = new List<string>();
            for (int i = 0; i < l.Stations.Count && parts.Count < 3; i++) {
                StationInfo st = l.Stations[i];
                if (st.BoundCount >= 4) continue;

                List<string> miss = new List<string>();
                if (!st.State.Bound) miss.Add("状态");
                if (!st.Start.Bound) miss.Add("启动");
                if (!st.Stop.Bound) miss.Add("停止");
                if (!st.Reset.Bound) miss.Add("复位");

                parts.Add(DeviceName(st.RouteId) + " 缺 " + string.Join("/", miss));
            }

            string text = string.Join("；", parts);
            int rest = l.Stations.Count(s => s.BoundCount < 4) - parts.Count;
            if (rest > 0) text += "；另有 " + rest + " 站";

            return text;
        }
    }

    /// <summary>未选点位提示的可见性。</summary>
    public Visibility UnboundWarningVisibility =>
        UnboundWarning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>线主控的一句话描述。</summary>
    public string ControllerText {
        get {
            LineInfo l = SelectedLine;
            if (l == null) return "";

            return l.ControllerRouteId.Length == 0
                ? "未选线主控 · 整线状态由工站推导"
                : DeviceName(l.ControllerRouteId) + " · " + DeviceSub(l.ControllerRouteId);
        }
    }

    /// <summary>当前产线选了线主控。</summary>
    public bool HasController => SelectedLine != null && SelectedLine.ControllerRouteId.Length > 0;

    /// <summary>没有线主控时，整线状态点位那一块要收起来。</summary>
    public Visibility ControllerStateVisibility =>
        HasController ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>没有线主控时显示「由工站推导」的说明。</summary>
    public Visibility NoControllerHintVisibility =>
        SelectedLine != null && SelectedLine.ControllerRouteId.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>当前工站的面包屑，形如「SMT 线 › 第 3 站 贴片机」。</summary>
    public string StationCrumb {
        get {
            StationInfo st = SelectedStation;
            if (st == null) return "";

            return (SelectedLine.Name.Length > 0 ? SelectedLine.Name : SelectedLine.Id)
                + " › 第 " + (SelectedStationIndex + 1) + " 站 "
                + DeviceName(st.RouteId);
        }
    }

    /// <summary>当前工站的设备连接描述。</summary>
    public string StationSub => SelectedStation == null ? "" : DeviceSub(SelectedStation.RouteId);

    /// <summary>状态栏提示。</summary>
    private string _status = "尚无修改";

    /// <summary>状态栏提示。</summary>
    public string Status {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>有没有未保存的改动。</summary>
    private bool _dirty;

    /// <summary>有没有未保存的改动。</summary>
    public bool Dirty {
        get => _dirty;
        private set => SetProperty(ref _dirty, value);
    }

    // =========================================================================
    // 命令
    // =========================================================================

    /// <summary>新建产线。</summary>
    public RelayCommand AddLineCommand { get; }

    /// <summary>复制当前产线。</summary>
    public RelayCommand DuplicateLineCommand { get; }

    /// <summary>删除当前产线。</summary>
    public RelayCommand RemoveLineCommand { get; }

    /// <summary>保存到磁盘。</summary>
    public RelayCommand SaveCommand { get; }

    /// <summary>放弃改动，从磁盘重新载入。</summary>
    public RelayCommand ReloadCommand { get; }

    /// <summary>切到整线面板。</summary>
    public RelayCommand ShowLinePanelCommand { get; }

    /// <summary>切到添加工站面板。</summary>
    public RelayCommand ShowAddStationCommand { get; }

    /// <summary>点工艺流上的某张卡片，选中该工站。</summary>
    public RelayCommand<StationCardItem> SelectStationCommand { get; }

    /// <summary>把选中的设备加成一个工站。</summary>
    public RelayCommand AddStationCommand { get; }

    /// <summary>移除当前工站。</summary>
    public RelayCommand RemoveStationCommand { get; }

    /// <summary>把当前工站往前挪一位。</summary>
    public RelayCommand MoveStationUpCommand { get; }

    /// <summary>把当前工站往后挪一位。</summary>
    public RelayCommand MoveStationDownCommand { get; }

    /// <summary>登记一个可下发参数。</summary>
    public RelayCommand AddParamCommand { get; }

    /// <summary>删除一个可下发参数。</summary>
    public RelayCommand<LineParam> RemoveParamCommand { get; }

    /// <summary>加一条产线级报警规则。</summary>
    public RelayCommand AddLineAlarmCommand { get; }

    /// <summary>给当前工站加一条报警规则。</summary>
    public RelayCommand AddStationAlarmCommand { get; }

    /// <summary>删除一条报警规则。</summary>
    public RelayCommand<AlarmRule> RemoveAlarmCommand { get; }

    // =========================================================================
    // 命令实现
    // =========================================================================

    /// <summary>选中工艺流上的某一站。</summary>
    /// <param name="card">被点的卡片。</param>
    private void SelectStation(StationCardItem card) {
        if (card == null) return;

        SelectedStationIndex = card.Index;
        Panel = LinePanel.Station;

        // 切站要换变量下拉与报警项——它们是按 RouteId 过滤的，
        // 上一站的列表对这一站毫无意义
        RefreshAll();
    }

    /// <summary>新建一条产线并选中它。</summary>
    private void AddLine() {
        LineInfo line = _edit.AddLine("产线 " + (Lines.Count + 1));
        ReloadLines();
        SelectedLine = Lines.FirstOrDefault(l => l.Id == line.Id);
        Rebuild("已新建产线");
    }

    /// <summary>复制当前产线。</summary>
    private void DuplicateLine() {
        LineInfo src = SelectedLine;
        if (src == null) return;

        LineInfo copy = _edit.DuplicateLine(src.Id);
        if (copy == null) return;

        ReloadLines();
        SelectedLine = Lines.FirstOrDefault(l => l.Id == copy.Id);
        Rebuild("已复制产线");
    }

    /// <summary>
    /// 删除当前产线。
    /// </summary>
    /// <remarks>
    /// 调用方（页面）负责先问一句。这里不弹窗——ViewModel 弹 MessageBox
    /// 会让它没法在测试里跑。
    /// </remarks>
    private void RemoveLine() {
        LineInfo line = SelectedLine;
        if (line == null) return;

        string name = line.Name.Length > 0 ? line.Name : line.Id;
        _edit.DeleteLine(line.Id);

        ReloadLines();
        SelectedLine = Lines.FirstOrDefault();
        Rebuild("已删除产线「" + name + "」");
        _log?.Warn(Cat, "已删除产线「" + name + "」，含 " + line.Stations.Count + " 个工站的点位配置");
    }

    /// <summary>
    /// 保存改过的产线。
    /// </summary>
    /// <remarks>
    /// 编辑期间被别处保存过的那几条<b>不覆盖</b>：静默覆盖的话，另一处刚保存的改动
    /// 就这么没了。如实说出是哪几条，让人重新载入后再改。
    /// </remarks>
    private void Save() {
        LineCommitResult r = _edit.Save();
        Dirty = _edit.IsDirty;

        if (!r.HasProblems) {
            Status = "已保存 " + DateTime.Now.ToString("HH:mm:ss");
            if (r.Saved.Count > 0) _log?.Info(Cat, "保存产线配置：" + NamesOf(r.Saved));
            return;
        }

        string msg = r.Saved.Count > 0 ? "已保存 " + NamesOf(r.Saved) + "。" : string.Empty;
        if (r.Conflicted.Count > 0)
            msg += "「" + NamesOf(r.Conflicted) + "」在你编辑期间被别处保存过（例如 MES 页改了离散设备），"
                 + "为免覆盖没有保存——点「重新载入」取回最新版本后再改。";
        if (r.Gone.Count > 0)
            msg += "「" + NamesOf(r.Gone) + "」已被别处删除，没有保存。";

        Status = msg;
        _log?.Warn(Cat, msg);
    }

    /// <summary>把一组产线 Id 换成名字，顿号分隔。</summary>
    private string NamesOf(IEnumerable<string> ids) =>
        string.Join("、", ids.Select(id => _edit.Get(id)?.Name is { Length: > 0 } n ? n : id));

    /// <summary>放弃改动：存储从磁盘重读，再开一个新的编辑会话。</summary>
    private void Reload() {
        string keep = SelectedLine?.Id;

        bool ok = _store.Reload();
        _edit = _store.BeginEdit();
        ReloadLines();

        SelectedLine = Lines.FirstOrDefault(l => l.Id == keep) ?? Lines.FirstOrDefault();
        Dirty = false;

        // 读坏了要如实说：磁盘上那份已挪去存档，页面上是重新载入前内存里的内容
        Status = ok
            ? "已从磁盘重新载入"
            : "磁盘上的产线配置读不出来，页面保留了重新载入前的内容；原文件已另存，位置见通讯日志";
    }

    /// <summary>能不能添加工站：得选了线、选了设备，且这台设备还没在线上。</summary>
    private bool CanAddStation() {
        if (SelectedLine == null || AddRouteId.Length == 0) return false;

        // 同一台设备在一条线上出现两次，启停会给它发两遍。
        // 脉冲点位上这意味着第二帧可能落在第一帧的复位之后
        return !SelectedLine.Stations.Any(
            s => string.Equals(s.RouteId, AddRouteId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>把选中的设备加成一个工站，追加到工艺流末尾。</summary>
    private void AddStation() {
        LineInfo line = SelectedLine;
        if (line == null || !CanAddStation()) return;

        StationInfo st = new StationInfo { RouteId = AddRouteId };
        line.Stations.Add(st);

        AddRouteId = "";
        SelectedStationIndex = line.Stations.Count - 1;

        Rebuild("已添加工站，点位还没选");
    }

    /// <summary>移除当前工站。</summary>
    private void RemoveStation() {
        LineInfo line = SelectedLine;
        StationInfo st = SelectedStation;
        if (line == null || st == null) return;

        string name = DeviceName(st.RouteId);
        int at = SelectedStationIndex;
        line.Stations.RemoveAt(at);

        // 删完之后选中它后面那一站；删的是最后一站就往前退一位。
        // 一律退回「未选」会把人踢回整线面板，而删工站通常是连着删几个
        _selectedStationIndex = line.Stations.Count == 0
            ? -1
            : Math.Min(at, line.Stations.Count - 1);

        if (_selectedStationIndex < 0) Panel = LinePanel.Line;

        Rebuild("已移除工站「" + name + "」");
    }

    /// <summary>把当前工站前后挪一位；工位号就是工艺顺序。</summary>
    /// <param name="delta">-1 前移，+1 后移。</param>
    private void MoveStation(int delta) => MoveStationTo(SelectedStationIndex, SelectedStationIndex + delta);

    /// <summary>
    /// 把第 <paramref name="from"/> 站挪到第 <paramref name="to"/> 站的位置（拖动工站卡片，与 Web 端一致）。
    /// </summary>
    /// <param name="from">被拖的那一站的序号（从 0 起）。</param>
    /// <param name="to">放下处的序号（从 0 起）。</param>
    /// <remarks>
    /// 选中的<b>那一台</b>拖完后仍然选中，而不是「原来那个序号」仍然选中：
    /// 把第 1 站拖到第 3 站之后，原来的第 2、3 站都往前挪了一位，
    /// 按序号记的话，右侧面板会悄悄换成另一台设备，而人正对着它改点位。
    /// （Web 端只处理了「被拖的正好是选中的那一站」这一种情况。）
    /// </remarks>
    public void MoveStationTo(int from, int to) {
        LineInfo line = SelectedLine;
        if (line == null) return;

        int n = line.Stations.Count;
        if (from < 0 || from >= n || to < 0 || to >= n || from == to) return;

        StationInfo selected = SelectedStation;

        StationInfo moving = line.Stations[from];
        line.Stations.RemoveAt(from);
        line.Stations.Insert(to, moving);

        if (selected != null)
            _selectedStationIndex = line.Stations.IndexOf(selected);

        Rebuild("已调整工艺顺序");
    }

    /// <summary>登记一个可下发参数。</summary>
    private void AddParam() {
        if (SelectedLine == null) return;

        SelectedLine.Params.Add(new LineParam());
        Rebuild("已登记参数，还要在各工站指定变量");
    }

    /// <summary>删除一个可下发参数，并清掉各工站对它的指定。</summary>
    /// <param name="p">要删的参数。</param>
    private void RemoveParam(LineParam p) {
        LineInfo line = SelectedLine;
        if (line == null || p == null) return;

        line.Params.Remove(p);

        // 各工站里指向它的那条绑定一并清掉。留着的话，下次新增参数若恰好
        // 撞上同一个 Id（复制产线时会重映射，但手工编过的配置不保证），
        // 这条旧绑定会突然复活，把值写到一条谁也没指定过的变量上
        foreach (StationInfo st in line.Stations)
            st.Params.RemoveAll(b => string.Equals(b.ParamId, p.Id, StringComparison.Ordinal));

        Rebuild("已删除参数");
    }

    /// <summary>加一条产线级报警规则。</summary>
    /// <remarks>
    /// 要先选线主控：产线报警判的是线主控上的变量。此前没选也能加，
    /// 加出来的一行变量下拉是空的、永远选不上——与 Web 端一致，改为先选线主控。
    /// </remarks>
    private void AddLineAlarm() {
        if (!HasController) return;

        SelectedLine.Alarms.Add(new AlarmRule { Title = "产线报警" });
        Rebuild("已加一条产线报警");
    }

    /// <summary>给当前工站加一条报警规则。</summary>
    private void AddStationAlarm() {
        StationInfo st = SelectedStation;
        if (st == null) return;

        st.Alarms.Add(new AlarmRule { Title = DeviceName(st.RouteId) + "报警" });
        Rebuild("已加一条工站报警");
    }

    /// <summary>删除一条报警规则，产线级和工站级都从这里走。</summary>
    /// <param name="r">要删的规则。</param>
    private void RemoveAlarm(AlarmRule r) {
        LineInfo line = SelectedLine;
        if (line == null || r == null) return;

        if (line.Alarms.Remove(r)) {
            Rebuild("已删除产线报警");
            return;
        }

        foreach (StationInfo st in line.Stations) {
            if (st.Alarms.Remove(r)) {
                Rebuild("已删除工站报警");
                return;
            }
        }
    }

    // =========================================================================
    // 刷新
    // =========================================================================

    /// <summary>
    /// 界面改了某个字段之后调这个（轻量）。
    /// </summary>
    /// <param name="what">状态栏要显示的一句话；留空则只标脏。</param>
    /// <remarks>
    /// 与 Web 端 LinesPage.Set(Action) 同义。配置模型不发通知，
    /// 派生出来的摘要只能在这里统一重算。
    /// <para>
    /// 这里<b>刻意不重建</b>报警项和变量下拉。那两个集合里装着输入框，
    /// 而本方法是在每次编辑之后调的——重建等于把用户正在打字的那个框
    /// 换成一个新的，光标当场丢掉，第二个字打不进去。
    /// 结构真的变了（增删工站 / 增删报警 / 换设备）时走 <see cref="Rebuild"/>。
    /// </para>
    /// </remarks>
    public void Touch(string what = null) {
        Dirty = true;
        Status = what ?? "有未保存的修改";

        // 工站卡片可以重建：它们是按钮，不接受键盘输入，没有焦点可丢
        RebuildStationCards();
        RefreshSummaries();
    }

    /// <summary>
    /// 线主控换了。
    /// </summary>
    /// <remarks>
    /// 必须重建变量下拉与产线级报警项——它们过滤的是<b>旧那台设备</b>的变量。
    /// 不重建的话，下拉里列的还是上一台设备的点位，选下去就是往另一台 PLC
    /// 上写，而界面上看不出任何异常：点位显示「已选」，颜色也是正常的。
    /// <para>
    /// 原来选中的整线状态点位也一并作废——它是旧设备上的一条变量。
    /// 留着比清掉更危险：界面会显示成已配好，而那个 Id 在新设备上根本不存在。
    /// </para>
    /// </remarks>
    public void ChangeController() {
        LineInfo line = SelectedLine;
        if (line == null) return;

        line.State.VariableId = "";

        foreach (AlarmRule r in line.Alarms)
            r.VariableId = "";

        Rebuild("已换线主控，整线状态点位与产线报警需重新指定");
    }

    /// <summary>
    /// 结构变了之后调这个：连同报警项与变量下拉一起重建。
    /// </summary>
    /// <param name="what">状态栏要显示的一句话。</param>
    private void Rebuild(string what = null) {
        Dirty = true;
        Status = what ?? "有未保存的修改";
        RefreshAll();
    }

    /// <summary>重算全部派生显示，含需要重建的集合。</summary>
    private void RefreshAll() {
        RebuildStationCards();
        RefreshControllerVariables();
        RefreshStation();
        RefreshSummaries();
    }

    /// <summary>只重算摘要文本与可见性，不动任何集合。</summary>
    private void RefreshSummaries() {
        OnPropertyChanged(nameof(SelectedStation));
        OnPropertyChanged(nameof(ParamCount));
        OnPropertyChanged(nameof(ParamHeaderVisibility));
        OnPropertyChanged(nameof(ParamUnboundVisibility));
        OnPropertyChanged(nameof(LineSummary));
        OnPropertyChanged(nameof(UnboundWarning));
        OnPropertyChanged(nameof(UnboundWarningVisibility));
        OnPropertyChanged(nameof(ControllerText));
        OnPropertyChanged(nameof(HasController));
        OnPropertyChanged(nameof(ControllerStateVisibility));
        OnPropertyChanged(nameof(NoControllerHintVisibility));
        OnPropertyChanged(nameof(LinePanelVisibility));
        OnPropertyChanged(nameof(StationPanelVisibility));
        OnPropertyChanged(nameof(AddStationPanelVisibility));
        OnPropertyChanged(nameof(HasLines));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(BodyVisibility));

        RaiseCanExecuteChanged();
    }

    /// <summary>只刷新与当前工站有关的部分。</summary>
    private void RefreshStation() {
        RefreshStationVariables();

        OnPropertyChanged(nameof(SelectedStation));
        OnPropertyChanged(nameof(StationCrumb));
        OnPropertyChanged(nameof(StationSub));
        OnPropertyChanged(nameof(StationPanelVisibility));

        // 卡片上的选中高亮跟着走
        for (int i = 0; i < StationCards.Count; i++)
            StationCards[i].IsSelected = i == _selectedStationIndex;

        RaiseCanExecuteChanged();
    }

    /// <summary>从存储重建产线列表，尽量保住当前选择。</summary>
    private void ReloadLines() {
        string keep = _selectedLine?.Id;

        Lines.Clear();
        foreach (LineInfo l in _edit.Lines)
            Lines.Add(l);

        // 直接写字段：走 SelectedLine 的 setter 会把面板和工站选择一起重置，
        // 而这里多数情况下只是列表内容变了，选的还是同一条线
        LineInfo again = Lines.FirstOrDefault(l => l.Id == keep) ?? Lines.FirstOrDefault();
        if (!ReferenceEquals(again, _selectedLine)) {
            _selectedLine = again;
            OnPropertyChanged(nameof(SelectedLine));
        }

        RefreshAll();
    }

    /// <summary>重建设备下拉。</summary>
    private void ReloadDevices() {
        Devices.Clear();
        foreach (DeviceListItem d in _devices.Snapshot()) {
            if (d?.Device == null) continue;

            Devices.Add(new DeviceChoice {
                RouteId = d.Device.Id,
                Label = DeviceLabel(d.Device),
            });
        }

        RefreshAll();
    }

    /// <summary>重建工艺流卡片。</summary>
    private void RebuildStationCards() {
        StationCards.Clear();

        LineInfo line = SelectedLine;
        if (line == null) return;

        for (int i = 0; i < line.Stations.Count; i++) {
            StationInfo st = line.Stations[i];

            StationCards.Add(new StationCardItem {
                Index = i,
                Seq = (i + 1).ToString(),
                Name = DeviceName(st.RouteId),
                Sub = DeviceSub(st.RouteId),
                AlarmCount = st.Alarms.Count,
                StartBound = st.Start.Bound,
                StopBound = st.Stop.Bound,
                ResetBound = st.Reset.Bound,
                StateBound = st.State.Bound,
                IsSelected = i == _selectedStationIndex,
            });
        }
    }

    /// <summary>重建当前工站的变量下拉与报警项。</summary>
    private void RefreshStationVariables() {
        StationVariables.Clear();
        StationAlarms.Clear();

        StationInfo st = SelectedStation;
        if (st == null) return;

        FillVariables(StationVariables, st.RouteId);

        foreach (AlarmRule r in st.Alarms)
            StationAlarms.Add(NewAlarmItem(r, StationVariables));
    }

    /// <summary>重建线主控的变量下拉与产线级报警项。</summary>
    private void RefreshControllerVariables() {
        ControllerVariables.Clear();
        LineAlarms.Clear();
        LineParams.Clear();

        LineInfo line = SelectedLine;
        if (line == null) return;

        foreach (LineParam p in line.Params)
            LineParams.Add(p);

        // 没有线主控时产线级报警<b>照样成立</b>：规则可以判任何一台工站设备的变量。
        // 这里给的是线主控的变量；没选线主控就给空列表，由界面提示先选线主控
        if (line.ControllerRouteId.Length > 0)
            FillVariables(ControllerVariables, line.ControllerRouteId);

        foreach (AlarmRule r in line.Alarms)
            LineAlarms.Add(NewAlarmItem(r, ControllerVariables));
    }

    /// <summary>把一条规则包成可绑定项。</summary>
    /// <param name="r">底层规则。</param>
    /// <param name="vars">该规则可选的变量。</param>
    /// <returns>可绑定项。</returns>
    private AlarmRuleItem NewAlarmItem(AlarmRule r, IReadOnlyList<VariableChoice> vars) =>
        new AlarmRuleItem(r, vars, TypeOf, () => Touch());

    /// <summary>按变量 Id 取数据类型名；查不到给空串。</summary>
    /// <param name="variableId">变量 Id。</param>
    /// <returns>数据类型名，形如 <c>Bool</c> / <c>Int16</c>。</returns>
    /// <remarks>
    /// 空串会让 <c>AlarmOpInfo.For</c> 回落到整数那一套——它最常见，
    /// 选了变量之后界面会纠正。
    /// </remarks>
    private string TypeOf(string variableId) {
        if (string.IsNullOrEmpty(variableId)) return "";

        foreach (VariableItem v in _vars.Variables) {
            if (string.Equals(v.Id, variableId, StringComparison.Ordinal))
                return v.DataType.ToString();
        }

        return "";
    }

    /// <summary>
    /// 把某台设备的变量填进下拉。
    /// </summary>
    /// <param name="into">目标集合。</param>
    /// <param name="routeId">设备 RouteId。</param>
    /// <remarks>
    /// 第一项固定是「— 未选择 —」（VariableId 为空串）。
    /// 没有这一项就没法把一个已选的点位改回未选——而配错了要撤销是常事。
    /// </remarks>
    private void FillVariables(ObservableCollection<VariableChoice> into, string routeId) {
        into.Add(new VariableChoice { VariableId = "", Label = "— 未选择 —" });

        foreach (VariableItem v in _vars.Variables) {
            if (!string.Equals(v.DeviceId, routeId, StringComparison.OrdinalIgnoreCase))
                continue;

            into.Add(new VariableChoice {
                VariableId = v.Id,
                Label = v.Name + "  " + v.Address + "  " + v.DataType
                    + (v.Access == VariableAccess.ReadOnly ? "  (只读)" : ""),
            });
        }
    }

    /// <summary>统一通知所有命令重算可用性。</summary>
    private void RaiseCanExecuteChanged() {
        DuplicateLineCommand.RaiseCanExecuteChanged();
        RemoveLineCommand.RaiseCanExecuteChanged();
        AddStationCommand.RaiseCanExecuteChanged();
        RemoveStationCommand.RaiseCanExecuteChanged();
        MoveStationUpCommand.RaiseCanExecuteChanged();
        MoveStationDownCommand.RaiseCanExecuteChanged();
        AddParamCommand.RaiseCanExecuteChanged();
        AddLineAlarmCommand.RaiseCanExecuteChanged();
        AddStationAlarmCommand.RaiseCanExecuteChanged();
    }

    // =========================================================================
    // 标签
    // =========================================================================

    /// <summary>设备显示名；查不到时说「已删除」而不是显示一串 Id。</summary>
    /// <param name="routeId">设备 RouteId。</param>
    /// <returns>可直接显示的名称。</returns>
    public string DeviceName(string routeId) {
        if (string.IsNullOrEmpty(routeId)) return "(未指定设备)";

        DeviceInfo d = FindDevice(routeId);
        if (d == null) return "(已删除 " + Short(routeId) + ")";

        return string.IsNullOrWhiteSpace(d.Name) ? routeId : d.Name;
    }

    /// <summary>设备连接描述，形如「Mewtocol · 192.168.0.10:9094」。</summary>
    /// <param name="routeId">设备 RouteId。</param>
    /// <returns>可直接显示的一行描述。</returns>
    public string DeviceSub(string routeId) {
        DeviceInfo d = FindDevice(routeId);
        if (d == null) return "该设备已不在设备管理里";

        string proto = string.IsNullOrWhiteSpace(d.Protocol) ? "" : d.Protocol + " · ";
        return proto + d.Endpoint;
    }

    /// <summary>下拉里的设备标签。</summary>
    /// <param name="d">设备。</param>
    /// <returns>可直接显示的标签。</returns>
    private static string DeviceLabel(DeviceInfo d) =>
        (string.IsNullOrWhiteSpace(d.Name) ? d.Id : d.Name) + "  " + d.Endpoint;

    /// <summary>按 RouteId 找设备；找不到返回 null。</summary>
    /// <param name="routeId">设备 RouteId。</param>
    /// <returns>设备，或 null。</returns>
    private DeviceInfo FindDevice(string routeId) {
        if (string.IsNullOrEmpty(routeId)) return null;

        foreach (DeviceListItem d in _devices.Snapshot()) {
            if (d?.Device != null
                && string.Equals(d.Device.Id, routeId, StringComparison.OrdinalIgnoreCase))
                return d.Device;
        }

        return null;
    }

    /// <summary>取 Id 前几位用于「已删除 xxxxxx」这类提示。</summary>
    /// <param name="id">完整 Id。</param>
    /// <returns>截断后的短 Id。</returns>
    private static string Short(string id) =>
        id.Length <= 6 ? id : id.Substring(0, 6);

    // =========================================================================
    // 外部变更
    // =========================================================================

    /// <summary>
    /// 存储变了（MES 页改了离散设备、本页新建或删除了一条、从磁盘重载）。
    /// </summary>
    /// <remarks>
    /// 手上没有未保存的改动时换一份新的草稿，别处的改动就显示出来；
    /// 有的话留着手上的——保存时若撞上别处的改动，会如实报冲突，不会静默覆盖。
    /// </remarks>
    private void OnStoreChanged() => OnUi(() => {
        if (!_edit.IsDirty) _edit = _store.BeginEdit();
        ReloadLines();
    });

    /// <summary>设备表整体刷新。</summary>
    /// <param name="_">新列表，这里不用——一律从 Snapshot 重取。</param>
    private void OnDevicesChanged(IReadOnlyList<DeviceListItem> _) => OnUi(ReloadDevices);

    /// <summary>某台设备新增或更新。</summary>
    /// <param name="_">被改动的设备。</param>
    private void OnDeviceUpserted(DeviceListItem _) => OnUi(ReloadDevices);

    /// <summary>
    /// 某台设备被删除。
    /// </summary>
    /// <param name="_">被删设备的 RouteId。</param>
    /// <remarks>
    /// 这里<b>不</b>顺手把引用它的工站删掉。设备被误删再加回来是常见操作，
    /// 而工站上那几个点位是一条条选出来的。卡片会显示成「(已删除 xxxxxx)」，
    /// 由人来决定是补回设备还是删掉这一站。
    /// </remarks>
    private void OnDeviceRemoved(string _) => OnUi(ReloadDevices);

    /// <summary>变量表变了，下拉要重建。</summary>
    private void OnVariablesChanged() => OnUi(() => {
        RefreshStationVariables();
        RefreshControllerVariables();
    });

    /// <summary>
    /// 切回 UI 线程执行。
    /// </summary>
    /// <param name="action">要执行的动作。</param>
    /// <remarks>
    /// 上述几个事件都<b>来自后台线程</b>（设备状态流、变量轮询）。
    /// 直接改 ObservableCollection 会在集合正被渲染时抛
    /// NotSupportedException，而它落在后台线程上——界面只是静默不动。
    /// </remarks>
    private static void OnUi(Action action) {
        Application app = Application.Current;

        // 退出途中 Application.Current 会变成 null；此时界面已经不在了，丢掉即可
        if (app == null) return;

        if (app.Dispatcher.CheckAccess())
            action();
        else
            app.Dispatcher.BeginInvoke(action);
    }

    /// <summary>退订全部外部事件。</summary>
    /// <remarks>
    /// 本类是单例，理论上活到进程结束。但不退订的话，单元测试里建出来的
    /// 实例会一直挂在那几个服务的事件上，下一个用例改设备表时
    /// 上一个用例的 ViewModel 还会跟着动。
    /// </remarks>
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        _store.Changed -= OnStoreChanged;
        _devices.DevicesChanged -= OnDevicesChanged;
        _devices.DeviceUpserted -= OnDeviceUpserted;
        _devices.DeviceRemoved -= OnDeviceRemoved;
        _vars.VariablesChanged -= OnVariablesChanged;
    }
}

/// <summary>工艺流上的一张工站卡片（只读展示）。</summary>
public sealed class StationCardItem : ViewModelBase {

    /// <summary>在 Stations 里的下标。</summary>
    public int Index { get; set; }

    /// <summary>工位号，即工艺顺序，从 1 开始。</summary>
    public string Seq { get; set; } = "";

    /// <summary>设备名。</summary>
    public string Name { get; set; } = "";

    /// <summary>设备连接描述。</summary>
    public string Sub { get; set; } = "";

    /// <summary>该站报警定义数。</summary>
    public int AlarmCount { get; set; }

    /// <summary>启动点位选了没有。</summary>
    public bool StartBound { get; set; }

    /// <summary>停止点位选了没有。</summary>
    public bool StopBound { get; set; }

    /// <summary>复位点位选了没有。</summary>
    public bool ResetBound { get; set; }

    /// <summary>状态点位选了没有。</summary>
    public bool StateBound { get; set; }

    /// <summary>四个点位是不是都选好了；没选全的卡片要标出来。</summary>
    public bool AllBound => StartBound && StopBound && ResetBound && StateBound;

    /// <summary>是否为当前选中的卡片。</summary>
    private bool _isSelected;

    /// <summary>是否为当前选中的卡片。</summary>
    public bool IsSelected {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>设备下拉的一项。</summary>
public sealed class DeviceChoice {

    /// <summary>设备 RouteId，即绑定值。</summary>
    public string RouteId { get; set; } = "";

    /// <summary>显示文本。</summary>
    public string Label { get; set; } = "";
}

/// <summary>变量下拉的一项。</summary>
public sealed class VariableChoice {

    /// <summary>变量 Id；空串表示「未选择」。</summary>
    public string VariableId { get; set; } = "";

    /// <summary>显示文本。</summary>
    public string Label { get; set; } = "";
}

/// <summary>报警比较方式下拉的一项。</summary>
public sealed class AlarmOpChoice {

    /// <summary>比较方式。</summary>
    public AlarmOp Op { get; set; }

    /// <summary>下拉里显示的中文名。</summary>
    public string Label { get; set; } = "";
}

/// <summary>
/// 一条报警规则的可绑定包装。
/// </summary>
/// <remarks>
/// 存在的理由只有一个：<b>能选哪些比较方式取决于这条规则判的是什么变量</b>。
/// AlarmOpInfo.All 的注释把话说死了——界面不要直接用它，否则会让人给一个线圈
/// 选「值 &lt;」这种永远不成立的条件，而配完之后界面上看不出任何异常，
/// 要等到现场该报的警一直不报才会发现。
/// <para>
/// 因此运算符列表必须按规则各算各的，不能整页共用一份。
/// </para>
/// </remarks>
public sealed class AlarmRuleItem : ViewModelBase {

    /// <summary>底层规则，直接绑它的 Title / Code / Critical / Advice。</summary>
    public AlarmRule Rule { get; }

    /// <summary>该规则所属设备的变量下拉。</summary>
    public IReadOnlyList<VariableChoice> Variables { get; }

    /// <summary>按变量 Id 查数据类型名；由 ViewModel 注入。</summary>
    private readonly Func<string, string> _typeOf;

    /// <summary>改动之后通知 ViewModel 标脏。</summary>
    private readonly Action _touch;

    /// <param name="rule">底层规则。</param>
    /// <param name="variables">该设备的变量下拉。</param>
    /// <param name="typeOf">按变量 Id 取数据类型名。</param>
    /// <param name="touch">改动回调。</param>
    public AlarmRuleItem(
        AlarmRule rule,
        IReadOnlyList<VariableChoice> variables,
        Func<string, string> typeOf,
        Action touch) {

        Rule = rule;
        Variables = variables;
        _typeOf = typeOf;
        _touch = touch;
    }

    /// <summary>这条规则判哪条变量。</summary>
    public string VariableId {
        get => Rule.VariableId;
        set {
            if (string.Equals(Rule.VariableId, value, StringComparison.Ordinal)) return;

            Rule.VariableId = value ?? "";

            // 换完变量要检查比较方式还适不适用：原来判的是一个报警字
            // （「第 3 位 = 1」），改成一个线圈之后那个条件就无从谈起了。
            // 不纠正的话，下拉里会显示一个不在选项中的值——WPF 会把
            // SelectedValue 显示成空白，而存下去的仍是旧的 Op，
            // 界面和配置从此对不上
            string type = _typeOf(Rule.VariableId);
            if (!AlarmOpInfo.Applies(Rule.Op, type)) {
                // 落到该类型的第一个可用方式：线圈是「接通 ON」，
                // 整数是「第 N 位 = 1」，都是各自最常用的那一个
                Rule.Op = AlarmOpInfo.For(type)[0];
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(Op));
            OnPropertyChanged(nameof(Ops));
            OnPropertyChanged(nameof(OperandPlaceholder));
            OnPropertyChanged(nameof(OperandVisibility));
            _touch();
        }
    }

    /// <summary>比较方式。</summary>
    public AlarmOp Op {
        get => Rule.Op;
        set {
            if (Rule.Op == value) return;

            Rule.Op = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OperandPlaceholder));
            OnPropertyChanged(nameof(OperandVisibility));
            _touch();
        }
    }

    /// <summary>这条规则当前能选的比较方式。</summary>
    public IReadOnlyList<AlarmOpChoice> Ops =>
        AlarmOpInfo.For(_typeOf(Rule.VariableId))
            .Select(op => new AlarmOpChoice { Op = op, Label = AlarmOpInfo.Label(op) })
            .ToList();

    /// <summary>右侧输入框的占位提示：位比较填位号，值比较填数值。</summary>
    public string OperandPlaceholder => AlarmOpInfo.Placeholder(Rule.Op);

    /// <summary>
    /// 操作数输入框要不要显示。
    /// </summary>
    /// <remarks>
    /// 线圈的通断不需要操作数——条件已经由方式本身表达完了。
    /// 还留一个空框在那儿，会让人以为漏填了什么。
    /// </remarks>
    public Visibility OperandVisibility =>
        AlarmOpInfo.NeedsOperand(Rule.Op) ? Visibility.Visible : Visibility.Collapsed;
}
