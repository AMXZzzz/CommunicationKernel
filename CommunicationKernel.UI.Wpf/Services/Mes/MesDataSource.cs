#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesDataSource.cs
// 层级: UI 层 — WPF MES 监控的真实数据来源
// 作用: 把「产线配置」这份编排，对着变量表里的实时读值，算成监控页要画的东西。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Mes/MesDataSource.cs，判定逐条一致。
//   两端各一份实现，改判定含义时那边通常也要改。
//
// 三份数据在这里汇合：
//   lines.json        谁在哪条线上、排第几站、哪个点位代表运行状态
//   variables.json    每个点位当前读到什么（由 VariablePollingService 后台刷新）
//   设备列表           这台设备现在通不通
//
// 本类<b>不发任何 I/O</b>。读值来自变量表——那是轮询服务填的，
// 一份数据一条采集路径。自己再去读一遍，同一个点位在监控页和变量页
// 就会显示不同的值，而两边都报成功。
//
// 与通讯层的关系：无。协议、字节序全在拿到这里之前就做完了。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services.Logging;

namespace CommunicationKernel.UI.Wpf.Services.Mes
{
    /// <summary>监控页的数据来源。</summary>
    public interface IMesDataSource
    {
        /// <summary>算一份当前快照。</summary>
        MesSnapshot Snapshot();

        /// <summary>确认一条报警。确认只表示「人看到并接手了」，不清除报警。</summary>
        /// <param name="alarmId">报警 Id。</param>
        void Acknowledge(string alarmId);

        /// <summary>确认某条线上全部报警。</summary>
        /// <param name="lineName">产线名。</param>
        void AcknowledgeLine(string lineName);
    }

    /// <summary>按产线配置与实时读值构造监控快照。单例。</summary>
    public sealed class MesDataSource : IMesDataSource
    {
        /// <summary>产线编排。</summary>
        private readonly LineConfigStore _lines;

        /// <summary>变量表，读值的唯一来源。</summary>
        private readonly IVariableService _vars;

        /// <summary>设备列表，用于取显示名、连接信息与在线状态。</summary>
        private readonly IDeviceService _devices;

        /// <summary>中断时最后的成功采样时刻，供重连后核对是否收到新的状态。</summary>
        private readonly Dictionary<string, DateTime> _waitForStateSample = new(StringComparer.Ordinal);
        /// <summary>保护 <see cref="_active"/> 与 <see cref="_track"/>。</summary>
        private readonly object _lock = new object();

        /// <summary>
        /// 当前成立的报警，按规则 Id 索引。
        /// </summary>
        /// <remarks>
        /// 报警本身是每次快照现算的，但「什么时候开始的」和「确认过没有」是状态，
        /// 必须跨快照留着——否则持续时长每次刷新都归零，确认过的下一秒又冒出来。
        /// 条件不再成立时整条移除：报警消失后再出现是<b>新的一次</b>，
        /// 不该继承上一次的确认。
        /// </remarks>
        private readonly Dictionary<string, ActiveAlarm> _active =
            new Dictionary<string, ActiveAlarm>(StringComparer.Ordinal);

        /// <summary>
        /// 报警记录：已经恢复的报警，新的在前。
        /// </summary>
        /// <remarks>
        /// 落盘到 <c>alarm-log.json</c>，重启后还在——报警恢复后才是真正要查它的时候，
        /// 而那往往已经是下一班了。
        /// </remarks>
        private readonly List<MesAlarmLog> _history = new List<MesAlarmLog>();

        /// <summary>报警记录落盘的位置；为空表示只在内存里（测试用）。</summary>
        private readonly string _historyPath;

        /// <summary>日志。只在载入/保存报警记录出问题时用——那是静默失败最伤人的地方。</summary>
        private readonly IAppLogger _log;

        /// <summary>上次真正写盘的时刻，用于限流。</summary>
        private DateTime _historySavedAt = DateTime.MinValue;

        /// <summary>有没有攒着还没写盘的改动。</summary>
        private bool _historyDirty;

        /// <summary>
        /// 两次写盘至少隔这么久。
        /// </summary>
        /// <remarks>
        /// 一条卡在阈值上下抖动的规则，每个轮询周期都会「成立→不成立」一轮，
        /// 不限流的话一秒能把这份文件重写五遍。
        /// 攒下的改动由下一次快照补写，最多丢两秒——丢的是追溯信息，不是生产数据。
        /// </remarks>
        private static readonly TimeSpan HistorySaveGap = TimeSpan.FromSeconds(2);

        /// <summary>
        /// 记录保留多少条。
        /// </summary>
        /// <remarks>
        /// 不设上限的话，一条一直在抖的规则（读值卡在阈值上下）能在一个班里塞进几万条。
        /// 200 条够覆盖一个班的常见故障，再往前翻意义也不大。
        /// </remarks>
        private const int HistoryCap = 200;

