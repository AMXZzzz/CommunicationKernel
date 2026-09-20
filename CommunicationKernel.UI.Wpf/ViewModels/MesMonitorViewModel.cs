#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/MesMonitorViewModel.cs
// 层级: UI 层 — WPF MES 监控页 ViewModel
// 作用: 把 MesDataSource 的快照摆到界面上，把界面上的启停与参数下发交给
//       MesControlService。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Components/Pages/Index.razor。
//   两端各一份实现，规则逐条一致。
//
// 分工：
//   本类<b>不算任何东西</b>。状态怎么判、报警成不成立、值陈不陈旧，全在
//   MesDataSource 里；能不能按、按了写什么，全在 MesControlService 与
//   MesControlGuard 里。这里只负责把结果搬到可绑定的对象上。
//   把判断逻辑挪进 ViewModel 的后果是两套规则——监控页说这一站在跑，
//   下发时关口说它离线。
//
// 关于刷新：
//   每秒一份新快照。集合<b>就地更新</b>，不整体重建：
//     · 重建会清掉列表选中项，正在看的那条报警详情会跳回列表；
//     · 更要命的是参数输入框——用户打到一半，一秒后框被换掉，字丢了。
//   参数的输入值是<b>用户的</b>，刷新永远不碰它；快照只更新旁边的回显。
//
// 关于定时器：
//   定时器不在这里，在页面 code-behind 里。本类只提供 Refresh()。
//   DispatcherTimer 需要 Dispatcher，放进来这个类就没法在测试里跑了。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

using CommunicationKernel.UI.Wpf.Core.Logging;
using CommunicationKernel.UI.Wpf.Core.Models;
using CommunicationKernel.UI.Wpf.Services.Mes;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>
/// MES 监控页 ViewModel。
/// </summary>
/// <remarks>
/// 单例：监控页是转场页，反复进出；每次新建一份会把产线选择和报警确认状态
/// 一起丢掉。
/// </remarks>
public sealed class MesMonitorViewModel : ViewModelBase, IDisposable {

    // =========================================================================
    // 依赖
    // =========================================================================

    /// <summary>快照来源。只读不写。</summary>
    private readonly IMesDataSource _mes;

    /// <summary>控制下发。唯一会让设备动起来的入口。</summary>
    private readonly IMesControlService _control;

    /// <summary>应用日志。</summary>
    private readonly IAppLogger _log;

    /// <summary>日志分类名。</summary>
    private const string Cat = "MES监控";

    /// <summary>是否已释放。</summary>
    private bool _disposed;

    /// <param name="mes">快照来源。</param>
    /// <param name="control">控制下发。</param>
    /// <param name="log">应用日志。</param>
    public MesMonitorViewModel(
        IMesDataSource mes,
        IMesControlService control,
        IAppLogger log = null) {

        _mes = mes;
        _control = control;
        _log = log;

        StartCommand = new RelayCommand(() => Send(-1, MesCommand.Start), () => LineControls.Start.Allowed);
        StopCommand = new RelayCommand(() => Send(-1, MesCommand.Stop), () => LineControls.Stop.Allowed);
        ResetCommand = new RelayCommand(() => Send(-1, MesCommand.Reset), () => LineControls.Reset.Allowed);

        StationStartCommand = new RelayCommand<StationTile>(s => Send(s.Index, MesCommand.Start));
        StationStopCommand = new RelayCommand<StationTile>(s => Send(s.Index, MesCommand.Stop));
        StationResetCommand = new RelayCommand<StationTile>(s => Send(s.Index, MesCommand.Reset));

        AckAlarmCommand = new RelayCommand<AlarmTile>(AckAlarm);
        AckAllCommand = new RelayCommand(AckAll, () => Alarms.Count > 0);
        CancelHoldCommand = new RelayCommand(CancelHold, () => Holding);

        WriteParamCommand = new RelayCommand<ParamTile>(WriteParam);

        // 保持状态从后台线程发来。不订阅的话，「保持中」那条横幅要等下一次
        // 快照刷新才更新——而撤销保持是立刻生效的，中间那一秒界面在说假话
        _control.Changed += OnHoldChanged;

        Refresh();
    }

    // =========================================================================
    // 产线
    // =========================================================================

    /// <summary>全部产线，顶部选择器绑定这里。</summary>
    public ObservableCollection<LineTab> Lines { get; } = new ObservableCollection<LineTab>();

    /// <summary>当前选中的产线 Id。</summary>
    private string _lineId = "";

    /// <summary>当前选中的产线 Id。</summary>
    public string LineId {
        get => _lineId;
        set {
            if (!SetProperty(ref _lineId, value ?? "")) return;
            Refresh();
        }
    }

