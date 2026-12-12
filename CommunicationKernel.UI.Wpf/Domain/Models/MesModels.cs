#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Models/MesModels.cs
// 层级: UI 层 — WPF 数据模型
// 作用: MES 监控页一次渲染要用到的全部形状：产线、工站、报警、KPI、可下发参数，
//       以及「这个按钮能不能按」的结论。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Mes/ 下的 MesModels.cs 与
//   MesControlGuard.cs 里的那几个类型，语义一致。两端各有一份实现，
//   改这里的判定含义时那边通常也要改——漏了不会报错，
//   只会在现场表现为「同一条线，两个上位机说的不一样」。
//
// 这里全是<b>算好的结果</b>，不是配置：
//   配置是 LineConfig.cs（哪个点位绑哪条变量），这里是「此刻这条线什么样」。
//   两者分开，页面就只认这一个形状，不必再去翻变量表和设备表。
//
// 判定逻辑不在这里：
//   状态怎么算在 Services/Mes/MesDataSource.cs，能不能按在 Services/Mes/MesControlGuard.cs。
//   结论类型放在 Core.Models 是为了让依赖方向只有一个方向——
//   模型不认识服务，服务认识模型。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace CommunicationKernel.UI.Wpf.Domain.Models
{
    /// <summary>
    /// 不能下发的原因分类。
    /// </summary>
    /// <remarks>
    /// 这一项是必要的：只有一个「能不能按」的布尔时，界面拿不到原因，
    /// 就会把「不能按」一律当成「没配」——于是一条<b>点位早就配全、只是设备没连上</b>
    /// 的产线，被提示成「3 站未配启停点位，逐站去配」，人跑去配置页翻了半天，
    /// 那里什么都不缺。
    /// </remarks>
    public enum MesBlock
    {
        /// <summary>能按。</summary>
        None,

        /// <summary>没选点位。</summary>
        Unbound,

        /// <summary>选了，但那条变量已被删除。</summary>
        VariableGone,

        /// <summary>变量是只读的。</summary>
        ReadOnly,

        /// <summary>设备没连上。</summary>
        Offline,

        /// <summary>这条线还没有工站。</summary>
        NoStation,
    }

    /// <summary>一个控制点位当前能否下发。</summary>
    public sealed class MesControlCheck
    {
        /// <summary>能不能按。</summary>
        public bool Allowed { get; set; }

        /// <summary>
        /// 不能按的原因，直接用作按钮提示；能按时是这次要写什么，同样用作提示——
        /// 按下去会发生什么，应当在按之前就看得见。
        /// </summary>
        public string Reason { get; set; } = "";

        /// <summary>不能按的原因分类，供界面归类计数；能按时为 <see cref="MesBlock.None"/>。</summary>
        public MesBlock Block { get; set; }
    }

    /// <summary>一个工站（或整线）三个按钮的可用性。</summary>
    public sealed class MesControls
    {
        /// <summary>启动。</summary>
        public MesControlCheck Start { get; set; } = new MesControlCheck();

        /// <summary>停止。</summary>
        public MesControlCheck Stop { get; set; } = new MesControlCheck();

        /// <summary>复位。</summary>
        public MesControlCheck Reset { get; set; } = new MesControlCheck();

        /// <summary>三个都按不了。界面据此决定要不要把原因摆到按钮旁边。</summary>
        public bool None => !Start.Allowed && !Stop.Allowed && !Reset.Allowed;
    }

    /// <summary>
    /// 产线或工站的运行状态。
    /// </summary>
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
    /// 本页的数据有没有在流进来。工具条右端那个指示只按它说话。
    /// </summary>
    /// <remarks>
    /// 此前那里是一个常亮的「实时」胶囊：只要没点「停止」就亮，
    /// 哪怕本页一个点位都没开轮询、页面上写着「周期 未轮询」，
    /// 或者设备全掉线、读数已经停了半分钟。它说的不是数据的状态，而是按钮的状态。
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

    /// <summary>
    /// 状态与严重度的显示辅助。
    /// </summary>
    /// <remarks>
    /// 集中在一处，避免界面里到处写 switch。多处各写一份时，
    /// 加一档状态只会改到其中几处，剩下的静默落进 default 分支。
    /// </remarks>
    public static class MesDisplay
    {
        /// <summary>状态的英文短标，工站卡上用。</summary>
        /// <remarks>
        /// 用英文缩写而不是中文：这一格宽度固定，四个中文字会换行；
        /// 而 RUN / STOP / ALARM 是设备面板上本来就印着的词，操作员认得。
        /// </remarks>
        public static string Code(MesState s)
        {
            switch (s)
            {
                case MesState.Run: return "RUN";
                case MesState.Stop: return "STOP";
                case MesState.Alarm: return "ALARM";
                case MesState.Unknown: return "状态未知";
                default: return "OFFLINE";
            }
        }

        /// <summary>状态的中文名，用于提示与日志。</summary>
        public static string Text(MesState s)
        {
            switch (s)
            {
                case MesState.Run: return "运行";
                case MesState.Stop: return "待机";
                case MesState.Alarm: return "报警";
                case MesState.Unknown: return "状态未知";
                default: return "离线";
            }
        }

        /// <summary>严重度的中文名。</summary>
        public static string SeverityText(MesSeverity s) => s == MesSeverity.Critical ? "严重" : "预警";
    }

    /// <summary>
    /// 一条产线的班次指标。
    /// </summary>
    /// <remarks>
    /// 五项全部存成<b>已格式化的字符串</b>而不是数值：这些量的小数位数、
    /// 单位、千分位由现场习惯决定（有的线报秒、有的报 UPH），
    /// 让计算处自己定好格式，界面不再二次加工，省得两边各改一次。
    /// <para>
    /// 产量与目标也是字符串，是为了能表达「没绑点位」——那种情况给一条短横，
    /// 而不是一个看起来煞有介事的 0。0 会被当成「这条线今天一件没做」。
    /// </para>
    /// </remarks>
    public sealed class MesKpi
    {
        /// <summary>班次产量，已格式化。</summary>
        public string OutputText { get; set; } = "—";

        /// <summary>班次目标，已格式化。</summary>
        public string TargetText { get; set; } = "—";

        /// <summary>良率，已带百分号。</summary>
        public string YieldText { get; set; } = "—";

        /// <summary>节拍，已带单位。</summary>
        public string CycleText { get; set; } = "—";

        /// <summary>累计停机，形如 <c>00:08:25</c>。</summary>
        public string DowntimeText { get; set; } = "—";
        public string UnobservedText { get; set; } = "—";
    }

    /// <summary>离散设备卡或报警详情里的一个读数。</summary>
    public sealed class MesValue
    {
        /// <summary>名称，例如「输出频率」。</summary>
        public string Label { get; set; } = "";

        /// <summary>数值本身，已格式化。</summary>
        public string Text { get; set; } = "";

        /// <summary>单位，可为空。</summary>
        public string Unit { get; set; } = "";
    }

    /// <summary>报警详情里的一行关联实时数据。</summary>
    public sealed class MesRelatedValue
    {
        /// <summary>变量名。</summary>
        public string Name { get; set; } = "";

        /// <summary>地址。</summary>
        public string Address { get; set; } = "";

        /// <summary>当前值。</summary>
        public string Value { get; set; } = "";

        /// <summary>单位。</summary>
        public string Unit { get; set; } = "";

        /// <summary>是否为异常值，决定这一格是否标红。</summary>
        public bool Abnormal { get; set; }
    }

    /// <summary>报警详情里的一条时间线。</summary>
    public sealed class MesTimelineItem
    {
        /// <summary>时刻，形如 <c>08:30:59</c>。</summary>
        public string Time { get; set; } = "";

        /// <summary>发生了什么。</summary>
        public string Text { get; set; } = "";
    }

    /// <summary>
    /// 报警记录里的一条：已经不成立、但留着给人追溯的报警。
    /// </summary>
    /// <remarks>
    /// 为什么不复用 <see cref="MesAlarm"/>：活动报警那个类型带着「关联实时数据」
    /// 「处理建议」这些<b>此刻</b>才有意义的东西，记录里的那条早就过去了，
    /// 再摆一份当时的实时值只会让人以为那是现在的数。
    /// 记录只回答四个问题：什么报的、什么时候报的、什么时候好的、持续多久。
    /// </remarks>
    public sealed class MesAlarmLog
    {
        /// <summary>规则 Id。同一条规则反复报警会有多条记录，Id 相同。</summary>
        public string Id { get; set; } = "";

        /// <summary>报警名称。</summary>
        public string Title { get; set; } = "";

        /// <summary>级别。</summary>
        public MesSeverity Severity { get; set; }

        /// <summary>产线名。</summary>
        public string LineName { get; set; } = "";

        /// <summary>工站名。</summary>
        public string StationName { get; set; } = "";

        /// <summary>报出来的时刻。</summary>
        public DateTime RaisedAt { get; set; }

        /// <summary>不再成立的时刻。</summary>
        public DateTime ClearedAt { get; set; }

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

        /// <summary>持续了多久。</summary>
        public string DurationText { get; set; } = "";

        /// <summary>报警代码。</summary>
        public string Code { get; set; } = "";

        /// <summary>这条历史记录的结束原因，保留早期版本保存的原文。</summary>
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// 一条活动报警。
    /// </summary>
    /// <remarks>
    /// <see cref="Acked"/> 是本类型里唯一可变的东西：确认是操作员在页面上做的动作，
    /// 要立刻反映在同一份对象上，否则列表里点了确认、详情里还显示「未确认」。
    /// </remarks>
    public sealed class MesAlarm
    {
        /// <summary>报警 Id，由「规则 Id + 归属」拼成，同一条规则每次命中都是同一个 Id。</summary>
        public string Id { get; set; } = "";

        /// <summary>标题。</summary>
        public string Title { get; set; } = "";

        /// <summary>严重度。</summary>
        public MesSeverity Severity { get; set; }

        /// <summary>归属产线 Id。</summary>
        public string LineId { get; set; } = "";

        /// <summary>归属产线名。</summary>
        public string LineName { get; set; } = "";

        /// <summary>归属工站序号；<c>-1</c> 表示产线级。</summary>
        public int StationIndex { get; set; } = -1;

        /// <summary>归属工站名；产线级报警时是线主控名或「整线」。</summary>
        public string StationName { get; set; } = "";

        /// <summary>首次命中的时刻，形如 <c>08:30:59</c>。</summary>
        public string RaisedAt { get; set; } = "";

        /// <summary>已持续多久，形如 <c>00:02:13</c>。</summary>
        public string DurationText { get; set; } = "";

        /// <summary>故障代码。</summary>
        public string Code { get; set; } = "";

        /// <summary>说明，通常是「条件成立 · 某变量 某条件」。</summary>
        public string Description { get; set; } = "";

        /// <summary>要点，详情弹窗顶部那几格。</summary>
        public IReadOnlyList<MesValue> Facts { get; set; } = new List<MesValue>();

        /// <summary>关联实时数据。</summary>
        public IReadOnlyList<MesRelatedValue> Related { get; set; } = new List<MesRelatedValue>();

        /// <summary>处理建议。</summary>
        public IReadOnlyList<string> Advice { get; set; } = new List<string>();

        /// <summary>时间线。</summary>
        public IReadOnlyList<MesTimelineItem> Timeline { get; set; } = new List<MesTimelineItem>();

        /// <summary>是否已确认。</summary>
        public string Observation { get; set; } = "";
        public bool Acked { get; set; }
    }

    /// <summary>某个可下发参数在某一个工站上的现状。</summary>
    /// <remarks>
    /// 没有「在不在线」这一项：连不上时 <see cref="ValueText"/> 本来就是短横，
    /// 再单列一个布尔量，就成了同一件事的两处表达，迟早有一处忘了跟着改。
    /// </remarks>
    public sealed class MesParamStation
    {
        /// <summary>工站显示名。</summary>
        public string Name { get; set; } = "";

        /// <summary>这一站有没有为这个参数指定变量。没指定＝这一站没有这个参数。</summary>
        public bool Bound { get; set; }

        /// <summary>读回来的当前值；读不到（没绑、离线、失败、陈旧）时是一条短横。</summary>
        public string ValueText { get; set; } = "—";
    }

    /// <summary>
    /// 一条产线上的一个可下发参数。
    /// </summary>
    /// <remarks>
    /// 回显的是<b>设备上此刻的值</b>，不是「上次下发的值」。两者必须是前者：
    /// 下发成功只说明那一帧写进去了，PLC 有没有采纳、有没有被人在 HMI 上改回去，
    /// 只有读回来才知道。<see cref="Mixed"/> 正是为了把「这条线上各站设定不一样」
    /// 这件事摆到台面上——它通常意味着某一次下发漏了几站。
    /// </remarks>
    public sealed class MesParam
    {
        /// <summary>参数 Id。</summary>
        public string Id { get; set; } = "";

        /// <summary>参数名。</summary>
        public string Name { get; set; } = "";

        /// <summary>单位，可为空。</summary>
        public string Unit { get; set; } = "";

        /// <summary>有多少个工站为它指定了变量。</summary>
        public int BoundCount { get; set; }

        /// <summary>各工站当前值；全都一样时就是那个值，不一样时见 <see cref="Mixed"/>。</summary>
        public string ValueText { get; set; } = "—";

        /// <summary>各工站读回来的值是否不一致。</summary>
        public bool Mixed { get; set; }

        /// <summary>逐站明细，悬停提示用。</summary>
        public IReadOnlyList<MesParamStation> Stations { get; set; } = new List<MesParamStation>();
    }

    /// <summary>
    /// 工艺流上的一个工站，算好的那一份。
    /// </summary>
    /// <remarks>
    /// <see cref="Online"/> 与 <see cref="State"/> 是<b>两件事</b>，不能互相代替：
    /// 前者是「链路通不通」，后者是「状态点位读出来是什么」。一台设备完全可以连得好好的，
    /// 却因为没绑状态点位而显示 OFFLINE——它照样指挥得动。
    /// </remarks>
    public sealed class MesStation
    {
        /// <summary>工站标识，形如 <c>线Id:序号</c>。</summary>
        public string Id { get; set; } = "";

        /// <summary>工站序号，即工艺顺序（从 0 起）。</summary>
        public int Index { get; set; }

        /// <summary>工站显示名，取自设备管理。</summary>
        public string Name { get; set; } = "";

        /// <summary>协议标识，卡片副标题。</summary>
        public string Model { get; set; } = "";

        /// <summary>状态点位算出来的状态。</summary>
        public MesState State { get; set; }

        /// <summary>链路通不通。</summary>
        public bool Online { get; set; }

        /// <summary>状态下方那行字：主显值，或者「为什么状态说不清」。</summary>
        public string SubText { get; set; } = "";

        /// <summary>本站仍然成立的报警条数。</summary>
        public int AlarmCount { get; set; }

        /// <summary>这些报警里有没有「严重」。角标据此选红还是橙。</summary>
        public bool AlarmCritical { get; set; }

        /// <summary>三个按钮此刻能不能按。</summary>
        public MesControls Controls { get; set; } = new MesControls();
    }

    /// <summary>
    /// 归属某条线、但不在工艺流上的设备。
    /// </summary>
    /// <remarks>
    /// 这类设备<b>只监视、不控制</b>：变频器、伺服、温湿度计这些挂在线上但不参与
    /// 节拍的东西，给它们配启停按钮既没有意义，也是误触的来源。
    /// 因此这个类型里没有 State——只有「读得到」和「读不到」，由 <see cref="Stale"/> 表达。
    /// </remarks>
    public sealed class MesSoloDevice
    {
        /// <summary>设备标识。</summary>
        public string Id { get; set; } = "";

        /// <summary>显示名。</summary>
        public string Name { get; set; } = "";

        /// <summary>协议与连接信息，例如 <c>modbus-rtu · COM4 · 站 3</c>。</summary>
        public string Meta { get; set; } = "";

        /// <summary>轮询周期文案。</summary>
        public string PollText { get; set; } = "";

        /// <summary>读值是否已陈旧（连不上、读失败，或超时未更新）。</summary>
        public bool Stale { get; set; }

        /// <summary>卡片上要显示的读数。</summary>
        public IReadOnlyList<MesValue> Values { get; set; } = new List<MesValue>();
    }

    /// <summary>一条产线，算好的那一份。</summary>
    public sealed class MesLine
    {
        /// <summary>产线 Id。</summary>
        public string Id { get; set; } = "";

        /// <summary>产线名。</summary>
        public string Name { get; set; } = "";

        /// <summary>线主控设备名；没有线主控时是空串。</summary>
        public string Controller { get; set; } = "";

        /// <summary>线主控的连接信息。</summary>
        public string ControllerEndpoint { get; set; } = "";

        /// <summary>整线状态。</summary>
        public MesState State { get; set; }

        /// <summary>班次指标。</summary>
        public MesKpi Kpi { get; set; } = new MesKpi();

        /// <summary>整线三个按钮此刻能不能按，由各工站合成。</summary>
        public MesControls Controls { get; set; } = new MesControls();

        /// <summary>工艺流工站，顺序即工艺顺序。</summary>
        public IReadOnlyList<MesStation> Stations { get; set; } = new List<MesStation>();

        /// <summary>线内离散设备。</summary>
        public IReadOnlyList<MesSoloDevice> Solo { get; set; } = new List<MesSoloDevice>();

        /// <summary>可下发参数。</summary>
        public IReadOnlyList<MesParam> Params { get; set; } = new List<MesParam>();

        /// <summary>工艺流上还连得上的工站数。</summary>
        /// <remarks>
        /// 没有线主控时，产线头部用「N 站 · M 在线」代替控制器那一行——
        /// 它回答的是同一个问题：这条线现在能指挥得动几台。
        /// <para>
        /// 按 <see cref="MesStation.Online"/> 数而不是按状态：一台连着却没绑状态点位的设备
        /// 状态是 OFFLINE，但它照样指挥得动，不该算进「掉线」。
        /// </para>
        /// </remarks>
        public int OnlineCount => Stations.Count(s => s.Online);
    }

    /// <summary>监控页一次渲染要用到的全部数据。</summary>
    public sealed class MesSnapshot
    {
        /// <summary>全部产线。</summary>
        public IReadOnlyList<MesLine> Lines { get; set; } = new List<MesLine>();

        /// <summary>全部活动报警，跨产线。</summary>
        public IReadOnlyList<MesAlarm> Alarms { get; set; } = new List<MesAlarm>();

        /// <summary>
        /// 报警记录：已经恢复的报警，新的在前。
        /// </summary>
        /// <remarks>
        /// 和 <see cref="Alarms"/> 分开两个集合，不是合在一起加个标志位——
        /// <see cref="Alarms"/> 驱动着徽标、工站角标与整线状态，
        /// 把已恢复的混进去，那些地方全要跟着加过滤，漏一处就是「报警早没了还红着」。
        /// </remarks>
        public IReadOnlyList<MesAlarmLog> History { get; set; } = new List<MesAlarmLog>();

        /// <summary>采集周期文案。</summary>
        public string PollText { get; set; } = "—";

        /// <summary>上次更新时刻，形如 <c>08:30:59</c>。</summary>
        public string LastUpdate { get; set; } = "—";

        /// <summary>本页数据有没有在流进来，见 <see cref="MesFeed"/>。</summary>
        public MesFeed Feed { get; set; } = MesFeed.None;

        /// <summary>
        /// 本页点位里最新那次读值的时刻；一次都没读到过时为 null。
        /// </summary>
        /// <remarks>
        /// 工具条上显示的是它，而不是「这一页上次重算的时刻」——
        /// 后者每秒都在走，设备断了它也照走，看着像数据还在来。
        /// </remarks>
        public DateTime? LastDataAt { get; set; }

        /// <summary>产线条数。</summary>
        public int LineCount => Lines.Count;

        /// <summary>离散设备总数。</summary>
        public int SoloCount => Lines.Sum(l => l.Solo.Count);

        /// <summary>设备总数：工艺流工站 + 离散设备。</summary>
        public int DeviceCount => Lines.Sum(l => l.Stations.Count) + SoloCount;

        /// <summary>正在运行的工站数。</summary>
        public int RunningCount => Lines.Sum(l => l.Stations.Count(s => s.State == MesState.Run));

        /// <summary>离线数：离线工站 + 读值陈旧的离散设备。</summary>
        /// <remarks>
        /// 与 Web 端 MesSnapshot.OfflineCount 同一口径。两者合并统计是有意的：
        /// 对操作员来说它们是同一件事——「这台的数据现在不可信」。
        /// 此前这里只数工站，同一套现场网页上报 3、桌面端报 2，
        /// 看的人会以为有一台只在一边掉线了。
        /// </remarks>
        public int OfflineCount =>
            Lines.Sum(l => l.Stations.Count(s => s.State == MesState.Offline) + l.Solo.Count(d => d.Stale));

        /// <summary>
        /// 当前仍然成立的报警条数。
        /// </summary>
        /// <remarks>
        /// <b>不看确认状态。</b>这里曾经是 <c>Count(a =&gt; !a.Acked)</c>——
        /// 于是点一下「确认」，整条线上的报警徽标就消失了，而机台上的报警灯还亮着。
        /// 人再想去处理它，界面上已经找不到入口。
        /// 确认只表示「有人看到了」，不表示故障没了。
        /// 要看还有多少没人认领，用 <see cref="UnackedCount"/>。
        /// </remarks>
        public int ActiveAlarmCount => Alarms.Count;

        /// <summary>其中还没人确认过的条数。</summary>
        public int UnackedCount => Alarms.Count(a => !a.Acked);
    }
}
