#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/MesMonitorViewModel.cs
// 层级: UI 层 — WPF MES 监控页 ViewModel
// 作用: 把 MesDataSource 的快照摆到界面上，把界面上的启停与参数下发交给
//       MesControlService。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Components/Pages/Index.razor，规则逐条一致：
//     · 全部产线纵向排在一页里，不做产线切换——有两条线的现场，
//       网页上一眼看全，桌面端要来回切，那就不是同一个产品了；
//     · 顶部六格汇总，口径与 Web 的 MesSnapshot 相同；
//     · 产线状态徽标按「报警 › 保持中的指令 › 读回来的状态」取；
//     · 启停复位<b>不因点位未配、设备未连而置灰</b>，只在下发途中置灰。
//       真正的关口在下发之前那一道（MesControlGuard），按钮的灰只是护栏——
//       拿掉它不会让任何一帧写出去，却能把「为什么按不动」从一个要悬停才看得见
//       的提示，变成按一下就出现在结果条上的一句话；
//     · 启动与复位下发前要确认，<b>停止不确认</b>——挡住让设备动起来的那两个，
//       绝不给「停」加一道门。
//
// 分工：
//   本类<b>不算任何东西</b>。状态怎么判、报警成不成立、值陈不陈旧，全在
//   MesDataSource 里；能不能按、按了写什么，全在 MesControlService 与
//   MesControlGuard 里。这里只负责把结果搬到可绑定的对象上。
//
// 关于刷新：
//   每秒一份新快照。集合<b>就地更新</b>，不整体重建：
//     · 重建会清掉列表选中项，正在看的那条报警详情会跳回列表；
//     · 更要命的是参数输入框——用户打到一半，一秒后框被换掉，字丢了。
//   产线、报警、参数都按 Id 对齐；工站按下标对齐（第 N 站永远是第 N 站）。
//
// 关于定时器与弹窗：
//   都不在这里。定时器在页面里（DispatcherTimer 要 Dispatcher）；
//   确认框由页面通过 <see cref="Confirm"/> 回调提供——ViewModel 弹窗就没法测了。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services.Mes;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>产线状态徽标的几档，对应 Web 的 .state.run / .stop / .alarm / .off / .going / .halting / .mixed。</summary>
public enum BadgeKind {
    /// <summary>在跑，或启动已到位。</summary>
    Run,

    /// <summary>停着，或停止已到位。</summary>
    Stop,

    /// <summary>有工站报警。</summary>
    Alarm,

    /// <summary>离线。</summary>
    Off,

    /// <summary>发了启动、还有工站没到位。</summary>
    Going,

    /// <summary>发了停止、还有工站没到位。</summary>
    Halting,

    /// <summary>同一条线上启动与停止的保持并存。</summary>
    Mixed,
}

/// <summary>「为什么按不动」那句话该链到哪一页。</summary>
public enum WhyGoto {
    /// <summary>不需要链。</summary>
    None,

    /// <summary>产线配置页：没配点位、变量被删。</summary>
    Lines,

    /// <summary>变量配置页：变量是只读的。</summary>
    Variables,

    /// <summary>设备管理页：设备没连上。</summary>
    Devices,
}

/// <summary>
/// 一次待确认的下发。
/// </summary>
/// <remarks>
/// 把「对象」和「会写什么」「涉及哪几台」摊开——只问「确定吗」的话，
/// 点错了产线也照样会按确定。
/// </remarks>
public sealed class CommandAsk {

    /// <summary>动作。</summary>
    public MesCommand Command { get; set; }

    /// <summary>弹窗标题：「确认启动」或「确认复位」。</summary>
    public string Title => Command == MesCommand.Start ? "确认启动" : "确认复位";

    /// <summary>对象，形如「SMT-16线 · 整线」。</summary>
    public string Target { get; set; } = "";

    /// <summary>将执行什么，形如「向 3 个工站写 R100=1，脉冲 300ms」。</summary>
    public string Detail { get; set; } = "";

    /// <summary>
    /// 整线下发时逐个列出会动的工站；单站时为空串。
    /// </summary>
    /// <remarks>
    /// 只说「向 3 个工站下发」不够——现场要确认的是<b>哪三台</b>周围有没有人。
    /// </remarks>
    public string Stations { get; set; } = "";

    /// <summary>
    /// 弹窗里的警示句，写清楚会发生什么物理动作。
    /// </summary>
    /// <remarks>
    /// 泛泛地问「确定吗」的话，人人都是直接点确定。
    /// </remarks>
    public IReadOnlyList<string> Warnings { get; set; } = new List<string>();
}