    /// <summary>当前产线的快照；没有产线时为 null。</summary>
    private MesLine _line;

    /// <summary>产线名。</summary>
    public string LineName => _line?.Name ?? "";

    /// <summary>线主控描述。</summary>
    public string ControllerText =>
        _line == null || _line.Controller.Length == 0
            ? "未选线主控 · 整线状态由工站推导"
            : _line.Controller + " · " + _line.ControllerEndpoint;

    /// <summary>整线状态的英文短标，形如 RUN / ALARM。</summary>
    public string StateCode => _line == null ? "—" : MesDisplay.Code(_line.State);

    /// <summary>整线状态的中文名。</summary>
    public string StateText => _line == null ? "尚未配置产线" : MesDisplay.Text(_line.State);

    /// <summary>整线状态，供界面按档位换色。</summary>
    public MesState State => _line?.State ?? MesState.Offline;

    /// <summary>班次指标。</summary>
    public MesKpi Kpi => _line?.Kpi ?? new MesKpi();

    /// <summary>有没有产线可看。</summary>
    public bool HasLine => _line != null;

    /// <summary>没有产线时显示引导区。</summary>
    public Visibility EmptyVisibility => HasLine ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>有产线时才显示主体。</summary>
    public Visibility BodyVisibility => HasLine ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>产线选择器只在有两条以上时才有意义。</summary>
    public Visibility LineTabsVisibility =>
        Lines.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 工站与独立设备
    // =========================================================================

    /// <summary>工艺流上的工站。</summary>
    public ObservableCollection<StationTile> Stations { get; } =
        new ObservableCollection<StationTile>();

    /// <summary>不参与启停的独立设备。</summary>
    public ObservableCollection<SoloTile> Solo { get; } = new ObservableCollection<SoloTile>();

    /// <summary>没有独立设备时整块收起。</summary>
    public Visibility SoloVisibility =>
        Solo.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 报警
    // =========================================================================

    /// <summary>当前活动报警。</summary>
    public ObservableCollection<AlarmTile> Alarms { get; } = new ObservableCollection<AlarmTile>();

    /// <summary>活动报警条数。</summary>
    public int AlarmCount => Alarms.Count;

    /// <summary>报警摘要，形如「严重 1 · 预警 2」。</summary>
    public string AlarmSummary {
        get {
            int crit = Alarms.Count(a => a.Severity == MesSeverity.Critical);
            return "严重 " + crit + " · 预警 " + (Alarms.Count - crit);
        }
    }

    /// <summary>
    /// 报警入口上的一句话；无报警时说无报警。
    /// </summary>
    /// <remarks>
    /// 挑<b>最严重</b>的那条，不是最早的那条。
    /// 报警按配置顺序产出，而配置顺序和轻重没有关系：一条预警配在前面时，
    /// 后来发生的严重报警会被压在下面，入口上写的还是那条预警——
    /// 而入口这一行往往是操作员唯一会看的地方。
    /// </remarks>
    public string AlarmHeadline {
        get {
            if (Alarms.Count == 0) return "暂无活动报警";

            AlarmTile worst = Alarms.FirstOrDefault(a => a.Severity == MesSeverity.Critical);
            return (worst ?? Alarms[0]).Title;
        }
    }

    /// <summary>有没有报警，供界面换色。</summary>
    public bool HasAlarm => Alarms.Count > 0;

    /// <summary>当前展开详情的那条报警；未展开时为 null。</summary>
    private AlarmTile _detail;

    /// <summary>当前展开详情的那条报警；未展开时为 null。</summary>
    public AlarmTile Detail {
        get => _detail;
        set {
            if (!SetProperty(ref _detail, value)) return;
            OnPropertyChanged(nameof(DetailVisibility));
        }
    }

    /// <summary>详情面板可见性。</summary>
    public Visibility DetailVisibility =>
        Detail != null ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 控制
    // =========================================================================

    /// <summary>整线三个按钮各自能不能按。</summary>
    private MesControls _lineControls = new MesControls();