        /// <summary>各产线的停机计时状态，按产线 Id 索引。</summary>
        /// <remarks>与 <see cref="_active"/> 同样是跨快照的状态：每帧现算的话，停机时长每次刷新都会归零。</remarks>
        private readonly Dictionary<string, DowntimeTracker> _track =
            new Dictionary<string, DowntimeTracker>(StringComparer.Ordinal);

        /// <summary>
        /// 陈旧判据的下限（秒）。
        /// </summary>
        /// <remarks>
        /// 值本身正确但已是十几秒前的，和读失败一样危险——而前者不会标红，
        /// 只能靠这个判出来。只是<b>下限</b>：真正的判据还要看该点位自己的扫描周期。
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

        /// <summary>「这一格没有值」统一用它，别处再写一遍字面量迟早会写成别的横线。</summary>
        private const string Dash = "—";

        /// <param name="lines">产线编排。</param>
        /// <param name="vars">变量表。</param>
        /// <param name="devices">设备列表。</param>
        /// <param name="lines">产线编排。</param>
        /// <param name="vars">变量表。</param>
        /// <param name="devices">设备配置。</param>
        /// <param name="historyPath">
        /// 报警记录落盘位置。<b>默认不落盘</b>——测试会直接 new 出好几个数据源，
        /// 默认写真实路径的话，每跑一次用例都会往用户的 config 目录里塞记录，
        /// 用例之间也会互相污染。真正的落盘位置由 App 启动时传进来。
        /// </param>
        /// <param name="log">日志，载入报警记录失败时要说一声。</param>
        public MesDataSource(
            LineConfigStore lines, IVariableService vars, IDeviceService devices,
            string historyPath = null, IAppLogger log = null)
        {
            _lines = lines;
            _vars = vars;
            _devices = devices;
            _historyPath = historyPath ?? string.Empty;
            _log = log;

            LoadHistory();
        }

        /// <summary>载入上次留下的报警记录。</summary>
        /// <remarks>
        /// 读坏了就把原文件挪去存档再以空表启动：否则空表的下一次保存会把它整个盖掉，
        /// 连人工抢救的机会都没有。
        /// </remarks>
        private void LoadHistory()
        {
            if (_historyPath.Length == 0) return;

            List<MesAlarmLog> saved = JsonFileStore.Load<MesAlarmLog>(_historyPath, out string error);

            if (error != null)
            {
                string kept = ConfigQuarantine.MoveAside(_historyPath);
                _log?.Error("Mes", "载入报警记录失败，将以空记录启动: " + error + kept);
                return;
            }

            lock (_lock)
            {
                _history.Clear();
                // 存盘时已经是新的在前；多截一道，防着手改过的文件
                _history.AddRange(saved.Take(HistoryCap));
            }
        }

        /// <summary>一条正在成立的报警的状态。</summary>
        private sealed class ActiveAlarm
        {
            /// <summary>首次成立的时刻。</summary>
            public DateTime RaisedAt { get; set; }

            /// <summary>是否已确认。确认只表示「人看到并接手了」，不清除报警。</summary>
            public bool Acked { get; set; }
            public VariableItem Trigger { get; set; }
            public DateTime? WaitThrough { get; set; }
        }

        // ============================================================================
        // 快照
        // ============================================================================

        /// <inheritdoc />
        public MesSnapshot Snapshot()
        {
            // 三份数据各取一次快照，之后全程用这一份：
            // 逐站去查会在同一帧里读到不同时刻的状态，画出来自相矛盾
            IReadOnlyList<LineInfo> lines = _lines.GetAll();

            Dictionary<string, VariableItem> vars = new Dictionary<string, VariableItem>(StringComparer.Ordinal);
            foreach (VariableItem v in _vars.Variables)
            {
                if (v != null && !string.IsNullOrWhiteSpace(v.Id)) vars[v.Id] = v;
            }

            Dictionary<string, DeviceInfo> devices =
                new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (DeviceListItem d in _devices.Snapshot())
            {
                if (d?.Device != null && !string.IsNullOrWhiteSpace(d.Device.Id))
                    devices[d.Device.Id] = d.Device;
            }

            List<MesAlarm> alarms = new List<MesAlarm>();
            List<MesLine> views = new List<MesLine>(lines.Count);

            foreach (LineInfo line in lines)
                views.Add(BuildLine(line, vars, devices, alarms));

            List<VariableItem> used = UsedVariables(vars, lines);

            return new MesSnapshot
            {
                Lines = views,
                Alarms = alarms,
                PollText = PollText(used),
                LastUpdate = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Feed = FeedOf(used),
                // 取读成功的时刻；空集合上 Max 得 null，正是「一次都没读到过」
                LastDataAt = used.Where(v => v.IsPollingEnabled).Select(v => v.LastGoodAt).Max(),
                // 拷一份出去：记录会被下一帧继续写，页面拿着原列表遍历会撞上并发修改
                History = HistorySnapshot(),
            };
        }