/// <summary>
/// MES 监控页 ViewModel。
/// </summary>
/// <remarks>
/// 单例：监控页是转场页，反复进出；每次新建一份会把报警确认状态一起丢掉。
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

        StartCommand = new RelayCommand<LineBlock>(l => Ask(l, -1, MesCommand.Start), _ => !Busy);
        StopCommand = new RelayCommand<LineBlock>(l => Send(l?.Id, -1, MesCommand.Stop), _ => !Busy);
        ResetCommand = new RelayCommand<LineBlock>(l => Ask(l, -1, MesCommand.Reset), _ => !Busy);

        StationStartCommand = new RelayCommand<StationTile>(s => AskStation(s, MesCommand.Start), _ => !Busy);
        StationStopCommand = new RelayCommand<StationTile>(s => Send(s?.LineId, s?.Index ?? -1, MesCommand.Stop), _ => !Busy);
        StationResetCommand = new RelayCommand<StationTile>(s => AskStation(s, MesCommand.Reset), _ => !Busy);

        AckAlarmCommand = new RelayCommand<AlarmTile>(AckAlarm);
        AckAllCommand = new RelayCommand(AckAll, () => Alarms.Count > 0);
        CancelHoldCommand = new RelayCommand<LineBlock>(CancelHold);

        WriteParamCommand = new RelayCommand<ParamTile>(WriteParam, _ => !Busy);

        StartLiveCommand = new RelayCommand(() => SetLive(true), () => !Live);
        StopLiveCommand = new RelayCommand(() => SetLive(false), () => Live);

        ToggleSoloCommand = new RelayCommand<LineBlock>(ToggleSolo);
        CollapseAllSoloCommand = new RelayCommand(() => SetAllSolo(collapsed: true));
        ExpandAllSoloCommand = new RelayCommand(() => SetAllSolo(collapsed: false));

        AddSoloCommand = new RelayCommand<LineBlock>(l => EditSolo(l?.Id, null));
        EditSoloCommand = new RelayCommand<SoloTile>(s => EditSolo(s?.LineId, s?.RouteId));

        // 保持状态从后台线程发来。不订阅的话，「保持中」那条横幅要等下一次
        // 快照刷新才更新——而撤销保持是立刻生效的，中间那一秒界面在说假话
        _control.Changed += OnHoldChanged;

        Rebuild();
    }

    // =========================================================================
    // 确认回调
    // =========================================================================

    /// <summary>
    /// 启动 / 复位下发前的确认。返回 true 才下发。
    /// </summary>
    /// <remarks>
    /// 由页面提供（弹一个确认框）。为 null 时直接下发——只有测试会这样用；
    /// 页面构造时一定会挂上。
    /// </remarks>
    public Func<CommandAsk, bool> Confirm { get; set; }

    // =========================================================================
    // 汇总：.mes-sum
    // =========================================================================

    /// <summary>产线条数。</summary>
    public int LineCount { get; private set; }

    /// <summary>离散设备数。</summary>
    public int SoloCount { get; private set; }

    /// <summary>设备合计：工站 + 离散设备。</summary>
    public int DeviceCount { get; private set; }

    /// <summary>运行中的工站数。</summary>
    public int RunningCount { get; private set; }

    /// <summary>离线数：离线工站 + 读值陈旧的离散设备。</summary>
    public int OfflineCount { get; private set; }

    /// <summary>当前仍然成立的报警条数，已确认的也算在内。</summary>
    public int ActiveAlarmCount { get; private set; }

    /// <summary>有报警成立时「活动报警」那一格要变红，确认过也照样红。</summary>
    public bool HasActiveAlarm => ActiveAlarmCount > 0;

    // =========================================================================
    // 产线
    // =========================================================================

    /// <summary>全部产线，纵向排列。</summary>
    public ObservableCollection<LineBlock> Lines { get; } = new ObservableCollection<LineBlock>();

    /// <summary>有没有产线可看。</summary>
    public bool HasLine => Lines.Count > 0;

    /// <summary>没有产线时显示引导区。</summary>
    public Visibility EmptyVisibility => HasLine ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>有产线时才显示主体。</summary>
    public Visibility BodyVisibility => HasLine ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 报警
    // =========================================================================

    /// <summary>当前活动报警（全部产线）。</summary>
    public ObservableCollection<AlarmTile> Alarms { get; } = new ObservableCollection<AlarmTile>();

    /// <summary>活动报警条数。</summary>
    public int AlarmCount => Alarms.Count;

    /// <summary>
    /// 报警记录：已经恢复的报警，新的在前。
    /// </summary>
    /// <remarks>
    /// 报警一恢复，活动列表就空了——事后想查「刚才那条是什么、响了多久」无从查起。
    /// 记录落在 <c>alarm-log.json</c>，重启后还在：真正要查它的时候往往已经是下一班了。
    /// </remarks>
    public IReadOnlyList<MesAlarmLog> History { get; private set; } = new List<MesAlarmLog>();

    /// <summary>没有记录时整块不显示。</summary>
    public Visibility HistoryVisibility =>
        History.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>记录区标题。</summary>
    public string HistoryHeader => "报警记录 · " + History.Count + " 条（最多留 200 条）";

    /// <summary>报警摘要，形如「严重 1 · 预警 2」。</summary>
    public string AlarmSummary {
        get {
            int crit = Alarms.Count(a => a.Severity == MesSeverity.Critical);
            return "严重 " + crit + " · 预警 " + (Alarms.Count - crit);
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
    // 下发结果与在途
    // =========================================================================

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

    /// <summary>最近一次下发的轻重。</summary>
    private MesOutcomeLevel _outcomeLevel;

    /// <summary>最近一次下发的轻重，供界面换色。</summary>
    public MesOutcomeLevel OutcomeLevel {
        get => _outcomeLevel;
        private set => SetProperty(ref _outcomeLevel, value);
    }

    /// <summary>没有下发过时不占位置。</summary>
    public Visibility OutcomeVisibility =>
        Outcome.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>下发在途。</summary>
    private bool _busy;

    /// <summary>
    /// 下发在途。
    /// </summary>
    /// <remarks>
    /// 这是按钮唯一会置灰的情形。那不是「不能做」，是「正在做」——
    /// 此时再按会让两帧写入挤在一起。
    /// </remarks>
    public bool Busy {
        get => _busy;
        private set {
            if (!SetProperty(ref _busy, value)) return;
            RaiseCanExecuteChanged();
        }
    }

    // =========================================================================
    // 数据指示（工具条右端）
    // =========================================================================
    //
    // 此前这里是一个常亮的「实时」胶囊加一行「上次 hh:mm:ss」：
    //   · 胶囊只看有没有点「停止」——本页一个点位都没开轮询、设备全掉线，它照样亮着；
    //   · 「上次」是这一页上次重算的时刻，每秒都在走，数据停了它也走。
    // 两样加起来，人会以为数据正在进来。现在只按数据本身说话（见 MesFeed），
    // 时刻取本页点位里最新那次真实读值。
    // 样子也从胶囊改成「点 + 字」：它是状态，不是按钮——长得像按钮的东西人会去点。

    /// <summary>最近一次快照里的数据状态。</summary>
    private MesFeed _feed = MesFeed.None;

    /// <summary>最近一次快照里最新那次读值的时刻。</summary>
    private DateTime? _lastDataAt;

    /// <summary>最近一次快照里的采集周期文案。</summary>
    private string _pollText = "—";

    /// <summary>
    /// 指示的语气：<c>ok</c> 绿、<c>warn</c> 琥珀、<c>idle</c> 灰（空心点）。
    /// </summary>
    /// <remarks>暂停也是琥珀：一屏冻住的读数和实时的长得一模一样，必须显著标出来。</remarks>
    public string FeedTone =>
        !Live ? "warn"
        : _feed == MesFeed.Live ? "ok"
        : _feed == MesFeed.Stale ? "warn"
        : "idle";

    /// <summary>指示的文字。</summary>
    public string FeedLabel =>
        !Live ? "⏸ 已暂停"
        : _feed == MesFeed.Live ? "实时"
        : _feed == MesFeed.Stale ? "数据停更 · 最后"
        : "未采集";

    /// <summary>指示后面的时刻：最新那次真实读值；暂停或从没读到过时为空。</summary>
    public string FeedTime =>
        Live && _lastDataAt != null ? _lastDataAt.Value.ToString("HH:mm:ss") : "";

    /// <summary>悬停说明：只放「为什么 / 怎么办」，常驻的文字只留一个词。</summary>
    public string FeedTip =>
        !Live ? "本页显示已冻结，后台轮询照常。点「开始监控」恢复。"
        : _feed == MesFeed.Live ? "采集周期 " + _pollText + "，时刻是本页最新一次读值。"
        : _feed == MesFeed.Stale ? "本页的点位都超过时限没有新读值：设备掉线，或通讯引擎断开。时刻是最后一次读值。"
        : "本页用到的点位都没开轮询，数值不会自动更新。到「变量配置」为它们打开轮询。";

    /// <summary>
    /// 指示显不显示：一条产线都没有时收起——那时页面正中是「还没有产线」，
    /// 右上角再挂一个「未采集」只是噪音。暂停时始终显示。
    /// </summary>
    public Visibility FeedVisibility => !Live || HasLine ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>数据指示的几个属性一起通知。</summary>
    private void RaiseFeed() {
        OnPropertyChanged(nameof(FeedTone));
        OnPropertyChanged(nameof(FeedLabel));
        OnPropertyChanged(nameof(FeedTime));
        OnPropertyChanged(nameof(FeedTip));
        OnPropertyChanged(nameof(FeedVisibility));
    }

    // =========================================================================
    // 命令
    // =========================================================================

    /// <summary>整线启动（先确认）。</summary>
    public RelayCommand<LineBlock> StartCommand { get; }

    /// <summary>整线停止（不确认）。</summary>
    public RelayCommand<LineBlock> StopCommand { get; }

    /// <summary>整线复位（先确认）。</summary>
    public RelayCommand<LineBlock> ResetCommand { get; }

    /// <summary>单站启动（先确认）。</summary>
    public RelayCommand<StationTile> StationStartCommand { get; }

    /// <summary>单站停止（不确认）。</summary>
    public RelayCommand<StationTile> StationStopCommand { get; }

    /// <summary>单站复位（先确认）。</summary>
    public RelayCommand<StationTile> StationResetCommand { get; }

    /// <summary>确认一条报警。</summary>
    public RelayCommand<AlarmTile> AckAlarmCommand { get; }

    /// <summary>确认全部报警。</summary>
    public RelayCommand AckAllCommand { get; }

    /// <summary>撤销某条线上的指令保持。</summary>
    public RelayCommand<LineBlock> CancelHoldCommand { get; }

    /// <summary>把某个参数的值写到各工站。</summary>
    public RelayCommand<ParamTile> WriteParamCommand { get; }

    /// <summary>恢复本页的实时刷新。</summary>
    public RelayCommand StartLiveCommand { get; }

    /// <summary>冻结本页显示。后台轮询照常，设备不受影响。</summary>
    public RelayCommand StopLiveCommand { get; }

    /// <summary>折叠 / 展开某条线的离散设备区。参数为产线块。</summary>
    public RelayCommand<LineBlock> ToggleSoloCommand { get; }

    /// <summary>收起全部产线的离散设备区。</summary>
    public RelayCommand CollapseAllSoloCommand { get; }

    /// <summary>展开全部产线的离散设备区。</summary>
    public RelayCommand ExpandAllSoloCommand { get; }

    /// <summary>给某条线添加离散设备。参数为产线块。</summary>
    public RelayCommand<LineBlock> AddSoloCommand { get; }

    /// <summary>编辑某台离散设备的显示字段。参数为离散设备卡。</summary>
    public RelayCommand<SoloTile> EditSoloCommand { get; }

    // =========================================================================
    // 监控开关
    // =========================================================================

    /// <summary>
    /// 本页是否在实时刷新。
    /// </summary>
    /// <remarks>
    /// 管的是<b>本页的刷新</b>，不碰设备——要启停产线用产线头部那三个按钮。
    /// 留着它的用处是排查：读数一直在跳时，先冻住屏幕才看得清刚才那一眼。
    /// 暂停期间工具条上必须显著标出来（见 <see cref="FeedLabel"/>）：
    /// 一屏冻住的读数和实时的长得一模一样，不标的话，操作员会拿着十分钟前的状态去下判断。
    /// </remarks>
    public bool Live { get; private set; } = true;

    /// <summary>开始 / 暂停实时刷新。</summary>
    /// <param name="on">true 为开始。</param>
    /// <remarks>恢复时立刻重算一次，否则要等下一个定时节拍才动，看着像没生效。</remarks>
    private void SetLive(bool on) {
        if (Live == on) return;

        Live = on;
        OnPropertyChanged(nameof(Live));
        RaiseFeed();
        StartLiveCommand.RaiseCanExecuteChanged();
        StopLiveCommand.RaiseCanExecuteChanged();

        if (on) Rebuild();
    }

    // =========================================================================
    // 离散设备
    // =========================================================================

    /// <summary>
    /// 离散设备区已折叠的产线 Id。
    /// </summary>
    /// <remarks>
    /// 存在 ViewModel 里而不是产线块上：产线块会随配置增删重建，
    /// 存在块上的话，配置页里加一条线再回来，别的线的折叠状态也跟着丢了。
    /// 存「折叠的」而不是「展开的」：新加的产线默认应当是展开的。
    /// </remarks>
    private readonly HashSet<string> _collapsedSolo = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 打开「添加 / 编辑离散设备」弹窗：(产线 Id, 设备 RouteId 或 null) → 是否改动了。
    /// </summary>
    /// <remarks>由页面挂上；为 null 时（测试）什么也不做。</remarks>
    public Func<string, string, bool> OpenSoloEditor { get; set; }

    /// <summary>折叠 / 展开一条线的离散设备区。</summary>
    /// <param name="line">产线块。</param>
    private void ToggleSolo(LineBlock line) {
        if (line == null) return;

        if (!_collapsedSolo.Remove(line.Id)) _collapsedSolo.Add(line.Id);
        line.SetSoloCollapsed(_collapsedSolo.Contains(line.Id));
    }

    /// <summary>全部收起或全部展开。</summary>
    /// <param name="collapsed">true 为收起。</param>
    private void SetAllSolo(bool collapsed) {
        foreach (LineBlock line in Lines) {
            if (collapsed) _collapsedSolo.Add(line.Id);
            else _collapsedSolo.Remove(line.Id);

            line.SetSoloCollapsed(collapsed);
        }
    }

    /// <summary>添加或编辑一台离散设备，改动之后立即重算。</summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="routeId">要编辑的设备；null 表示新增。</param>
    private void EditSolo(string lineId, string routeId) {
        if (string.IsNullOrEmpty(lineId) || OpenSoloEditor == null) return;

        if (OpenSoloEditor(lineId, routeId))
            Rebuild();
    }

    // =========================================================================
    // 刷新
    // =========================================================================

    /// <summary>
    /// 定时刷新：取一份新快照并摆到界面上；「停止」监控期间什么也不做。
    /// </summary>
    /// <remarks>由页面的定时器每秒调一次，后台保持状态变化时也走这里。</remarks>
    public void Refresh() {
        if (Live) Rebuild();
    }

    /// <summary>
    /// 立即重算一遍，不看是否暂停。
    /// </summary>
    /// <remarks>
    /// 人自己的操作之后走这里（下发、确认报警、撤销保持、改离散设备）：
    /// 暂停冻住的是「别人在变」的画面，不是「我刚做的事」——点了确认报警
    /// 那条却还红着，人会以为没点上，再点一次。全部集合就地更新——见文件头。
    /// </remarks>
    private void Rebuild() {
        MesSnapshot snap = _mes.Snapshot();

        SyncLines(snap);
        SyncAlarms(snap);

        LineCount = snap.LineCount;
        SoloCount = snap.SoloCount;
        DeviceCount = snap.DeviceCount;
        RunningCount = snap.RunningCount;
        OfflineCount = snap.OfflineCount;
        ActiveAlarmCount = snap.ActiveAlarmCount;

        // 只在真的变了才换引用：每帧都换，整个记录列表会跟着重画，
        // 而刷新是按轮询周期来的
        if (HistoryChanged(snap.History)) {
            History = snap.History;
            OnPropertyChanged(nameof(History));
            OnPropertyChanged(nameof(HistoryVisibility));
            OnPropertyChanged(nameof(HistoryHeader));
        }

        _feed = snap.Feed;
        _lastDataAt = snap.LastDataAt;
        _pollText = snap.PollText;

        OnPropertyChanged(nameof(LineCount));
        OnPropertyChanged(nameof(SoloCount));
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(OfflineCount));
        OnPropertyChanged(nameof(ActiveAlarmCount));
        OnPropertyChanged(nameof(HasActiveAlarm));
        OnPropertyChanged(nameof(HasLine));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(BodyVisibility));
        RaiseFeed();

        RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 同步产线块。
    /// </summary>
    /// <param name="snap">当前快照。</param>
    /// <remarks>
    /// 按 Id 对齐：配置页里删掉中间一条线之后，按下标对齐会把第 3 条线上
    /// 正在输入的参数值挪到第 2 条线上。
    /// </remarks>
    private void SyncLines(MesSnapshot snap) {
        for (int i = Lines.Count - 1; i >= 0; i--) {
            if (snap.Lines.Any(l => l.Id == Lines[i].Id)) continue;

            // 线没了，它的折叠状态也跟着丢掉：留着的话，日后有人用同一个 Id
            // 新建一条线，这条「新」线一进来就是收起的，而谁都没有收起过它
            _collapsedSolo.Remove(Lines[i].Id);
            Lines.RemoveAt(i);
        }

        for (int i = 0; i < snap.Lines.Count; i++) {
            MesLine l = snap.Lines[i];
            LineBlock block = Lines.FirstOrDefault(b => b.Id == l.Id);

            if (block == null) {
                block = new LineBlock();
                Lines.Insert(Math.Min(i, Lines.Count), block);
            }

            MesHold hold = _control.Holds.FirstOrDefault(h => h.LineId == l.Id);
            // 不过滤已确认：确认只是「有人看到了」，故障还在时徽标就得一直挂着
            int alarms = snap.Alarms.Count(a => a.LineId == l.Id);

            block.Apply(l, hold, alarms);
            block.SetSoloCollapsed(_collapsedSolo.Contains(l.Id));
        }
    }

    /// <summary>同步报警列表（全部产线）。</summary>
    /// <param name="snap">当前快照。</param>
    /// <remarks>
    /// 按 Id 对齐：报警按<b>配置顺序</b>产出，一条后来才成立的报警可能排到
    /// 已有报警的前面。按下标对齐时，已有报警的对象会被就地改写成新报警的内容——
    /// 人刚点开「飞达缺料」的详情，下一秒同一个面板变成「AOI NG」的内容。
    /// </remarks>
    private void SyncAlarms(MesSnapshot snap) {
        for (int i = Alarms.Count - 1; i >= 0; i--) {
            if (!snap.Alarms.Any(a => a.Id == Alarms[i].Id))
                Alarms.RemoveAt(i);
        }

        foreach (MesAlarm a in snap.Alarms) {
            AlarmTile tile = Alarms.FirstOrDefault(t => t.Id == a.Id);

            if (tile == null) {
                tile = new AlarmTile();
                Alarms.Add(tile);
            }

            tile.Apply(a);
        }

        // 正在看的那条报警清除了，把详情收起来。不收的话，面板会一直停在一条
        // 已经不存在的报警上，而「确认」按钮点下去什么也不会发生
        if (Detail != null && !Alarms.Contains(Detail))
            Detail = null;

        OnPropertyChanged(nameof(AlarmCount));
        OnPropertyChanged(nameof(AlarmSummary));
        OnPropertyChanged(nameof(HasAlarm));
    }

    // =========================================================================
    // 下发
    // =========================================================================

    /// <summary>单站启动 / 复位：先确认。</summary>
    /// <param name="s">工站卡片。</param>
    /// <param name="command">动作。</param>
    private void AskStation(StationTile s, MesCommand command) {
        if (s == null) return;

        LineBlock line = Lines.FirstOrDefault(l => l.Id == s.LineId);
        Ask(line, s.Index, command);
    }

    /// <summary>
    /// 启动 / 复位：摊开确认信息，确认后下发。
    /// </summary>
    /// <param name="line">产线块。</param>
    /// <param name="stationIndex">工站序号；-1 表示整线。</param>
    /// <param name="command">动作。</param>
    /// <remarks>
    /// 下发不了就不开确认框——那个框是用来问「真要让设备动吗」的，
    /// 而这里根本动不了，直接把原因摆到结果条上。
    /// <para>
    /// 唯独<b>「没连上」要放行</b>：下发路径会先去连一次再写。这一层拦掉的话，
    /// 「点启动先连接」就永远走不到——Web 端曾经犯过这个错：「停止」不过弹窗
    /// 所以能连上，「启动」过弹窗反而被自己拦死。
    /// </para>
    /// </remarks>
    private void Ask(LineBlock line, int stationIndex, MesCommand command) {
        if (line == null || line.Source == null) return;

        MesLine l = line.Source;
        bool whole = stationIndex < 0;

        if (!whole && stationIndex >= l.Stations.Count) return;

        MesControlCheck check = whole
            ? Pick(l.Controls, command)
            : Pick(l.Stations[stationIndex].Controls, command);

        if (!check.Allowed && check.Block != MesBlock.Offline) {
            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = check.Reason;
            return;
        }

        CommandAsk ask = new CommandAsk {
            Command = command,
            Target = whole ? l.Name + " · 整线" : l.Name + " · " + l.Stations[stationIndex].Name,
            Detail = check.Reason,
            Stations = whole ? StationList(l, command) : "",
            Warnings = WarningsFor(command),
        };

        if (Confirm != null && !Confirm(ask)) return;

        Send(l.Id, stationIndex, command);
    }

    /// <summary>
    /// 确认框里的警示句。
    /// </summary>
    /// <param name="command">动作。</param>
    /// <returns>警示句列表。</returns>
    /// <remarks>
    /// 启动按下去之后不会停，这件事必须<b>按之前</b>就说清楚——一个按完还会
    /// 自己继续发指令、而且没有期限的按钮，操作员有权在按下前知道它会一直发到什么时候。
    /// </remarks>
    public static IReadOnlyList<string> WarningsFor(MesCommand command) {
        if (command == MesCommand.Start) {
            return new List<string> {
                "上面列出的设备会同时开始动作。确认现场无人在这些设备的行程内，防护门已关闭。",
                "按下之后这个状态会一直保持住：每 5 秒核一次，工站掉出运行状态（掉线、断电重启、"
                    + "被现场停掉）就重新下发，没有期限——断电检修的设备再上电时也会被自动启动。"
                    + "报警的工站会退出保持，清除报警后要重新按一次；按「停止」「复位」或「撤销保持」可随时解除。",
            };
        }

        return new List<string> {
            "复位会清除已锁存的故障。故障原因若未排除，设备可能随即再次动作。",
        };
    }

    /// <summary>
    /// 整线下发时逐个列出会动的工站。
    /// </summary>
    /// <param name="line">产线快照。</param>
    /// <param name="command">动作。</param>
    /// <returns>形如「将动作：A、B  ·  先连接再动作：C  ·  跳过：D」。</returns>
    /// <remarks>
    /// 「没连上」不是跳过，是会先去连一次。列到跳过里，操作员会以为这几台
    /// 不会动，而它们连上之后照样动——确认框问的正是「这些设备周围有没有人」，
    /// 答错了就白问了。
    /// </remarks>
    public static string StationList(MesLine line, MesCommand command) {
        List<string> go = new List<string>();
        List<string> retry = new List<string>();
        List<string> skip = new List<string>();

        foreach (MesStation s in line.Stations) {
            MesControlCheck c = Pick(s.Controls, command);

            if (c.Allowed) go.Add(s.Name);
            else if (c.Block == MesBlock.Offline) retry.Add(s.Name);
            else skip.Add(s.Name);
        }

        List<string> parts = new List<string>();
        if (go.Count > 0) parts.Add("将动作：" + string.Join("、", go));
        if (retry.Count > 0) parts.Add("先连接再动作：" + string.Join("、", retry));
        if (skip.Count > 0) parts.Add("跳过：" + string.Join("、", skip));

        return parts.Count > 0 ? string.Join("  ·  ", parts) : "将动作：（无）";
    }

    /// <summary>取某个动作对应的那一项可用性。</summary>
    /// <param name="c">三个按钮的可用性。</param>
    /// <param name="command">动作。</param>
    /// <returns>对应的那一项。</returns>
    private static MesControlCheck Pick(MesControls c, MesCommand command) {
        switch (command) {
            case MesCommand.Start: return c.Start;
            case MesCommand.Stop: return c.Stop;
            default: return c.Reset;
        }
    }

    /// <summary>
    /// 下发一个动作。
    /// </summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="stationIndex">工站序号；-1 表示整线。</param>
    /// <param name="command">动作。</param>
    /// <remarks>
    /// 即发即忘：下发是异步的，界面不等它。等待会把界面卡住——
    /// 而整线下发要挨个连十台设备，最坏情况是十次超时叠加。
    /// </remarks>
    private void Send(string lineId, int stationIndex, MesCommand command) {
        if (string.IsNullOrEmpty(lineId) || Busy) return;

        _ = SendAsync(lineId, stationIndex, command);
    }

    /// <summary>真正的下发。</summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="stationIndex">工站序号；-1 表示整线。</param>
    /// <param name="command">动作。</param>
    private async Task SendAsync(string lineId, int stationIndex, MesCommand command) {
        Busy = true;

        try {
            MesControlOutcome r = await _control.ExecuteAsync(lineId, stationIndex, command).ConfigureAwait(true);

            OutcomeLevel = r.Level;
            Outcome = r.Message;
        } catch (Exception ex) {
            // 下发路径上的异常绝不能静默：操作员会以为指令发出去了。
            // MesControlService 内部已经把可预期的失败包成 Outcome，走到这里的是真正的意外
            _log?.Error(Cat, "下发时发生意外异常: " + ex.Message, ex);

            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "下发失败：" + ex.Message;
        } finally {
            Busy = false;
        }

        Rebuild();
    }

    /// <summary>确认一条报警。</summary>
    /// <param name="a">被确认的报警。</param>
    private void AckAlarm(AlarmTile a) {
        if (a == null) return;

        _mes.Acknowledge(a.Id);
        Rebuild();
    }

    /// <summary>
    /// 记录列表是不是真的变了。
    /// </summary>
    /// <remarks>
    /// 比条数 + 首条引用：记录条目生成之后就不再改动，而且新的总是插在最前，
    /// 所以这两样一致就说明没有新记录。逐条比对没必要，每个轮询周期都要跑一次。
    /// </remarks>
    /// <param name="incoming">这一帧的记录。</param>
    private bool HistoryChanged(IReadOnlyList<MesAlarmLog> incoming) {
        if (incoming == null) return History.Count > 0;
        if (incoming.Count != History.Count) return true;
        if (incoming.Count == 0) return false;

        return !ReferenceEquals(incoming[0], History[0]);
    }

    /// <summary>确认全部报警。</summary>
    private void AckAll() {
        foreach (AlarmTile a in Alarms.ToList())
            _mes.Acknowledge(a.Id);

        Rebuild();
    }

    /// <summary>撤销某条线上的指令保持。</summary>
    /// <param name="line">产线块。</param>
    private void CancelHold(LineBlock line) {
        if (line == null) return;

        _control.CancelHold(line.Id);
        Rebuild();
    }

    /// <summary>
    /// 把某个参数的值写到各工站。
    /// </summary>
    /// <param name="p">参数行。</param>
    /// <remarks>
    /// 写成功才<b>清空输入框</b>。不清的话那个值会一直留在框里，看起来像
    /// 「当前设定值」——而它只是上一次输入的残留。失败时留着，人改一下就能重发。
    /// </remarks>
    private void WriteParam(ParamTile p) {
        if (p == null || Busy) return;

        string value = (p.Input ?? "").Trim();
        if (value.Length == 0) {
            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "请先填写「" + p.Name + "」要下发的值";
            return;
        }

        _ = WriteParamAsync(p, value);
    }

    /// <summary>真正的参数下发。</summary>
    /// <param name="p">参数行。</param>
    /// <param name="value">要写的值。</param>
    private async Task WriteParamAsync(ParamTile p, string value) {
        Busy = true;

        try {
            MesControlOutcome r = await _control.WriteParamAsync(p.LineId, p.Id, value).ConfigureAwait(true);

            OutcomeLevel = r.Level;
            Outcome = r.Message;

            if (r.Success) p.Input = "";
        } catch (Exception ex) {
            _log?.Error(Cat, "参数下发时发生意外异常: " + ex.Message, ex);

            OutcomeLevel = MesOutcomeLevel.Error;
            Outcome = "参数下发失败：" + ex.Message;
        } finally {
            Busy = false;
        }

        Rebuild();
    }

    /// <summary>统一通知所有命令重算可用性。</summary>
    private void RaiseCanExecuteChanged() {
        StartCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        ResetCommand.RaiseCanExecuteChanged();
        StationStartCommand.RaiseCanExecuteChanged();
        StationStopCommand.RaiseCanExecuteChanged();
        StationResetCommand.RaiseCanExecuteChanged();
        AckAllCommand.RaiseCanExecuteChanged();
        WriteParamCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 保持状态变了。
    /// </summary>
    /// <remarks><b>来自后台线程</b>（保持循环），必须切回 UI 线程。</remarks>
    private void OnHoldChanged() {
        Application app = Application.Current;

        // 退出途中 Application.Current 会变成 null；此时界面已经不在了
        if (app == null) return;

        if (app.Dispatcher.CheckAccess())
            Refresh();
        else
            app.Dispatcher.BeginInvoke(new Action(Refresh));
    }

    /// <summary>退订保持事件。</summary>
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        _control.Changed -= OnHoldChanged;
    }
}