    /// <summary>整线三个按钮各自能不能按。</summary>
    public MesControls LineControls {
        get => _lineControls;
        private set {
            _lineControls = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartReason));
            OnPropertyChanged(nameof(StopReason));
            OnPropertyChanged(nameof(ResetReason));
        }
    }

    /// <summary>启动按钮按不了时的原因；能按时说会写什么。</summary>
    public string StartReason => LineControls.Start.Reason;

    /// <summary>停止按钮的提示。</summary>
    public string StopReason => LineControls.Stop.Reason;

    /// <summary>复位按钮的提示。</summary>
    public string ResetReason => LineControls.Reset.Reason;

    /// <summary>最近一次下发的结果。</summary>
    private string _outcome = "";

    /// <summary>最近一次下发的结果。</summary>
    public string Outcome {
        get => _outcome;
        private set {
            if (!SetProperty(ref _outcome, value)) return;
            OnPropertyChanged(nameof(OutcomeVisibility));
        }
    }

    /// <summary>最近一次下发的轻重，供界面换色。</summary>
    private MesOutcomeLevel _outcomeLevel;

    /// <summary>最近一次下发的轻重。</summary>
    public MesOutcomeLevel OutcomeLevel {
        get => _outcomeLevel;
        private set => SetProperty(ref _outcomeLevel, value);
    }

    /// <summary>没有下发过时不占位置。</summary>
    public Visibility OutcomeVisibility =>
        Outcome.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 指令保持
    // =========================================================================

    /// <summary>这条线在不在保持中。</summary>
    private bool _holding;

    /// <summary>这条线在不在保持中。</summary>
    public bool Holding {
        get => _holding;
        private set {
            if (!SetProperty(ref _holding, value)) return;
            OnPropertyChanged(nameof(HoldVisibility));
            CancelHoldCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>保持横幅可见性。</summary>
    public Visibility HoldVisibility => Holding ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 保持横幅上的一句话。
    /// </summary>
    /// <remarks>
    /// 启动与停止的数字<b>分开报</b>，不合成一个「保持 N 站」：
    /// 整线按了启动、又把其中一站单独按停之后，这条线上同时存在两种相反的
    /// 意图，合成一个数字会让操作员以为整条线都在往同一个方向走。
    /// </remarks>
    private string _holdText = "";

    /// <summary>保持横幅上的一句话。</summary>
    public string HoldText {
        get => _holdText;
        private set => SetProperty(ref _holdText, value);
    }

    /// <summary>还没到位、正在继续下发的工站。</summary>
    private string _holdPending = "";

    /// <summary>还没到位、正在继续下发的工站。</summary>
    public string HoldPending {
        get => _holdPending;
        private set {
            if (!SetProperty(ref _holdPending, value)) return;
            OnPropertyChanged(nameof(HoldPendingVisibility));
        }
    }

    /// <summary>全部到位时不显示「未到位」那一行。</summary>
    public Visibility HoldPendingVisibility =>
        HoldPending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 可下发参数
    // =========================================================================

    /// <summary>这条线登记的可下发参数。</summary>
    public ObservableCollection<ParamTile> Params { get; } = new ObservableCollection<ParamTile>();

    /// <summary>没有登记参数时整块收起。</summary>
    public Visibility ParamsVisibility =>
        Params.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 刷新时刻
    // =========================================================================

    /// <summary>上次刷新时刻。</summary>
    private string _updatedAt = "—";

    /// <summary>上次刷新时刻。</summary>
    public string UpdatedAt {
        get => _updatedAt;
        private set => SetProperty(ref _updatedAt, value);
    }

    // =========================================================================
    // 命令
    // =========================================================================

    /// <summary>整线启动。</summary>
    public RelayCommand StartCommand { get; }

    /// <summary>整线停止。</summary>
    public RelayCommand StopCommand { get; }

    /// <summary>整线复位。</summary>
    public RelayCommand ResetCommand { get; }

    /// <summary>单站启动。</summary>
    public RelayCommand<StationTile> StationStartCommand { get; }

    /// <summary>单站停止。</summary>
    public RelayCommand<StationTile> StationStopCommand { get; }

    /// <summary>单站复位。</summary>
    public RelayCommand<StationTile> StationResetCommand { get; }

    /// <summary>确认一条报警。</summary>
    public RelayCommand<AlarmTile> AckAlarmCommand { get; }

    /// <summary>确认这条线上全部报警。</summary>
    public RelayCommand AckAllCommand { get; }

    /// <summary>撤销这条线上的指令保持。</summary>
    public RelayCommand CancelHoldCommand { get; }

    /// <summary>把某个参数的值写到各工站。</summary>
    public RelayCommand<ParamTile> WriteParamCommand { get; }

    // =========================================================================
    // 刷新
    // =========================================================================

    /// <summary>
    /// 取一份新快照并摆到界面上。
    /// </summary>
    /// <remarks>
    /// 由页面的定时器每秒调一次。全部集合<b>就地更新</b>——见文件头。
    /// </remarks>
    public void Refresh() {
        MesSnapshot snap = _mes.Snapshot();

        SyncLines(snap);

        _line = snap.Lines.FirstOrDefault(l => l.Id == _lineId)
            ?? snap.Lines.FirstOrDefault();

        // 选中的线被删了（或第一次进来还没选），补上当前这条的 Id。
        // 直接写字段：走 setter 会再跑一次 Refresh，无谓地多算一份快照
        if (_line != null && _line.Id != _lineId) {
            _lineId = _line.Id;
            OnPropertyChanged(nameof(LineId));
        }

        SyncStations();
        SyncSolo();
        SyncParams();
        SyncAlarms(snap);
        SyncHold();

        LineControls = _line?.Controls ?? new MesControls();
        UpdatedAt = DateTime.Now.ToString("HH:mm:ss");

        OnPropertyChanged(nameof(LineName));
        OnPropertyChanged(nameof(ControllerText));
        OnPropertyChanged(nameof(StateCode));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(Kpi));
        OnPropertyChanged(nameof(HasLine));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(BodyVisibility));
        OnPropertyChanged(nameof(LineTabsVisibility));
        OnPropertyChanged(nameof(SoloVisibility));
        OnPropertyChanged(nameof(ParamsVisibility));

        RaiseCanExecuteChanged();
    }

    /// <summary>同步产线选择器。</summary>
    /// <param name="snap">当前快照。</param>
    private void SyncLines(MesSnapshot snap) {
        // 产线数量变化很少，整体重建代价可以忽略；
        // 而它没有输入框也没有选中态（选中由 LineId 单独持有），重建无害
        if (Lines.Count == snap.Lines.Count
            && Lines.Select(t => t.Id).SequenceEqual(snap.Lines.Select(l => l.Id))) {

            for (int i = 0; i < Lines.Count; i++)
                Lines[i].Apply(snap.Lines[i], _lineId);

            return;
        }

        Lines.Clear();
        foreach (MesLine l in snap.Lines)
            Lines.Add(new LineTab(l, _lineId));
    }

    /// <summary>同步工站卡片。</summary>
    private void SyncStations() {
        IReadOnlyList<MesStation> list = _line?.Stations ?? new List<MesStation>();

        Resize(Stations, list.Count, () => new StationTile());

        for (int i = 0; i < list.Count; i++)
            Stations[i].Apply(list[i]);
    }

    /// <summary>同步独立设备。</summary>
    private void SyncSolo() {
        IReadOnlyList<MesSoloDevice> list = _line?.Solo ?? new List<MesSoloDevice>();

        Resize(Solo, list.Count, () => new SoloTile());

        for (int i = 0; i < list.Count; i++)
            Solo[i].Apply(list[i]);
    }

    /// <summary>
    /// 同步参数行。
    /// </summary>
    /// <remarks>
    /// 只更新回显，<b>不碰输入框</b>。用户打到一半、一秒后框里的字被换掉，
    /// 是这一页最容易踩的坑——而且踩了之后很难查：它只在打字慢的时候出现。
    /// </remarks>
    private void SyncParams() {
        IReadOnlyList<MesParam> list = _line?.Params ?? new List<MesParam>();

        // 参数<b>按 Id 对齐</b>而不是按下标：配置页里删掉中间一个参数之后，
        // 按下标对齐会把第 3 个参数的输入值移花接木到第 2 个上
        for (int i = Params.Count - 1; i >= 0; i--) {
            if (!list.Any(p => p.Id == Params[i].Id))
                Params.RemoveAt(i);
        }

        for (int i = 0; i < list.Count; i++) {
            MesParam p = list[i];
            ParamTile tile = Params.FirstOrDefault(t => t.Id == p.Id);

            if (tile == null) {
                tile = new ParamTile();
                Params.Add(tile);
            }

            tile.Apply(p);
        }
    }

    /// <summary>同步报警列表。</summary>
    /// <param name="snap">当前快照。</param>
    private void SyncAlarms(MesSnapshot snap) {
        List<MesAlarm> mine = snap.Alarms
            .Where(a => _line == null || a.LineId == _line.Id)
            .ToList();

        // 同样按 Id 对齐：报警是会消失的，按下标更新会让一条报警的详情
        // 突然变成另一条的内容，而标题看起来没变
        for (int i = Alarms.Count - 1; i >= 0; i--) {
            if (!mine.Any(a => a.Id == Alarms[i].Id))
                Alarms.RemoveAt(i);
        }

        for (int i = 0; i < mine.Count; i++) {
            MesAlarm a = mine[i];
            AlarmTile tile = Alarms.FirstOrDefault(t => t.Id == a.Id);

            if (tile == null) {
                tile = new AlarmTile();
                Alarms.Add(tile);
            }

            tile.Apply(a);
        }

        // 正在看详情的那条报警清除了，把详情收起来。
        // 不收的话，面板会一直停在一条已经不存在的报警上，
        // 而「确认」按钮点下去什么也不会发生
        if (Detail != null && !Alarms.Contains(Detail))
            Detail = null;

        OnPropertyChanged(nameof(AlarmCount));
        OnPropertyChanged(nameof(AlarmSummary));
        OnPropertyChanged(nameof(AlarmHeadline));
        OnPropertyChanged(nameof(HasAlarm));
    }

    /// <summary>同步保持横幅。</summary>
    private void SyncHold() {
        MesHold h = _line == null
            ? null
            : _control.Holds.FirstOrDefault(x => x.LineId == _line.Id);

        Holding = h != null;

        if (h == null) {
            HoldText = "";
            HoldPending = "";
            return;
        }

        List<string> parts = new List<string>();
        if (h.StartHeld > 0) parts.Add("启动 " + h.StartHeld + " 站");
        if (h.StopHeld > 0) parts.Add("停止 " + h.StopHeld + " 站");

        HoldText = "指令保持中：" + string.Join(" · ", parts)
            + "　已保持 " + h.Elapsed + "，第 " + h.Round + " 轮";

        HoldPending = h.Pending.Count == 0
            ? ""
            : "未到位：" + string.Join("、", h.Pending);
    }

    /// <summary>
    /// 把集合调整到指定长度，多退少补。
    /// </summary>
    /// <typeparam name="T">元素类型。</typeparam>
    /// <param name="list">目标集合。</param>
    /// <param name="count">目标长度。</param>
    /// <param name="make">造一个新元素。</param>
    /// <remarks>
    /// 工站按下标对齐是对的——它们的顺序就是工艺顺序，第 N 站永远是第 N 站。
    /// 报警和参数不行，那两个要按 Id 对齐，见各自的注释。
    /// </remarks>
    private static void Resize<T>(ObservableCollection<T> list, int count, Func<T> make) {
        while (list.Count > count) list.RemoveAt(list.Count - 1);
        while (list.Count < count) list.Add(make());
    }

    // =========================================================================
    // 下发
    // =========================================================================

    /// <summary>
    /// 下发一个动作。
    /// </summary>
    /// <param name="stationIndex">工站序号；-1 表示整线。</param>
    /// <param name="command">动作。</param>
    /// <remarks>
    /// 即发即忘：下发是异步的，界面不等它。等待会把界面卡住——
    /// 而整线下发要挨个连十台设备，最坏情况是十次超时叠加。
    /// 结果由 <see cref="Outcome"/> 异步显示。
    /// </remarks>
    private void Send(int stationIndex, MesCommand command) {
        if (_line == null) return;

        string lineId = _line.Id;
        _ = SendAsync(lineId, stationIndex, command);
    }

    /// <summary>真正的下发。</summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="stationIndex">工站序号；-1 表示整线。</param>
    /// <param name="command">动作。</param>
    private async Task SendAsync(string lineId, int stationIndex, MesCommand command) {
        MesControlOutcome r;

        try {
            r = await _control.ExecuteAsync(lineId, stationIndex, command).ConfigureAwait(true);
        } catch (Exception ex) {
            // 下发路径上的异常绝不能静默：操作员会以为指令发出去了。
            // MesControlService 内部已经把可预期的失败包成 Outcome，
            // 走到这里的是真正的意外
            _log?.Error(Cat, "下发时发生意外异常: " + ex.Message, ex);

            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "下发失败：" + ex.Message;
            return;
        }

        OutcomeLevel = r.Level;
        Outcome = r.Message;

        Refresh();
    }

    /// <summary>确认一条报警。</summary>
    /// <param name="a">被确认的报警。</param>
    private void AckAlarm(AlarmTile a) {
        if (a == null) return;

        _mes.Acknowledge(a.Id);
        Refresh();
    }

    /// <summary>确认这条线上全部报警。</summary>
    private void AckAll() {
        if (_line == null) return;

        _mes.AcknowledgeLine(_line.Name);
        Refresh();
    }

    /// <summary>撤销这条线上的指令保持。</summary>
    private void CancelHold() {
        if (_line == null) return;

        _control.CancelHold(_line.Id);
        Refresh();
    }

    /// <summary>
    /// 把某个参数的值写到各工站。
    /// </summary>
    /// <param name="p">参数行。</param>
    /// <remarks>
    /// 写完<b>清空输入框</b>。不清的话，那个值会一直留在框里，
    /// 看起来像「当前设定值」——而它其实只是上一次输入的残留，
    /// 真正的设定值在旁边的回显里，两者随时可能不一致。
    /// </remarks>
    private void WriteParam(ParamTile p) {
        if (_line == null || p == null) return;

        string value = (p.Input ?? "").Trim();
        if (value.Length == 0) {
            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "请先填写「" + p.Name + "」要下发的值";
            return;
        }

        string lineId = _line.Id;
        _ = WriteParamAsync(lineId, p, value);
    }

    /// <summary>真正的参数下发。</summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="p">参数行。</param>
    /// <param name="value">要写的值。</param>
    private async Task WriteParamAsync(string lineId, ParamTile p, string value) {
        MesControlOutcome r;

        try {
            r = await _control.WriteParamAsync(lineId, p.Id, value).ConfigureAwait(true);
        } catch (Exception ex) {
            _log?.Error(Cat, "参数下发时发生意外异常: " + ex.Message, ex);

            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "参数下发失败：" + ex.Message;
            return;
        }

        OutcomeLevel = r.Level;
        Outcome = r.Message;

        // 只有真的写进去了才清空。失败时留着，人改一下就能重发，
        // 不必对着回显把那个值重新敲一遍
        if (r.Success) p.Input = "";

        Refresh();
    }

    /// <summary>统一通知所有命令重算可用性。</summary>
    private void RaiseCanExecuteChanged() {
        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        ResetCommand.RaiseCanExecuteChanged();
        AckAllCommand.RaiseCanExecuteChanged();
        CancelHoldCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 保持状态变了。
    /// </summary>
    /// <remarks>
    /// <b>来自后台线程</b>（保持循环），必须切回 UI 线程再动集合与属性。
    /// </remarks>
    private void OnHoldChanged() {
        Application app = Application.Current;

        // 退出途中 Application.Current 会变成 null；此时界面已经不在了
        if (app == null) return;

        if (app.Dispatcher.CheckAccess())
            SyncHold();
        else
            app.Dispatcher.BeginInvoke(new Action(SyncHold));
    }

    /// <summary>退订保持事件。</summary>
    /// <remarks>
    /// 本类是单例，理论上活到进程结束。但不退订的话，测试里建出来的实例会
    /// 一直挂在控制服务的事件上，下一个用例按下启动时上一个用例的 ViewModel
    /// 还会跟着动。
    /// </remarks>
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        _control.Changed -= OnHoldChanged;
    }
}

