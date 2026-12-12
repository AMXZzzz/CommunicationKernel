// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesModels.cs
// 层级: UI 层 — MES 监控的视图模型
// 作用: 描述监控页要渲染的东西，与「这些值从哪来」彻底解耦。
//
// 为什么单独建一层模型：
//   监控页要展示的概念——产线、工艺流工站、离散设备、活动报警——在现有的
//   设备表和变量表里<b>一个都不存在</b>。设备表只知道路由、协议、端点，
//   变量表只知道地址和读值，没有任何地方记录「谁在哪条线上、排第几站、
//   哪个点位代表运行状态」。
//
//   所以先把页面要的形状定下来，由 IMesDataSource 提供数据。
//   实现是 MesDataSource：它读 web-lines.json 的编排、变量表的实时值，
//   算出这里的形状。页面不认识那两份数据，只认这些类型。
//
// 这些类型<b>只是形状</b>，不含任何业务规则，也不碰通讯层。
// -----------------------------------------------------------------------------

using System.Globalization;
using System.Text.Json.Serialization;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>产线或工站的运行状态。</summary>
/// <remarks>
/// 四档而不是「在线/离线」两档：现场真正要分开处置的是四种情况——
/// 在跑、被人停了、报警停机、根本连不上。合成两档会让「有人按了急停」
/// 和「网线掉了」显示成同一个样子。
/// </remarks>
public enum MesState
{
    /// <summary>运行中。</summary>
    Run,

    /// <summary>已停止。设备在线，但没有在生产——多为人工停机或等料。</summary>
    Stop,

    /// <summary>报警。需要处理并确认后才能复位。</summary>
    Alarm,

    /// <summary>离线。通讯不通，此时其余数值一律是陈旧的。</summary>
    Offline,
    Unknown,
}

/// <summary>
/// 本页的数据有没有在流进来。工具栏右端那个指示只按它说话。
/// </summary>
/// <remarks>
/// 此前那里是一个呼吸的「实时」胶囊：只要没点「停止」、引擎在线就亮，
/// 哪怕本页一个点位都没开轮询、旁边写着「周期 未轮询」，
/// 或者设备全掉线、读数已经停了半分钟。它说的不是数据的状态，而是按钮的状态。
/// 与桌面版同名枚举同一套含义。
/// </remarks>
public enum MesFeed
{
    /// <summary>本页用到的点位一个都没开轮询——没有东西可「实时」。</summary>
    None,

    /// <summary>至少有一个点位的读值是新鲜的。</summary>
    Live,

    /// <summary>有开轮询的点位，但全部超过陈旧判据没有新读值（设备或引擎断了）。</summary>
    Stale,
}

/// <summary>报警严重度。</summary>
public enum MesSeverity
{
    /// <summary>预警。不停线，但要有人去看。</summary>
    Warning,

    /// <summary>严重。已经影响生产，必须处理并确认。</summary>
    Critical,
}

/// <summary>状态与严重度的显示辅助。</summary>
/// <remarks>
/// 集中在一处，避免页面里到处写 switch。多处各写一份时，
/// 加一档状态只会改到其中几处，剩下的静默落进 default 分支。
/// </remarks>
public static class MesDisplay
{
    /// <summary>状态的英文短标，工站卡上用。</summary>
    /// <remarks>
    /// 用英文缩写而不是中文：这一格宽度固定，四个中文字会换行；
    /// 而 RUN / STOP / ALARM 是设备面板上本来就印着的词，操作员认得。
    /// </remarks>
    public static string Code(MesState s) => s switch
    {
        MesState.Run => "RUN",
        MesState.Stop => "STOP",
        MesState.Alarm => "ALARM",
        MesState.Unknown => "状态未知",
        _ => "OFFLINE",
    };

    /// <summary>状态对应的 CSS 修饰类，与 base.css 中 .st / .state 下的类名一致。</summary>
    public static string Css(MesState s) => s switch
    {
        MesState.Run => "run",
        MesState.Stop => "stop",
        MesState.Alarm => "alarm",
        _ => "off",
    };

    /// <summary>严重度的中文名。</summary>
    public static string SeverityText(MesSeverity s) =>
        s == MesSeverity.Critical ? "严重" : "预警";
}

