// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesControlService.cs
// 层级: UI 层 — MES 监控的控制下发
// 作用: 把监控页上的「启动 / 停止 / 复位」变成对 PLC 的一次写入。
//
// 与 MesDataSource 的分工：
//   那一个只算不写，本类只写不算。分开不是为了好看——监控页每秒要取好几次快照，
//   把写入混进那条路径上，任何一次误触发都会变成一串误触发。
//
// 下发链路：
//   Index.razor → 本类 → IWebVariableService → IHostingClient → Hosting.App → 协议插件
//   本类不认识任何协议，只给出「哪条变量、写什么」，编码与字节序是下游的事。
//
// 这是整个工程里<b>唯一</b>会让设备动起来的地方，因此：
//   · 每一次尝试都写日志，成功与失败都写——现场追「刚才谁按的」只能靠这个
//   · 下发之前再挡一次（见 MesControlGuard），不信任界面上的灰
//   · 同一个点位不允许两次下发重叠
//   · 脉冲的收尾<b>不跟随</b>调用方的取消令牌
//
// 按下一次不等于只发一次：「启动」和「停止」按下去是一个会一直维持的<b>意图</b>，
// 由本类末尾的保持循环负责让设备跟上——断电重启、掉线重连之后都会重新下发。
// 那一段是本文件里风险最高的部分，它自己的注释把边界和理由写在了开头。
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>监控页能下发的三个动作。</summary>
/// <remarks>
/// 只有这三个。状态点位是只读的，不在此列；
/// 「开始监控 / 停止监控」是页面自己的事，不写设备。
/// </remarks>
public enum MesCommand
{
    /// <summary>启动。</summary>
    Start,

    /// <summary>停止。</summary>
    Stop,

    /// <summary>复位。</summary>
    Reset,
}

/// <summary>下发结果的轻重。</summary>
/// <remarks>
/// 三档而不是成功/失败两档，是整线扇出逼出来的：
/// 五个工站里三个下发了、两个连不上，既不是「成功」也不是「失败」。
/// 归成成功会把两台没启动的设备藏掉；归成失败又会让人以为整条线都没动。
/// </remarks>
public enum MesOutcomeLevel
{
    /// <summary>该下发的都下发了。</summary>
    Ok,

    /// <summary>下发了，但有工站被跳过——线没有整条起来。</summary>
    Partial,

    /// <summary>一站都没能下发，或下发过程中出错。</summary>
    Error,
}

/// <summary>一次下发的结果。</summary>
/// <param name="Level">轻重。</param>
/// <param name="Code">失败代码；成功时为空串。</param>
/// <param name="Message">面向操作员的一句话。</param>
/// <remarks>
/// 说的是<b>那一帧写进去了</b>，不是「设备已经启动」。
/// 设备到底动没动要看状态点位——那是 MesDataSource 下一次快照的事。
/// 这两件事必须分开：把写成功说成启动成功，会让一台收到指令却没动的设备
/// 在界面上显示为正常。
/// </remarks>
public sealed record MesControlOutcome(MesOutcomeLevel Level, string Code, string Message)
{
    /// <summary>下发有没有走通。跳过了几站仍算走通——那正是整线下发要的语义。</summary>
    public bool Success => Level != MesOutcomeLevel.Error;
}

/// <summary>一条产线上正在保持的指令。</summary>
/// <param name="LineId">产线 Id。</param>
/// <param name="LineName">产线名。</param>
/// <param name="StartHeld">保持着「启动」的工站数。</param>
/// <param name="StopHeld">保持着「停止」的工站数。</param>
/// <param name="Stations">哪一站保持着哪个指令，键是工站序号。</param>
/// <param name="Pending">还没到位、正在继续下发的工站，形如「贴片机→启动」。</param>
/// <param name="Round">已经重发过多少轮；刚按下时是 0。</param>
/// <param name="Elapsed">已保持多久，形如 <c>00:12:30</c>。</param>
/// <remarks>
/// 启动与停止的数字要<b>分开报</b>，不能合成一个「保持 N 站」：整线按了启动、
/// 又把其中一站单独按停之后，这条线上同时存在两种相反的意图，
/// 合成一个数字会让操作员以为整条线都在往同一个方向走。
/// <para>
/// <paramref name="Stations"/> 是给工站卡片上那三个按钮用的：光有整线的两个数字，
/// 页面能说出「这条线保持着启动」，却指不出被单独按停的是哪一站——
/// 而那一站恰恰是现场有人在动的那一台。
/// </para>
/// </remarks>
public sealed record MesHold(
    string LineId,
    string LineName,
    int StartHeld,
    int StopHeld,
    IReadOnlyDictionary<int, MesCommand> Stations,
    IReadOnlyList<string> Pending,
    int Round,
    string Elapsed);

/// <summary>控制下发契约。</summary>
public interface IMesControlService
{
    /// <summary>
    /// 对某条产线或某个工站下发一个动作。
    /// </summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="stationIndex">工站序号；<c>-1</c> 表示整线（扇出到全部工站）。</param>
    /// <param name="command">动作。</param>
    /// <remarks>
    /// 「启动」「停止」除了当场下发，还会把这个意图<b>保持住</b>：
    /// 覆盖到的工站一旦掉出目标状态（掉线、断电重启、被现场停掉），后台会重新下发，
    /// 直到有人按下相反的指令或撤销保持。「复位」只发一次，并撤掉同范围的保持。
    /// </remarks>
    Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command);

    /// <summary>
    /// 把一个参数值下发到这条线上每个为它指定了变量的工站。
    /// </summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="paramId">参数 Id，见 <c>WebLine.Params</c>。</param>
    /// <param name="value">要写的值，按各工站那条变量自己的数据类型与小数位换算。</param>
    /// <remarks>
    /// <b>不保持</b>：写一次就完了，不会再补写。设定值现场常要在 HMI 上微调，
    /// 保持会把人刚调好的值改回去。丢没丢由回显负责说——MES 页显示的是
    /// 各工站读回来的当前值，不是上次发的值。
    /// <para>
    /// 没为这个参数指定变量的工站直接跳过，不算失败：一条线上
    /// 「每台设备都有同一个设定」本来就不成立。
    /// </para>
    /// </remarks>
    Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value);

    /// <summary>当前有指令在保持的产线；没有时为空。</summary>
    IReadOnlyList<MesHold> Holds { get; }

    /// <summary>撤销某条线上全部保持中的指令。</summary>
    /// <param name="lineId">产线 Id。</param>
    void CancelHold(string lineId);

    /// <summary>保持状态有变。来自后台线程，页面必须经 InvokeAsync 重绘。</summary>
    event Action? Changed;
}

/// <summary>控制下发实现。单例。</summary>
public sealed class MesControlService : IMesControlService
{
    /// <summary>产线编排，点位配置的来源。</summary>
    private readonly WebLineStore _lines;

    /// <summary>变量表，点位指向的变量定义。</summary>
    private readonly WebVariableStore _vars;

    /// <summary>设备配置，用于日志里写清是哪台。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>会话，提供路由在线状态。</summary>
    private readonly EngineSession _session;

    /// <summary>底层写入。编码与字节序都在它里面。</summary>
    private readonly IWebVariableService _io;