/// <summary>产线选择器上的一项。</summary>
public sealed class LineTab : ViewModelBase {

    /// <param name="l">产线快照。</param>
    /// <param name="selectedId">当前选中的产线 Id。</param>
    public LineTab(MesLine l, string selectedId) => Apply(l, selectedId);

    /// <summary>产线 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>产线名。</summary>
    private string _name = "";

    /// <summary>产线名。</summary>
    public string Name {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>产线状态，供界面按档位换色。</summary>
    private MesState _state;

    /// <summary>产线状态。</summary>
    public MesState State {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    /// <summary>是否为当前选中的那条。</summary>
    private bool _isSelected;

    /// <summary>是否为当前选中的那条。</summary>
    public bool IsSelected {
        get => _isSelected;
        private set => SetProperty(ref _isSelected, value);
    }

    /// <summary>用新快照刷新这一项。</summary>
    /// <param name="l">产线快照。</param>
    /// <param name="selectedId">当前选中的产线 Id。</param>
    public void Apply(MesLine l, string selectedId) {
        Id = l.Id;
        Name = l.Name;
        State = l.State;
        IsSelected = l.Id == selectedId;
    }
}

/// <summary>工艺流上的一张工站卡片。</summary>
public sealed class StationTile : ViewModelBase {

    /// <summary>工站序号，下发时按它定位。</summary>
    private int _index;

    /// <summary>工站序号。</summary>
    public int Index {
        get => _index;
        private set => SetProperty(ref _index, value);
    }

    /// <summary>工位号，从 1 开始，即工艺顺序。</summary>
    public string Seq => (Index + 1).ToString();

    /// <summary>设备名。</summary>
    private string _name = "";

    /// <summary>设备名。</summary>
    public string Name {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>型号与连接。</summary>
    private string _model = "";

    /// <summary>型号与连接。</summary>
    public string Model {
        get => _model;
        private set => SetProperty(ref _model, value);
    }

    /// <summary>状态。</summary>
    private MesState _state;

    /// <summary>状态。</summary>
    public MesState State {
        get => _state;
        private set {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(StateCode));
        }
    }

    /// <summary>状态的英文短标。</summary>
    public string StateCode => MesDisplay.Code(State);

    /// <summary>状态下方那行补充说明。</summary>
    private string _subText = "";

    /// <summary>状态下方那行补充说明。</summary>
    public string SubText {
        get => _subText;
        private set => SetProperty(ref _subText, value);
    }

    /// <summary>该站活动报警数。</summary>
    private int _alarmCount;

    /// <summary>该站活动报警数。</summary>
    public int AlarmCount {
        get => _alarmCount;
        private set {
            if (!SetProperty(ref _alarmCount, value)) return;
            OnPropertyChanged(nameof(AlarmVisibility));
        }
    }

    /// <summary>没有报警时不显示那个角标。</summary>
    public Visibility AlarmVisibility =>
        AlarmCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>这一站三个按钮各自能不能按。</summary>
    private MesControls _controls = new MesControls();

    /// <summary>这一站三个按钮各自能不能按。</summary>
    public MesControls Controls {
        get => _controls;
        private set {
            _controls = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanStop));
            OnPropertyChanged(nameof(CanReset));
            OnPropertyChanged(nameof(StartReason));
            OnPropertyChanged(nameof(StopReason));
            OnPropertyChanged(nameof(ResetReason));
        }
    }