/// <summary>一条产线的班次指标。</summary>
/// <param name="OutputText">班次产量，已格式化。</param>
/// <param name="TargetText">班次目标，已格式化。</param>
/// <param name="YieldText">良率，已带百分号。</param>
/// <param name="CycleText">节拍，已带单位。</param>
/// <param name="DowntimeText">累计停机，形如 <c>00:08:25</c>。</param>
/// <remarks>
/// 五项全部存成<b>已格式化的字符串</b>而不是数值：这些量的小数位数、
/// 单位、千分位由现场习惯决定（有的线报秒、有的报 UPH），
/// 让数据源自己定好格式，页面不再二次加工，省得两边各改一次。
/// <para>
/// 产量与目标也是字符串，是为了能表达「没绑点位」——那种情况给一条短横，
/// 而不是一个看起来煞有介事的 0。0 会被当成「这条线今天一件没做」。
/// </para>
/// </remarks>
public sealed record MesKpi(
    string OutputText,
    string TargetText,
    string YieldText,
    string CycleText,
    string DowntimeText)
{
    public string UnobservedText { get; init; } = "—";
}

/// <summary>
/// 启动 / 停止 / 复位三个按钮此刻的可用性与提示。
/// </summary>
/// <param name="Start">启动按钮。</param>
/// <param name="Stop">停止按钮。</param>
/// <param name="Reset">复位按钮。</param>
/// <remarks>
/// 随快照一起算好交给页面，页面不去查点位配置——它只认 <see cref="MesSnapshot"/>，
/// 这条边界一破，监控页就得同时认识产线编排、变量表和路由表三份数据。
/// <para>
/// 这里的可用性只是<b>界面护栏</b>。真正的关口在下发之前再判一次，
/// 见 <c>MesControlGuard</c>：从这一帧渲染到操作员点下去之间，
/// 设备可能已经掉线了。
/// </para>
/// </remarks>
public sealed record MesControls(
    MesControlCheck Start,
    MesControlCheck Stop,
    MesControlCheck Reset)
{
    /// <summary>三个都不可用——整组按钮可以整体置灰。</summary>
    public bool None => !Start.Allowed && !Stop.Allowed && !Reset.Allowed;
}

/// <summary>工艺流上的一个工站。</summary>
/// <param name="Id">工站标识，用于 @key 与报警关联。</param>
/// <param name="Index">在本线工艺流里的序号，下发控制时用它定位。</param>
/// <param name="Name">工站名，例如「回流焊」。</param>
/// <param name="Model">设备型号或路由标识，显示在名字下方一行。</param>
/// <param name="State">当前状态。</param>
/// <param name="Online">
/// 这台设备此刻通不通。
/// </param>
/// <param name="SubText">主显值，例如产量、温度、良率。空串时该行留空占位。</param>
/// <param name="Controls">三个控制按钮的可用性。</param>
/// <param name="AlarmCount">该站未确认的报警条数，0 表示不显示角标。</param>
/// <remarks>
/// <paramref name="Online"/> 与 <paramref name="State"/> 是<b>两件事</b>，不能互相代替：
/// 前者是「链路通不通」，后者是「状态点位读出来是什么」。一台设备完全可以连得好好的，
/// 却因为没绑状态点位而显示 OFFLINE——它照样指挥得动。
/// <para>
/// 这两者曾被混用：产线头部的「N 站 · M 在线」按 <paramref name="State"/> 算，
/// 而按钮按链路算，于是同一屏上出现过「0 在线」和确认弹窗「向 2 个工站下发」并存。
/// </para>
/// </remarks>
public sealed record MesStation(
    string Id,
    int Index,
    string Name,
    string Model,
    MesState State,
    bool Online,
    string SubText,
    MesControls Controls,
    int AlarmCount = 0,
    bool AlarmCritical = false);

/// <summary>离散设备卡上的一个读数。</summary>
/// <param name="Label">名称，例如「输出频率」。</param>
/// <param name="Text">数值本身，已格式化。</param>
/// <param name="Unit">单位，可为空。</param>
public sealed record MesValue(string Label, string Text, string Unit = "");