/// <summary>一条产线：.line。</summary>
public sealed class LineBlock : ViewModelBase {

    /// <summary>产线 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>最近一次的快照，确认框要从这里取工站清单。</summary>
    public MesLine Source { get; private set; }

    /// <summary>产线名。</summary>
    public string Name { get; private set; } = "";

    /// <summary>线主控一句话；没选线主控时说由工站推导。</summary>
    public string ControllerText { get; private set; } = "";

    /// <summary>形如「3 站 · 0 在线」。</summary>
    public string StationSummary { get; private set; } = "";

    /// <summary>状态徽标文字。</summary>
    public string BadgeText { get; private set; } = "";

    /// <summary>状态徽标档位。</summary>
    public BadgeKind Badge { get; private set; }

    /// <summary>状态徽标的悬停说明。</summary>
    public string BadgeWhy { get; private set; } = "";

    /// <summary>启动是否点亮（保持中）。</summary>
    public bool StartLit { get; private set; }

    /// <summary>停止是否点亮（保持中）。</summary>
    public bool StopLit { get; private set; }

    /// <summary>启动按钮提示。</summary>
    public string StartReason { get; private set; } = "";

    /// <summary>停止按钮提示。</summary>
    public string StopReason { get; private set; } = "";

    /// <summary>复位按钮提示。</summary>
    public string ResetReason { get; private set; } = "";