    /// <summary>启动能不能按。</summary>
    public bool CanStart => Controls.Start.Allowed;

    /// <summary>停止能不能按。</summary>
    public bool CanStop => Controls.Stop.Allowed;

    /// <summary>复位能不能按。</summary>
    public bool CanReset => Controls.Reset.Allowed;

    /// <summary>启动按钮的提示。</summary>
    public string StartReason => Controls.Start.Reason;

    /// <summary>停止按钮的提示。</summary>
    public string StopReason => Controls.Stop.Reason;

    /// <summary>复位按钮的提示。</summary>
    public string ResetReason => Controls.Reset.Reason;

    /// <summary>用新快照刷新这张卡片。</summary>
    /// <param name="s">工站快照。</param>
    public void Apply(MesStation s) {
        Index = s.Index;
        Name = s.Name;
        Model = s.Model;
        State = s.State;
        SubText = s.SubText;
        AlarmCount = s.AlarmCount;
        Controls = s.Controls;

        OnPropertyChanged(nameof(Seq));
    }
}

/// <summary>不参与启停的独立设备。</summary>
public sealed class SoloTile : ViewModelBase {

    /// <summary>设备名。</summary>
    private string _name = "";

    /// <summary>设备名。</summary>
    public string Name {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>型号与连接。</summary>
    private string _meta = "";

    /// <summary>型号与连接。</summary>
    public string Meta {
        get => _meta;
        private set => SetProperty(ref _meta, value);
    }

    /// <summary>采集周期与上次读取时刻。</summary>
    private string _pollText = "";

    /// <summary>采集周期与上次读取时刻。</summary>
    public string PollText {
        get => _pollText;
        private set => SetProperty(ref _pollText, value);
    }

    /// <summary>值是不是陈旧的。</summary>
    private bool _stale;

    /// <summary>值是不是陈旧的。</summary>
    public bool Stale {
        get => _stale;
        private set => SetProperty(ref _stale, value);
    }

    /// <summary>该设备的实时值。</summary>
    public ObservableCollection<MesValue> Values { get; } = new ObservableCollection<MesValue>();

    /// <summary>用新快照刷新。</summary>
    /// <param name="d">独立设备快照。</param>
    public void Apply(MesSoloDevice d) {
        Name = d.Name;
        Meta = d.Meta;
        PollText = d.PollText;
        Stale = d.Stale;

        // 值是纯展示的小结构，没有选中态也没有输入框，整体重建无害
        Values.Clear();
        foreach (MesValue v in d.Values)
            Values.Add(v);
    }
}

/// <summary>报警列表上的一条。</summary>
public sealed class AlarmTile : ViewModelBase {