/// <summary>
/// 归属某条线、但不在工艺流上的设备。
/// </summary>
/// <param name="Id">设备标识。</param>
/// <param name="Name">显示名。</param>
/// <param name="Meta">协议与连接信息，例如 <c>modbus-rtu · COM4 · 站 3</c>。</param>
/// <param name="PollText">轮询周期文案，例如 <c>500 ms</c>。</param>
/// <param name="Stale">读值是否已陈旧（最近一次读取失败或超时未更新）。</param>
/// <param name="Values">卡片上要显示的读数。</param>
/// <remarks>
/// 这类设备<b>只监视、不控制</b>：变频器、伺服、温湿度计这些挂在线上但不参与
/// 节拍的东西，给它们配启停按钮既没有意义，也是误触的来源。
/// 因此这个类型里没有 State——只有「读得到」和「读不到」，由 <paramref name="Stale"/> 表达。
/// </remarks>
public sealed record MesSoloDevice(
    string Id,
    string Name,
    string Meta,
    string PollText,
    bool Stale,
    IReadOnlyList<MesValue> Values);

/// <summary>报警详情里的一条时间线事件。</summary>
/// <param name="Time">时刻，形如 <c>02:42:10</c>。</param>
/// <param name="Text">发生了什么。</param>
public sealed record MesTimelineItem(string Time, string Text);