        /// <summary>
        /// 本页数据有没有在流进来。
        /// </summary>
        /// <param name="used">本页用到的点位。</param>
        /// <returns>没开轮询的点位为 None；有一条新鲜即 Live；否则 Stale。</returns>
        /// <remarks>
        /// <para>
        /// 「新鲜」= 上一次<b>读成功</b>在时限之内、且眼下没在报错。时限与工站判陈旧同一把尺子
        /// （<see cref="StaleFloorSeconds"/> 与 <see cref="StaleScanCycles"/>）。
        /// </para>
        /// <para>
        /// 不能用 <see cref="IsStale"/>：它看的是 LastReadAt，读失败也会盖——设备掉线后
        /// 轮询每秒读、每秒失败，那个时刻一直在走，指示就会一直写「实时」（实测踩过）。
        /// </para>
        /// <para>
        /// 一条新鲜就算 Live：掉线的那几台在各自卡片上已经标了，
        /// 这里回答的是「这一页还有没有数据在进来」。
        /// </para>
        /// </remarks>
        internal static MesFeed FeedOf(IReadOnlyList<VariableItem> used)
        {
            List<VariableItem> polled = used.Where(v => v.IsPollingEnabled).ToList();
            if (polled.Count == 0) return MesFeed.None;

            return polled.Any(IsFreshGood) ? MesFeed.Live : MesFeed.Stale;
        }

        /// <summary>这条变量最近一次读成功还在时限内、且眼下没在报错。</summary>
        private static bool IsFreshGood(VariableItem v)
        {
            if (IsError(v) || v.LastGoodAt == null) return false;

            double limit = Math.Max(StaleFloorSeconds, v.ScanRateMs / 1000.0 * StaleScanCycles);
            return (DateTime.Now - v.LastGoodAt.Value).TotalSeconds <= limit;
        }

        /// <summary>取报警记录的一份拷贝，顺带把攒着的改动写盘。</summary>
        private List<MesAlarmLog> HistorySnapshot()
        {
            List<MesAlarmLog> copy;
            bool flush = false;

            lock (_lock)
            {
                copy = new List<MesAlarmLog>(_history);

                if (_historyDirty && _historyPath.Length > 0
                    && DateTime.Now - _historySavedAt >= HistorySaveGap)
                {
                    _historyDirty = false;
                    _historySavedAt = DateTime.Now;
                    flush = true;
                }
            }

            // 写盘放在锁外：JsonFileStore 要落临时文件再原子替换，
            // 持着锁做磁盘 I/O 会把刷新线程一起卡住
            if (flush && !JsonFileStore.Save(_historyPath, copy, out string error))
                _log?.Error("Mes", "保存报警记录失败: " + error);

            return copy;
        }

        /// <summary>
        /// 往报警记录里写一条。调用方必须已持有 <c>_lock</c>。
        /// </summary>
        /// <param name="r">规则。</param>
        /// <param name="ending">正在结束的那条活动报警。</param>
        /// <param name="lineName">产线名。</param>
        /// <param name="stationName">工站名。</param>
        /// <param name="reason">怎么结束的。</param>
        private void Log(
            AlarmRule r, ActiveAlarm ending, string lineName, string stationName, string reason)
        {
            DateTime now = DateTime.Now;

            _history.Insert(0, new MesAlarmLog
            {
                Id = r.Id,
                Title = r.Title.Length > 0
                    ? r.Title
                    : stationName + " " + AlarmOpInfo.Text(r.Op, r.Operand),
                Severity = r.Critical ? MesSeverity.Critical : MesSeverity.Warning,
                LineName = lineName,
                StationName = stationName,
                RaisedAt = ending.RaisedAt,
                ClearedAt = now,
                DurationText = Duration(now - ending.RaisedAt),
                Code = r.Code,
                Reason = reason,
            });

            // 从尾部删：新的在前，超出的那些是最旧的
            if (_history.Count > HistoryCap)
                _history.RemoveRange(HistoryCap, _history.Count - HistoryCap);

            // 真正写盘由 HistorySnapshot 限流后做，这里只标脏
            _historyDirty = true;
        }

        /// <inheritdoc />
        public void Acknowledge(string alarmId)
        {
            if (string.IsNullOrWhiteSpace(alarmId)) return;

            lock (_lock)
            {
                if (_active.TryGetValue(alarmId, out ActiveAlarm a)) a.Acked = true;
            }
        }

        /// <inheritdoc />
        public void AcknowledgeLine(string lineName)
        {
            if (string.IsNullOrWhiteSpace(lineName)) return;

            // 规则 Id 里不带线名，只能先算一遍快照拿到归属再逐条确认。
            // 这个动作一天点不了几次，多算一遍无所谓
            foreach (MesAlarm a in Snapshot().Alarms)
            {
                if (string.Equals(a.LineName, lineName, StringComparison.Ordinal)) Acknowledge(a.Id);
            }
        }

        // ============================================================================
        // 产线
        // ============================================================================