    /// <summary>报警 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>标题。</summary>
    private string _title = "";

    /// <summary>标题。</summary>
    public string Title {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    /// <summary>严重度。</summary>
    private MesSeverity _severity;

    /// <summary>严重度。</summary>
    public MesSeverity Severity {
        get => _severity;
        private set {
            if (!SetProperty(ref _severity, value)) return;
            OnPropertyChanged(nameof(SeverityText));
        }
    }

    /// <summary>严重度的中文名。</summary>
    public string SeverityText => MesDisplay.SeverityText(Severity);

    /// <summary>出处，形如「第 3 站 贴片机」。</summary>
    private string _where = "";

    /// <summary>出处。</summary>
    public string Where {
        get => _where;
        private set => SetProperty(ref _where, value);
    }

    /// <summary>发生时刻与已持续时长。</summary>
    private string _when = "";

    /// <summary>发生时刻与已持续时长。</summary>
    public string When {
        get => _when;
        private set => SetProperty(ref _when, value);
    }

    /// <summary>报警代码。</summary>
    private string _code = "";

    /// <summary>报警代码。</summary>
    public string Code {
        get => _code;
        private set => SetProperty(ref _code, value);
    }

    /// <summary>报警描述。</summary>
    private string _description = "";

    /// <summary>报警描述。</summary>
    public string Description {
        get => _description;
        private set => SetProperty(ref _description, value);
    }

    /// <summary>有没有人确认过。</summary>
    private bool _acked;

    /// <summary>有没有人确认过。</summary>
    public bool Acked {
        get => _acked;
        private set {
            if (!SetProperty(ref _acked, value)) return;
            OnPropertyChanged(nameof(AckText));
        }
    }

    /// <summary>确认状态的一句话。</summary>
    public string AckText => Acked ? "已确认" : "待确认";

    /// <summary>关联实时值。</summary>
    public ObservableCollection<MesRelatedValue> Related { get; } =
        new ObservableCollection<MesRelatedValue>();

    /// <summary>处理建议。</summary>
    public ObservableCollection<string> Advice { get; } = new ObservableCollection<string>();

    /// <summary>时间线。</summary>
    public ObservableCollection<MesTimelineItem> Timeline { get; } =
        new ObservableCollection<MesTimelineItem>();

    /// <summary>用新快照刷新这一条。</summary>
    /// <param name="a">报警快照。</param>
    public void Apply(MesAlarm a) {
        Id = a.Id;
        Title = a.Title;
        Severity = a.Severity;
        Code = a.Code;
        Description = a.Description;
        Acked = a.Acked;

        Where = a.StationIndex >= 0
            ? "第 " + (a.StationIndex + 1) + " 站 " + a.StationName
            : a.LineName;

        When = a.RaisedAt + " · 已持续 " + a.DurationText;

        Replace(Related, a.Related);
        Replace(Advice, a.Advice);
        Replace(Timeline, a.Timeline);
    }

    /// <summary>整体换掉一个纯展示集合。</summary>
    /// <typeparam name="T">元素类型。</typeparam>
    /// <param name="into">目标集合。</param>
    /// <param name="from">新内容。</param>
    private static void Replace<T>(ObservableCollection<T> into, IReadOnlyList<T> from) {
        into.Clear();
        foreach (T x in from)
            into.Add(x);
    }
}

/// <summary>可下发参数的一行。</summary>
public sealed class ParamTile : ViewModelBase {