    /// <summary>设备连接。下发前把没连上的那台拉起来，见 EnsureConnectedAsync。</summary>
    private readonly IWebDeviceService _link;

    /// <summary>监控快照，用来判「这一站起来了没有」。只读不写。</summary>
    private readonly IMesDataSource _mes;

    /// <summary>应用日志。控制动作的审计就靠它。</summary>
    private readonly AppLogStore _log;

    /// <summary>
    /// 正在下发中的点位（按变量 Id）。
    /// </summary>
    /// <remarks>
    /// 防的是脉冲重叠：连点两下启动，第二帧的「写 1」可能落在第一帧的「写 0」之后，
    /// 于是点位被永久置 1，下一次上升沿再也来不了。
    /// <para>
    /// 重叠时<b>直接拒绝</b>而不是排队。排队意味着操作员放弃之后，
    /// 那一帧还会在某个时刻自己发出去——控制指令绝不能有这种延迟生效。
    /// </para>
    /// 用 Id 而不是点位对象：整线的启动和某个工站的启动可能指向同一条变量。
    /// </remarks>
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    /// <summary>日志分类名。</summary>
    private const string Cat = "MES控制";

    /// <param name="lines">产线编排。</param>
    /// <param name="vars">变量表。</param>
    /// <param name="devices">设备配置。</param>
    /// <param name="session">会话。</param>
    /// <param name="io">底层写入。</param>
    /// <param name="link">设备连接。</param>
    /// <param name="mes">监控快照。</param>
    /// <param name="log">应用日志。</param>
    public MesControlService(
        WebLineStore lines,
        WebVariableStore vars,
        WebDeviceStore devices,
        EngineSession session,
        IWebVariableService io,
        IWebDeviceService link,
        IMesDataSource mes,
        AppLogStore log)
    {
        _lines = lines;
        _vars = vars;
        _devices = devices;
        _session = session;
        _io = io;
        _link = link;
        _mes = mes;
        _log = log;
    }

    // =========================================================================
    // 下发
    // =========================================================================

    /// <inheritdoc />
    public async Task<MesControlOutcome> ExecuteAsync(
        string lineId, int stationIndex, MesCommand command)
    {
        WebLine? line = _lines.Get(lineId);
        if (line is null)
            return Fail("LINE_GONE", "产线已不存在，刷新页面。");

        // 先落意图，再下发。
        //
        // 顺序是硬性的：按下「停止」的那一瞬间，这一站原来保持着的「启动」就必须失效。
        // 反过来写的话，停止指令发出去到意图更新之间留着一个窗口，后台循环恰好在那个
        // 窗口里醒来，就会把刚停下的设备又拉起来——而操作员正站在它旁边。
        //
        // 也因此，意图不等首帧的结果。首帧失败恰恰是最需要保持的情形：
        // 设备还没上电、网线刚插回去——那正是「按一次就该熬过去」的那几种。
        ApplyHold(line, stationIndex, command);

        if (stationIndex >= 0)
            return await OneStationAsync(line, stationIndex, command).ConfigureAwait(false);

        return await WholeLineAsync(line, command).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value)
    {
        WebLine? line = _lines.Get(lineId);
        if (line is null)
            return Fail("LINE_GONE", "产线已不存在，刷新页面。");

        WebParam? p = line.Params
            .FirstOrDefault(x => string.Equals(x.Id, paramId, StringComparison.Ordinal));

        if (p is null)
            return Fail("PARAM_GONE", "这个参数已不存在，刷新页面。");

        // 空值一律挡下。往 PLC 写一个空串，到了下游会变成 0——
        // 而「把节拍设成 0」和「我什么都没填」是两件完全不同的事
        string v = (value ?? string.Empty).Trim();
        if (v.Length == 0)
            return Fail("EMPTY", "先填一个值再下发。");

        return await WriteParamCoreAsync(line, p, v).ConfigureAwait(false);
    }

    /// <summary>对单个工站下发。</summary>
    private async Task<MesControlOutcome> OneStationAsync(
        WebLine line, int stationIndex, MesCommand command)
    {
        if (stationIndex >= line.Stations.Count)
            return Fail("STATION_GONE", "工站已不存在，刷新页面。");

        WebStation st = line.Stations[stationIndex];
        string target = Name(line) + " · " + DeviceName(st.RouteId);

        // 没连上就先连一次，再判——不该要求操作员先去设备页点「连接」
        StationTarget t = await EnsureConnectedAsync(Resolve(st, command), Label(command))
            .ConfigureAwait(false);

        // 关口。界面上的灰只是护栏——从渲染到点击之间，路由可能掉线、
        // 变量可能被删、方向可能被改成只读
        if (!t.Check.Allowed)
        {
            _log.Warn(Cat, Label(command) + " 被拒绝：" + target + " — " + t.Check.Reason);
            return Fail("NOT_ALLOWED", t.Check.Reason);
        }

        return await PulseAsync(t.Point!, t.Variable!, Label(command), target).ConfigureAwait(false);
    }

    /// <summary>
    /// 整线下发：挨个写每个工站控制器的对应地址。
    /// </summary>
    /// <remarks>
    /// 一条产线就是由一个个控制器组成的，没有凌驾其上的「整线控制器」。
    /// 所以整线启动＝把启动写给每一台，而不是写给某一台特殊的。
    /// <para>
    /// <b>连不上的直接跳过，不阻塞其余工站。</b>为了两台掉线的设备
    /// 把另外八台也拦下，等于让整条线陪着一起停——现场要的恰恰相反。
    /// 但跳过必须说出来：线没有整条起来，这件事操作员必须知道，
    /// 所以结果是 <see cref="MesOutcomeLevel.Partial"/> 而不是「成功」。
    /// </para>
    /// <para>
    /// 各站<b>并行</b>下发。挨个来的话，每站要等前一站的脉冲走完，
    /// 十个工站配 300 ms 脉冲，最后一台要等三秒才收到指令——
    /// 这对启动只是慢，对停止就是三秒的危险。
    /// 各站是各自独立的路由，并发由通讯层按路由排队，互不影响。
    /// </para>
    /// </remarks>
    private async Task<MesControlOutcome> WholeLineAsync(WebLine line, MesCommand command)
    {
        if (line.Stations.Count == 0)
            return Fail("NO_STATION", "这条线还没有工站。到「产线配置」里添加。");

        _log.Info(Cat, "整线" + Label(command) + " 下发：" + Name(line) + " — " + line.Stations.Count + " 站");

        // 每一站各走各的「连接 → 下发」，整条流水线并行。
        //
        // 关键是<b>不能</b>先把所有站的连接等完再统一下发：一台拔了网线的设备
        // 要耗掉整个 TCP 连接超时，在线的那几台就得陪着一起等。实测过——
        // 三站里一台连不上时，另外两台被拖了两秒才收到指令。
        // 对启动只是慢，对停止就是两秒的危险。
        StationRun[] runs = await Task.WhenAll(
            line.Stations.Select(st => RunOneAsync(line, st, command)))
            .ConfigureAwait(false);

        List<string> skipped = new();
        List<string> ranNames = new();
        List<MesControlOutcome> results = new();

        foreach (StationRun r in runs)
        {
            if (r.Outcome is null)
            {
                skipped.Add(r.Name + "（" + r.SkipReason + "）");
                continue;
            }

            ranNames.Add(r.Name);
            results.Add(r.Outcome);
        }

        if (results.Count == 0)
        {
            string why = string.Join("、", skipped);
            _log.Warn(Cat, "整线" + Label(command) + " 被拒绝：" + Name(line) + " — 无可下发工站；" + why);

            return Fail("NONE_RUNNABLE", "没有一个工站能下发" + Label(command) + "：" + why);
        }

        return Summarize(
            line,
            "整线" + Label(command) + " ",
            line.Stations.Count,
            "这条线没有整条起来。",
            ranNames,
            results,
            skipped);
    }

