// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesDataSource.cs
// 层级: UI 层 — MES 监控的真实数据来源
// 作用: 把「产线配置」这份编排，对着变量表里的实时读值，算成监控页要画的东西。
//
// 三份数据在这里汇合：
//   web-lines.json     谁在哪条线上、排第几站、哪个点位代表运行状态
//   web-variables.json 每个点位当前读到什么（由 VariablePoller 后台刷新）
//   宿主路由表          这条路由现在通不通
//
// 本类<b>不发任何 I/O</b>。读值来自变量表——那是 VariablePoller 填的，
// 一份数据一条采集路径。自己再去读一遍，同一个点位在监控页和变量页
// 就会显示不同的值，而两边都报成功。
//
// 与通讯层的关系：无。协议、字节序、小数位换算全在拿到这里之前就做完了。
// -----------------------------------------------------------------------------

using System.Globalization;

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>按产线配置与实时读值构造监控快照。单例。</summary>
public sealed class MesDataSource : IMesDataSource
{
    /// <summary>产线编排。</summary>
    private readonly WebLineStore _lines;

    /// <summary>变量表，读值的唯一来源。</summary>
    private readonly WebVariableStore _vars;

    /// <summary>设备配置，用于取显示名与连接信息。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>会话，提供路由在线状态。</summary>
    private readonly EngineSession _session;

    /// <summary>保护 <see cref="_active"/>。快照可能被多个浏览器会话并发构造。</summary>
    private readonly object _lock = new();

    /// <summary>
    /// 当前成立的报警，按规则 Id 索引。
    /// </summary>
    /// <remarks>
    /// 报警本身是每次快照现算的，但「什么时候开始的」和「确认过没有」是状态，
    /// 必须跨快照留着——否则持续时长每次刷新都归零，确认过的下一秒又冒出来。
    /// 条件不再成立时整条移除：报警消失后再出现是<b>新的一次</b>，
    /// 不该继承上一次的确认。
    /// </remarks>
    private readonly Dictionary<string, ActiveAlarm> _active = new(StringComparer.Ordinal);

    /// <summary>
    /// 各产线的停机计时状态，按产线 Id 索引。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="_active"/> 同样是跨快照的状态，理由也一样：
    /// 每帧现算的话，停机时长每次刷新都会归零。判定规则见 <see cref="Downtime"/>。
    /// </remarks>
    private readonly Dictionary<string, DowntimeTracker> _track = new(StringComparer.Ordinal);

    /// <summary>
    /// 陈旧判据的下限（秒）。
    /// </summary>
    /// <remarks>
    /// 与变量页那一列保持一致。值本身正确但已是十几秒前的，
    /// 和读失败一样危险——而前者不会标红，只能靠这个判出来。
    /// <para>
    /// 只是<b>下限</b>：真正的判据还要看该点位自己的扫描周期，见 <see cref="IsStale"/>。
    /// </para>
    /// </remarks>
    private const int StaleFloorSeconds = 10;

    /// <summary>
    /// 允许连续漏掉几个扫描周期。
    /// </summary>
    /// <remarks>
    /// 一个周期太紧：轮询本来就有抖动，正好赶在下一次读之前取快照，
    /// 每一轮都会闪一下离线。三个周期是「确实没读上来」而不是「刚好错开」。
    /// </remarks>
    private const int StaleScanCycles = 3;

    /// <param name="lines">产线编排。</param>
    /// <param name="vars">变量表。</param>
    /// <param name="devices">设备配置。</param>
    /// <param name="session">会话。</param>
    public MesDataSource(
        WebLineStore lines, WebVariableStore vars, WebDeviceStore devices, EngineSession session)
    {
        _lines = lines;
        _vars = vars;
        _devices = devices;
        _session = session;
    }

    /// <summary>一条正在成立的报警的状态。</summary>
    /// <param name="RaisedAt">首次成立的时刻。</param>
    private sealed record ActiveAlarm(DateTime RaisedAt)
    {
        /// <summary>是否已确认。确认只表示「人看到并接手了」，不清除报警。</summary>
        public bool Acked { get; set; }
    }


    // =========================================================================
    // 快照
    // =========================================================================