    /// <summary>参数 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>参数名。</summary>
    private string _name = "";

    /// <summary>参数名。</summary>
    public string Name {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>单位。</summary>
    private string _unit = "";

    /// <summary>单位。</summary>
    public string Unit {
        get => _unit;
        private set => SetProperty(ref _unit, value);
    }

    /// <summary>
    /// 输入框里的值。
    /// </summary>
    /// <remarks>
    /// 这是<b>用户的</b>状态，刷新永远不碰它。被每秒一次的刷新覆盖掉，
    /// 表现是「打字打到一半字没了」——而且只在打字慢的时候出现，很难查。
    /// </remarks>
    private string _input = "";

    /// <summary>输入框里的值。</summary>
    public string Input {
        get => _input;
        set => SetProperty(ref _input, value);
    }

    /// <summary>
    /// 各工站当前的回显值。
    /// </summary>
    /// <remarks>
    /// 各站不一致时由 <see cref="Mixed"/> 标出来，而不是随便挑一个显示。
    /// 挑一个的话，某一站没跟上会被完全掩盖。
    /// </remarks>
    private string _valueText = "—";

    /// <summary>各工站当前的回显值。</summary>
    public string ValueText {
        get => _valueText;
        private set => SetProperty(ref _valueText, value);
    }

    /// <summary>各工站的值不一致。</summary>
    private bool _mixed;

    /// <summary>各工站的值不一致。</summary>
    public bool Mixed {
        get => _mixed;
        private set {
            if (!SetProperty(ref _mixed, value)) return;
            OnPropertyChanged(nameof(MixedVisibility));
        }
    }

    /// <summary>不一致时才显示那个提醒。</summary>
    public Visibility MixedVisibility => Mixed ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>指定了这个参数的工站数。</summary>
    private int _boundCount;

    /// <summary>指定了这个参数的工站数。</summary>
    public int BoundCount {
        get => _boundCount;
        private set {
            if (!SetProperty(ref _boundCount, value)) return;
            OnPropertyChanged(nameof(CanWrite));
            OnPropertyChanged(nameof(WriteHint));
        }
    }

    /// <summary>一个工站都没指定时不能下发。</summary>
    public bool CanWrite => BoundCount > 0;

    /// <summary>下发按钮旁边的提示。</summary>
    public string WriteHint =>
        BoundCount > 0
            ? "写入 " + BoundCount + " 个工站"
            : "还没有工站指定这个参数，去产线配置页指定";

    /// <summary>用新快照刷新这一行。</summary>
    /// <param name="p">参数快照。</param>
    public void Apply(MesParam p) {
        Id = p.Id;
        Name = p.Name;
        Unit = p.Unit;
        ValueText = p.ValueText;
        Mixed = p.Mixed;
        BoundCount = p.BoundCount;
    }
}