    /// <summary>一站的完整过程：没连上先连，能下发就下发。</summary>
    /// <param name="line">产线，用于拼日志里的目标名。</param>
    /// <param name="st">工站。</param>
    /// <param name="command">动作。</param>
    /// <param name="quiet">
    /// 这一趟不写日志。保持循环每 5 秒就走一遍这条路径，照常写的话
    /// 只要一台设备长期连不上，它自己的日志就能把整个日志环冲干净——
    /// 那一段改由 NoteRound 按「情况有变才写」记，理由见 HeartbeatRounds。
    /// </param>
    /// <returns>下发过的带 <c>Outcome</c>；被跳过的带 <c>SkipReason</c>。</returns>
    private async Task<StationRun> RunOneAsync(
        WebLine line, WebStation st, MesCommand command, bool quiet = false)
    {
        StationTarget t = await EnsureConnectedAsync(Resolve(st, command), Label(command), quiet)
            .ConfigureAwait(false);

        if (!t.Check.Allowed)
            return new StationRun(t.Name, Short(t.Check.Reason), null);

        MesControlOutcome o = await PulseAsync(
            t.Point!, t.Variable!, Label(command), Name(line) + " · " + t.Name, quiet)
            .ConfigureAwait(false);

        return new StationRun(t.Name, null, o);
    }

    /// <summary>整线下发时，一个工站的去向。</summary>
    /// <param name="Name">工站显示名。</param>
    /// <param name="SkipReason">被跳过的原因；下发过则为 null。</param>
    /// <param name="Outcome">下发结果；被跳过则为 null。</param>
    private sealed record StationRun(string Name, string? SkipReason, MesControlOutcome? Outcome);

    /// <summary>把逐站结果汇成一句话。</summary>
    /// <remarks>
    /// 失败的工站必须<b>逐个点名</b>。只说「2 站失败」的话，
    /// 操作员得挨个去翻才知道是哪两台——而这两台此刻正停在产线上。
    /// </remarks>
    /// <param name="line">产线。</param>
    /// <param name="head">这句话的开头，例如 <c>整线启动 </c> 或 <c>参数 节拍设定 </c>。</param>
    /// <param name="total">本次该覆盖到的工站总数。</param>
    /// <param name="skipNote">有工站被跳过时补的那半句，说清跳过意味着什么。</param>
    /// <param name="ranNames">真正下发过的工站名，与 <paramref name="results"/> 同序。</param>
    /// <param name="results">逐站结果。</param>
    /// <param name="skipped">被跳过的工站，已带原因。</param>
    private MesControlOutcome Summarize(
        WebLine line,
        string head,
        int total,
        string skipNote,
        List<string> ranNames,
        List<MesControlOutcome> results,
        List<string> skipped)
    {
        List<string> failed = new();
        for (int i = 0; i < results.Count; i++)
        {
            if (!results[i].Success)
                failed.Add(ranNames[i] + "（" + Short(results[i].Message) + "）");
        }

        int ok = results.Count - failed.Count;

        if (failed.Count > 0)
        {
            _log.Error(
                Cat,
                head + "部分失败：" + Name(line) + " — 成功 " + ok + " 站，失败 " + string.Join("、", failed));

            return new MesControlOutcome(
                MesOutcomeLevel.Error,
                "PARTIAL_FAIL",
                head + "成功 " + ok + " 站，失败 " + failed.Count + " 站：" + string.Join("、", failed));
        }

        if (skipped.Count > 0)
        {
            _log.Warn(
                Cat,
                head + "完成：" + Name(line) + " — 已下发 " + ok + "/" + total
                + " 站，跳过 " + string.Join("、", skipped));

            return new MesControlOutcome(
                MesOutcomeLevel.Partial,
                "SKIPPED",
                head + "已下发 " + ok + " 站；" + skipped.Count + " 站跳过："
                + string.Join("、", skipped) + "。" + skipNote);
        }

        _log.Info(Cat, head + "完成：" + Name(line) + " — 全部 " + ok + " 站");

        return new MesControlOutcome(
            MesOutcomeLevel.Ok, string.Empty, head + "已下发到全部 " + ok + " 站。");
    }

    // =========================================================================
    // 参数下发
    // =========================================================================
    //
    // 和整线启停走的是同一条路，区别只有三处：
    //
    //   · 写什么由操作员当场填，不是配置里那个固定的 WriteValue
    //   · <b>恒不脉冲</b>。设定值写进去就得留着；脉冲会在几百毫秒后把它清成 0，
    //     那是控制点位要的行为，对参数则是把刚发下去的设定当场抹掉
    //   · 没绑这个参数的工站不算「跳过」，它本来就没有这个参数——
    //     一条线上「每台设备都有温度设定」本来就不成立
    //
    // 参数<b>不保持</b>。设定值现场常要在 HMI 上微调，保持会把人刚调好的值
    // 每 5 秒改回去，而他看不出是谁改的。丢没丢由回显负责说：MES 页显示的是
    // 各工站读回来的当前值，各站不一致时直接标出来。

    /// <summary>把一个参数值写到这条线上每个绑了它的工站。</summary>
    private async Task<MesControlOutcome> WriteParamCoreAsync(
        WebLine line, WebParam p, string value)
    {
        List<WebStation> targets = line.Stations
            .Where(st => st.ParamVariableId(p.Id).Length > 0)
            .ToList();

        if (targets.Count == 0)
        {
            _log.Warn(Cat, "参数下发被拒绝：" + Name(line) + " · " + p.Name + " — 没有工站指定变量");

            return Fail(
                "NO_BINDING",
                "「" + p.Name + "」还没有任何工站指定变量。到「产线配置」里点工站卡片，"
                + "在这个参数那一行选一条变量。");
        }

        _log.Info(
            Cat,
            "参数下发：" + Name(line) + " · " + p.Name + " = " + value + " — " + targets.Count + " 站");

        // 各站并行，理由与整线下发同：一台连不上的设备不该让其余几台陪着等
        StationRun[] runs = await Task.WhenAll(targets.Select(st => RunParamAsync(line, st, p, value)))
            .ConfigureAwait(false);

        List<string> skipped = new();
        List<string> ranNames = new();
        List<MesControlOutcome> results = new();

        foreach (StationRun r in runs)
        {
            if (r.Outcome is null) { skipped.Add(r.Name + "（" + r.SkipReason + "）"); continue; }

            ranNames.Add(r.Name);
            results.Add(r.Outcome);
        }

        if (results.Count == 0)
        {
            string why = string.Join("、", skipped);
            _log.Warn(Cat, "参数下发被拒绝：" + Name(line) + " · " + p.Name + " — 无可下发工站；" + why);

            return Fail("NONE_RUNNABLE", "没有一个工站能写「" + p.Name + "」：" + why);
        }

        return Summarize(
            line,
            "参数 " + p.Name + " ",
            targets.Count,
            "这几站还是旧值。",
            ranNames,
            results,
            skipped);
    }

