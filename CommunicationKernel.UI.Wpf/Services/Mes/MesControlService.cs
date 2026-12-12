#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesControlService.cs
// 层级: UI 层 — WPF MES 监控的控制下发
// 作用: 把监控页上的「启动 / 停止 / 复位」和参数下发变成对 PLC 的写入。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Mes/MesControlService.cs，规则逐条一致。
//   两端各一份实现——改这里的任何一条边界时，那边通常也要改。
//
// 与 MesDataSource 的分工：
//   那一个只算不写，本类只写不算。分开不是为了好看——监控页每秒要取好几次快照，
//   把写入混进那条路径上，任何一次误触发都会变成一串误触发。
//
// 这是 WPF 端<b>唯一</b>会让设备动起来的地方，因此：
//   · 每一次尝试都写日志，成功与失败都写——现场追「刚才谁按的」只能靠这个
//   · 下发之前再挡一次（见 MesControlGuard），不信任界面上的灰
//   · 同一个点位不允许两次下发重叠
//   · 脉冲的收尾<b>不跟随</b>调用方的取消令牌
//
// 按下一次不等于只发一次：「启动」和「停止」按下去是一个会一直维持的意图，
// 由本文件末尾的保持循环负责让设备跟上。那一段是本文件里风险最高的部分，
// 它自己的注释把边界和理由写在了开头。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services.Mes
{
    /// <summary>监控页能下发的三个动作。</summary>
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
    /// <remarks>
    /// 说的是<b>那一帧写进去了</b>，不是「设备已经启动」。
    /// 设备到底动没动要看状态点位——那是下一次快照的事。
    /// 把写成功说成启动成功，会让一台收到指令却没动的设备在界面上显示为正常。
    /// </remarks>
    public sealed class MesControlOutcome
    {
        /// <summary>轻重。</summary>
        public MesOutcomeLevel Level { get; set; }

        /// <summary>失败代码；成功时为空串。</summary>
        public string Code { get; set; } = "";

        /// <summary>面向操作员的一句话。</summary>
        public string Message { get; set; } = "";

        /// <summary>下发有没有走通。跳过了几站仍算走通——那正是整线下发要的语义。</summary>
        public bool Success => Level != MesOutcomeLevel.Error;
    }

    /// <summary>一条产线上正在保持的指令。</summary>
    /// <remarks>
    /// 启动与停止的数字要<b>分开报</b>，不能合成一个「保持 N 站」：整线按了启动、
    /// 又把其中一站单独按停之后，这条线上同时存在两种相反的意图，
    /// 合成一个数字会让操作员以为整条线都在往同一个方向走。
    /// </remarks>
    public sealed class MesHold
    {
        /// <summary>产线 Id。</summary>
        public string LineId { get; set; } = "";

        /// <summary>产线名。</summary>
        public string LineName { get; set; } = "";

        /// <summary>保持着「启动」的工站数。</summary>
        public int StartHeld { get; set; }

        /// <summary>保持着「停止」的工站数。</summary>
        public int StopHeld { get; set; }

        /// <summary>哪一站保持着哪个指令，键是工站序号。给工站卡片上那三个按钮用。</summary>
        public IReadOnlyDictionary<int, MesCommand> Stations { get; set; } =
            new Dictionary<int, MesCommand>();

        /// <summary>还没到位、正在继续下发的工站，形如「贴片机→启动」。</summary>
        public IReadOnlyList<string> Pending { get; set; } = new List<string>();

        /// <summary>已经重发过多少轮；刚按下时是 0。</summary>
        public int Round { get; set; }

        /// <summary>已保持多久，形如 <c>00:12:30</c>。</summary>
        public string Elapsed { get; set; } = "00:00:00";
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
        /// <param name="paramId">参数 Id。</param>
        /// <param name="value">要写的值。</param>
        /// <remarks>
        /// <b>不保持</b>：写一次就完了。设定值现场常要在 HMI 上微调，
        /// 保持会把人刚调好的值改回去。丢没丢由回显负责说。
        /// </remarks>
        Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value);

        /// <summary>当前有指令在保持的产线；没有时为空。</summary>
        IReadOnlyList<MesHold> Holds { get; }

        /// <summary>撤销某条线上全部保持中的指令。</summary>
        /// <param name="lineId">产线 Id。</param>
        void CancelHold(string lineId);

        /// <summary>保持状态有变。<b>来自后台线程</b>，界面必须自己切回 UI 线程。</summary>
        event Action Changed;
    }

    /// <summary>控制下发实现。单例。</summary>
    public sealed class MesControlService : IMesControlService, IDisposable
    {
        /// <summary>产线编排，点位配置的来源。</summary>
        private readonly LineConfigStore _lines;

        /// <summary>变量表：点位指向的变量定义，以及底层写入。</summary>
        private readonly IVariableService _vars;

        /// <summary>设备列表，用于取显示名与在线状态。</summary>
        private readonly IDeviceService _devices;

        /// <summary>路由对账：下发前把没连上的那台拉起来。</summary>
        private readonly IRouteReconciler _routes;

        /// <summary>监控快照，用来判「这一站到位了没有」。只读不写。</summary>
        private readonly IMesDataSource _mes;

        /// <summary>应用日志。控制动作的审计就靠它。</summary>
        private readonly IAppLogger _log;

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
        /// </remarks>
        private readonly ConcurrentDictionary<string, byte> _inFlight =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        /// <summary>日志分类名。</summary>
        private const string Cat = "MES控制";

        /// <param name="lines">产线编排。</param>
        /// <param name="vars">变量表。</param>
        /// <param name="devices">设备列表。</param>
        /// <param name="routes">路由对账。</param>
        /// <param name="mes">监控快照。</param>
        /// <param name="log">应用日志。</param>
        public MesControlService(
            LineConfigStore lines,
            IVariableService vars,
            IDeviceService devices,
            IRouteReconciler routes,
            IMesDataSource mes,
            IAppLogger log = null)
        {
            _lines = lines;
            _vars = vars;
            _devices = devices;
            _routes = routes;
            _mes = mes;
            _log = log;
        }

        // ============================================================================
        // 下发
        // ============================================================================

        /// <inheritdoc />
        public async Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command)
        {
            LineInfo line = _lines.Get(lineId);
            if (line == null) return Fail("LINE_GONE", "产线已不存在，刷新页面。");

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
            LineInfo line = _lines.Get(lineId);
            if (line == null) return Fail("LINE_GONE", "产线已不存在，刷新页面。");

            LineParam p = line.Params.FirstOrDefault(
                x => string.Equals(x.Id, paramId, StringComparison.Ordinal));

            if (p == null) return Fail("PARAM_GONE", "这个参数已不存在，刷新页面。");

            // 空值一律挡下。往 PLC 写一个空串，到了下游会变成 0——
            // 而「把节拍设成 0」和「我什么都没填」是两件完全不同的事
            string v = (value ?? "").Trim();
            if (v.Length == 0) return Fail("EMPTY", "先填一个值再下发。");

            return await WriteParamCoreAsync(line, p, v).ConfigureAwait(false);
        }

        /// <summary>对单个工站下发。</summary>
        private async Task<MesControlOutcome> OneStationAsync(
            LineInfo line, int stationIndex, MesCommand command)
        {
            if (stationIndex >= line.Stations.Count)
                return Fail("STATION_GONE", "工站已不存在，刷新页面。");

            StationInfo st = line.Stations[stationIndex];
            string target = Name(line) + " · " + DeviceName(st.RouteId);

            // 没连上就先连一次，再判——不该要求操作员先去设备页点「连接」
            StationTarget t = await EnsureConnectedAsync(Resolve(st, command), Label(command))
                .ConfigureAwait(false);

            // 关口。界面上的灰只是护栏——从渲染到点击之间，路由可能掉线、
            // 变量可能被删、方向可能被改成只读
            if (!t.Check.Allowed)
            {
                _log?.Warn(Cat, Label(command) + " 被拒绝：" + target + " — " + t.Check.Reason);
                return Fail("NOT_ALLOWED", t.Check.Reason);
            }

            return await PulseAsync(t.Point, t.Variable, Label(command), target).ConfigureAwait(false);
        }

        /// <summary>
        /// 整线下发：挨个写每个工站控制器的对应地址。
        /// </summary>
        /// <remarks>
        /// 一条产线就是由一个个控制器组成的，没有凌驾其上的「整线控制器」。
        /// 所以整线启动＝把启动写给每一台，而不是写给某一台特殊的。
        /// <para>
        /// <b>连不上的直接跳过，不阻塞其余工站。</b>但跳过必须说出来：
        /// 线没有整条起来，这件事操作员必须知道。
        /// </para>
        /// <para>
        /// 各站<b>并行</b>下发，而且每一站各走各的「连接 → 下发」。
        /// 不能先把所有站的连接等完再统一下发：一台拔了网线的设备要耗掉整个
        /// 连接超时，在线的那几台就得陪着一起等。对启动只是慢，对停止就是危险。
        /// </para>
        /// </remarks>
        private async Task<MesControlOutcome> WholeLineAsync(LineInfo line, MesCommand command)
        {
            if (line.Stations.Count == 0)
                return Fail("NO_STATION", "这条线还没有工站。到「产线配置」里添加。");

            _log?.Info(Cat, "整线" + Label(command) + " 下发：" + Name(line) + " — "
                + line.Stations.Count + " 站");

            StationRun[] runs = await Task.WhenAll(
                line.Stations.Select(st => RunOneAsync(line, st, command))).ConfigureAwait(false);

            List<string> skipped = new List<string>();
            List<string> ranNames = new List<string>();
            List<MesControlOutcome> results = new List<MesControlOutcome>();

            foreach (StationRun r in runs)
            {
                if (r.Outcome == null) { skipped.Add(r.Name + "（" + r.SkipReason + "）"); continue; }

                ranNames.Add(r.Name);
                results.Add(r.Outcome);
            }

            if (results.Count == 0)
            {
                string why = string.Join("、", skipped);
                _log?.Warn(Cat, "整线" + Label(command) + " 被拒绝：" + Name(line) + " — 无可下发工站；" + why);

                return Fail("NONE_RUNNABLE", "没有一个工站能下发" + Label(command) + "：" + why);
            }

            return Summarize(line, "整线" + Label(command) + " ", line.Stations.Count,
                "这条线没有整条起来。", ranNames, results, skipped);
        }

        /// <summary>一站的完整过程：没连上先连，能下发就下发。</summary>
        /// <param name="quiet">
        /// 这一趟不写日志。保持循环每 5 秒就走一遍这条路径，照常写的话
        /// 只要一台设备长期连不上，它自己的日志就能把整个日志环冲干净。
        /// </param>
        private async Task<StationRun> RunOneAsync(
            LineInfo line, StationInfo st, MesCommand command, bool quiet = false)
        {
            StationTarget t = await EnsureConnectedAsync(Resolve(st, command), Label(command), quiet)
                .ConfigureAwait(false);

            if (!t.Check.Allowed)
                return new StationRun { Name = t.Name, SkipReason = Short(t.Check.Reason) };

            MesControlOutcome o = await PulseAsync(
                t.Point, t.Variable, Label(command), Name(line) + " · " + t.Name, quiet)
                .ConfigureAwait(false);

            return new StationRun { Name = t.Name, Outcome = o };
        }

        /// <summary>整线下发时，一个工站的去向。</summary>
        private sealed class StationRun
        {
            /// <summary>工站显示名。</summary>
            public string Name { get; set; } = "";

            /// <summary>被跳过的原因；下发过则为 null。</summary>
            public string SkipReason { get; set; }

            /// <summary>下发结果；被跳过则为 null。</summary>
            public MesControlOutcome Outcome { get; set; }
        }

        /// <summary>一个工站在本次动作里的下发对象。</summary>
        private sealed class StationTarget
        {
            /// <summary>该工站那台设备，没连上时要拿它去连。</summary>
            public string RouteId { get; set; } = "";

            /// <summary>工站显示名。</summary>
            public string Name { get; set; } = "";

            /// <summary>点位；未绑定时为 null。</summary>
            public PointRef Point { get; set; }

            /// <summary>点位指向的变量；未绑定或已删除时为 null。</summary>
            public VariableItem Variable { get; set; }

            /// <summary>这一站此刻能不能下发。</summary>
            public MesControlCheck Check { get; set; }
        }

        /// <summary>把一个工站解析成下发对象，并当场过一遍关口。</summary>
        private StationTarget Resolve(StationInfo st, MesCommand command)
        {
            PointRef p = PointOf(st, command);
            VariableItem v = p == null || !p.Bound ? null : Lookup(p.VariableId);

            return new StationTarget
            {
                RouteId = st.RouteId,
                Name = DeviceName(st.RouteId),
                Point = p,
                Variable = v,
                Check = MesControlGuard.Check(p, v, IsOnline(st.RouteId)),
            };
        }

        /// <summary>
        /// 没连上就先连，连上了再下发。
        /// </summary>
        /// <remarks>
        /// 操作员按的是「启动」，不该被要求先去设备页点一遍「连接」——
        /// 那是把软件的内部状态摊给人去维护。
        /// <para>
        /// 只对<b>确实没连上</b>的那几台做。已经在线的一台都不碰，
        /// 一毫秒都不耽误——这一点对「停止」很要紧。
        /// </para>
        /// <para>
        /// 复判时<b>直接给 true</b>，不去问设备列表里的在线标志。那个标志由状态流
        /// 异步填：EnsureRouteAsync 返回时，注册成功的消息还没走完「宿主事件 →
        /// gRPC 流 → 回调 → 写入设备对象」这一圈，去问它多半得到 false，
        /// 于是刚连上的设备仍被判成「未连接」而跳过——连了等于没连。
        /// 注册成功本身就是权威信号：注册会真的去建连接，它成功就意味着链路已经建起来了。
        /// </para>
        /// </remarks>
        private async Task<StationTarget> EnsureConnectedAsync(
            StationTarget t, string label, bool quiet = false)
        {
            // 只救「就差没连上」的那种。没配点位、变量被删、只读，连上了也没用
            if (t.Check.Block != MesBlock.Offline) return t;

            if (!quiet) _log?.Info(Cat, label + " 前自动连接：" + t.Name);

            bool ok;
            try
            {
                // 人按下去的动作：立刻试，不等退避（见 IRouteReconciler.ConnectNowAsync）
                ok = await _routes.ConnectNowAsync(t.RouteId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 连接路径上的异常不该把整次下发掀翻：这一站按「连不上」处理，
                // 其余工站照常
                if (!quiet) _log?.Warn(Cat, "自动连接出错：" + t.Name + " — " + ex.Message);
                return t;
            }

            if (!ok)
            {
                // 人手动断开的不替人连：那往往是检修时要让上位机松开串口
                if (!quiet)
                {
                    _log?.Warn(Cat, _routes.IsManuallyDisconnected(t.RouteId)
                        ? "未自动连接：" + t.Name + " 已在设备页手动断开，点「连接」后再下发"
                        : "自动连接失败：" + t.Name);
                }
                return t;
            }

            t.Check = MesControlGuard.Check(t.Point, t.Variable, routeOnline: true);
            return t;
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
            string s = cut > 0 ? reason.Substring(0, cut) : reason;

            return s.Length > 24 ? s.Substring(0, 24) + "…" : s;
        }

        /// <summary>
        /// 写一帧，必要时在脉冲时长之后把它复位。
        /// </summary>
        /// <remarks>
        /// 首帧失败就到此为止，不再写 0——设备根本没收到 1，
        /// 再补一个 0 只是多打扰一次，还会在日志里留下一条看不懂的写入。
        /// </remarks>
        private async Task<MesControlOutcome> PulseAsync(
            PointRef point, VariableItem v, string label, string target, bool quiet = false)
        {
            // 占位。同一条变量上已有一次下发在途时直接退，理由见 _inFlight
            if (!_inFlight.TryAdd(v.Id, 0))
            {
                if (!quiet) _log?.Warn(Cat, label + " 被拒绝：" + target + " — 上一次下发还没走完");
                return Fail("BUSY", "上一次下发还没走完，稍候再按。");
            }

            try
            {
                if (!quiet)
                    _log?.Info(Cat, label + " 下发：" + target + " — " + MesControlGuard.Describe(point, v));

                HostingOperationResult first = await _vars
                    .WriteAsync(v.Id, point.WriteValue, CancellationToken.None)
                    .ConfigureAwait(false);

                if (!first.Success)
                {
                    if (!quiet)
                        _log?.Error(Cat, label + " 失败：" + target + " — "
                            + first.ErrorCode + " " + first.ErrorMessage);

                    return Fail(first.ErrorCode, "下发失败：" + first.ErrorMessage);
                }

                // 不脉冲：写进去就保持。多用于「模式字」这类需要留着的点位
                if (point.PulseMs <= 0)
                {
                    if (!quiet) _log?.Info(Cat, label + " 已写入并保持：" + target);
                    return Ok(label + " 已下发。");
                }

                await Task.Delay(point.PulseMs).ConfigureAwait(false);

                // 收尾必须发生。这里<b>不接</b>调用方的取消令牌：
                // 页面关掉、任务被取消，都不能成为点位停在 1 的理由
                HostingOperationResult tail = await _vars
                    .WriteAsync(v.Id, "0", CancellationToken.None).ConfigureAwait(false);

                if (tail.Success)
                {
                    if (!quiet) _log?.Info(Cat, label + " 完成：" + target + " — 脉冲已复位");
                    return Ok(label + " 已下发。");
                }

                // 重试一次。收尾失败多半是一次瞬时的通讯抖动，而代价却很重
                HostingOperationResult retry = await _vars
                    .WriteAsync(v.Id, "0", CancellationToken.None).ConfigureAwait(false);

                if (retry.Success)
                {
                    if (!quiet) _log?.Warn(Cat, label + " 完成：" + target + " — 脉冲复位重试一次才成功");
                    return Ok(label + " 已下发（复位重试一次）。");
                }

                // 点位停在 1 了。对上升沿触发的 PLC，这意味着<b>下一次按不会有反应</b>，
                // 而界面上什么都看不出来。必须说出来，并且说清该去哪儿手动清。
                //
                // 保持循环里走的是 quiet：这一条会每 5 秒重复一次，照写会把日志环冲干净。
                // 那条路径由 NoteRound 代劳——它见到 PULSE_STUCK 会升到 Error
                if (!quiet)
                    _log?.Error(Cat, label + " 脉冲未复位：" + target + " — " + v.Name + " 仍为 "
                        + point.WriteValue + "，" + retry.ErrorCode + " " + retry.ErrorMessage
                        + "。上升沿触发的设备在此点位清零前不会再响应。");

                return Fail("PULSE_STUCK",
                    label + " 已发出，但脉冲没能复位——" + v.Name + " 仍停在 " + point.WriteValue
                    + "。到「变量配置」手动写 0，否则下一次按可能没有反应。");
            }
            finally
            {
                _inFlight.TryRemove(v.Id, out _);
            }
        }

        /// <summary>把逐站结果汇成一句话。</summary>
        /// <remarks>
        /// 失败的工站必须<b>逐个点名</b>。只说「2 站失败」的话，
        /// 操作员得挨个去翻才知道是哪两台——而这两台此刻正停在产线上。
        /// </remarks>
        private MesControlOutcome Summarize(
            LineInfo line, string head, int total, string skipNote,
            List<string> ranNames, List<MesControlOutcome> results, List<string> skipped)
        {
            List<string> failed = new List<string>();
            for (int i = 0; i < results.Count; i++)
            {
                if (!results[i].Success)
                    failed.Add(ranNames[i] + "（" + Short(results[i].Message) + "）");
            }

            int ok = results.Count - failed.Count;

            if (failed.Count > 0)
            {
                _log?.Error(Cat, head + "部分失败：" + Name(line) + " — 成功 " + ok
                    + " 站，失败 " + string.Join("、", failed));

                return new MesControlOutcome
                {
                    Level = MesOutcomeLevel.Error,
                    Code = "PARTIAL_FAIL",
                    Message = head + "成功 " + ok + " 站，失败 " + failed.Count + " 站："
                        + string.Join("、", failed),
                };
            }

            if (skipped.Count > 0)
            {
                _log?.Warn(Cat, head + "完成：" + Name(line) + " — 已下发 " + ok + "/" + total
                    + " 站，跳过 " + string.Join("、", skipped));

                return new MesControlOutcome
                {
                    Level = MesOutcomeLevel.Partial,
                    Code = "SKIPPED",
                    Message = head + "已下发 " + ok + " 站；" + skipped.Count + " 站跳过："
                        + string.Join("、", skipped) + "。" + skipNote,
                };
            }

            _log?.Info(Cat, head + "完成：" + Name(line) + " — 全部 " + ok + " 站");
            return Ok(head + "已下发到全部 " + ok + " 站。");
        }

        // ============================================================================
        // 参数下发
        // ============================================================================
        //
        // 和整线启停走的是同一条路，区别只有三处：
        //
        //   · 写什么由操作员当场填，不是配置里那个固定的 WriteValue
        //   · <b>恒不脉冲</b>。设定值写进去就得留着；脉冲会在几百毫秒后把它清成 0，
        //     那是控制点位要的行为，对参数则是把刚发下去的设定当场抹掉
        //   · 没绑这个参数的工站不算「跳过」，它本来就没有这个参数
        //
        // 参数<b>不保持</b>。设定值现场常要在 HMI 上微调，保持会把人刚调好的值
        // 每 5 秒改回去，而他看不出是谁改的。丢没丢由回显负责说。

        /// <summary>把一个参数值写到这条线上每个绑了它的工站。</summary>
        private async Task<MesControlOutcome> WriteParamCoreAsync(
            LineInfo line, LineParam p, string value)
        {
            List<StationInfo> targets = line.Stations
                .Where(st => st.ParamVariableId(p.Id).Length > 0)
                .ToList();

            if (targets.Count == 0)
            {
                _log?.Warn(Cat, "参数下发被拒绝：" + Name(line) + " · " + p.Name + " — 没有工站指定变量");

                return Fail("NO_BINDING",
                    "「" + p.Name + "」还没有任何工站指定变量。到「产线配置」里点工站卡片，"
                    + "在这个参数那一行选一条变量。");
            }

            _log?.Info(Cat, "参数下发：" + Name(line) + " · " + p.Name + " = " + value
                + " — " + targets.Count + " 站");

            StationRun[] runs = await Task.WhenAll(
                targets.Select(st => RunParamAsync(line, st, p, value))).ConfigureAwait(false);

            List<string> skipped = new List<string>();
            List<string> ranNames = new List<string>();
            List<MesControlOutcome> results = new List<MesControlOutcome>();

            foreach (StationRun r in runs)
            {
                if (r.Outcome == null) { skipped.Add(r.Name + "（" + r.SkipReason + "）"); continue; }

                ranNames.Add(r.Name);
                results.Add(r.Outcome);
            }

            if (results.Count == 0)
            {
                string why = string.Join("、", skipped);
                _log?.Warn(Cat, "参数下发被拒绝：" + Name(line) + " · " + p.Name + " — 无可下发工站；" + why);

                return Fail("NONE_RUNNABLE", "没有一个工站能写「" + p.Name + "」：" + why);
            }

            return Summarize(line, "参数 " + p.Name + " ", targets.Count,
                "这几站还是旧值。", ranNames, results, skipped);
        }

        /// <summary>一个工站写一次参数：没连上先连，能写就写。</summary>
        /// <remarks>
        /// 拿参数绑定当场拼一条 <see cref="PointRef"/>，好让这一趟完全复用
        /// 启停那条链路——关口、自动连接、写入、在途互斥一个不少。
        /// 另起一套的话，这四道里漏掉任何一道都不会有人发现，直到现场出事。
        /// </remarks>
        private async Task<StationRun> RunParamAsync(
            LineInfo line, StationInfo st, LineParam p, string value)
        {
            PointRef point = new PointRef
            {
                VariableId = st.ParamVariableId(p.Id),
                WriteValue = value,

                // 恒为 0：设定值写进去就得留着，见本段开头
                PulseMs = 0,
            };

            string label = "参数 " + p.Name;
            VariableItem v = Lookup(point.VariableId);

            StationTarget t = new StationTarget
            {
                RouteId = st.RouteId,
                Name = DeviceName(st.RouteId),
                Point = point,
                Variable = v,
                Check = MesControlGuard.Check(point, v, IsOnline(st.RouteId)),
            };

            t = await EnsureConnectedAsync(t, label).ConfigureAwait(false);

            if (!t.Check.Allowed)
                return new StationRun { Name = t.Name, SkipReason = Short(t.Check.Reason) };

            MesControlOutcome o = await PulseAsync(
                t.Point, t.Variable, label, Name(line) + " · " + t.Name).ConfigureAwait(false);

            return new StationRun { Name = t.Name, Outcome = o };
        }

        // ============================================================================
        // 指令保持
        // ============================================================================
        //
        // 按下的不是一次动作，而是一个<b>意图</b>：意图落在工站上，后台循环负责让
        // 现实与意图一致——掉线、断电重启、被现场停掉，任何一次偏离都会被重新下发，
        // 没有期限。
        //
        // 要解决的是这件事：启动成功之后 PLC 断电检修再上电，回来停在手动态，
        // 而那时候没有任何人再往它发指令——线就那么停着，直到有人发现、跑到现场、
        // 按一遍本地启动。要省的正是这趟路。
        //
        // 反复往机器发指令是这个工程里最危险的一件事，边界钉死六条：
        //
        //   1. 「停止」当场撤销同一范围内保持着的「启动」，而且<b>撤在下发之前</b>。
        //      没有它，操作员按下停止、设备停了，循环几秒后又把它拉起来——
        //      而他正站在设备旁边。
        //   2. 单站按下只动那一站。整线保持启动的线上，某一站被单独按停，
        //      那一站就退出启动保持，其余站不受影响——现场停一台去处理料是常事。
        //   3. 复位<b>不保持</b>，并且顺带撤掉同范围的保持——按复位的人多半正要去动那台设备。
        //   4. 工站一报警就<b>退出</b>启动保持，清完故障要人重新按一次。不这么做的话，
        //      设备会在报警消失的那一刻自己动起来——而刚处理完故障的人可能还没走开。
        //   5. 保持期间必须看得见、随时能撤。一个在后台悄悄发指令的循环，比不发危险得多。
        //   6. 保持<b>只活在内存里，不落盘</b>。软件重启之后一条保持都不剩，
        //      要人重新按一次——这是现场定的规矩，不是还没做的功能。
        //      落盘的话，程序一开机就会自己把机器启动起来，而那一刻没有任何人
        //      按过按钮、也没有任何人在现场确认。<b>别给 _holds 加持久化。</b>
        //
        // 「到位了没有」一律以<b>状态点位读到的状态</b>为准，不以「那一帧写成功」为准。
        // 没绑状态点位的工站因此不参与保持——判不出成败，保持就成了无限次盲发。

        /// <summary>两轮之间隔多久（毫秒）。</summary>
        /// <remarks>
        /// 5 秒：短了等于连点，PLC 还没走完上一次的启动时序就又来一帧；
        /// 长了则错过「刚就绪」的那个窗口，白等一轮。
        /// </remarks>
        private const int HoldIntervalMs = 5000;

        /// <summary>情况没变时，隔多少轮写一条心跳日志。</summary>
        /// <remarks>
        /// 120 轮 ＝ 10 分钟。保持是没有期限的，若按每轮一条写日志，
        /// 一台关着电的 PLC 每分钟能写出十几条，日志环不到一小时就被自己的心跳
        /// 冲干净，别的故障全被挤掉。因此只在<b>情况有变</b>时写，
        /// 外加这一条低频心跳证明循环还活着。
        /// </remarks>
        private const int HeartbeatRounds = 120;

        /// <summary>各产线正在保持的指令，按产线 Id 索引。</summary>
        private readonly ConcurrentDictionary<string, Hold> _holds =
            new ConcurrentDictionary<string, Hold>(StringComparer.OrdinalIgnoreCase);

        /// <summary>保持的增删改都在这把锁里。</summary>
        /// <remarks>
        /// 按钮是人点的，频率极低，用一把锁换「循环恰好被创建一次」这件事的确定性，
        /// 比一串 GetOrAdd 加标志位的组合好读也好证。
        /// </remarks>
        private readonly object _holdGate = new object();

        /// <inheritdoc />
        public event Action Changed;

        /// <inheritdoc />
        public IReadOnlyList<MesHold> Holds
        {
            get
            {
                List<MesHold> list = new List<MesHold>();

                foreach (Hold h in _holds.Values)
                {
                    // Desired 只快照<b>一次</b>。分三次去遍历它的话，中间循环线程
                    // 恰好撤掉一站，就会报出「保持启动 3 站」而清单里只有 2 站
                    Dictionary<int, MesCommand> st = h.Desired.ToDictionary(kv => kv.Key, kv => kv.Value);

                    list.Add(new MesHold
                    {
                        LineId = h.LineId,
                        LineName = h.LineName,
                        StartHeld = st.Count(kv => kv.Value == MesCommand.Start),
                        StopHeld = st.Count(kv => kv.Value == MesCommand.Stop),
                        Stations = st,
                        Pending = h.Pending,
                        Round = h.Round,
                        Elapsed = Elapsed(h.Since),
                    });
                }

                return list;
            }
        }

        /// <inheritdoc />
        public void CancelHold(string lineId) => StopHold(lineId, "人工撤销");

        /// <summary>一条产线上保持中的指令。</summary>
        private sealed class Hold
        {
            /// <summary>产线 Id。</summary>
            public string LineId { get; set; } = "";

            /// <summary>产线名。</summary>
            public string LineName { get; set; } = "";

            /// <summary>取消源。撤销保持与产线被删都经它。</summary>
            public CancellationTokenSource Cts { get; set; }

            /// <summary>从什么时候开始保持的。</summary>
            public DateTime Since { get; set; }

            /// <summary>
            /// 每个工站各自该保持的指令，键是工站序号。
            /// </summary>
            /// <remarks>
            /// 按工站存而不是一条产线存一个：整线保持启动的线上，某一站被单独按停之后，
            /// 这两个意图必须能同时存在。
            /// </remarks>
            public ConcurrentDictionary<int, MesCommand> Desired { get; } =
                new ConcurrentDictionary<int, MesCommand>();

            /// <summary>已经重发过多少轮。刚按下时是 0——那一发是 ExecuteAsync 打的。</summary>
            public int Round;

            /// <summary>这一轮还没到位、正在继续下发的工站。</summary>
            public IReadOnlyList<string> Pending = new List<string>();

            /// <summary>上一次写进日志的情况摘要。只有循环线程碰。</summary>
            public string LastNote = "";

            /// <summary>上一次写日志是第几轮。只有循环线程碰。</summary>
            public int LastNoteRound;

            /// <summary>上一轮是不是全部工站都到位了。只有循环线程碰。</summary>
            public bool LastSettled;
        }

        /// <summary>
        /// 把一次按下变成保持中的意图。
        /// </summary>
        /// <remarks>
        /// 在下发<b>之前</b>调用：意图晚于指令落地的话，中间那个窗口足够循环把刚停下的
        /// 设备再拉起来。
        /// </remarks>
        private void ApplyHold(LineInfo line, int stationIndex, MesCommand command)
        {
            List<int> scope = Scope(line, stationIndex);
            if (scope.Count == 0) return;

            Hold hold;

            lock (_holdGate)
            {
                bool wanted = (command == MesCommand.Start || command == MesCommand.Stop)
                    && scope.Any(i => Holdable(line.Stations[i], command));

                Hold h;
                if (!_holds.TryGetValue(line.Id, out h))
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
                    MesCommand ignored;
                    h.Desired.TryRemove(i, out ignored);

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
            // 一边把那一站列进「未到位：某站→启动」。
            IReadOnlyList<string> pending;
            DueStations(line, hold, out pending);
            hold.Pending = pending;

            // 重算会顺手撤掉报警工站的启动保持（见 DueStations）。整线按下启动、
            // 而每一站都在报警时，撤完就一站不剩了
            if (hold.Desired.IsEmpty)
            {
                StopHold(line.Id, "已无保持中的工站");
                return;
            }

            Raise();
        }

        /// <summary>开一条线的保持循环。调用方必须已持有 <see cref="_holdGate"/>。</summary>
        private Hold Open(LineInfo line)
        {
            Hold h = new Hold
            {
                LineId = line.Id,
                LineName = Name(line),
                Cts = new CancellationTokenSource(),
                Since = DateTime.UtcNow,
            };

            _holds[line.Id] = h;

            _log?.Info(Cat, "指令保持开始：" + h.LineName + " — 每 " + (HoldIntervalMs / 1000)
                + " 秒核一次，工站掉出目标状态即重新下发；按「停止」「复位」"
                + "或页面上的「撤销保持」可随时解除");

            Task.Run(() => HoldLoopAsync(h));

            return h;
        }

        /// <summary>撤掉某条线的全部保持。没有在保持时什么也不做。</summary>
        private void StopHold(string lineId, string why)
        {
            Hold h;
            if (!_holds.TryRemove(lineId, out h)) return;

            _log?.Info(Cat, "指令保持解除：" + h.LineName + " — " + why
                + "（已保持 " + Elapsed(h.Since) + "，共 " + h.Round + " 轮）");

            try { h.Cts.Cancel(); } catch (ObjectDisposedException) { }
            Raise();
        }

        /// <summary>
        /// 保持主循环。
        /// </summary>
        /// <remarks>
        /// 每一轮都<b>重新算一次</b>谁还没到位——期间设备可能自己起来了、可能报警了、
        /// 可能断电又回来了，也可能被人从产线配置里删了。
        /// <para>
        /// 全部到位<b>也不退出</b>。这正是「保持」与「重试」的分界：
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
                    LineInfo line = _lines.Get(h.LineId);
                    if (line == null) { ending = "产线已删除"; break; }

                    // 先算、先报，再等。
                    //
                    // 顺序反过来（先等 5 秒再算）会让界面撒谎：按下启动的那一刻
                    // Pending 还是空的，而「Pending 为空」在徽标上的意思是「全部已到位」。
                    IReadOnlyList<string> names;
                    List<Due> due = DueStations(line, h, out names);
                    h.Pending = names;
                    Raise();

                    // 保持中的工站可能被 DueStations 一个个撤光：全线报警，
                    // 或者工站被从产线配置里删掉
                    if (h.Desired.IsEmpty) { ending = "已无保持中的工站"; break; }

                    if (names.Count == 0)
                    {
                        NoteSettled(h);
                    }
                    else if (due.Count > 0 && h.Round > 0)
                    {
                        // 第 0 圈不下发：ExecuteAsync 刚刚已经发过一遍，这里只负责
                        // 把「谁还没到位」算出来摆到界面上。紧接着再发一遍等于连点。
                        //
                        // quiet 让这条路径不写日志，改由 NoteRound 按「情况有变才写」记
                        StationRun[] runs = await Task.WhenAll(
                            due.Select(d => RunOneAsync(line, line.Stations[d.Index], d.Command, true)))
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
                _log?.Error(Cat, "指令保持异常：" + h.LineName + " — " + ex.Message);
                ending = "出错";
            }
            finally
            {
                // 摘之前先确认表里那一份<b>就是自己</b>：这个循环走到 break 与走到这里
                // 之间，操作员可能又按了一次启动，把一条新的保持挂在了同一条产线上。
                // 无条件摘会把别人那份摘掉——横幅一闪就没了，而那次按下再也没人替他盯着
                lock (_holdGate)
                {
                    Hold cur;
                    if (_holds.TryGetValue(h.LineId, out cur) && ReferenceEquals(cur, h))
                    {
                        Hold removed;
                        _holds.TryRemove(h.LineId, out removed);

                        string left = h.Pending.Count > 0
                            ? "；仍未到位：" + string.Join("、", h.Pending)
                            : "";

                        _log?.Warn(Cat, "指令保持结束（" + ending + "）：" + h.LineName
                            + " — 共 " + h.Round + " 轮" + left);

                        Raise();
                    }
                }

                h.Cts.Dispose();
            }
        }

        /// <summary>这一轮要对哪一站下发什么。</summary>
        private sealed class Due
        {
            /// <summary>工站序号。</summary>
            public int Index { get; set; }

            /// <summary>该下发的动作。</summary>
            public MesCommand Command { get; set; }
        }

        /// <summary>
        /// 这条线上还有哪几站没到位。
        /// </summary>
        /// <remarks>
        /// 按工站序号排序返回，好让 <see cref="NoteRound"/> 算出来的摘要是稳定的——
        /// 并发字典的遍历顺序不固定，不排序的话同一种情况会算出不同的摘要，
        /// 「情况有变才写日志」就退化成每轮都写。
        /// </remarks>
        private List<Due> DueStations(LineInfo line, Hold h, out IReadOnlyList<string> names)
        {
            List<Due> due = new List<Due>();
            List<string> pending = new List<string>();

            MesLine view = _mes.Snapshot().Lines
                .FirstOrDefault(l => string.Equals(l.Id, h.LineId, StringComparison.Ordinal));

            foreach (KeyValuePair<int, MesCommand> kv in h.Desired.OrderBy(x => x.Key))
            {
                int i = kv.Key;

                // 产线配置随时可能被改小。序号对不上的条目直接清掉
                if (i >= line.Stations.Count)
                {
                    MesCommand gone;
                    h.Desired.TryRemove(i, out gone);
                    continue;
                }

                if (view == null || i >= view.Stations.Count) continue;

                StationInfo st = line.Stations[i];
                MesStation s = view.Stations[i];

                // 点位可能在保持期间被解绑——那一刻起就判不出成败了
                if (!Holdable(st, kv.Value)) continue;

                // 已经到位。到位<b>不</b>撤销保持：下一次掉出去还要把它拉回来
                if (s.State is MesState.Unknown or MesState.Offline)
                {
                    pending.Add(s.Name + "→等待状态读回");
                    continue;
                }
                if (Satisfied(kv.Value, s.State)) continue;

                // 报警的工站<b>退出</b>启动保持，不是这一轮先跳过、等报警清了再接着发。
                //
                // 报警意味着有人要到现场去。清完故障之后那台设备该不该马上动，
                // 得由站在它旁边的那个人决定，不能由一个几小时前按下的意图替他决定——
                // 「跳过但保持」会让设备在报警消失的那一刻自己动起来，而他可能
                // 刚把手伸进去。清完报警重新按一次启动，这一下按得值。
                if (kv.Value == MesCommand.Start && s.State == MesState.Alarm)
                {
                    // 只有真的是自己摘掉的才写日志：ApplyHold 在按钮那一路也会走一遍
                    // DueStations，两条路径撞在同一站上时会写出两条一模一样的记录
                    MesCommand dropped;
                    if (h.Desired.TryRemove(i, out dropped))
                    {
                        _log?.Warn(Cat, "退出启动保持：" + h.LineName + " · " + s.Name
                            + " — 该工站报警；清除报警后需重新按「启动」");
                    }

                    continue;
                }

                due.Add(new Due { Index = i, Command = kv.Value });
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
        private static bool Satisfied(MesCommand command, MesState state)
        {
            switch (command)
            {
                case MesCommand.Start: return state == MesState.Run;
                case MesCommand.Stop: return state == MesState.Stop || state == MesState.Alarm;
                default: return true;
            }
        }

        /// <summary>
        /// 这一站的这个动作保持得了吗。
        /// </summary>
        /// <remarks>
        /// 两个条件缺一不可：动作点位得绑着（不然发不出去），状态点位也得绑着
        /// （不然判不出到没到位，保持就成了无限次盲发）。
        /// </remarks>
        private static bool Holdable(StationInfo st, MesCommand command)
        {
            PointRef p = PointOf(st, command);
            return p != null && p.Bound && st.State.Bound;
        }

        /// <summary>一次按下覆盖哪几个工站。</summary>
        private static List<int> Scope(LineInfo line, int stationIndex)
        {
            if (stationIndex >= 0)
            {
                return stationIndex < line.Stations.Count
                    ? new List<int> { stationIndex }
                    : new List<int>();
            }

            return Enumerable.Range(0, line.Stations.Count).ToList();
        }

        /// <summary>这一轮的情况有变才写日志，外加一条低频心跳。</summary>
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
            // 保持循环会一直发下去却永远不成功。这一条必须是 Error，而且要把
            // 「到变量配置手动写 0」带出来——那句在 quiet 下没写，只剩这里还能说
            string[] stuck = runs
                .Where(r => r.Outcome != null && r.Outcome.Code == "PULSE_STUCK")
                .Select(r => r.Outcome.Message)
                .ToArray();

            if (stuck.Length > 0)
                _log?.Error(Cat, head + " — " + string.Join(" ", stuck));
            else if (runs.Any(r => r.Outcome == null || !r.Outcome.Success))
                _log?.Warn(Cat, head);
            else
                _log?.Info(Cat, head);
        }

        /// <summary>全部到位时，只在「刚刚到位」那一下写一条。</summary>
        /// <remarks>
        /// 之后就彻底安静——保持可能一挂就是一整个班次，
        /// 一条「一切正常」每 5 秒写一次会把日志环冲干净。
        /// </remarks>
        private void NoteSettled(Hold h)
        {
            if (h.LastSettled) return;

            h.LastSettled = true;

            // 摘要清空：从「全到位」再掉回「有站没到位」时，下一轮那条摘要
            // 必须被认成「情况有变」，否则掉线这件事会被上一次的旧摘要挡掉
            h.LastNote = "";
            h.LastNoteRound = h.Round;

            _log?.Info(Cat, "保持中：" + h.LineName + " — 全部工站已到位，继续盯着");
        }

        /// <summary>把一站这一轮的去向压成一句，用于摘要比对。</summary>
        private static string Describe(StationRun r)
        {
            if (r.SkipReason != null) return r.Name + "（跳过：" + r.SkipReason + "）";
            if (r.Outcome == null) return r.Name + "（无结果）";

            return r.Outcome.Success ? r.Name + " 已下发" : r.Name + "（失败：" + r.Outcome.Code + "）";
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

        /// <summary>通知界面重绘。订阅方的异常不许掀翻后台循环。</summary>
        private void Raise()
        {
            try
            {
                Action handler = Changed;
                if (handler != null) handler();
            }
            catch { /* 订阅方自己的问题，不连累保持 */ }
        }

        // ============================================================================
        // 小工具
        // ============================================================================

        /// <summary>工站的某个动作对应哪个点位。</summary>
        private static PointRef PointOf(StationInfo st, MesCommand c)
        {
            switch (c)
            {
                case MesCommand.Start: return st.Start;
                case MesCommand.Stop: return st.Stop;
                case MesCommand.Reset: return st.Reset;
                default: return null;
            }
        }

        /// <summary>动作的中文名，日志与提示共用一份。</summary>
        public static string Label(MesCommand c)
        {
            switch (c)
            {
                case MesCommand.Start: return "启动";
                case MesCommand.Stop: return "停止";
                case MesCommand.Reset: return "复位";
                default: return c.ToString();
            }
        }

        /// <summary>按 Id 找变量。</summary>
        private VariableItem Lookup(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;

            foreach (VariableItem v in _vars.Variables)
            {
                if (v != null && string.Equals(v.Id, id, StringComparison.Ordinal)) return v;
            }

            return null;
        }

        /// <summary>这台设备此刻连得上吗。</summary>
        private bool IsOnline(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return false;

            foreach (DeviceListItem d in _devices.Snapshot())
            {
                if (d?.Device != null
                    && string.Equals(d.Device.Id, routeId, StringComparison.OrdinalIgnoreCase))
                    return d.Device.IsConnected;
            }

            return false;
        }

        /// <summary>设备显示名，用于日志与提示。</summary>
        private string DeviceName(string routeId)
        {
            foreach (DeviceListItem d in _devices.Snapshot())
            {
                if (d?.Device != null
                    && string.Equals(d.Device.Id, routeId, StringComparison.OrdinalIgnoreCase))
                    return d.Device.Name;
            }

            return routeId;
        }

        /// <summary>产线显示名。</summary>
        private static string Name(LineInfo l) => l.Name.Length > 0 ? l.Name : l.Id;

        /// <summary>成功结果的简写。</summary>
        private static MesControlOutcome Ok(string msg) =>
            new MesControlOutcome { Level = MesOutcomeLevel.Ok, Code = "", Message = msg };

        /// <summary>失败结果的简写。</summary>
        private static MesControlOutcome Fail(string code, string msg) =>
            new MesControlOutcome { Level = MesOutcomeLevel.Error, Code = code, Message = msg };

        /// <summary>
        /// 撤掉所有保持循环。
        /// </summary>
        /// <remarks>
        /// 保持循环是没有自然终点的——「全部到位也不退出」正是它存在的理由。
        /// 关闭应用时若不主动收口，这些循环会在进程拆除的过程中继续向 PLC 写启动帧：
        /// 变量表、gRPC 通道、日志器都可能已经先一步释放，那一帧要么静默失败，
        /// 要么带着一串看不懂的异常落进日志——而这两种结果都在写真实的产线点位。
        /// <para>
        /// 这里只取消、不等待。保持循环醒来后第一件事就是查 <c>ct</c>，
        /// 阻塞等它退出只会拖慢关闭。
        /// </para>
        /// <para>
        /// 注意这<b>不改变</b>「保持不落盘」这条边界：进程重启后一条保持都不会恢复，
        /// 必须由员工重新按启动。
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            foreach (string lineId in _holds.Keys.ToList())
                StopHold(lineId, "应用正在退出");
        }

        /// <summary>是否已释放；容器与显式调用可能各来一次，需幂等。</summary>
        private bool _disposed;
    }
}