        /// <summary>把一条编排算成一条可画的产线。</summary>
        private MesLine BuildLine(
            LineInfo line,
            Dictionary<string, VariableItem> vars,
            Dictionary<string, DeviceInfo> devices,
            List<MesAlarm> alarms)
        {
            string lineName = line.Name.Length > 0 ? line.Name : line.Id;
            DeviceInfo ctl = DeviceOf(line.ControllerRouteId, devices);

            // 产线级报警挂在控制器上
            CollectAlarms(line.Alarms, vars, devices, line.Id, lineName, -1,
                ctl != null ? ctl.Name : "整线", ctl, alarms);

            List<MesStation> stations = new List<MesStation>(line.Stations.Count);
            for (int i = 0; i < line.Stations.Count; i++)
            {
                StationInfo st = line.Stations[i];
                DeviceInfo dev = DeviceOf(st.RouteId, devices);
                string stName = dev != null ? dev.Name : st.RouteId;

                int before = alarms.Count;
                CollectAlarms(st.Alarms, vars, devices, line.Id, lineName, i, stName, dev, alarms,
                    st.RelatedVariableIds);
                int mine = alarms.Count - before;

                // 这一站里有没有「严重」。角标据此选红还是橙——
                // 两种级别一个颜色，配了级别等于白配
                bool critical = false;
                for (int k = before; k < alarms.Count; k++)
                    if (alarms[k].Severity == MesSeverity.Critical) { critical = true; break; }

                var stationState = StationState(st, line, vars, devices);
                stations.Add(new MesStation
                {
                    Id = line.Id + ":" + i,
                    Index = i,
                    Name = stName,
                    Model = dev == null ? "设备已删除" : dev.Protocol,
                    State = stationState,
                    Online = IsOnline(st.RouteId, devices),
                    SubText = SubText(st, line, vars, devices, stationState),
                    Controls = Controls(st.Start, st.Stop, st.Reset, st.RouteId, vars, devices),
                    AlarmCount = mine,
                    AlarmCritical = critical,
                });
            }

            MesState state = LineState(line, stations, vars, devices);

            List<MesControlCheck> starts = stations.Select(s => s.Controls.Start).ToList();
            List<MesControlCheck> stops = stations.Select(s => s.Controls.Stop).ToList();
            List<MesControlCheck> resets = stations.Select(s => s.Controls.Reset).ToList();

            return new MesLine
            {
                Id = line.Id,
                Name = lineName,
                Controller = ctl != null ? ctl.Name : "",
                ControllerEndpoint = ctl != null ? ctl.Endpoint : "",
                State = state,
                Kpi = BuildKpi(line, vars, Downtime(line.Id, state)),

                // 整线的三个按钮由各工站合成：这条线就是由一个个控制器组成的，
                // 没有凌驾其上的那一台
                Controls = new MesControls
                {
                    Start = MesControlGuard.Aggregate(starts),
                    Stop = MesControlGuard.Aggregate(stops),
                    Reset = MesControlGuard.Aggregate(resets),
                },

                Stations = stations,
                Solo = line.Solo.Select(s => BuildSolo(s, vars, devices)).ToList(),
                Params = line.Params.Select(p => BuildParam(p, line, stations, vars)).ToList(),
            };
        }

        /// <summary>算出三个控制按钮此刻的可用性。</summary>
        /// <remarks>
        /// 规则本身在 <see cref="MesControlGuard"/> 里，本类只负责把点位和变量找齐。
        /// 下发时还会再判一次——按钮的灰挡不住已经打开着的页面。
        /// </remarks>
        private MesControls Controls(
            PointRef start, PointRef stop, PointRef reset, string routeId,
            Dictionary<string, VariableItem> vars, Dictionary<string, DeviceInfo> devices)
        {
            bool online = IsOnline(routeId, devices);

            return new MesControls
            {
                Start = MesControlGuard.Check(start, Lookup(start.VariableId, vars), online),
                Stop = MesControlGuard.Check(stop, Lookup(stop.VariableId, vars), online),
                Reset = MesControlGuard.Check(reset, Lookup(reset.VariableId, vars), online),
            };
        }

        /// <summary>工站离线时显示通信中断。在线时仅用新鲜且有映射的状态读数判定状态。</summary>
        private MesState StationState(
            StationInfo st, LineInfo line,
            Dictionary<string, VariableItem> vars, Dictionary<string, DeviceInfo> devices)
        {
            return ReadState(Lookup(st.State.VariableId, vars), IsOnline(st.RouteId, devices),
                st.StateMap ?? line.StateMap);
        }

        /// <summary>优先使用整线状态点位。未绑定时按工站汇总，所有工站都停止才推定停机。</summary>
        private MesState LineState(
            LineInfo line, List<MesStation> stations,
            Dictionary<string, VariableItem> vars, Dictionary<string, DeviceInfo> devices)
        {
            if (line.State.Bound)
                return ReadState(Lookup(line.State.VariableId, vars), IsOnline(line.ControllerRouteId, devices), line.StateMap);

            if (stations.Count == 0) return MesState.Offline;
            if (stations.Any(s => s.State == MesState.Alarm)) return MesState.Alarm;
            if (stations.All(s => s.State == MesState.Offline)) return MesState.Offline;
            if (stations.Any(s => s.State == MesState.Run)) return MesState.Run;

            return stations.All(s => s.State == MesState.Stop) ? MesState.Stop : MesState.Unknown;
        }