    /// <summary>
    /// 三个都下发不了时摆在按钮旁边的那句话；能下发时为空串。
    /// </summary>
    /// <remarks>
    /// 按下去也会说同一件事，但那要按一下才知道——而这一句在按之前就看得见。
    /// </remarks>
    public string WhyText { get; private set; } = "";

    /// <summary>那句话该链到哪一页。</summary>
    public WhyGoto WhyGoto { get; private set; }

    /// <summary>那句话的可见性。</summary>
    public Visibility WhyVisibility => WhyText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>这条线上仍然成立的报警数。</summary>
    public int AlarmCount { get; private set; }

    /// <summary>有未确认报警时整块描红边。</summary>
    public bool HasAlarm => AlarmCount > 0;

    /// <summary>班次指标。</summary>
    public MesKpi Kpi { get; private set; } = new MesKpi();

    /// <summary>形如「工艺流 · 3 站」。</summary>
    public string FlowTitle { get; private set; } = "";

    /// <summary>工站卡片。</summary>
    public ObservableCollection<StationTile> Stations { get; } = new ObservableCollection<StationTile>();

    /// <summary>可下发参数。</summary>
    public ObservableCollection<ParamTile> Params { get; } = new ObservableCollection<ParamTile>();

    /// <summary>没有参数时不占位置。</summary>
    public Visibility ParamsVisibility => Params.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>离散设备。</summary>
    public ObservableCollection<SoloTile> Solo { get; } = new ObservableCollection<SoloTile>();