    /// <summary>一个工站写一次参数：没连上先连，能写就写。</summary>
    /// <remarks>
    /// 拿参数绑定当场拼一条 <see cref="WebPointRef"/>，好让这一趟完全复用
    /// 启停那条链路——关口、自动连接、写入、在途互斥一个不少。
    /// 另起一套的话，这四道里漏掉任何一道都不会有人发现，直到现场出事。
    /// </remarks>
    private async Task<StationRun> RunParamAsync(
        WebLine line, WebStation st, WebParam p, string value)
    {
        WebPointRef point = new()
        {
            VariableId = st.ParamVariableId(p.Id),
            WriteValue = value,

            // 恒为 0：设定值写进去就得留着，见本段开头
            PulseMs = 0,
        };

        string label = "参数 " + p.Name;
        WebVariable? v = Lookup(point.VariableId);
        MesControlCheck check = MesControlGuard.Check(point, v, _session.IsRouteOnline(st.RouteId));

        StationTarget t = await EnsureConnectedAsync(
            new StationTarget(st.RouteId, DeviceName(st.RouteId), point, v, check), label)
            .ConfigureAwait(false);

        if (!t.Check.Allowed) return new StationRun(t.Name, Short(t.Check.Reason), null);

        MesControlOutcome o = await PulseAsync(
            t.Point!, t.Variable!, label, Name(line) + " · " + t.Name).ConfigureAwait(false);

        return new StationRun(t.Name, null, o);
    }

    /// <summary>一个工站在本次动作里的下发对象。</summary>
    /// <param name="RouteId">该工站那台设备，没连上时要拿它去连。</param>
    /// <param name="Name">工站显示名，用于提示与日志。</param>
    /// <param name="Point">点位；未绑定时为 null。</param>
    /// <param name="Variable">点位指向的变量；未绑定或已删除时为 null。</param>
    /// <param name="Check">这一站此刻能不能下发。</param>
    private sealed record StationTarget(
        string RouteId, string Name, WebPointRef? Point, WebVariable? Variable, MesControlCheck Check);

    /// <summary>把一个工站解析成下发对象，并当场过一遍关口。</summary>
    private StationTarget Resolve(WebStation st, MesCommand command)
    {
        WebPointRef? p = PointOf(st, command);
        WebVariable? v = p is null || !p.Bound ? null : Lookup(p.VariableId);
        MesControlCheck c = MesControlGuard.Check(p!, v, _session.IsRouteOnline(st.RouteId));

        return new StationTarget(st.RouteId, DeviceName(st.RouteId), p, v, c);
    }

    /// <summary>
    /// 没连上就先连，连上了再下发。
    /// </summary>
    /// <remarks>
    /// 操作员按的是「启动」，不该被要求先去设备页点一遍「连接」——
    /// 那是把软件的内部状态摊给人去维护。后台本来就在自动重连（见 EngineSession
    /// 的对账），这里是<b>不等它那一拍</b>：按下去立刻试一次。
    /// <para>
    /// 只对<b>确实没连上</b>的那几台做。已经在线的一台都不碰，
    /// 也就一毫秒都不耽误——这一点对「停止」很要紧：
    /// 为了旁边一台掉线的设备让停止指令多等几秒，是拿在跑的设备去等不在跑的。
    /// </para>
    /// <para>
    /// 连不上也不算错，按原样返回那条「设备未连接」——整线下发会把它跳过去，
    /// 其余工站照常。这正是「连不上的就不管他」。
    /// </para>
    /// </remarks>
    private async Task<StationTarget> EnsureConnectedAsync(
        StationTarget t, string label, bool quiet = false)
    {
        // 只救「就差没连上」的那种。没配点位、变量被删、只读，连上了也没用
        if (t.Check.Block != MesBlock.Offline) return t;

        // 人在设备页手动断开的不替人连。那往往是检修：上位机要松开串口、
        // 现场有人在动这台设备。设备服务的 ConnectAsync 会撤掉「断开」的保持——
        // 那是给人亲手点「连接」用的，在这里调它，等于另一个人在 MES 页按一下「启动」
        // 就把检修中的设备连回去、接着往它的 PLC 里写指令
        if (_link.IsManuallyDisconnected(t.RouteId))
        {
            if (!quiet) _log.Warn(Cat, "未自动连接：" + t.Name + " 已在设备页手动断开，点「连接」后再下发");
            return t;
        }

        if (!quiet) _log.Info(Cat, label + " 前自动连接：" + t.Name);

        DeviceOperationResult r = await _link
            .ConnectAsync(t.RouteId)
            .ConfigureAwait(false);

        if (!r.Success)
        {
            if (!quiet) _log.Warn(Cat, "自动连接失败：" + t.Name + " — " + r.ErrorMessage);
            return t;
        }

        // 复判时<b>直接给 true</b>，不去问 _session.IsRouteOnline。
        //
        // 那个方法读的是状态流填的表，而状态流是另一条<b>异步</b>通路：
        // ConnectAsync 返回时，注册成功的消息还没走完「引擎事件 → gRPC 流 →
        // 客户端回调 → 写入状态表」这一圈。去问它多半会得到 false，
        // 于是刚刚连上的设备仍被判成「未连接」而跳过——连了等于没连，
        // 而日志里还留着一条「自动连接」的成功记录，对不上。
        //
        // 注册成功本身就是权威信号：RegisterRoute 失败时报的正是 TCP 连接失败，
        // 它返回成功就意味着链路已经建起来了。
        MesControlCheck again = MesControlGuard.Check(t.Point!, t.Variable, routeOnline: true);

        return t with { Check = again };
    }

    /// <summary>
    /// 把一句提示压成短语，用在「某某站（原因）」这种并列里。
    /// </summary>
    /// <remarks>
    /// 原句都带「到某某页改」的后半句，五六站并排列出来会糊成一大段。
    /// 完整原因在日志里，界面上只留能分辨是哪一类的那半句。
    /// </remarks>
    private static string Short(string reason)
    {
        int cut = reason.IndexOf('。');
        string s = cut > 0 ? reason[..cut] : reason;

        return s.Length > 24 ? s[..24] + "…" : s;
    }