        /// <summary>通信中断后等待该状态点新的成功采样，再恢复状态判断和自动保持。</summary>
        private MesState ReadState(VariableItem v, bool online, StateMap map)
        {
            if (v is null) return online ? MesState.Unknown : MesState.Offline;
            lock (_lock)
            {
                if (!online || IsStale(v) || !IsFreshGood(v))
                {
                    if (v.LastGoodAt is { } last) _waitForStateSample[v.Id] = last;
                    return online ? MesState.Unknown : MesState.Offline;
                }
                if (_waitForStateSample.TryGetValue(v.Id, out var previous) && v.LastGoodAt <= previous)
                    return MesState.Unknown;
                _waitForStateSample.Remove(v.Id);
                return Translate(v.LastValue, map);
            }
        }

        /// <summary>将配置值映射为运行、停止或报警，其他值保留为未知。</summary>
        private static MesState Translate(string value, StateMap map)
        {
            if (Same(value, map.Alarm)) return MesState.Alarm;
            if (Same(value, map.Run)) return MesState.Run;
            if (Same(value, map.Stop)) return MesState.Stop;

            return MesState.Unknown;
        }

        /// <summary>状态值比对，复用报警那套数值/文本双路比较。</summary>
        private static bool Same(string value, string expected) =>
            AlarmOpInfo.Evaluate(AlarmOp.Equal, expected, value) == true;

        /// <summary>
        /// 卡片状态下方那行。
        /// </summary>
        /// <remarks>
        /// 状态格无法说明「为什么说不清」。那句话放在这里：
        /// 工站状态未知时，这一行要回答「是本来就没配，还是读不上来，
        /// 还是读到了一个没见过的值」——否则无法区分原因，无从查起。
        /// <para>
        /// 设备连得上、状态也读得好时，这一行才让位给操作员配的那个副值。
        /// </para>
        /// </remarks>
        private string SubText(
            StationInfo st, LineInfo line,
            Dictionary<string, VariableItem> vars, Dictionary<string, DeviceInfo> devices, MesState state)
        {
            // 连不上时状态格已经写着 OFFLINE，这一行不必重复
            if (!IsOnline(st.RouteId, devices)) return SubValue(st, vars);

            if (!st.State.Bound) return "未绑定状态点位";

            VariableItem sv = Lookup(st.State.VariableId, vars);
            if (sv == null) return "状态点位的变量已删除";
            if (IsError(sv)) return "状态读取失败 " + sv.LastError;
            if (IsStale(sv)) return sv.IsPollingEnabled ? "状态已陈旧" : "状态点位未开轮询";

            StateMap map = st.StateMap ?? line.StateMap;
            if (Translate(sv.LastValue, map) == MesState.Unknown)
            {
                // 读到了，但三条映射都对不上。把那个值写出来——
                // 不写的话，映射填错和设备真停着长得一模一样
                return "状态值 " + sv.LastValue + " 不在映射中";
            }

            return state == MesState.Unknown ? "等待新状态采样" : SubValue(st, vars);
        }

        /// <summary>操作员配的那个副值。</summary>
        private static string SubValue(StationInfo st, Dictionary<string, VariableItem> vars)
        {
            VariableItem v = Lookup(st.SubValueVariableId, vars);
            return v == null ? "" : WithUnit(v, v.Unit);
        }

        /// <summary>
        /// 把读值和单位拼成一格文本。
        /// </summary>
        /// <remarks>
        /// 读失败时这一格是错误码，不是读数，单位一律不加——
        /// 拼出来的「OFFLINE MPa」既不是错误也不是读数，只会让人多看两眼才反应过来。
        /// <para>
        /// 陈旧的值一律不显示：一条绑在<b>没开轮询</b>的变量上的「班次产量」，
        /// 会把某一次手动读回来的数字当成当前产量一直挂着，而那个数永远不会再变，
        /// 界面上也看不出任何异样。
        /// </para>
        /// </remarks>
        private static string WithUnit(VariableItem v, string unit)
        {
            if (IsError(v)) return v.LastError;
            if (IsStale(v)) return Dash;

            string text = v.LastValue ?? "";
            return string.IsNullOrWhiteSpace(unit) ? text : text + " " + unit;
        }