    /// <summary>
    /// 卡片区要画的东西：各台离散设备，末尾一张虚线「添加离散设备」卡。
    /// </summary>
    /// <remarks>
    /// 添加入口放在网格末尾、与卡片同排：新卡片会出现在那个位置，操作与结果在同一处。
    /// 与设备管理页的 AddDeviceMarker 同一个做法。
    /// </remarks>
    public ObservableCollection<object> SoloCards { get; } = new ObservableCollection<object>();

    /// <summary>离散设备数。</summary>
    public int SoloCount => Solo.Count;

    /// <summary>离散设备区是否折叠。</summary>
    /// <remarks>
    /// 离散设备只是监视、不参与节拍。盯产线的时候这一块是干扰，
    /// 排查某台变频器时才需要展开。折叠状态由 ViewModel 记着，见 _collapsedSolo。
    /// </remarks>
    public bool SoloCollapsed { get; private set; }

    /// <summary>离散设备卡片区的可见性（折叠时收起，头部仍在）。</summary>
    public Visibility SoloBodyVisibility => SoloCollapsed ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>折叠标记：▶ 已收起 / ▼ 已展开。</summary>
    public string SoloToggleGlyph => SoloCollapsed ? "▶" : "▼";

    /// <summary>设置折叠状态。</summary>
    /// <param name="collapsed">true 为收起。</param>
    public void SetSoloCollapsed(bool collapsed) {
        if (SoloCollapsed == collapsed) return;

        SoloCollapsed = collapsed;
        OnPropertyChanged(nameof(SoloCollapsed));
        OnPropertyChanged(nameof(SoloBodyVisibility));
        OnPropertyChanged(nameof(SoloToggleGlyph));
    }