/// <summary>
/// 报警记录里的一条：已经不成立、但留着给人追溯的报警。
/// </summary>
/// <remarks>
/// 为什么不复用 <c>MesAlarm</c>：活动报警那个类型带着「关联实时数据」「处理建议」
/// 这些<b>此刻</b>才有意义的东西，记录里的那条早就过去了，再摆一份当时的实时值
/// 只会让人以为那是现在的数。记录只回答四个问题：什么报的、什么时候报的、
/// 什么时候好的、持续多久。
/// </remarks>
/// <param name="Id">规则 Id。同一条规则反复报警会有多条记录，Id 相同。</param>
/// <param name="Title">报警名称。</param>
/// <param name="Severity">级别。</param>
/// <param name="LineName">产线名。</param>
/// <param name="StationName">工站名。</param>
/// <param name="RaisedAt">报出来的时刻。</param>
/// <param name="ClearedAt">不再成立的时刻。</param>
/// <param name="DurationText">持续了多久。</param>
/// <param name="Code">报警代码。</param>
/// <param name="Reason">这条历史记录的结束原因，保留早期版本保存的原文。</param>
public sealed record MesAlarmLog(
    string Id,
    string Title,
    MesSeverity Severity,
    string LineName,
    string StationName,
    DateTime RaisedAt,
    DateTime ClearedAt,
    string DurationText,
    string Code,
    string Reason)
{
    /// <summary>报出来的时刻，当天只写时分秒，跨天带上日期。</summary>
    /// <remarks>
    /// 记录会落盘、跨重启留着，光一个 <c>14:22:07</c> 没法说明是哪天的——
    /// 查昨夜那班的故障时，这个区别就是全部。
    /// </remarks>
    [JsonIgnore]
    public string RaisedText => Stamp(RaisedAt);

    /// <summary>恢复的时刻，格式同 <see cref="RaisedText"/>。</summary>
    [JsonIgnore]
    public string ClearedText => Stamp(ClearedAt);

    private static string Stamp(DateTime t) =>
        t.Date == DateTime.Today
            ? t.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : t.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

/// <summary>一条活动报警。</summary>
/// <param name="Id">报警标识。</param>
/// <param name="Title">标题，操作员一眼要看懂的那句话。</param>
/// <param name="Severity">严重度。</param>
/// <param name="LineId">所属产线 Id，详情弹窗里「复位该设备」要用它定位。</param>
/// <param name="LineName">所属产线名。</param>
/// <param name="StationIndex">触发设备在工艺流里的序号；<c>-1</c> 表示产线级报警。</param>
/// <param name="StationName">触发设备名。</param>
/// <param name="RaisedAt">发生时刻，形如 <c>02:42:10</c>。</param>
/// <param name="DurationText">已持续时长，形如 <c>00:08:25</c>。</param>
/// <param name="Code">报警代码，排查时用来查手册。</param>
/// <param name="Description">报警描述。</param>
/// <param name="Facts">详情弹窗上方的事实格，键值对。</param>
/// <param name="Related">关联的实时数据行：名称 / 地址 / 当前值 / 单位。</param>
/// <param name="Advice">处理建议，按顺序执行。</param>
/// <param name="Timeline">事件时间线，第一条是触发点。</param>
/// <param name="Acked">是否已确认。已确认的仍留在列表里，直到复位。</param>
/// <remarks>
/// <c>Acked</c> 是可变的（<c>set</c>），这是本文件里唯一的例外：
/// 确认是操作员在页面上做的动作，要立刻反映在同一份对象上，
/// 否则抽屉里点了确认、详情弹窗里还显示「未确认」。
/// </remarks>
public sealed record MesAlarm(
    string Id,
    string Title,
    MesSeverity Severity,
    string LineId,
    string LineName,
    int StationIndex,
    string StationName,
    string RaisedAt,
    string DurationText,
    string Code,
    string Description,
    IReadOnlyList<MesValue> Facts,
    IReadOnlyList<MesRelatedValue> Related,
    IReadOnlyList<string> Advice,
    IReadOnlyList<MesTimelineItem> Timeline)
{
    public string Observation { get; init; } = "";
    /// <summary>是否已确认。</summary>
    public bool Acked { get; set; }
}

/// <summary>报警详情里的一行关联实时数据。</summary>
/// <param name="Name">变量名。</param>
/// <param name="Address">地址。</param>
/// <param name="Value">当前值。</param>
/// <param name="Unit">单位。</param>
/// <param name="Abnormal">是否为异常值，决定这一格是否标红。</param>
public sealed record MesRelatedValue(
    string Name,
    string Address,
    string Value,
    string Unit,
    bool Abnormal = false);

/// <summary>一条产线。</summary>
/// <param name="Id">产线标识。</param>
/// <param name="Name">产线名。</param>
/// <param name="Controller">
/// 整线控制器名；<b>空串表示没有</b>，那是常态。
/// </param>
/// <param name="ControllerEndpoint">整线控制器连接地址；没有控制器时为空串。</param>
/// <remarks>
/// 这两项是<b>可选</b>的。一条产线由一个个工站控制器组成，多数现场没有
/// 凌驾其上的那一台；有的现场才有一台线主控，用来提供整线状态点位与 KPI。
/// 启停复位与它无关——那是扇出到各工站的，见 <see cref="MesControls"/>。
/// </remarks>
/// <param name="State">整线状态。</param>
/// <param name="Kpi">班次指标。</param>
/// <param name="Stations">工艺流工站，<b>按工艺顺序</b>排列。</param>
/// <param name="Solo">线内离散设备。</param>
/// <remarks>
/// <paramref name="Stations"/> 的顺序就是画面上从左到右的顺序，
/// 这个顺序是工艺信息本身——上板机在回流焊后面是错的。
/// 因此排序责任在数据源，页面不得重排。
/// </remarks>
/// <summary>
/// 某个可下发参数在某一个工站上的现状。
/// </summary>
/// <param name="Name">工站显示名。</param>
/// <param name="Bound">这一站有没有为这个参数指定变量。没指定＝这一站没有这个参数。</param>
/// <param name="ValueText">读回来的当前值；读不到（没绑、离线、失败、陈旧）时是一条短横。</param>
/// <remarks>
/// 没有「在不在线」这一项：连不上时 <paramref name="ValueText"/> 本来就是短横，
/// 再单列一个布尔量，就成了同一件事的两处表达，迟早有一处忘了跟着改。
/// </remarks>
public sealed record MesParamStation(
    string Name,
    bool Bound,
    string ValueText);

/// <summary>
/// 一条产线上的一个可下发参数。
/// </summary>
/// <param name="Id">参数 Id。</param>
/// <param name="Name">参数名。</param>
/// <param name="Unit">单位，可为空。</param>
/// <param name="BoundCount">有多少个工站为它指定了变量。</param>
/// <param name="ValueText">各工站当前值；全都一样时就是那个值，不一样时见 <paramref name="Mixed"/>。</param>
/// <param name="Mixed">各工站读回来的值是否不一致。</param>
/// <param name="Stations">逐站明细，弹窗里用。</param>
/// <remarks>
/// 回显的是<b>设备上此刻的值</b>，不是「上次下发的值」。两者必须是前者：
/// 下发成功只说明那一帧写进去了，PLC 有没有采纳、有没有被人在 HMI 上改回去，
/// 只有读回来才知道。<paramref name="Mixed"/> 正是为了把「这条线上各站设定不一样」
/// 这件事摆到台面上——它通常意味着某一次下发漏了几站。
/// <para>
/// 值读得到与否取决于那条变量有没有开轮询，没开就是一条短横。
/// 这一点和工站状态点位是同一个规矩。
/// </para>
/// </remarks>
public sealed record MesParam(
    string Id,
    string Name,
    string Unit,
    int BoundCount,
    string ValueText,
    bool Mixed,
    IReadOnlyList<MesParamStation> Stations);

public sealed record MesLine(
    string Id,
    string Name,
    string Controller,
    string ControllerEndpoint,
    MesState State,
    MesKpi Kpi,
    MesControls Controls,
    IReadOnlyList<MesStation> Stations,
    IReadOnlyList<MesSoloDevice> Solo,
    IReadOnlyList<MesParam> Params)
{
    /// <summary>工艺流上还连得上的工站数。</summary>
    /// <remarks>
    /// 没有线主控时，产线头部用「N 站 · M 在线」代替控制器那一行——
    /// 它回答的是同一个问题：这条线现在能指挥得动几台。
    /// </remarks>
    public int OnlineCount => Stations.Count(s => s.Online);
}

/// <summary>监控页一次渲染要用到的全部数据。</summary>
/// <param name="Lines">全部产线。</param>
/// <param name="Alarms">全部活动报警，跨产线。</param>
/// <param name="PollText">采集周期文案。</param>
/// <param name="LastUpdate">上次更新时刻，形如 <c>08:30:59</c>。</param>
/// <param name="Feed">本页数据有没有在流进来，见 <see cref="MesFeed"/>。</param>
/// <param name="LastDataAt">
/// 本页点位里最新那次读值的时刻；一次都没读到过时为 null。
/// 工具栏显示的是它而不是 <paramref name="LastUpdate"/>——后者是页面重算的时刻，
/// 每秒都在走，设备断了它也照走，看着像数据还在来。
/// </param>
public sealed record MesSnapshot(
    IReadOnlyList<MesLine> Lines,
    IReadOnlyList<MesAlarm> Alarms,
    string PollText,
    string LastUpdate,
    MesFeed Feed = MesFeed.None,
    DateTime? LastDataAt = null,
    IReadOnlyList<MesAlarmLog>? History = null)
{
    /// <summary>
    /// 报警记录：已经恢复的报警，新的在前。
    /// </summary>
    /// <remarks>
    /// 和 <see cref="Alarms"/> 分开两个集合，不是合在一起加个标志位——
    /// <see cref="Alarms"/> 驱动着徽标、工站角标、复位门禁，
    /// 把已恢复的混进去，那些地方全要跟着加过滤，漏一处就是「报警早没了还红着」。
    /// </remarks>
    public IReadOnlyList<MesAlarmLog> History { get; init; } = History ?? Array.Empty<MesAlarmLog>();

    /// <summary>产线条数。</summary>
    public int LineCount => Lines.Count;

    /// <summary>离散设备台数，跨产线合计。</summary>
    public int SoloCount => Lines.Sum(l => l.Solo.Count);

    /// <summary>设备合计：工艺流工站 + 离散设备。</summary>
    public int DeviceCount => Lines.Sum(l => l.Stations.Count + l.Solo.Count);

    /// <summary>运行中的工站数。离散设备不计——它们没有运行状态，只有读得到读不到。</summary>
    public int RunningCount => Lines.Sum(l => l.Stations.Count(s => s.State == MesState.Run));

    /// <summary>离线数：离线工站 + 读值陈旧的离散设备。</summary>
    /// <remarks>
    /// 两者合并统计是有意的：对操作员来说它们是同一件事——
    /// 「这台的数据现在不可信」。分开报两个数字反而要他自己去加。
    /// </remarks>
    public int OfflineCount =>
        Lines.Sum(l => l.Stations.Count(s => s.State == MesState.Offline) + l.Solo.Count(d => d.Stale));

    /// <summary>
    /// 当前仍然成立的报警条数。
    /// </summary>
    /// <remarks>
    /// <b>不看确认状态。</b>这里曾经是 <c>Count(a =&gt; !a.Acked)</c>——
    /// 于是点一下「确认」，整条线上的报警徽标就消失了，而机台上的报警灯还亮着。
    /// 人再想去处理它，界面上已经找不到入口，只能去抽屉里翻。
    /// 确认只表示「有人看到了」，不表示故障没了：故障没没，这个数就不该变。
    /// 要看还有多少没人认领，用 <see cref="UnackedCount"/>。
    /// </remarks>
    public int ActiveAlarmCount => Alarms.Count;

    /// <summary>其中还没人确认过的条数。整线复位的前置条件看这个。</summary>
    public int UnackedCount => Alarms.Count(a => !a.Acked);
}