        // ============================================================================
        // 可下发参数
        // ============================================================================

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
        private static MesParam BuildParam(
            LineParam p, LineInfo line, List<MesStation> stations, Dictionary<string, VariableItem> vars)
        {
            List<MesParamStation> rows = new List<MesParamStation>(line.Stations.Count);
            List<string> seen = new List<string>();

            for (int i = 0; i < line.Stations.Count && i < stations.Count; i++)
            {
                string varId = line.Stations[i].ParamVariableId(p.Id);
                bool bound = varId.Length > 0;
                VariableItem v = bound ? Lookup(varId, vars) : null;

                // 绑了、连得上、读到的还是新鲜值，才算数得出一个值。
                // 缺一就是一条短横，而短横<b>不参与</b>「各站一不一致」的判断——
                // 不知道不等于不一样，拿读不到的那几站去凑「不一致」，
                // 只会让这条线上永远挂着一个假警报
                bool known = v != null && stations[i].Online && !IsError(v) && !IsStale(v);
                string text = known ? Round(v.LastValue, p.Decimals) : Dash;

                // 比对用的是<b>统一格式化之后</b>的文本，见 LineParam.Decimals：
                // 甲站变量配 1 位小数、乙站配 2 位，同一个宽度会读成 340.0 和 340.00，
                // 直接比字符串就报一次根本不存在的不一致
                if (known) seen.Add(text);

                if (known && p.Unit.Length > 0) text += " " + p.Unit;

                rows.Add(new MesParamStation { Name = stations[i].Name, Bound = bound, ValueText = text });
            }

            bool mixed = seen.Distinct(StringComparer.Ordinal).Count() > 1;

            string summary = seen.Count == 0
                ? Dash
                : mixed
                    ? "不一致"
                    : (p.Unit.Length > 0 ? seen[0] + " " + p.Unit : seen[0]);

            return new MesParam
            {
                Id = p.Id,
                Name = p.Name,
                Unit = p.Unit,
                BoundCount = rows.Count(r => r.Bound),
                ValueText = summary,
                Mixed = mixed,
                Stations = rows,
            };
        }

        /// <summary>
        /// 把一个读回来的数按参数定的小数位重新格式化。
        /// </summary>
        /// <remarks>
        /// 认不出是数的原样退回——读失败时这一格是错误码而不是读数，
        /// 硬套 <c>F2</c> 会把「OFFLINE」变成一个看不懂的空串。
        /// </remarks>
        private static string Round(string text, int decimals)
        {
            if (decimals <= 0) return text ?? "";

            decimal d;
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                ? d.ToString("F" + Math.Max(0, Math.Min(6, decimals)), CultureInfo.InvariantCulture)
                : (text ?? "");
        }

        // ============================================================================
        // KPI 与离散设备
        // ============================================================================

        /// <summary>取四项 KPI 与停机时长。</summary>
        private static MesKpi BuildKpi(LineInfo line, Dictionary<string, VariableItem> vars, (string Stopped, string Unobserved) duration) =>
            new MesKpi
            {
                OutputText = Kpi(line.Output, vars),
                TargetText = Kpi(line.Target, vars),
                YieldText = Kpi(line.Yield, vars),
                CycleText = Kpi(line.Cycle, vars),
                DowntimeText = duration.Stopped,
                UnobservedText = duration.Unobserved,
            };

        /// <summary>本次运行中断内按有效状态与缺失数据分别计时。</summary>
        private (string Stopped, string Unobserved) Downtime(string lineId, MesState state)
        {
            lock (_lock)
            {
                DowntimeTracker t;
                if (!_track.TryGetValue(lineId, out t))
                {
                    t = new DowntimeTracker();
                    _track[lineId] = t;
                }

                return t.Tick(state, DateTime.Now);
            }
        }

        /// <summary>一项 KPI 的显示文本。</summary>
        /// <remarks>
        /// 没绑点位也没填常量时给一条短横，不给 0——0 会被读成
        /// 「这条线今天一件没做」，而真相是这一项根本没配。
        /// </remarks>
        private static string Kpi(KpiItem k, Dictionary<string, VariableItem> vars)
        {
            if (k.VariableId.Length > 0)
            {
                VariableItem v = Lookup(k.VariableId, vars);
                if (v == null) return Dash;

                // KPI 的单位配在 KPI 上而不是变量上：同一个计数点位
                // 在这条线上叫「件」，在别处可能是「箱」
                return WithUnit(v, k.Unit);
            }

            if (k.Constant.Length == 0) return Dash;

            return k.Unit.Length > 0 ? k.Constant + " " + k.Unit : k.Constant;
        }

        /// <summary>把一台离散设备算成一张只读卡片。</summary>
        private static MesSoloDevice BuildSolo(
            SoloDeviceInfo d, Dictionary<string, VariableItem> vars, Dictionary<string, DeviceInfo> devices)
        {
            DeviceInfo dev = DeviceOf(d.RouteId, devices);

            List<VariableItem> picked = d.FieldVariableIds
                .Select(id => Lookup(id, vars))
                .Where(v => v != null)
                .ToList();

            // 只要有一格读不上来，整张卡就算陈旧：卡片是拿来扫一眼的，
            // 四个数里混着一个过期的而不标出来，比全部过期更容易误判
            bool stale = dev == null
                || !dev.IsConnected
                || picked.Count == 0
                || picked.Any(v => IsError(v) || IsStale(v));

            return new MesSoloDevice
            {
                Id = d.RouteId,
                Name = dev != null ? dev.Name : d.RouteId,
                Meta = dev == null ? "设备已删除" : dev.Protocol + " · " + dev.Endpoint,
                PollText = PollText(picked),
                Stale = stale,

                // 单位与值分两格给界面：卡片上单位是小一号的灰字，拼在一起就没法分开排版。
                // 读失败时不给单位，理由同 WithUnit
                Values = picked.Select(v => new MesValue
                {
                    Label = v.Name,
                    Text = IsError(v) ? v.LastError : (v.LastValue ?? ""),
                    Unit = IsError(v) ? "" : v.Unit,
                }).ToList(),
            };
        }