    /// <summary>这条线在不在保持中。</summary>
    public bool Holding { get; private set; }

    /// <summary>保持横幅可见性。</summary>
    public Visibility HoldVisibility => Holding ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 保持横幅上的一句话。
    /// </summary>
    /// <remarks>
    /// 启动与停止的数字<b>分开报</b>：整线按了启动、又把其中一站单独按停之后，
    /// 这条线上同时存在两种相反的意图，合成一个数字会让操作员以为整条线
    /// 都在往同一个方向走。
    /// </remarks>
    public string HoldText { get; private set; } = "";

    /// <summary>还没到位、正在继续下发的工站。</summary>
    public string HoldPending { get; private set; } = "";

    /// <summary>全部到位时不显示「未到位」那一行。</summary>
    public Visibility HoldPendingVisibility =>
        HoldPending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>用新快照刷新这一条线。</summary>
    /// <param name="l">产线快照。</param>
    /// <param name="hold">这条线上的保持；没有时为 null。</param>
    /// <param name="alarmCount">这条线上仍然成立的报警数。</param>
    public void Apply(MesLine l, MesHold hold, int alarmCount) {
        Id = l.Id;
        Source = l;
        Name = l.Name;
        ControllerText = l.Controller.Length == 0
            ? "未选线主控 · 整线状态由工站推导"
            : "线主控 " + l.Controller + " · " + l.ControllerEndpoint;
        StationSummary = l.Stations.Count + " 站 · " + l.OnlineCount + " 在线";
        FlowTitle = "工艺流 · " + l.Stations.Count + " 站";
        AlarmCount = alarmCount;
        Kpi = l.Kpi;

        ApplyBadge(l, hold);

        StartLit = hold != null && hold.StartHeld > 0;
        StopLit = hold != null && hold.StopHeld > 0;
        StartReason = l.Controls.Start.Reason;
        StopReason = l.Controls.Stop.Reason;
        ResetReason = l.Controls.Reset.Reason;

        ApplyWhy(l);
        ApplyHold(hold);

        SyncStations(l, hold);
        SyncParams(l);
        SyncSolo(l);

        // 属性多，统一通知一遍即可：这个对象每秒刷一次，逐个比较的收益不大
        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// 状态徽标：报警 › 保持中的指令 › 读回来的状态。
    /// </summary>
    /// <param name="l">产线快照。</param>
    /// <param name="hold">保持；可为 null。</param>
    /// <remarks>
    /// 报警排第一是因为它要人到现场；保持排在读数之前，是因为
    /// 「发了启动但还没跑起来」和「本来就没发过」必须分得开。
    /// </remarks>
    private void ApplyBadge(MesLine l, MesHold hold) {
        string[] bad = l.Stations.Where(s => s.State == MesState.Alarm).Select(s => s.Name).ToArray();

        if (bad.Length > 0) {
            Badge = BadgeKind.Alarm;
            BadgeText = "报警";
            BadgeWhy = "工站报警：" + string.Join("、", bad)
                + "。报警的工站已退出启动保持——清除报警后要重新按一次「启动」。";
            return;
        }

        if (hold == null || l.State is MesState.Unknown or MesState.Offline || (hold.StartHeld == 0 && hold.StopHeld == 0)) {
            Badge = FromState(l.State);
            BadgeText = MesDisplay.Code(l.State);
            BadgeWhy = l.State is MesState.Unknown or MesState.Offline
                ? "正在等待新鲜的状态读数。"
                : "这条线现在没有保持中的指令，徽标显示的是状态点位读回来的状态。"
                + "按「启动」或「停止」之后，MES 会一直把这条线维持在那个状态上。";
            return;
        }

        bool pending = hold.Pending.Count > 0;

        if (hold.StartHeld > 0 && hold.StopHeld > 0) {
            Badge = BadgeKind.Mixed;
            BadgeText = "启停并存";
        } else if (hold.StartHeld > 0) {
            Badge = pending ? BadgeKind.Going : BadgeKind.Run;
            BadgeText = pending ? "启动中" : "已启动";
        } else {
            Badge = pending ? BadgeKind.Halting : BadgeKind.Stop;
            BadgeText = pending ? "停止中" : "已停止";
        }

        BadgeWhy = "保持中：" + HoldWhat(hold) + "；已保持 " + hold.Elapsed + "，已重发 " + hold.Round + " 轮。"
            + (pending ? "未到位：" + string.Join("、", hold.Pending) : "全部已到位。");
    }

    /// <summary>读回来的状态对应哪一档徽标。</summary>
    /// <param name="s">状态。</param>
    /// <returns>徽标档位。</returns>
    private static BadgeKind FromState(MesState s) {
        switch (s) {
            case MesState.Run: return BadgeKind.Run;
            case MesState.Stop: return BadgeKind.Stop;
            case MesState.Alarm: return BadgeKind.Alarm;
            default: return BadgeKind.Off;
        }
    }

    /// <summary>
    /// 三个按钮都下发不了时的那句话。
    /// </summary>
    /// <param name="l">产线快照。</param>
    /// <remarks>
    /// 按<b>原因分类</b>数，不能按「不能按」数。Web 端曾经把所有不能下发的站
    /// 一律算成没配点位，于是一条点位早就配全、只是设备没连上的产线，
    /// 被提示成「3 站未配启停点位」——人跑去配置页翻了半天，那里什么都不缺。
    /// </remarks>
    private void ApplyWhy(MesLine l) {
        WhyText = "";
        WhyGoto = WhyGoto.None;

        if (!l.Controls.None) return;

        if (l.Stations.Count == 0) {
            WhyText = "还没有工站，去添加 ›";
            WhyGoto = WhyGoto.Lines;
            return;
        }

        int n = Count(l, MesBlock.Unbound);
        if (n > 0) { WhyText = n + " 站未配启动点位，去配置 ›"; WhyGoto = WhyGoto.Lines; return; }

        n = Count(l, MesBlock.VariableGone);
        if (n > 0) { WhyText = n + " 站的启动变量已被删除，去重选 ›"; WhyGoto = WhyGoto.Lines; return; }

        n = Count(l, MesBlock.ReadOnly);
        if (n > 0) { WhyText = n + " 站的启动变量是只读的，去改方向 ›"; WhyGoto = WhyGoto.Variables; return; }

        n = Count(l, MesBlock.Offline);
        if (n > 0) { WhyText = n + " 站未连接，去连接设备 ›"; WhyGoto = WhyGoto.Devices; return; }

        WhyText = "暂时不能下发";
    }

    /// <summary>这条线上有几站卡在同一类原因上。</summary>
    /// <param name="l">产线快照。</param>
    /// <param name="block">原因。</param>
    /// <returns>站数。</returns>
    private static int Count(MesLine l, MesBlock block) =>
        l.Stations.Count(s => s.Controls.Start.Block == block);

    /// <summary>同步保持横幅。</summary>
    /// <param name="h">保持；可为 null。</param>
    private void ApplyHold(MesHold h) {
        Holding = h != null && (h.StartHeld > 0 || h.StopHeld > 0);

        if (!Holding) {
            HoldText = "";
            HoldPending = "";
            return;
        }

        HoldText = "指令保持中：" + HoldWhat(h) + "　已保持 " + h.Elapsed + "，第 " + h.Round + " 轮";
        HoldPending = h.Pending.Count == 0 ? "" : "未到位：" + string.Join("、", h.Pending);
    }

    /// <summary>形如「启动 4 站 · 停止 1 站」。</summary>
    /// <param name="h">保持。</param>
    /// <returns>一句话。</returns>
    private static string HoldWhat(MesHold h) {
        List<string> parts = new List<string>();
        if (h.StartHeld > 0) parts.Add("启动 " + h.StartHeld + " 站");
        if (h.StopHeld > 0) parts.Add("停止 " + h.StopHeld + " 站");
        return parts.Count > 0 ? string.Join(" · ", parts) : "（无工站）";
    }

    /// <summary>同步工站卡片：按下标对齐，第 N 站永远是第 N 站。</summary>
    /// <param name="l">产线快照。</param>
    /// <param name="hold">保持；可为 null。</param>
    private void SyncStations(MesLine l, MesHold hold) {
        while (Stations.Count > l.Stations.Count) Stations.RemoveAt(Stations.Count - 1);
        while (Stations.Count < l.Stations.Count) Stations.Add(new StationTile());

        for (int i = 0; i < l.Stations.Count; i++) {
            MesCommand held = MesCommand.Reset;
            bool isHeld = hold != null && hold.Stations.TryGetValue(l.Stations[i].Index, out held);

            // 连接线：前一站离线或本站离线时画灰，本站报警画红，否则绿
            MesState prev = i > 0 ? l.Stations[i - 1].State : MesState.Run;

            Stations[i].Apply(l.Id, l.Stations[i], isHeld ? held : (MesCommand?)null, i > 0, prev);
        }
    }

    /// <summary>
    /// 同步参数行：按 Id 对齐，只更新回显，<b>不碰输入框</b>。
    /// </summary>
    /// <param name="l">产线快照。</param>
    private void SyncParams(MesLine l) {
        for (int i = Params.Count - 1; i >= 0; i--) {
            if (!l.Params.Any(p => p.Id == Params[i].Id))
                Params.RemoveAt(i);
        }

        foreach (MesParam p in l.Params) {
            ParamTile tile = Params.FirstOrDefault(t => t.Id == p.Id);

            if (tile == null) {
                tile = new ParamTile();
                Params.Add(tile);
            }

            tile.Apply(l.Id, p);
        }
    }

    /// <summary>同步离散设备。</summary>
    /// <param name="l">产线快照。</param>
    private void SyncSolo(MesLine l) {
        bool countChanged = Solo.Count != l.Solo.Count;

        while (Solo.Count > l.Solo.Count) Solo.RemoveAt(Solo.Count - 1);
        while (Solo.Count < l.Solo.Count) Solo.Add(new SoloTile());

        for (int i = 0; i < l.Solo.Count; i++)
            Solo[i].Apply(l.Solo[i], l.Id);

        // 卡片集合只在台数变了时重排：台数不变时里面是同一批对象，已经就地刷新过了
        if (countChanged || SoloCards.Count != Solo.Count + 1) {
            SoloCards.Clear();
            foreach (SoloTile t in Solo) SoloCards.Add(t);
            SoloCards.Add(SoloAddMarker.Instance);
        }
    }
}

/// <summary>工艺流上的一张工站卡片：.st。</summary>
public sealed class StationTile : ViewModelBase {