    /// <summary>
    /// 写一帧，必要时在脉冲时长之后把它复位。
    /// </summary>
    /// <remarks>
    /// 首帧失败就到此为止，不再写 0——设备根本没收到 1，
    /// 再补一个 0 只是多打扰一次，还会在日志里留下一条看不懂的写入。
    /// </remarks>
    private async Task<MesControlOutcome> PulseAsync(
        WebPointRef point, WebVariable v, string label, string target, bool quiet = false)
    {
        // 占位。同一条变量上已有一次下发在途时直接退，理由见 _inFlight
        if (!_inFlight.TryAdd(v.Id, 0))
        {
            if (!quiet) _log.Warn(Cat, label + " 被拒绝：" + target + " — 上一次下发还没走完");
            return Fail("BUSY", "上一次下发还没走完，稍候再按。");
        }

        try
        {
            if (!quiet)
                _log.Info(Cat, label + " 下发：" + target + " — " + MesControlGuard.Describe(point, v));

            HostingOperationResult first = await WriteAsync(v, point.WriteValue).ConfigureAwait(false);
            if (!first.Success)
            {
                if (!quiet)
                    _log.Error(Cat, label + " 失败：" + target + " — " + first.ErrorCode + " " + first.ErrorMessage);

                return Fail(first.ErrorCode, "下发失败：" + first.ErrorMessage);
            }

            // 不脉冲：写进去就保持。多用于「模式字」这类需要留着的点位
            if (point.PulseMs <= 0)
            {
                if (!quiet) _log.Info(Cat, label + " 已写入并保持：" + target);
                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, label + " 已下发。");
            }

            await Task.Delay(point.PulseMs).ConfigureAwait(false);

            // 收尾必须发生。这里<b>不接</b>调用方的取消令牌：
            // 浏览器在脉冲中途关掉、Blazor 电路断开，都不能成为点位停在 1 的理由
            HostingOperationResult tail = await WriteAsync(v, "0").ConfigureAwait(false);
            if (tail.Success)
            {
                if (!quiet) _log.Info(Cat, label + " 完成：" + target + " — 脉冲已复位");
                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, label + " 已下发。");
            }