        // ============================================================================
        // 报警
        // ============================================================================

        /// <summary>新鲜读数触发或解除报警。失去有效观测时，保留活动报警和确认状态。</summary>
        private void CollectAlarms(
            List<AlarmRule> rules,
            Dictionary<string, VariableItem> vars,
            Dictionary<string, DeviceInfo> devices,
            string lineId,
            string lineName,
            int stationIndex,
            string stationName,
            DeviceInfo dev,
            List<MesAlarm> into,
            List<string> relatedIds = null)
        {
            foreach (AlarmRule r in rules)
            {
                VariableItem v = Lookup(r.VariableId, vars);
                bool online = !string.IsNullOrEmpty(v?.DeviceId) ? IsOnline(v.DeviceId, devices) : dev?.IsConnected == true;
                string observation = v is null ? "点位缺失，恢复待确认"
                    : !online ? "通信中断，恢复待确认"
                    : IsError(v) || IsStale(v) || !IsFreshGood(v) ? "采集无效，恢复待确认" : "";
                bool? hit = observation.Length == 0
                    ? AlarmOpInfo.Evaluate(r.Op, r.Operand, v.LastValue) : null;
                if (hit is null && observation.Length == 0) observation = "值不可判定，恢复待确认";

                ActiveAlarm state;
                lock (_lock)
                {
                    _active.TryGetValue(r.Id, out var existing);
                    if (existing is null)
                    {
                        if (hit != true) continue;
                        state = new ActiveAlarm { RaisedAt = DateTime.Now, Trigger = v };
                        _active[r.Id] = state;
                    }
                    else
                    {
                        state = existing;
                        if (hit is null)
                            state.WaitThrough = v?.LastGoodAt ?? state.Trigger.LastGoodAt ?? DateTime.MinValue;
                        else if (v!.LastGoodAt <= state.WaitThrough)
                            observation = "等待新采样，恢复待确认";
                        else if (hit == false)
                        {
                            _active.Remove(r.Id);
                            Log(r, state, lineName, stationName, "条件不再成立");
                            continue;
                        }
                        else
                        {
                            state.Trigger = v!;
                            state.WaitThrough = null;
                        }
                    }
                }
                v ??= state.Trigger;
                TimeSpan dur = DateTime.Now - state.RaisedAt;

                into.Add(new MesAlarm
                {
                    Id = r.Id,
                    Title = r.Title.Length > 0
                        ? r.Title
                        : stationName + " " + AlarmOpInfo.Text(r.Op, r.Operand),
                    Severity = r.Critical ? MesSeverity.Critical : MesSeverity.Warning,
                    LineId = lineId,
                    LineName = lineName,
                    StationIndex = stationIndex,
                    StationName = stationName,
                    RaisedAt = state.RaisedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    DurationText = Duration(dur),
                    Code = r.Code,
                    Description = r.Advice.Length > 0
                        ? r.Advice
                        : "配置里没有填写描述。到「产线配置」补上，现场排查时会用得上。",
                    Facts = Facts(r, v, lineName, stationName, dev, dur),
                    Related = Related(relatedIds, vars, v, observation.Length == 0),
                    Advice = AdviceSteps(r.Advice),
                    Timeline = new List<MesTimelineItem>
                    {
                        new MesTimelineItem
                        {
                            Time = state.RaisedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                            Text = "条件成立 · " + v.Name + " " + AlarmOpInfo.Text(r.Op, r.Operand),
                        },
                    },
                    Observation = observation,
                    Acked = state.Acked,
                });
            }
        }

        /// <summary>详情弹窗上方那六个事实格。</summary>
        private static List<MesValue> Facts(
            AlarmRule r, VariableItem v, string lineName, string stationName, DeviceInfo dev, TimeSpan dur) =>
            new List<MesValue>
            {
                new MesValue { Label = "设备名称", Text = stationName },
                new MesValue { Label = "协议", Text = dev != null ? dev.Protocol : Dash },
                new MesValue { Label = "连接", Text = dev != null ? dev.Endpoint : Dash },
                new MesValue { Label = "所属产线", Text = lineName },
                new MesValue { Label = "触发条件", Text = v.Name + " " + AlarmOpInfo.Text(r.Op, r.Operand) },
                new MesValue { Label = "持续时间", Text = Duration(dur) },
            };