    /// <summary>所属产线 Id，单站下发时要带上。</summary>
    public string LineId { get; private set; } = "";

    /// <summary>工站序号，下发时按它定位。</summary>
    public int Index { get; private set; }

    /// <summary>设备名。</summary>
    public string Name { get; private set; } = "";

    /// <summary>协议 / 型号。</summary>
    public string Model { get; private set; } = "";

    /// <summary>状态。</summary>
    public MesState State { get; private set; }

    /// <summary>状态的英文短标。</summary>
    public string StateCode => MesDisplay.Code(State);

    /// <summary>
    /// 状态下方那行补充说明；空时给一条短横。
    /// </summary>
    /// <remarks>
    /// 这一行始终占位：空着时不留高度的话，同一排卡片会高低不齐，
    /// 工艺流看起来像断了。
    /// </remarks>
    public string SubText { get; private set; } = "—";

    /// <summary>该站活动报警数。</summary>
    public int AlarmCount { get; private set; }

    /// <summary>这些报警里有没有「严重」。角标据此选红还是橙。</summary>
    /// <remarks>两级一个颜色的话，配了级别等于没配——远看一眼工艺流，
    /// 分不出哪站是「要停机」哪站是「留意一下」。</remarks>
    public bool AlarmCritical { get; private set; }

    /// <summary>没有报警时不显示角标。</summary>
    public Visibility AlarmVisibility => AlarmCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 这一站自己保持着启动。
    /// </summary>
    /// <remarks>
    /// 看的是<b>这一站</b>的保持，不跟着整线画：整条线保持着启动、其中一站被
    /// 单独按停，是现场常态（那一站有人在处理料）。跟着整线画的话，这张卡片会
    /// 亮着「启」，而它实际上正被保持在停止上。
    /// </remarks>
    public bool StartLit { get; private set; }

    /// <summary>这一站自己保持着停止。</summary>
    public bool StopLit { get; private set; }

    /// <summary>启动按钮提示。</summary>
    public string StartReason { get; private set; } = "";

    /// <summary>停止按钮提示。</summary>
    public string StopReason { get; private set; } = "";

    /// <summary>复位按钮提示。</summary>
    public string ResetReason { get; private set; } = "";

    /// <summary>左边要不要画连接线（第一站不画）。</summary>
    public Visibility ConnectorVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>连接线的状态：离线灰、报警红、否则绿。</summary>
    public MesState ConnectorState { get; private set; }