            // 重试一次。收尾失败多半是一次瞬时的通讯抖动，而代价却很重
            HostingOperationResult retry = await WriteAsync(v, "0").ConfigureAwait(false);
            if (retry.Success)
            {
                if (!quiet)
                    _log.Warn(Cat, label + " 完成：" + target + " — 脉冲复位重试一次才成功");

                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, label + " 已下发（复位重试一次）。");
            }

            // 点位停在 1 了。对上升沿触发的 PLC，这意味着<b>下一次按不会有反应</b>，
            // 而界面上什么都看不出来。必须说出来，并且说清该去哪儿手动清。
            //
            // 保持循环里走的是 quiet：这一条会每 5 秒重复一次，照写会把日志环冲干净。
            // 那条路径由 NoteRound 代劳——它见到 PULSE_STUCK 会升到 Error，
            // 并把下面那句「到变量配置手动写 0」原样带出去
            if (!quiet)
                _log.Error(
                    Cat,
                    label + " 脉冲未复位：" + target + " — " + v.Name + " 仍为 " + point.WriteValue
                    + "，" + retry.ErrorCode + " " + retry.ErrorMessage
                    + "。上升沿触发的设备在此点位清零前不会再响应。");

            return Fail(
                "PULSE_STUCK",
                label + " 已发出，但脉冲没能复位——" + v.Name + " 仍停在 "
                + point.WriteValue + "。到「变量配置」手动写 0，否则下一次按可能没有反应。");
        }
        finally
        {
            _inFlight.TryRemove(v.Id, out _);
        }
    }

    /// <summary>
    /// 按给定的值写一条变量。
    /// </summary>
    /// <remarks>
    /// 传的是<b>副本</b>而不是变量表里那个对象：<c>WebVariableStore.GetAll</c> 交出的是
    /// 内部实例，直接改它的 <c>WriteText</c> 会把操作员正在变量页输入框里打的字冲掉，
    /// 而且两次并发下发会互相覆盖对方的值。
    /// <para>
    /// 小数位照旧参与换算——这条变量的 Decimals 是变量自己的属性，
    /// 在这里绕过它，同一条点位手动写和按钮写就会得出两个不同的结果。
    /// </para>
    /// </remarks>
    private Task<HostingOperationResult> WriteAsync(WebVariable v, string value) =>
        _io.WriteAsync(new WebVariable
        {
            Id = v.Id,
            Name = v.Name,
            RouteId = v.RouteId,
            Address = v.Address,
            DataType = v.DataType,
            Length = v.Length,
            Decimals = v.Decimals,
            Access = v.Access,
            WriteText = value,
        });

    // =========================================================================
    // 小工具
    // =========================================================================


    /// <summary>工站的某个动作对应哪个点位。</summary>
    private static WebPointRef? PointOf(WebStation st, MesCommand c) => c switch
    {
        MesCommand.Start => st.Start,
        MesCommand.Stop => st.Stop,
        MesCommand.Reset => st.Reset,
        _ => null,
    };

    /// <summary>动作的中文名，日志与提示共用一份。</summary>
    public static string Label(MesCommand c) => c switch
    {
        MesCommand.Start => "启动",
        MesCommand.Stop => "停止",
        MesCommand.Reset => "复位",
        _ => c.ToString(),
    };

    /// <summary>按 Id 找变量。</summary>
    private WebVariable? Lookup(string id) =>
        _vars.GetAll().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));

    /// <summary>设备显示名，用于日志。</summary>
    private string DeviceName(string routeId) => _devices.Get(routeId)?.Name ?? routeId;

    /// <summary>产线显示名。</summary>
    private static string Name(WebLine l) => l.Name.Length > 0 ? l.Name : l.Id;

    /// <summary>失败结果的简写。</summary>
    private static MesControlOutcome Fail(string code, string msg) =>
        new(MesOutcomeLevel.Error, code, msg);

    // =========================================================================
    // 指令保持
    // =========================================================================
    //
    // 「按一次启动就一直发，直到起来为止」曾经是这一段的全部职责，做法是一轮
    // 两分钟的重试，全部工站读到 RUN 就收工。现场跑下来发现它盖不住真正花时间的
    // 那一种：<b>启动成功之后</b> PLC 断电检修再上电，回来停在手动态，
    // 而那时候重试循环早已结束，没有任何人再往它发指令——线就那么停着，
    // 直到有人发现、跑到现场、按一遍本地启动。要省的正是这趟路。
    //
    // 所以语义从「重试」改成「保持」：按下的不是一次动作，而是一个<b>意图</b>。
    // 意图落在工站上，后台循环负责让现实与意图一致——掉线、断电重启、被现场停掉，
    // 任何一次偏离都会被重新下发，没有期限。
    //
    // 反复往机器发指令是这个工程里最危险的一件事，边界钉死六条：
    //
    //   1. 「停止」当场撤销同一范围内保持着的「启动」，而且<b>撤在下发之前</b>。
    //      这是硬联锁：没有它，操作员按下停止、设备停了，循环几秒后又把它拉起来——
    //      而他正站在设备旁边。
    //   2. 单站按下只动那一站。整线保持启动的线上，某一站被单独按停，
    //      那一站就退出启动保持，其余站不受影响——现场停一台去处理料是常事。
    //   3. 复位<b>不保持</b>。复位清的是锁存故障，反复发等于把刚亮起的报警
    //      立刻抹掉，操作员永远看不见故障原因。按一次发一次，并且顺带撤掉
    //      同范围的保持——按复位的人多半正要去动那台设备。
    //   4. 工站一报警就<b>退出</b>启动保持，清完故障要人重新按一次。不这么做的话，
    //      设备会在报警消失的那一刻自己动起来——而刚处理完故障的人可能还没走开。
    //   5. 保持期间必须看得见、随时能撤。一个在后台悄悄发指令的循环，
    //      比不发危险得多——页面顶部那条常驻横幅和它旁边的「撤销保持」是刹车。
    //   6. 保持<b>只活在内存里，不落盘</b>。软件重启之后一条保持都不剩，
    //      要人重新按一次——这是现场定的规矩，不是还没做的功能。
    //      落盘的话，客户端一开机就会自己把机器启动起来，而那一刻没有任何人
    //      按过按钮、也没有任何人在现场确认。<b>别给 _holds 加持久化。</b>
    //
    // 「到位了没有」一律以<b>状态点位读到的状态</b>为准，不以「那一帧写成功」为准：
    // 写进去只说明 PLC 收到了，收到之后动没动是另一回事。没绑状态点位的工站
    // 因此不参与保持——判不出成败，保持就成了无限次盲发。

    /// <summary>两轮之间隔多久（毫秒）。</summary>
    /// <remarks>
    /// 5 秒：短了等于连点，PLC 还没走完上一次的启动时序就又来一帧；
    /// 长了则错过「刚就绪」的那个窗口，白等一轮。
    /// </remarks>
    private const int HoldIntervalMs = 5000;

    /// <summary>情况没变时，隔多少轮写一条心跳日志。</summary>
    /// <remarks>
    /// 120 轮 ＝ 10 分钟。保持是没有期限的，若按每轮一条写日志，
    /// 一台关着电的 PLC 每分钟能写出十几条，而 <see cref="AppLogStore.Capacity"/>
    /// 只有 2000 条——不到一小时就被自己的心跳冲干净，别的线的故障全被挤掉。
    /// 因此只在<b>情况有变</b>时写，外加这一条低频心跳证明循环还活着。
    /// </remarks>
    private const int HeartbeatRounds = 120;

    /// <summary>各产线正在保持的指令，按产线 Id 索引。</summary>
    private readonly ConcurrentDictionary<string, Hold> _holds =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 保持的增删改都在这把锁里。
    /// </summary>
    /// <remarks>
    /// 按钮是人点的，频率极低，用一把锁换「循环恰好被创建一次」这件事的确定性，
    /// 比一串 GetOrAdd 加标志位的组合好读也好证。循环自己读
    /// <see cref="Hold.Desired"/> 不走这把锁——那是并发字典。
    /// </remarks>
    private readonly object _holdGate = new();

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public IReadOnlyList<MesHold> Holds =>
        _holds.Values
            .Select(h =>
            {
                // Desired 只快照<b>一次</b>。分三次去遍历它的话，中间循环线程
                // 恰好撤掉一站，就会报出「保持启动 3 站」而清单里只有 2 站这种自相矛盾的数
                Dictionary<int, MesCommand> st = h.Desired.ToDictionary(kv => kv.Key, kv => kv.Value);

                return new MesHold(
                    h.LineId,
                    h.LineName,
                    st.Count(kv => kv.Value == MesCommand.Start),
                    st.Count(kv => kv.Value == MesCommand.Stop),
                    st,
                    h.Pending,
                    h.Round,
                    Elapsed(h.Since));
            })
            .ToList();

    /// <inheritdoc />
    public void CancelHold(string lineId) => StopHold(lineId, "人工撤销");

    /// <summary>一条产线上保持中的指令。</summary>
    private sealed class Hold
    {
        /// <summary>产线 Id。</summary>
        public required string LineId { get; init; }

        /// <summary>产线名，写日志与界面提示用。</summary>
        public required string LineName { get; init; }

        /// <summary>取消源。撤销保持与产线被删都经它。</summary>
        public required CancellationTokenSource Cts { get; init; }

        /// <summary>从什么时候开始保持的。</summary>
        public required DateTime Since { get; init; }

        /// <summary>
        /// 每个工站各自该保持的指令，键是工站序号。
        /// </summary>
        /// <remarks>
        /// 按工站存而不是一条产线存一个：整线保持启动的线上，某一站被单独按停之后，
        /// 这两个意图必须能同时存在。存成一条产线一个指令的话，那一站要么被强行拉起来，
        /// 要么得靠一张「例外名单」去打补丁。
        /// </remarks>
        public ConcurrentDictionary<int, MesCommand> Desired { get; } = new();

        /// <summary>已经重发过多少轮。刚按下时是 0——那一发是 ExecuteAsync 打的。</summary>
        public int Round;

        /// <summary>这一轮还没到位、正在继续下发的工站，形如「贴片机→启动」。</summary>
        public IReadOnlyList<string> Pending = Array.Empty<string>();

        /// <summary>上一次写进日志的情况摘要。只有循环线程碰。</summary>
        public string LastNote = string.Empty;

        /// <summary>上一次写日志是第几轮。只有循环线程碰。</summary>
        public int LastNoteRound;

        /// <summary>上一轮是不是全部工站都到位了。只有循环线程碰。</summary>
        public bool LastSettled;
    }

    // -------------------------------------------------------------------------
    // 意图
    // -------------------------------------------------------------------------

    /// <summary>
    /// 把一次按下变成保持中的意图。
    /// </summary>
    /// <param name="line">产线。</param>
    /// <param name="stationIndex">工站序号；<c>-1</c> 表示整线。</param>
    /// <param name="command">按下的动作。</param>
    /// <remarks>
    /// 在下发<b>之前</b>调用。理由见 <see cref="ExecuteAsync"/> 里的注释：
    /// 意图晚于指令落地的话，中间那个窗口足够循环把刚停下的设备再拉起来。
    /// </remarks>
    private void ApplyHold(WebLine line, int stationIndex, MesCommand command)
    {
        List<int> scope = Scope(line, stationIndex);
        if (scope.Count == 0) return;

        Hold hold;

        lock (_holdGate)
        {
            bool wanted = command is MesCommand.Start or MesCommand.Stop
                && scope.Any(i => Holdable(line.Stations[i], command));

            if (!_holds.TryGetValue(line.Id, out Hold? h))
            {
                // 这条线本来就没在保持，碰上「复位」或「没一站保持得了」时无事可做
                if (!wanted) return;

                h = Open(line);
            }

            foreach (int i in scope)
            {
                // 先撤后设，而且<b>无条件先撤</b>。
                //
                // 这一站的停止点位没配时，下面那两个 continue 会让这一轮什么也设不上，
                // 而它原来可能正保持着「启动」。不先撤的话，操作员按了停止，
                // 五秒后那台机器又被拉起来——恰恰是最危险的那一种。
                h.Desired.TryRemove(i, out _);

                // 复位不保持，只撤。见本段开头第 3 条
                if (command == MesCommand.Reset) continue;

                // 判不出成败的工站不参与保持，否则就是无限次盲发
                if (!Holdable(line.Stations[i], command)) continue;

                h.Desired[i] = command;
            }

            if (h.Desired.IsEmpty)
            {
                StopHold(line.Id, "已无保持中的工站");
                return;
            }

            hold = h;
        }

        // 锁外立刻重算一次「谁还没到位」。
        //
        // 不重算的话，横幅上那份清单还是上一轮循环算的：整线保持着启动、
        // 刚把某一站单独按停，横幅会在长达五秒里一边写着「停止 1 站」，
        // 一边把那一站列进「未到位：测试PLC→启动」。这条横幅是常驻可见的
        // 安全提示，它自相矛盾的那五秒，正是操作员盯着它决定要不要走开的五秒。
        _ = DueStations(line, hold, out IReadOnlyList<string> pending);
        hold.Pending = pending;

        // 重算会顺手撤掉报警工站的启动保持（见 DueStations）。整线按下启动、
        // 而每一站都在报警时，撤完就一站不剩了——留着一条空保持，
        // 横幅会挂着「保持中（无工站）」，看上去像系统在做什么，实际什么也没做。
        if (hold.Desired.IsEmpty)
        {
            StopHold(line.Id, "已无保持中的工站");
            return;
        }

        Raise();
    }

    /// <summary>开一条线的保持循环。调用方必须已持有 <see cref="_holdGate"/>。</summary>
    private Hold Open(WebLine line)
    {
        Hold h = new()
        {
            LineId = line.Id,
            LineName = Name(line),
            Cts = new CancellationTokenSource(),
            Since = DateTime.UtcNow,
        };

        _holds[line.Id] = h;

        _log.Info(Cat, "指令保持开始：" + h.LineName + " — 每 " + (HoldIntervalMs / 1000)
            + " 秒核一次，工站掉出目标状态即重新下发；按「停止」「复位」"
            + "或页面顶部的「撤销保持」可随时解除");

        _ = Task.Run(() => HoldLoopAsync(h), CancellationToken.None);

        return h;
    }

    /// <summary>撤掉某条线的全部保持。没有在保持时什么也不做。</summary>
    private void StopHold(string lineId, string why)
    {
        if (!_holds.TryRemove(lineId, out Hold? h)) return;

        _log.Info(Cat, "指令保持解除：" + h.LineName + " — " + why
            + "（已保持 " + Elapsed(h.Since) + "，共 " + h.Round + " 轮）");

        try { h.Cts.Cancel(); } catch (ObjectDisposedException) { }
        Raise();
    }

    // -------------------------------------------------------------------------
    // 循环
    // -------------------------------------------------------------------------

    /// <summary>
    /// 保持主循环。
    /// </summary>
    /// <remarks>
    /// 每一轮都<b>重新算一次</b>谁还没到位——期间设备可能自己起来了、可能报警了、
    /// 可能断电又回来了，也可能被人从产线配置里删了。拿开始那一刻的名单一路发到底，
    /// 会给一台已经在跑的设备继续发启动。
    /// <para>
    /// 全部到位<b>也不退出</b>。这正是「保持」与原来那个「重试」的分界：
    /// PLC 关电再上电之后会掉出运行状态，那一刻得有人还在盯着。
    /// </para>
    /// </remarks>
    private async Task HoldLoopAsync(Hold h)
    {
        CancellationToken ct = h.Cts.Token;
        string ending = "已解除";

        try
        {
            while (!ct.IsCancellationRequested)
            {
                WebLine? line = _lines.Get(h.LineId);
                if (line is null) { ending = "产线已删除"; break; }

                // 先算、先报，再等。
                //
                // 顺序反过来（先等 5 秒再算）曾经让界面撒谎：按下启动的那一刻
                // Pending 还是空的，而「Pending 为空」在徽标上的意思是「全部已到位」——
                // 于是三台离线的设备刚被下发完，线头就显示「已启动」，
                // 五秒后才改口。第一眼恰恰是最多人看的那一眼。
                List<Due> due = DueStations(line, h, out IReadOnlyList<string> names);
                h.Pending = names;
                Raise();

                // 保持中的工站可能被 DueStations 一个个撤光：全线报警，
                // 或者工站被从产线配置里删掉。此时这条保持已经没有对象了，
                // 让它继续空转只会在横幅上留一条什么也不做的「保持中」
                if (h.Desired.IsEmpty) { ending = "已无保持中的工站"; break; }

                if (due.Count == 0)
                {
                    NoteSettled(h);
                }
                else if (h.Round > 0)
                {
                    // 第 0 圈不下发：ExecuteAsync 刚刚已经发过一遍，这里只负责
                    // 把「谁还没到位」算出来摆到界面上。紧接着再发一遍等于连点，
                    // PLC 还没走完上一次的启动时序就又来一帧。
                    //
                    // 与首次下发同一条路径：没连上的先连，各站并行，互不等待。
                    // quiet 让这条路径不写日志，改由 NoteRound 按
                    // 「情况有变才写」记——理由见 HeartbeatRounds
                    StationRun[] runs = await Task.WhenAll(
                        due.Select(d => RunOneAsync(line, line.Stations[d.Index], d.Command, quiet: true)))
                        .ConfigureAwait(false);

                    NoteRound(h, runs);
                }

                await Task.Delay(HoldIntervalMs, ct).ConfigureAwait(false);
                h.Round++;
            }
        }
        catch (OperationCanceledException)
        {
            // 被「停止」「复位」或人工撤销掐掉，属正常路径
            return;
        }
        catch (Exception ex)
        {
            // 后台循环里漏出去的异常没人接，会变成一个静默失效的保持——
            // 界面上横幅还挂着，而实际上再也没有人往设备发指令
            _log.Error(Cat, "指令保持异常：" + h.LineName + " — " + ex.Message);
            ending = "出错";
        }
        finally
        {
            // 正常撤销时 StopHold 已经摘掉了，这里只兜「循环自己走到头」的那几种。
            //
            // 摘之前先确认表里那一份<b>就是自己</b>：这个循环走到 break 与走到这里
            // 之间，操作员可能又按了一次启动，把一条新的保持挂在了同一条产线上。
            // 无条件 TryRemove 会把别人那份摘掉——界面上横幅一闪就没了，
            // 而那一次按下再也没有人替他盯着。
            lock (_holdGate)
            {
                if (_holds.TryGetValue(h.LineId, out Hold? cur) && ReferenceEquals(cur, h))
                {
                    _holds.TryRemove(h.LineId, out _);

                    string left = h.Pending.Count > 0
                        ? "；仍未到位：" + string.Join("、", h.Pending)
                        : string.Empty;

                    _log.Warn(Cat, "指令保持结束（" + ending + "）：" + h.LineName
                        + " — 共 " + h.Round + " 轮" + left);

                    Raise();
                }
            }

            h.Cts.Dispose();
        }
    }

    /// <summary>这一轮要对哪一站下发什么。</summary>
    /// <param name="Index">工站序号。</param>
    /// <param name="Command">该下发的动作。</param>
    private sealed record Due(int Index, MesCommand Command);

    /// <summary>
    /// 这条线上还有哪几站没到位。
    /// </summary>
    /// <remarks>
    /// 按工站序号排序返回，好让 <see cref="NoteRound"/> 算出来的摘要是稳定的——
    /// 并发字典的遍历顺序不固定，不排序的话同一种情况会算出不同的摘要，
    /// 「情况有变才写日志」就退化成每轮都写。
    /// </remarks>
    private List<Due> DueStations(WebLine line, Hold h, out IReadOnlyList<string> names)
    {
        List<Due> due = new();
        List<string> pending = new();

        MesLine? view = _mes.Snapshot().Lines
            .FirstOrDefault(l => string.Equals(l.Id, h.LineId, StringComparison.Ordinal));

        foreach (KeyValuePair<int, MesCommand> kv in h.Desired.OrderBy(x => x.Key))
        {
            int i = kv.Key;

            // 产线配置随时可能被改小。序号对不上的条目直接清掉，
            // 留着只会每轮被跳过一次，还让「保持 N 站」这个数字虚高
            if (i >= line.Stations.Count) { h.Desired.TryRemove(i, out _); continue; }
            if (view is null || i >= view.Stations.Count) continue;

            WebStation st = line.Stations[i];
            MesStation s = view.Stations[i];

            // 点位可能在保持期间被解绑——那一刻起就判不出成败了
            if (!Holdable(st, kv.Value)) continue;

            // 已经到位。到位<b>不</b>撤销保持：下一次掉出去还要把它拉回来
            if (Satisfied(kv.Value, s.State)) continue;

            // 报警的工站<b>退出</b>启动保持，不是这一轮先跳过、等报警清了再接着发。
            //
            // 报警意味着有人要到现场去。清完故障之后那台设备该不该马上动，
            // 得由站在它旁边的那个人决定，不能由一个几小时前按下的意图替他决定——
            // 「跳过但保持」会让设备在报警消失的那一刻自己动起来，而他可能
            // 刚把手伸进去。清完报警重新按一次启动，这一下按得值。
            if (kv.Value == MesCommand.Start && s.State == MesState.Alarm)
            {
                // 只有真的是自己摘掉的才写日志。ApplyHold 在按钮那一路也会走一遍
                // DueStations（为了让横幅立刻停止自相矛盾），两条路径撞在同一站上时，
                // 不看返回值就会给同一次报警写两条一模一样的记录
                if (h.Desired.TryRemove(i, out _))
                {
                    _log.Warn(Cat, "退出启动保持：" + h.LineName + " · " + s.Name
                        + " — 该工站报警；清除报警后需重新按「启动」");
                }

                continue;
            }

            due.Add(new Due(i, kv.Value));
            pending.Add(s.Name + "→" + Label(kv.Value));
        }

        names = pending;
        return due;
    }

    /// <summary>
    /// 这一站到位了没有。
    /// </summary>
    /// <remarks>
    /// 停止把<b>报警</b>也算到位：一台报着警的设备已经不在生产了，
    /// 再往它发停止既没有意义，也会让保持横幅一直挂着「未到位」，
    /// 把操作员的注意力从真正该看的报警上引开。
    /// <para>
    /// 复位永远算到位——它根本不保持，这里返回 true 只是让它不可能进入下发名单。
    /// </para>
    /// </remarks>
    private static bool Satisfied(MesCommand command, MesState state) => command switch
    {
        MesCommand.Start => state == MesState.Run,
        MesCommand.Stop => state is MesState.Stop or MesState.Alarm,
        _ => true,
    };

    /// <summary>
    /// 这一站的这个动作保持得了吗。
    /// </summary>
    /// <remarks>
    /// 两个条件缺一不可：动作点位得绑着（不然发不出去），状态点位也得绑着
    /// （不然判不出到没到位，保持就成了无限次盲发）。
    /// </remarks>
    private static bool Holdable(WebStation st, MesCommand command) =>
        (PointOf(st, command)?.Bound ?? false) && st.State.Bound;

    /// <summary>一次按下覆盖哪几个工站。</summary>
    private static List<int> Scope(WebLine line, int stationIndex)
    {
        if (stationIndex >= 0)
        {
            return stationIndex < line.Stations.Count
                ? new List<int> { stationIndex }
                : new List<int>();
        }

        return Enumerable.Range(0, line.Stations.Count).ToList();
    }

    // -------------------------------------------------------------------------
    // 记录
    // -------------------------------------------------------------------------

    /// <summary>这一轮的情况有变才写日志，外加一条低频心跳。</summary>
    /// <remarks>理由见 <see cref="HeartbeatRounds"/>。</remarks>
    private void NoteRound(Hold h, StationRun[] runs)
    {
        string note = string.Join("；", runs.Select(Describe));

        bool changed = !string.Equals(note, h.LastNote, StringComparison.Ordinal);
        bool heartbeat = h.Round - h.LastNoteRound >= HeartbeatRounds;

        if (!changed && !heartbeat) return;

        h.LastNote = note;
        h.LastNoteRound = h.Round;
        h.LastSettled = false;

        string head = "保持中（第 " + h.Round + " 轮）：" + h.LineName + " — " + note;

        // 脉冲没复位是<b>物理上锁存</b>的一种：上升沿设备在点位清零前不会再响应，
        // 保持循环会一直发下去却永远不成功。这一条必须是 Error，而且必须把
        // PulseAsync 那句「到变量配置手动写 0」带出来——那一条在 quiet 下没写，
        // 只剩这里还能告诉人该去哪儿清
        string[] stuck = runs
            .Where(r => r.Outcome is { Code: "PULSE_STUCK" })
            .Select(r => r.Outcome!.Message)
            .ToArray();

        if (stuck.Length > 0)
            _log.Error(Cat, head + " — " + string.Join(" ", stuck));
        else if (runs.Any(r => r.Outcome is null or { Success: false }))
            _log.Warn(Cat, head);
        else
            _log.Info(Cat, head);
    }

    /// <summary>全部到位时，只在「刚刚到位」那一下写一条。</summary>
    /// <remarks>
    /// 之后就彻底安静——保持可能一挂就是一整个班次，
    /// 一条「一切正常」每 5 秒写一次会把日志环冲干净。
    /// <para>
    /// 用一个独立的布尔量记「上一轮是不是全到位了」，而不是往
    /// <see cref="Hold.LastNote"/> 里塞一个占位串：那个字段装的是逐站摘要，
    /// 任何占位串都得先保证站名拼不出它来，而这种保证迟早会被一个新的站名破掉。
    /// </para>
    /// </remarks>
    private void NoteSettled(Hold h)
    {
        if (h.LastSettled) return;

        h.LastSettled = true;

        // 摘要清空：从「全到位」再掉回「有站没到位」时，下一轮那条摘要
        // 必须被认成「情况有变」，否则掉线这件事会被上一次的旧摘要挡掉
        h.LastNote = string.Empty;
        h.LastNoteRound = h.Round;

        _log.Info(Cat, "保持中：" + h.LineName + " — 全部工站已到位，继续盯着");
    }

    /// <summary>把一站这一轮的去向压成一句，用于摘要比对。</summary>
    private static string Describe(StationRun r)
    {
        if (r.SkipReason is not null) return r.Name + "（跳过：" + r.SkipReason + "）";
        if (r.Outcome is null) return r.Name + "（无结果）";

        return r.Outcome.Success
            ? r.Name + " 已下发"
            : r.Name + "（失败：" + r.Outcome.Code + "）";
    }

    /// <summary>已保持多久。</summary>
    /// <remarks>
    /// 超过一天就把天数显示出来。不带天数的话，跨班次留下来的保持会显示成
    /// <c>01:00:00</c>，看上去像一小时前刚按的——而它实际上挂了 25 小时。
    /// </remarks>
    private static string Elapsed(DateTime sinceUtc)
    {
        TimeSpan d = DateTime.UtcNow - sinceUtc;
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;

        return d.TotalHours >= 24 ? d.ToString(@"d\.hh\:mm\:ss") : d.ToString(@"hh\:mm\:ss");
    }

    /// <summary>通知页面重绘。订阅方的异常不许掀翻后台循环。</summary>
    private void Raise()
    {
        try { Changed?.Invoke(); } catch { /* 订阅方自己的问题，不连累保持 */ }
    }
}