        /// <summary>
        /// 详情弹窗里的「关联实时数据」表。
        /// </summary>
        /// <remarks>
        /// 触发这条报警的那个变量始终排第一并标红，哪怕它不在关联清单里——
        /// 打开详情第一眼要看的就是「到底是哪个值不对」。
        /// </remarks>
        private static List<MesRelatedValue> Related(
            List<string> ids, Dictionary<string, VariableItem> vars, VariableItem trigger, bool observed)
        {
            List<MesRelatedValue> rows = new List<MesRelatedValue>
            {
                new MesRelatedValue
                {
                    Name = trigger.Name,
                    Address = trigger.Address,
                    Value = observed ? trigger.LastValue ?? "" : Dash,
                    Unit = observed ? trigger.Unit : "",
                    Abnormal = observed,
                },
            };

            foreach (string id in ids ?? new List<string>())
            {
                if (string.Equals(id, trigger.Id, StringComparison.Ordinal)) continue;

                VariableItem v = Lookup(id, vars);
                if (v == null) continue;

                rows.Add(new MesRelatedValue
                {
                    Name = v.Name,
                    Address = v.Address,
                    Value = v.LastValue ?? "",
                    Unit = v.Unit,
                });
            }

            return rows;
        }

        /// <summary>把处理建议拆成分步的列表。</summary>
        /// <remarks>
        /// 配置里是一个输入框，现场习惯用换行或分号分步写。拆开之后弹窗里是
        /// 带序号的清单，照着做一条划一条；不拆就是一坨连在一起的长句。
        /// </remarks>
        private static List<string> AdviceSteps(string text)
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

        // ============================================================================
        // 小工具
        // ============================================================================

        /// <summary>按 Id 找变量；Id 为空或已删除时返回 null。</summary>
        private static VariableItem Lookup(string id, Dictionary<string, VariableItem> vars)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;

            VariableItem v;
            return vars.TryGetValue(id, out v) ? v : null;
        }

        /// <summary>这条变量最近一次读取失败了吗。</summary>
        private static bool IsError(VariableItem v) => !string.IsNullOrWhiteSpace(v.LastError);

        /// <summary>这台设备此刻连得上吗。设备已从列表里删掉时算连不上。</summary>
        private static bool IsOnline(string routeId, Dictionary<string, DeviceInfo> devices)
        {
            DeviceInfo d = DeviceOf(routeId, devices);
            return d != null && d.IsConnected;
        }

        /// <summary>按路由 Id 取设备；不存在返回 null。</summary>
        private static DeviceInfo DeviceOf(string routeId, Dictionary<string, DeviceInfo> devices)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return null;

            DeviceInfo d;
            return devices.TryGetValue(routeId, out d) ? d : null;
        }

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
        /// 一直显示成正在运行。
        /// </para>
        /// 从没读过同样算陈旧——值还停在初值，那不是状态。
        /// </remarks>
        private static bool IsStale(VariableItem v)
        {
            if (!v.IsPollingEnabled) return true;
            if (v.LastReadAt == null) return true;

            // 下限保证快点位不会因为一两次抖动就判离线，
            // 倍数保证慢点位不会在自己的周期里被判死
            double limit = Math.Max(StaleFloorSeconds, v.ScanRateMs / 1000.0 * StaleScanCycles);

            return (DateTime.Now - v.LastReadAt.Value).TotalSeconds > limit;
        }

        /// <summary>本页用到的全部点位：整线、工站、报警判据、卡片副值与离散设备字段。</summary>
        /// <remarks>整页的采集周期与数据新鲜度都按这一份算，两处口径一致。</remarks>
        private static List<VariableItem> UsedVariables(Dictionary<string, VariableItem> vars, IReadOnlyList<LineInfo> lines)
        {
            HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);

            foreach (LineInfo l in lines)
            {
                Add(used, l.State.VariableId);
                foreach (AlarmRule r in l.Alarms) Add(used, r.VariableId);

                foreach (StationInfo s in l.Stations)
                {
                    Add(used, s.State.VariableId);
                    Add(used, s.SubValueVariableId);
                    foreach (AlarmRule r in s.Alarms) Add(used, r.VariableId);
                }

                foreach (SoloDeviceInfo d in l.Solo)
                {
                    foreach (string id in d.FieldVariableIds) Add(used, id);
                }
            }

            return used
                .Select(id => Lookup(id, vars))
                .Where(v => v != null)
                .ToList();
        }

        /// <summary>把一个变量 Id 收进集合；空串忽略。</summary>
        private static void Add(HashSet<string> set, string id)
        {
            if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
        }

        /// <summary>一组变量的采集周期文案：取最快的那个。</summary>
        private static string PollText(List<VariableItem> vars)
        {
            List<VariableItem> polling = vars.Where(v => v.IsPollingEnabled).ToList();
            if (polling.Count == 0) return "未轮询";

            int ms = polling.Min(v => v.ScanRateMs);
            return ms >= 1000
                ? (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s"
                : ms + " ms";
        }

        /// <summary>把时长格式化成 <c>00:08:25</c>。</summary>
        private static string Duration(TimeSpan t) =>
            t < TimeSpan.Zero ? "00:00:00" : t.ToString(@"hh\:mm\:ss");
    }
}