    /// <summary>用新快照刷新这张卡片。</summary>
    /// <param name="lineId">所属产线 Id。</param>
    /// <param name="s">工站快照。</param>
    /// <param name="held">这一站保持着的指令；没有时为 null。</param>
    /// <param name="hasPrev">左边有没有前一站。</param>
    /// <param name="prev">前一站的状态。</param>
    public void Apply(string lineId, MesStation s, MesCommand? held, bool hasPrev, MesState prev) {
        LineId = lineId;
        Index = s.Index;
        Name = s.Name;
        Model = s.Model;
        State = s.State;
        SubText = s.SubText.Length > 0 ? s.SubText : "—";
        AlarmCount = s.AlarmCount;
        AlarmCritical = s.AlarmCritical;
        StartLit = held == MesCommand.Start;
        StopLit = held == MesCommand.Stop;
        StartReason = s.Controls.Start.Reason;
        StopReason = s.Controls.Stop.Reason;
        ResetReason = s.Controls.Reset.Reason;

        ConnectorVisibility = hasPrev ? Visibility.Visible : Visibility.Collapsed;
        ConnectorState =
            s.State == MesState.Alarm ? MesState.Alarm
            : s.State is MesState.Offline or MesState.Unknown || prev is MesState.Offline or MesState.Unknown ? MesState.Offline
            : MesState.Run;

        OnPropertyChanged(string.Empty);
    }
}

/// <summary>离散设备卡片区末尾那张「添加」卡的占位对象；模板按类型认它。</summary>
public sealed class SoloAddMarker {

    /// <summary>唯一实例：它只是个标记。</summary>
    public static readonly SoloAddMarker Instance = new SoloAddMarker();

    /// <summary>私有构造，只允许 <see cref="Instance"/>。</summary>
    private SoloAddMarker() { }
}

/// <summary>不参与启停的离散设备。</summary>
public sealed class SoloTile : ViewModelBase {

    /// <summary>所属产线 Id；编辑时要知道改的是哪条线上的这台。</summary>
    public string LineId { get; private set; } = "";

    /// <summary>设备 RouteId。</summary>
    public string RouteId { get; private set; } = "";

    /// <summary>设备名。</summary>
    public string Name { get; private set; } = "";

    /// <summary>型号与连接。</summary>
    public string Meta { get; private set; } = "";

    /// <summary>采集周期与上次读取时刻。</summary>
    public string PollText { get; private set; } = "";

    /// <summary>值是不是陈旧的。</summary>
    public bool Stale { get; private set; }

    /// <summary>该设备的实时值。</summary>
    public ObservableCollection<MesValue> Values { get; } = new ObservableCollection<MesValue>();

    /// <summary>用新快照刷新。</summary>
    /// <param name="d">离散设备快照。</param>
    /// <param name="lineId">所属产线 Id。</param>
    public void Apply(MesSoloDevice d, string lineId) {
        LineId = lineId ?? "";
        RouteId = d.Id;
        Name = d.Name;
        Meta = d.Meta;
        PollText = d.PollText;
        Stale = d.Stale;

        // 值是纯展示的小结构，没有选中态也没有输入框，整体重建无害
        Values.Clear();
        foreach (MesValue v in d.Values)
            Values.Add(v);

        OnPropertyChanged(string.Empty);
    }
}

/// <summary>报警列表上的一条。</summary>
public sealed class AlarmTile : ViewModelBase {

    /// <summary>报警 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>标题。</summary>
    public string Title { get; private set; } = "";

    /// <summary>严重度。</summary>
    public MesSeverity Severity { get; private set; }

    /// <summary>严重度的中文名。</summary>
    public string SeverityText => MesDisplay.SeverityText(Severity);

    /// <summary>出处，形如「SMT-16线 · 第 3 站 贴片机」。</summary>
    public string Where { get; private set; } = "";

    /// <summary>发生时刻与已持续时长。</summary>
    public string When { get; private set; } = "";

    /// <summary>报警代码。</summary>
    public string Code { get; private set; } = "";

    /// <summary>报警描述。</summary>
    public string Description { get; private set; } = "";

    /// <summary>有没有人确认过。</summary>
    public bool Acked { get; private set; }

    /// <summary>确认状态的一句话。</summary>
    public string AckText => Acked ? "已确认" : "待确认";

    /// <summary>关联实时值。</summary>
    public ObservableCollection<MesRelatedValue> Related { get; } = new ObservableCollection<MesRelatedValue>();

    /// <summary>处理建议。</summary>
    public ObservableCollection<string> Advice { get; } = new ObservableCollection<string>();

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
            ? a.LineName + " · 第 " + (a.StationIndex + 1) + " 站 " + a.StationName
            : a.LineName;

        When = a.RaisedAt + " · 已持续 " + a.DurationText
            + (a.Observation.Length > 0 ? " · " + a.Observation : "");

        Related.Clear();
        foreach (MesRelatedValue r in a.Related) Related.Add(r);

        Advice.Clear();
        foreach (string s in a.Advice) Advice.Add(s);

        OnPropertyChanged(string.Empty);
    }
}

/// <summary>可下发参数的一行：.line-params .pm。</summary>
public sealed class ParamTile : ViewModelBase {

    /// <summary>所属产线 Id，下发时要带上。</summary>
    public string LineId { get; private set; } = "";

    /// <summary>参数 Id。</summary>
    public string Id { get; private set; } = "";

    /// <summary>参数名。</summary>
    public string Name { get; private set; } = "";

    /// <summary>单位。</summary>
    public string Unit { get; private set; } = "";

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
    /// 各工站读回来的当前值。
    /// </summary>
    /// <remarks>
    /// 是<b>读回来的</b>，不是上次发的：下发成功只说明那一帧写进去了，
    /// PLC 采纳没有、有没有被人在 HMI 上改回去，只有读回来才知道。
    /// </remarks>
    public string ValueText { get; private set; } = "—";

    /// <summary>各工站的值不一致。</summary>
    public bool Mixed { get; private set; }

    /// <summary>指定了这个参数的工站数。</summary>
    public int BoundCount { get; private set; }

    /// <summary>一个工站都没指定时不能下发。</summary>
    public bool CanWrite => BoundCount > 0;

    /// <summary>下发按钮旁边的提示。</summary>
    public string WriteHint =>
        BoundCount > 0
            ? "写到这条线上 " + BoundCount + " 个指定了变量的工站"
            : "还没有工站指定这个参数，去产线配置页指定";

    /// <summary>回显的悬停说明：各站不一致时说是哪几站。</summary>
    public string ValueWhy { get; private set; } = "";

    /// <summary>用新快照刷新这一行。</summary>
    /// <param name="lineId">所属产线 Id。</param>
    /// <param name="p">参数快照。</param>
    public void Apply(string lineId, MesParam p) {
        LineId = lineId;
        Id = p.Id;
        Name = p.Name;
        Unit = p.Unit;
        ValueText = p.ValueText;
        Mixed = p.Mixed;
        BoundCount = p.BoundCount;
        ValueWhy = p.Mixed
            ? "各工站读回来的值不一致：" + string.Join("，", p.Stations.Where(s => s.Bound).Select(s => s.Name + " " + s.ValueText))
            : "各工站读回来的当前值";

        // Input 不在这里——见 Input 的注释
        OnPropertyChanged(nameof(LineId));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Unit));
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(Mixed));
        OnPropertyChanged(nameof(BoundCount));
        OnPropertyChanged(nameof(CanWrite));
        OnPropertyChanged(nameof(WriteHint));
        OnPropertyChanged(nameof(ValueWhy));
    }
}
