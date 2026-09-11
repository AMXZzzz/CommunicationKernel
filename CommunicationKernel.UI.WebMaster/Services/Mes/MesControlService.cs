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

/// <summary>控制下发契约。</summary>
public interface IMesControlService
{
    /// <summary>
    /// 对某条产线或某个工站下发一个动作。
    /// </summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="stationIndex">工站序号；<c>-1</c> 表示整线（扇出到全部工站）。</param>
    /// <param name="command">动作。</param>
    Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command);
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
    /// <param name="log">应用日志。</param>
    public MesControlService(
        WebLineStore lines,
        WebVariableStore vars,
        WebDeviceStore devices,
        EngineSession session,
        IWebVariableService io,
        IWebDeviceService link,
        AppLogStore log)
    {
        _lines = lines;
        _vars = vars;
        _devices = devices;
        _session = session;
        _io = io;
        _link = link;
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

        return stationIndex >= 0
            ? await OneStationAsync(line, stationIndex, command).ConfigureAwait(false)
            : await WholeLineAsync(line, command).ConfigureAwait(false);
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
        StationTarget t = await EnsureConnectedAsync(Resolve(st, command), command)
            .ConfigureAwait(false);

        // 关口。界面上的灰只是护栏——从渲染到点击之间，路由可能掉线、
        // 变量可能被删、方向可能被改成只读
        if (!t.Check.Allowed)
        {
            _log.Warn(Cat, Label(command) + " 被拒绝：" + target + " — " + t.Check.Reason);
            return Fail("NOT_ALLOWED", t.Check.Reason);
        }

        return await PulseAsync(t.Point!, t.Variable!, command, target).ConfigureAwait(false);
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

        return Summarize(line, command, ranNames, results, skipped);
    }

    /// <summary>一站的完整过程：没连上先连，能下发就下发。</summary>
    /// <returns>下发过的带 <c>Outcome</c>；被跳过的带 <c>SkipReason</c>。</returns>
    private async Task<StationRun> RunOneAsync(WebLine line, WebStation st, MesCommand command)
    {
        StationTarget t = await EnsureConnectedAsync(Resolve(st, command), command)
            .ConfigureAwait(false);

        if (!t.Check.Allowed)
            return new StationRun(t.Name, Short(t.Check.Reason), null);

        MesControlOutcome o = await PulseAsync(
            t.Point!, t.Variable!, command, Name(line) + " · " + t.Name).ConfigureAwait(false);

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
    private MesControlOutcome Summarize(
        WebLine line,
        MesCommand command,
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
        string head = "整线" + Label(command) + " ";
        int total = line.Stations.Count;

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
                + string.Join("、", skipped) + "。这条线没有整条起来。");
        }

        _log.Info(Cat, head + "完成：" + Name(line) + " — 全部 " + ok + " 站");

        return new MesControlOutcome(
            MesOutcomeLevel.Ok, string.Empty, head + "已下发到全部 " + ok + " 站。");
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
    private async Task<StationTarget> EnsureConnectedAsync(StationTarget t, MesCommand command)
    {
        // 只救「就差没连上」的那种。没配点位、变量被删、只读，连上了也没用
        if (t.Check.Block != MesBlock.Offline) return t;

        _log.Info(Cat, Label(command) + " 前自动连接：" + t.Name);

        DeviceOperationResult r = await _link
            .ConnectAsync(t.RouteId)
            .ConfigureAwait(false);

        if (!r.Success)
        {
            _log.Warn(Cat, "自动连接失败：" + t.Name + " — " + r.ErrorMessage);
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
        WebPointRef point, WebVariable v, MesCommand command, string target)
    {
        // 占位。同一条变量上已有一次下发在途时直接退，理由见 _inFlight
        if (!_inFlight.TryAdd(v.Id, 0))
        {
            _log.Warn(Cat, Label(command) + " 被拒绝：" + target + " — 上一次下发还没走完");
            return Fail("BUSY", "上一次下发还没走完，稍候再按。");
        }

        try
        {
            _log.Info(Cat, Label(command) + " 下发：" + target + " — " + MesControlGuard.Describe(point, v));

            HostingOperationResult first = await WriteAsync(v, point.WriteValue).ConfigureAwait(false);
            if (!first.Success)
            {
                _log.Error(Cat, Label(command) + " 失败：" + target + " — " + first.ErrorCode + " " + first.ErrorMessage);
                return Fail(first.ErrorCode, "下发失败：" + first.ErrorMessage);
            }

            // 不脉冲：写进去就保持。多用于「模式字」这类需要留着的点位
            if (point.PulseMs <= 0)
            {
                _log.Info(Cat, Label(command) + " 已写入并保持：" + target);
                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, Label(command) + " 已下发。");
            }

            await Task.Delay(point.PulseMs).ConfigureAwait(false);

            // 收尾必须发生。这里<b>不接</b>调用方的取消令牌：
            // 浏览器在脉冲中途关掉、Blazor 电路断开，都不能成为点位停在 1 的理由
            HostingOperationResult tail = await WriteAsync(v, "0").ConfigureAwait(false);
            if (tail.Success)
            {
                _log.Info(Cat, Label(command) + " 完成：" + target + " — 脉冲已复位");
                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, Label(command) + " 已下发。");
            }

            // 重试一次。收尾失败多半是一次瞬时的通讯抖动，而代价却很重
            HostingOperationResult retry = await WriteAsync(v, "0").ConfigureAwait(false);
            if (retry.Success)
            {
                _log.Warn(Cat, Label(command) + " 完成：" + target + " — 脉冲复位重试一次才成功");
                return new MesControlOutcome(MesOutcomeLevel.Ok, string.Empty, Label(command) + " 已下发（复位重试一次）。");
            }

            // 点位停在 1 了。对上升沿触发的 PLC，这意味着<b>下一次按不会有反应</b>，
            // 而界面上什么都看不出来。必须说出来，并且说清该去哪儿手动清
            _log.Error(
                Cat,
                Label(command) + " 脉冲未复位：" + target + " — " + v.Name + " 仍为 " + point.WriteValue
                + "，" + retry.ErrorCode + " " + retry.ErrorMessage
                + "。上升沿触发的设备在此点位清零前不会再响应。");

            return Fail(
                "PULSE_STUCK",
                Label(command) + " 已发出，但脉冲没能复位——" + v.Name + " 仍停在 "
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
}