    /// <inheritdoc />
    public MesSnapshot Snapshot()
    {
        // 三份数据各取一次快照，之后全程用这一份：
        // 逐站去查会在同一帧里读到不同时刻的状态，画出来自相矛盾
        IReadOnlyList<WebLine> lines = _lines.GetAll();
        Dictionary<string, WebVariable> vars = _vars.GetAll()
            .GroupBy(v => v.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // 设备视图<b>整帧只合成一次</b>。此前是每用到一台就现合一次——
        // 而那一次要把全部设备深拷贝一遍再逐台合成视图，结果只取其中一条。
        // 一条十站的线每帧要白做十一次，而本方法在每次轮询回填后都会被调用
        Dictionary<string, DeviceView> devices = DeviceViewBuilder
            .Build(_session.Routes, _devices.GetAll())
            .GroupBy(d => d.RouteId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<MesAlarm> alarms = new();
        List<MesLine> views = new(lines.Count);

        foreach (WebLine line in lines)
            views.Add(BuildLine(line, vars, devices, alarms));

        List<WebVariable> used = UsedVariables(vars, lines);

        return new MesSnapshot(
            views,
            alarms,
            PollText(used),
            DateTime.Now.ToString("HH:mm:ss"),
            FeedOf(used),
            // 取读成功的时刻；空集合上 Max 得 null，正是「一次都没读到过」
            used.Where(v => v.Polling).Select(v => v.LastGoodAt).Max());
    }

    /// <inheritdoc />
    public void Acknowledge(string alarmId)
    {
        if (string.IsNullOrWhiteSpace(alarmId)) return;

        lock (_lock)
            if (_active.TryGetValue(alarmId, out ActiveAlarm? a)) a.Acked = true;
    }

    /// <inheritdoc />
    public void AcknowledgeLine(string lineName)
    {
        if (string.IsNullOrWhiteSpace(lineName)) return;

        // 规则 Id 里不带线名，只能先算一遍快照拿到归属再逐条确认。
        // 这个动作一天点不了几次，多算一遍无所谓
        foreach (MesAlarm a in Snapshot().Alarms.Where(x => x.LineName == lineName))
            Acknowledge(a.Id);
    }

    // =========================================================================
    // 产线
    // =========================================================================

    /// <summary>把一条编排算成一条可画的产线。</summary>
    private MesLine BuildLine(
        WebLine line,
        Dictionary<string, WebVariable> vars,
        Dictionary<string, DeviceView> devices,
        List<MesAlarm> alarms)
    {
        string lineName = line.Name.Length > 0 ? line.Name : line.Id;
        DeviceView? ctl = DeviceOf(line.ControllerRouteId, devices);

        // 产线级报警挂在控制器上
        CollectAlarms(line.Alarms, vars, line.Id, lineName, -1, ctl?.Name ?? "整线", ctl, alarms);

        List<MesStation> stations = new(line.Stations.Count);
        for (int i = 0; i < line.Stations.Count; i++)
        {
            WebStation st = line.Stations[i];
            DeviceView? dev = DeviceOf(st.RouteId, devices);
            string stName = dev?.Name ?? st.RouteId;

            int before = alarms.Count;
            CollectAlarms(st.Alarms, vars, line.Id, lineName, i, stName, dev, alarms, st.RelatedVariableIds);
            int mine = alarms.Count - before;

            stations.Add(new MesStation(
                Id: line.Id + ":" + i,
                Index: i,
                Name: stName,
                Model: dev is null ? "设备已删除" : dev.ProtocolId,
                State: StationState(st, line, vars),
                Online: _session.IsRouteOnline(st.RouteId),
                SubText: SubText(st, line, vars),
                Controls: Controls(st.Start, st.Stop, st.Reset, st.RouteId, vars),
                AlarmCount: mine));
        }

        MesState state = LineState(line, stations, vars);

        return new MesLine(
            line.Id,
            lineName,
            ctl?.Name ?? string.Empty,
            ctl?.Endpoint ?? string.Empty,
            state,
            BuildKpi(line, vars, Downtime(line.Id, state)),
            // 整线的三个按钮由各工站合成：这条线就是由一个个控制器组成的，
            // 没有凌驾其上的那一台。合成规则见 MesControlGuard.Aggregate
            new MesControls(
                MesControlGuard.Aggregate(stations.Select(s => s.Controls.Start).ToList()),
                MesControlGuard.Aggregate(stations.Select(s => s.Controls.Stop).ToList()),
                MesControlGuard.Aggregate(stations.Select(s => s.Controls.Reset).ToList())),
            stations,
            line.Solo.Select(s => BuildSolo(s, vars, devices)).ToList(),
            line.Params.Select(p => BuildParam(p, line, stations, vars)).ToList());
    }

    /// <summary>
    /// 把一个可下发参数算成一行能显示的现状。
    /// </summary>
    /// <remarks>
    /// 回显读的是<b>各工站变量此刻的值</b>，不是「上次下发了什么」。
    /// 后者存在配置里最省事，也最能骗人：下发成功只说明那一帧写进去了，
    /// PLC 采纳没有、有没有被人在 HMI 上改回去，只有读回来才知道。
    /// <para>
    /// 因此这里还要判「各站一不一致」。整线下发时有几台恰好离线，
    /// 结果就是线上一半是新设定、一半是旧设定——那件事不摆出来，
    /// 要等到产品尺寸对不上才会有人发现。
    /// </para>
    /// </remarks>
    private MesParam BuildParam(
        WebParam p,
        WebLine line,
        List<MesStation> stations,
        Dictionary<string, WebVariable> vars)
    {
        List<MesParamStation> rows = new(line.Stations.Count);
        List<string> seen = new();

        for (int i = 0; i < line.Stations.Count && i < stations.Count; i++)
        {
            string varId = line.Stations[i].ParamVariableId(p.Id);
            bool bound = varId.Length > 0;
            WebVariable? v = bound ? Lookup(varId, vars) : null;

            // 绑了、连得上、读到的还是新鲜值，才算数得出一个值。
            // 缺一就是一条短横，而短横<b>不参与</b>「各站一不一致」的判断——
            // 不知道不等于不一样，拿读不到的那几站去凑「不一致」，
            // 只会让这条线上永远挂着一个假警报
            bool known = v is not null && stations[i].Online && !v.IsError && !IsStale(v);
            string text = known ? Round(v!.DisplayValue, p.Decimals) : Dash;

            // 比对用的是<b>统一格式化之后</b>的文本，见 WebParam.Decimals：
            // 甲站变量配 1 位小数、乙站配 2 位，同一个宽度会读成 340.0 和 340.00，
            // 直接比字符串就报一次根本不存在的不一致
            if (known) seen.Add(text);

            if (known && p.Unit.Length > 0) text += " " + p.Unit;

            rows.Add(new MesParamStation(stations[i].Name, bound, text));
        }

        bool mixed = seen.Distinct(StringComparer.Ordinal).Count() > 1;

        string summary = seen.Count == 0
            ? Dash
            : mixed
                ? "不一致"
                : p.Unit.Length > 0 ? seen[0] + " " + p.Unit : seen[0];

        return new MesParam(
            p.Id,
            p.Name,
            p.Unit,
            rows.Count(r => r.Bound),
            summary,
            mixed,
            rows);
    }

    /// <summary>
    /// 把一个读回来的数按参数定的小数位重新格式化。
    /// </summary>
    /// <param name="text">变量给出的显示值，已按<b>变量自己</b>的小数位换算过。</param>
    /// <param name="decimals">参数要求保留几位。</param>
    /// <remarks>
    /// 认不出是数的原样退回——读失败时这一格是错误码而不是读数，
    /// 硬套 <c>F2</c> 会把「OFFLINE」变成一个看不懂的空串。
    /// </remarks>
    private static string Round(string text, int decimals)
    {
        if (decimals <= 0) return text;

        return decimal.TryParse(
            text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d)
            ? d.ToString("F" + Math.Clamp(decimals, 0, 6), CultureInfo.InvariantCulture)
            : text;
    }

    /// <summary>算出三个控制按钮此刻的可用性。</summary>
    /// <remarks>
    /// 规则本身在 <see cref="MesControlGuard"/> 里，本类只负责把点位和变量找齐。
    /// 下发时还会再判一次——按钮的灰挡不住已经打开着的页面。
    /// </remarks>
    private MesControls Controls(
        WebPointRef start, WebPointRef stop, WebPointRef reset,
        string routeId, Dictionary<string, WebVariable> vars)
    {
        bool online = _session.IsRouteOnline(routeId);

        return new MesControls(
            MesControlGuard.Check(start, Lookup(start.VariableId, vars), online),
            MesControlGuard.Check(stop, Lookup(stop.VariableId, vars), online),
            MesControlGuard.Check(reset, Lookup(reset.VariableId, vars), online));
    }

    /// <summary>
    /// 工站状态。
    /// </summary>
    /// <remarks>
    /// <b>OFFLINE 只表示一件事：这台设备连不上。</b>
    /// <para>
    /// 别的「读不出状态」一律给 STOP（待机）。设备卡上写着在线、工站却显示
    /// OFFLINE，是两个指标在说同一台设备的两件事，而操作员只会读成「它掉线了」，
    /// 然后去查一条根本没毛病的网线。连得上就不是离线；连得上但说不清在不在跑，
    /// 那就是待机——这是三档里最保守的一档，既不谎称运行，也不谎称掉线。
    /// </para>
    /// <para>
    /// 「说不清」的几种原因不会被吞掉，它们会写在卡片状态下面那行（见 SubText）：
    /// 没绑点位、读取失败、读值陈旧、值不在状态映射里，各有各的说法。
    /// 状态格保持保守，原因放在旁边——而不是把两件事挤进同一个格子。
    /// </para>
    /// </remarks>
    private MesState StationState(WebStation st, WebLine line, Dictionary<string, WebVariable> vars)
    {
        // 连不上。此刻状态点位上的值是上一次读到的，拿它判 RUN 就是在用过期数据下结论
        if (!_session.IsRouteOnline(st.RouteId)) return MesState.Offline;

        // 以下都是「连得上，但状态说不清」——一律待机
        if (!st.State.Bound) return MesState.Stop;

        WebVariable? v = Lookup(st.State.VariableId, vars);
        if (v is null || v.IsError || IsStale(v)) return MesState.Stop;

        WebStateMap map = st.StateMap ?? line.StateMap;
        return Translate(v.DisplayValue, map);
    }

    /// <summary>
    /// 整线状态。
    /// </summary>
    /// <remarks>
    /// 优先用整线控制器上那个状态点位——那是 PLC 自己的判断，最权威。
    /// 没绑的话由工站推导：有一个报警就是报警，全部离线就是离线，
    /// 有人在跑就算运行，否则停止。推导出来的结论不如点位准，
    /// 但比什么都不显示强。
    /// </remarks>
    private MesState LineState(
        WebLine line, List<MesStation> stations, Dictionary<string, WebVariable> vars)
    {
        if (line.State.Bound && _session.IsRouteOnline(line.ControllerRouteId))
        {
            WebVariable? v = Lookup(line.State.VariableId, vars);
            if (v is not null && !v.IsError && !IsStale(v))
                return Translate(v.DisplayValue, line.StateMap);
        }

        if (stations.Count == 0) return MesState.Offline;
        if (stations.Any(s => s.State == MesState.Alarm)) return MesState.Alarm;
        if (stations.All(s => s.State == MesState.Offline)) return MesState.Offline;
        if (stations.Any(s => s.State == MesState.Run)) return MesState.Run;

        return MesState.Stop;
    }

    /// <summary>按状态映射把读值翻成 RUN / STOP / ALARM。</summary>
    /// <remarks>
    /// 三条都对不上时给 OFFLINE 而不是随便挑一个：
    /// 映射填错时就该在界面上显示成「读不出状态」，而不是装成正在运行。
    /// </remarks>
    private static MesState Translate(string value, WebStateMap map)
    {
        if (Same(value, map.Alarm)) return MesState.Alarm;
        if (Same(value, map.Run)) return MesState.Run;
        if (Same(value, map.Stop)) return MesState.Stop;

        // 三条都对不上：映射填错了，或者 PLC 上出现了没配过的状态码。
        // 给待机而不是 OFFLINE——设备明明连得上，说它掉线是错的；
        // 也不给 RUN，那才是真正危险的猜测。具体是哪个值对不上，写在副值那行
        return MesState.Stop;
    }

    /// <summary>状态值比对，复用报警那套数值/文本双路比较。</summary>
    private static bool Same(string value, string expected) =>
        AlarmOpInfo.Evaluate(AlarmOp.Equal, expected, value) == true;

    /// <summary>
    /// 卡片状态下方那行。
    /// </summary>
    /// <remarks>
    /// 状态格只有四档，装不下「为什么说不清」。那句话放在这里：
    /// 工站显示成待机时，这一行要回答「是本来就没配，还是读不上来，
    /// 还是读到了一个没见过的值」——否则一屏待机全长一个样，无从查起。
    /// <para>
    /// 设备连得上、状态也读得好时，这一行才让位给操作员配的那个副值。
    /// </para>
    /// </remarks>
    private string SubText(WebStation st, WebLine line, Dictionary<string, WebVariable> vars)
    {
        // 连不上时状态格已经写着 OFFLINE，这一行不必重复
        if (!_session.IsRouteOnline(st.RouteId)) return SubValue(st, vars);

        if (!st.State.Bound) return "未绑定状态点位";

        WebVariable? sv = Lookup(st.State.VariableId, vars);
        if (sv is null) return "状态点位的变量已删除";
        if (sv.IsError) return "状态读取失败 " + sv.DisplayValue;
        if (IsStale(sv)) return sv.Polling ? "状态已陈旧" : "状态点位未开轮询";

        WebStateMap map = st.StateMap ?? line.StateMap;
        if (Translate(sv.DisplayValue, map) == MesState.Stop
            && !Same(sv.DisplayValue, map.Stop))
        {
            // 读到了，但三条映射都对不上。把那个值写出来——
            // 不写的话，映射填错和设备真停着长得一模一样
            return "状态值 " + sv.DisplayValue + " 不在映射中";
        }

        return SubValue(st, vars);
    }

    /// <summary>操作员配的那个副值。</summary>
    private string SubValue(WebStation st, Dictionary<string, WebVariable> vars)
    {
        WebVariable? v = Lookup(st.SubValueVariableId, vars);
        if (v is null) return string.Empty;

        return WithUnit(v, v.Unit);
    }

    /// <summary>
    /// 把读值和单位拼成一格文本。
    /// </summary>
    /// <remarks>
    /// 读失败时这一格是错误码，不是读数，单位一律不加——
    /// 拼出来的「OFFLINE MPa」既不是错误也不是读数，只会让人多看两眼才反应过来。
    /// </remarks>
    /// <summary>「这一格没有值」统一用它，别处再写一遍字面量迟早会写成别的横线。</summary>
    private const string Dash = "—";

    private static string WithUnit(WebVariable v, string unit)
    {
        // 陈旧的值一律不显示。
        //
        // 本类别处（工站状态、离散设备卡）都判了陈旧，只有产量/良率这几格和
        // 卡片副值漏了——而漏掉的后果更重：一条绑在<b>没开轮询</b>的变量上的
        // 「班次产量」，会把某一次手动读回来的数字当成当前产量一直挂着，
        // 而那个数永远不会再变，界面上也看不出任何异样。
        if (v.IsError) return v.DisplayValue;
        if (IsStale(v)) return "—";

        return unit.Length == 0 ? v.DisplayValue : v.DisplayValue + " " + unit;
    }

    // =========================================================================
    // KPI 与离散设备
    // =========================================================================

    /// <summary>取四项 KPI 与停机时长。</summary>
    private MesKpi BuildKpi(WebLine line, Dictionary<string, WebVariable> vars, string downtime) => new(
        Kpi(line.Output, vars),
        Kpi(line.Target, vars),
        Kpi(line.Yield, vars),
        Kpi(line.Cycle, vars),
        downtime);

    /// <summary>
    /// 这条线距上次确认在运行有多久。
    /// </summary>
    /// <remarks>
    /// 说的是<b>「上一次看见它 RUN 是多久以前」</b>，不是 OEE 意义上的班次停机累计——
    /// 后者要有班次边界，而这份配置里没有班次这个概念。写成累计值会让人拿它去算稼动率，
    /// 那个数会是错的。
    /// <para>
    /// 只从<b>观察到的</b> RUN → 非 RUN 变迁开始计时，因此必须先见过它 RUN。
    /// 程序刚起来就看见一条停着的线时给短横——从启动时刻算起的话，
    /// 那个数看着像「已停机 30 分钟」，实际只是本程序开了 30 分钟。
    /// 一条从没配过控制器的线更是永远不该有停机时长。
    /// </para>
    /// <para>
    /// 代价是重启之后要等它跑过一次才有数。这是有意的：
    /// 停机时长宁可缺着，也不能是个编出来的数——那种数字会被拿去算稼动率。
    /// </para>
    /// OFFLINE 同样计入——读不到就是没确认在跑。这一点对现场是有用的：
    /// 「这条线我已经十分钟没看见它动了」正是要抓的那件事。
    /// </remarks>
    private string Downtime(string lineId, MesState state)
    {
        lock (_lock)
        {
            if (!_track.TryGetValue(lineId, out DowntimeTracker? t))
            {
                t = new DowntimeTracker();
                _track[lineId] = t;
            }

            return t.Tick(state == MesState.Run, DateTime.Now);
        }
    }

    /// <summary>一项 KPI 的显示文本。</summary>
    /// <remarks>
    /// 没绑点位也没填常量时给一条短横，不给 0——0 会被读成
    /// 「这条线今天一件没做」，而真相是这一项根本没配。
    /// </remarks>
    private string Kpi(WebKpiItem k, Dictionary<string, WebVariable> vars)
    {
        if (k.VariableId.Length > 0)
        {
            WebVariable? v = Lookup(k.VariableId, vars);
            if (v is null) return "—";

            // KPI 的单位配在 KPI 上而不是变量上：同一个计数点位
            // 在这条线上叫「件」，在别处可能是「箱」
            return WithUnit(v, k.Unit);
        }

        if (k.Constant.Length == 0) return "—";

        return k.Unit.Length > 0 ? k.Constant + " " + k.Unit : k.Constant;
    }

    /// <summary>把一台离散设备算成一张只读卡片。</summary>
    private MesSoloDevice BuildSolo(
        WebSoloDevice d, Dictionary<string, WebVariable> vars, Dictionary<string, DeviceView> devices)
    {
        DeviceView? dev = DeviceOf(d.RouteId, devices);

        List<WebVariable> picked = d.FieldVariableIds
            .Select(id => Lookup(id, vars))
            .Where(v => v is not null)
            .Select(v => v!)
            .ToList();

        // 只要有一格读不上来，整张卡就算陈旧：卡片是拿来扫一眼的，
        // 四个数里混着一个过期的而不标出来，比全部过期更容易误判
        bool stale = !_session.IsRouteOnline(d.RouteId)
            || picked.Count == 0
            || picked.Any(v => v.IsError || IsStale(v));

        return new MesSoloDevice(
            d.RouteId,
            dev?.Name ?? d.RouteId,
            dev is null ? "设备已删除" : dev.ProtocolId + " · " + dev.Endpoint,
            PollText(picked),
            stale,
            // 单位与值分两格给页面：卡片上单位是小一号的灰字，拼在一起就没法分开排版。
            // 读失败时不给单位，理由同 WithUnit
            picked.Select(v => new MesValue(v.Name, v.DisplayValue, v.IsError ? string.Empty : v.Unit)).ToList());
    }

    // =========================================================================
    // 报警
    // =========================================================================

    /// <summary>
    /// 逐条判定规则，把成立的那些追加进 <paramref name="into"/>。
    /// </summary>
    /// <remarks>
    /// 判不了的（读不到值、位号填错、类型对不上）<b>不算成立</b>，但也不是「正常」——
    /// 它们会在产线配置页显示成未选择或类型不符。这里的取舍是：
    /// 宁可漏报也不误报。一条凭空冒出来的报警会让人去查一台好设备，
    /// 而真出事时状态点位本身也会跟着变。
    /// </remarks>
    private void CollectAlarms(
        List<WebAlarmRule> rules,
        Dictionary<string, WebVariable> vars,
        string lineId,
        string lineName,
        int stationIndex,
        string stationName,
        DeviceView? dev,
        List<MesAlarm> into,
        List<string>? relatedIds = null)
    {
        foreach (WebAlarmRule r in rules)
        {
            WebVariable? v = Lookup(r.VariableId, vars);
            if (v is null) continue;

            bool? hit = AlarmOpInfo.Evaluate(r.Op, r.Operand, v.DisplayValue);
            if (hit != true)
            {
                // 不成立就把状态清掉：下次再成立算新的一次，不继承上回的确认
                lock (_lock) _active.Remove(r.Id);
                continue;
            }

            ActiveAlarm state;
            lock (_lock)
            {
                if (!_active.TryGetValue(r.Id, out ActiveAlarm? existing))
                {
                    existing = new ActiveAlarm(DateTime.Now);
                    _active[r.Id] = existing;
                }
                state = existing;
            }

            TimeSpan dur = DateTime.Now - state.RaisedAt;

            into.Add(new MesAlarm(
                r.Id,
                r.Title.Length > 0 ? r.Title : stationName + " " + AlarmOpInfo.Text(r.Op, r.Operand),
                r.Critical ? MesSeverity.Critical : MesSeverity.Warning,
                lineId,
                lineName,
                stationIndex,
                stationName,
                state.RaisedAt.ToString("HH:mm:ss"),
                Duration(dur),
                r.Code,
                r.Advice.Length > 0 ? r.Advice : "配置里没有填写描述。到「产线配置」补上，现场排查时会用得上。",
                Facts(r, v, lineName, stationName, dev, dur),
                Related(relatedIds, vars, v),
                Advice(r.Advice),
                new List<MesTimelineItem>
                {
                    new(state.RaisedAt.ToString("HH:mm:ss"),
                        "条件成立 · " + v.Name + " " + AlarmOpInfo.Text(r.Op, r.Operand)),
                })
            {
                Acked = state.Acked,
            });
        }
    }

    /// <summary>详情弹窗上方那六个事实格。</summary>
    private static List<MesValue> Facts(
        WebAlarmRule r, WebVariable v, string lineName, string stationName,
        DeviceView? dev, TimeSpan dur) => new()
    {
        new("设备名称", stationName),
        new("协议", dev?.ProtocolId ?? "—"),
        new("连接", dev?.Endpoint ?? "—"),
        new("所属产线", lineName),
        new("触发条件", v.Name + " " + AlarmOpInfo.Text(r.Op, r.Operand)),
        new("持续时间", Duration(dur)),
    };

    /// <summary>
    /// 详情弹窗里的「关联实时数据」表。
    /// </summary>
    /// <remarks>
    /// 触发这条报警的那个变量始终排第一并标红，哪怕它不在关联清单里——
    /// 打开详情第一眼要看的就是「到底是哪个值不对」。
    /// </remarks>
    private static List<MesRelatedValue> Related(
        List<string>? ids, Dictionary<string, WebVariable> vars, WebVariable trigger)
    {
        List<MesRelatedValue> rows = new()
        {
            new(trigger.Name, trigger.Address, trigger.DisplayValue, trigger.Unit, Abnormal: true),
        };

        foreach (string id in ids ?? new List<string>())
        {
            if (string.Equals(id, trigger.Id, StringComparison.Ordinal)) continue;

            WebVariable? v = Lookup(id, vars);
            if (v is null) continue;

            rows.Add(new MesRelatedValue(v.Name, v.Address, v.DisplayValue, v.Unit));
        }

        return rows;
    }

    /// <summary>把处理建议拆成分步的列表。</summary>
    /// <remarks>
    /// 配置里是一个输入框，现场习惯用换行或分号分步写。拆开之后弹窗里是
    /// 带序号的清单，照着做一条划一条；不拆就是一坨连在一起的长句。
    /// </remarks>
    private static List<string> Advice(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new List<string> { "配置里没有填写处理建议。到「产线配置」补上。" };

        List<string> parts = text
            .Split(new[] { '\n', '\r', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        return parts.Count > 0 ? parts : new List<string> { text.Trim() };
    }

    // =========================================================================
    // 小工具
    // =========================================================================

    /// <summary>按 Id 找变量；Id 为空或已删除时返回 null。</summary>
    private static WebVariable? Lookup(string id, Dictionary<string, WebVariable> vars) =>
        string.IsNullOrWhiteSpace(id) ? null : vars.GetValueOrDefault(id);

    /// <summary>
    /// 读值是不是已经陈旧。
    /// </summary>
    /// <remarks>
    /// 判据随点位自己的扫描周期走，不是一个固定秒数。
    /// <para>
    /// 固定 10 秒会把慢点位判残：状态字若配成 20 秒一读，
    /// 每个周期里有一半时间「距上次读取已超过 10 秒」，
    /// 设备明明好好的，卡片却在 RUN 和 OFFLINE 之间来回跳。
    /// 现场看到的是一台时好时坏的设备，而实际什么事都没有。
    /// </para>
    /// <para>
    /// 没开轮询一律算陈旧。这种点位的值只可能来自某次手动读取，
    /// 之后再不会更新；放行的话，一台早就断了的设备会凭那一次读数
    /// 一直显示成正在运行。页脚那句「点位没开轮询……该站会显示成离线」
    /// 说的就是这一条。
    /// </para>
    /// 从没读过同样算陈旧——值还停在 "--"，那不是状态。
    /// </remarks>
    private static bool IsStale(WebVariable v)
    {
        if (!v.Polling) return true;
        if (v.LastReadAt is null) return true;

        // 下限保证快点位不会因为一两次抖动就判离线，
        // 倍数保证慢点位不会在自己的周期里被判死
        double limit = Math.Max(StaleFloorSeconds, v.ScanRateMs / 1000.0 * StaleScanCycles);

        return (DateTime.Now - v.LastReadAt.Value).TotalSeconds > limit;
    }

    /// <summary>合并宿主路由与本地配置，取一台设备的显示信息。</summary>
    private static DeviceView? DeviceOf(string routeId, Dictionary<string, DeviceView> devices)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return null;

        return devices.GetValueOrDefault(routeId);
    }

    /// <summary>本页用到的全部点位：整线、工站、报警判据、卡片副值与离散设备字段。</summary>
    /// <remarks>
    /// 整页的采集周期与数据新鲜度都按这一份算，两处口径一致；与桌面版同一取法。
    /// 此前这里漏了报警判据——一条线只靠报警点位开了轮询时，页面会写「未轮询」。
    /// </remarks>
    private List<WebVariable> UsedVariables(Dictionary<string, WebVariable> vars, IReadOnlyList<WebLine> lines)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (WebLine l in lines)
        {
            Add(l.State.VariableId);
            foreach (WebAlarmRule r in l.Alarms) Add(r.VariableId);
            foreach (WebStation s in l.Stations)
            {
                Add(s.State.VariableId);
                Add(s.SubValueVariableId);
                foreach (WebAlarmRule r in s.Alarms) Add(r.VariableId);
            }
            foreach (WebSoloDevice d in l.Solo) foreach (string id in d.FieldVariableIds) Add(id);
        }

        return ids.Select(id => Lookup(id, vars)).OfType<WebVariable>().ToList();

        void Add(string id)
        {
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
        }
    }

    /// <summary>
    /// 本页数据有没有在流进来。
    /// </summary>
    /// <param name="used">本页用到的点位。</param>
    /// <returns>没开轮询的点位为 None；有一条新鲜即 Live；否则 Stale。</returns>
    /// <remarks>
    /// <para>
    /// 「新鲜」= 上一次<b>读成功</b>在时限之内、且眼下没在报错。时限与工站判陈旧同一把尺子
    /// （<see cref="StaleFloorSeconds"/> 与 <see cref="StaleScanCycles"/>）。与桌面版同一取法。
    /// </para>
    /// <para>
    /// 不能用 <see cref="IsStale"/>：它看的是 LastReadAt，读失败也会盖——设备掉线后
    /// 轮询每秒读、每秒失败，那个时刻一直在走，指示就会一直写「实时」。
    /// </para>
    /// <para>
    /// 一条新鲜就算 Live：掉线的那几台在各自卡片上已经标了，
    /// 这里回答的是「这一页还有没有数据在进来」。
    /// </para>
    /// </remarks>
    internal static MesFeed FeedOf(IReadOnlyList<WebVariable> used)
    {
        List<WebVariable> polled = used.Where(v => v.Polling).ToList();
        if (polled.Count == 0) return MesFeed.None;

        return polled.Any(IsFreshGood) ? MesFeed.Live : MesFeed.Stale;
    }

    /// <summary>这条变量最近一次读成功还在时限内、且眼下没在报错。</summary>
    private static bool IsFreshGood(WebVariable v)
    {
        if (v.IsError || v.LastGoodAt is null) return false;

        double limit = Math.Max(StaleFloorSeconds, v.ScanRateMs / 1000.0 * StaleScanCycles);
        return (DateTime.Now - v.LastGoodAt.Value).TotalSeconds <= limit;
    }

    /// <summary>一组变量里最快的扫描周期。</summary>
    private static string PollText(List<WebVariable> vars)
    {
        List<WebVariable> polling = vars.Where(v => v.Polling).ToList();
        if (polling.Count == 0) return "未轮询";

        int ms = polling.Min(v => v.ScanRateMs);
        return ms >= 1000 ? (ms / 1000.0).ToString("0.#") + " s" : ms + " ms";
    }

    /// <summary>把时长格式化成 <c>00:08:25</c>。</summary>
    private static string Duration(TimeSpan t) =>
        t < TimeSpan.Zero ? "00:00:00" : t.ToString(@"hh\:mm\:ss");
}
