#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/LineConfigStore.cs
// 层级: UI 层 — WPF 服务实现
// 作用: 产线编排的磁盘持久化，是 MES 监控页与产线配置页共同的事实来源。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Lines/WebLineStore.cs。
//   两端各存各的（本端 config\lines.json，Web 端 config\web-lines.json）。
//
// 为什么产线配置必须落在上位机：
//   Hosting.App 只是无状态的通讯引擎，它认识路由，不认识「产线」「工站」
//   「这个点位代表运行状态」。这些是业务编排，宿主重启不该、也无从恢复它们。
//
// 与 DeviceConfigStore 的分工：
//   那一个存「有哪些设备、怎么连」，这一个存「这些设备怎么组成一条线」。
//   产线里<b>只存 RouteId</b>，设备名和连接信息一概不存副本——
//   存了的话设备改名后产线里还是旧名字，而且没有任何提示。
//
// 线程安全：所有公开方法内部加锁，与 DeviceConfigStore 一致。
//
// 写时复制：
//   存储里已发布的产线对象一经发布就不再修改——要改，就换上一份新的。
//   MES 监控（界面线程的定时器）与下发的保持循环（后台线程）读的都是这一份：
//   此前产线配置页直接改它，没保存的点位在 MES 页按「启动」时就已经在用，
//   后台循环遍历工站列表的同时界面线程在增删，会抛「集合已修改」。
//   配置页经 BeginEdit 拿一份草稿去改，见 LineEditSession。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>
    /// 产线编排的磁盘持久化。线程安全。
    /// </summary>
    public sealed class LineConfigStore
    {
        // ============================================================================
        // 常量与字段
        // ============================================================================

        /// <summary>
        /// 配置文件完整路径。默认是本端独立目录下的 lines.json，见 <see cref="WpfPaths"/>。
        /// </summary>
        /// <remarks>
        /// 做成实例字段而不是静态常量，是为了能在测试里指向临时文件。
        /// 写死成静态的话，几个用例会同时读写同一份真实配置，彼此打架，
        /// 还会把开发机上真配好的产线冲掉。
        /// </remarks>
        private readonly string _filePath;

        /// <summary>保护 <see cref="_lines"/> 与落盘的互斥锁。</summary>
        private readonly object _lock = new object();

        /// <summary>
        /// 内存中的产线列表，<b>顺序即界面顺序</b>。
        /// </summary>
        /// <remarks>
        /// 用 List 而不是按 Id 索引的字典：产线数量是个位数，而顺序本身有意义
        /// （左栏从上到下就是这个顺序），字典还得另存一份顺序。
        /// </remarks>
        private readonly List<LineInfo> _lines = new List<LineInfo>();

        /// <summary>可选日志记录器。</summary>
        private readonly IAppLogger _log;

        // ============================================================================
        // 事件
        // ============================================================================

        /// <summary>
        /// 产线配置有变（增删改、重新载入）。
        /// </summary>
        /// <remarks>
        /// MES 监控页据此重建工艺流。<b>订阅方必须自己切回 UI 线程</b>——
        /// 本类不碰 Dispatcher，它不该知道有没有界面。
        /// </remarks>
        public event Action Changed;

        // ============================================================================
        // 构造
        // ============================================================================

        /// <summary>构造并立即从磁盘载入既有配置。</summary>
        /// <param name="log">可选日志记录器。</param>
        /// <param name="filePath">配置文件路径；留空用默认位置。仅测试会传。</param>
        public LineConfigStore(IAppLogger log = null, string filePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath) ? WpfPaths.LinesFile : filePath;
            _log = log;
            // 启动即载入，保证监控页构造时产线列表已有内容
            LoadFromDisk();
        }

        // ============================================================================
        // 查询
        // ============================================================================

        /// <summary>返回全部已保存的产线。</summary>
        /// <returns>
        /// 已发布的对象本身（不拷贝，MES 页每秒要取好几次）。<b>只读</b>：
        /// 要改请走 <see cref="BeginEdit"/> 或 <see cref="UpdateLine"/>。
        /// </returns>
        public IReadOnlyList<LineInfo> GetAll()
        {
            lock (_lock)
            {
                return new List<LineInfo>(_lines);
            }
        }

        /// <summary>按 Id 取一条已保存的产线（只读）；不存在返回 null。</summary>
        /// <param name="id">产线 Id。</param>
        public LineInfo Get(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;

            lock (_lock)
            {
                foreach (LineInfo line in _lines)
                {
                    if (string.Equals(line.Id, id, StringComparison.Ordinal)) return line;
                }
                return null;
            }
        }

        // ============================================================================
        // 增删改
        // ============================================================================

        /// <summary>开一个编辑会话：全部产线的深拷贝。</summary>
        public LineEditSession BeginEdit()
        {
            lock (_lock)
            {
                return new LineEditSession(this, _lines);
            }
        }

        /// <summary>
        /// 提交编辑会话里改过的产线。
        /// </summary>
        /// <param name="changed">改过的草稿，以及它开始编辑时的原样。</param>
        /// <remarks>
        /// 存储里那份若已不是「原样」，说明编辑期间被别处保存过（例如 MES 页改了离散设备）：
        /// 不覆盖，报冲突。静默覆盖的话，另一处刚保存的改动就这么没了。
        /// </remarks>
        internal LineCommitResult Commit(IReadOnlyList<(LineInfo Draft, string Baseline)> changed)
        {
            List<string> saved = new List<string>(), conflicted = new List<string>(), gone = new List<string>();

            lock (_lock)
            {
                foreach ((LineInfo draft, string baseline) in changed)
                {
                    int i = _lines.FindIndex(l => string.Equals(l.Id, draft.Id, StringComparison.Ordinal));
                    if (i < 0) { gone.Add(draft.Id); continue; }
                    if (Json(_lines[i]) != baseline) { conflicted.Add(draft.Id); continue; }

                    // 存一份新的拷贝：草稿还在配置页手里，继续改它不能改到已发布的这份
                    _lines[i] = Copy(draft);
                    saved.Add(draft.Id);
                }

                if (saved.Count > 0) FlushToDisk();
            }

            if (saved.Count > 0) Raise();
            return new LineCommitResult(saved, conflicted, gone);
        }

        /// <summary>
        /// 原子地改一条产线并落盘：拷一份、改拷贝、换上去。
        /// </summary>
        /// <param name="id">产线 Id。</param>
        /// <param name="edit">对拷贝做的修改。</param>
        /// <returns>产线存在并已保存为 true。</returns>
        public bool UpdateLine(string id, Action<LineInfo> edit)
        {
            if (edit == null) throw new ArgumentNullException(nameof(edit));

            lock (_lock)
            {
                int i = _lines.FindIndex(l => string.Equals(l.Id, id, StringComparison.Ordinal));
                if (i < 0) return false;

                LineInfo copy = Copy(_lines[i]);
                edit(copy);
                _lines[i] = copy;
                FlushToDisk();
            }

            Raise();
            return true;
        }

        /// <summary>
        /// 把一台设备设为某条线的离散设备（已在就更新显示字段）并落盘。
        /// </summary>
        /// <param name="lineId">产线 Id。</param>
        /// <param name="routeId">设备路由 Id。</param>
        /// <param name="fieldVariableIds">卡片上显示的变量 Id，按格位顺序；空的不存。</param>
        /// <returns>产线存在并已保存为 true。</returns>
        public bool UpsertSolo(string lineId, string routeId, IEnumerable<string> fieldVariableIds)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return false;

            List<string> fields = (fieldVariableIds ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrEmpty(x)).ToList();

            return UpdateLine(lineId, line =>
            {
                SoloDeviceInfo existing = line.Solo.FirstOrDefault(
                    s => string.Equals(s.RouteId, routeId, StringComparison.OrdinalIgnoreCase));

                if (existing != null) existing.FieldVariableIds = fields;
                else line.Solo.Add(new SoloDeviceInfo { RouteId = routeId, FieldVariableIds = fields });
            });
        }

        /// <summary>把一台设备移出某条线的离散设备并落盘。不动设备本身。</summary>
        public bool RemoveSolo(string lineId, string routeId) =>
            UpdateLine(lineId, line => line.Solo.RemoveAll(
                s => string.Equals(s.RouteId, routeId, StringComparison.OrdinalIgnoreCase)));

        /// <summary>新建一条产线并落盘。</summary>
        /// <param name="name">产线名；留空时按序号给一个。</param>
        /// <returns>新产线的<b>拷贝</b>：改它不影响存储，要改用 <see cref="UpdateLine"/> 或编辑会话。</returns>
        public LineInfo Add(string name)
        {
            LineInfo line;

            lock (_lock)
            {
                line = new LineInfo
                {
                    Name = string.IsNullOrWhiteSpace(name)
                        ? "产线 " + (_lines.Count + 1)
                        : name.Trim()
                };

                _lines.Add(line);
                FlushToDisk();
            }

            Raise();
            return Copy(line);
        }

        /// <summary>
        /// 按给定内容复制出一条新产线（含全部工站与点位）并落盘。
        /// </summary>
        /// <param name="source">复制的来源（通常是配置页草稿眼前的样子）。</param>
        /// <returns>副本的拷贝。</returns>
        /// <remarks>
        /// 现场常见「两条一模一样的线」，逐站重配一遍既慢又容易漏一个点位。
        /// 副本里<b>所有 Id 都要换新</b>：产线 Id、报警规则 Id、参数 Id——
        /// 沿用旧 Id 的话，两条线会在按 Id 定位时互相串。
        /// 工站上的参数绑定要跟着换成新参数 Id，否则副本的参数一个都绑不上。
        /// </remarks>
        public LineInfo AddCopyOf(LineInfo source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            LineInfo copy = CloneLine(source);
            copy.Name = source.Name + " 副本";

            lock (_lock)
            {
                _lines.Add(copy);
                FlushToDisk();
            }

            Raise();
            return Copy(copy);
        }

        /// <summary>删除一条产线并落盘。不存在时什么也不做。</summary>
        /// <param name="id">产线 Id。</param>
        public void Remove(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;

            bool removed = false;

            lock (_lock)
            {
                for (int i = 0; i < _lines.Count; i++)
                {
                    if (!string.Equals(_lines[i].Id, id, StringComparison.Ordinal)) continue;

                    _lines.RemoveAt(i);
                    removed = true;
                    break;
                }

                if (removed) FlushToDisk();
            }

            if (removed) Raise();
        }

        /// <summary>从磁盘重新载入，替换已发布的全部产线。</summary>
        /// <remarks>配置页的「重新载入」用它：先让存储回到磁盘上的样子，再开一个新的编辑会话。</remarks>
        /// <returns>读成功（含文件还不存在）为 true；磁盘上的文件读不出来时为 false，此时内存保持原样。</returns>
        public bool Reload()
        {
            bool ok;
            lock (_lock)
            {
                ok = LoadFromDisk();
            }

            Raise();
            return ok;
        }

        // ============================================================================
        // 磁盘 I/O
        // ============================================================================

        /// <summary>从磁盘载入，成功时替换内存里的产线；不抛异常。</summary>
        /// <returns>读成功（含文件还不存在）为 true；读坏了为 false。</returns>
        /// <remarks>
        /// 落盘细节在 <see cref="JsonFileStore"/> 里，与设备配置同一份实现：
        /// 先写临时文件再替换，掉电不会留下半截 JSON。
        /// <para>
        /// 读坏了就<b>不动内存</b>：此前是先清空再读，现场手改 lines.json 写错一处、
        /// 点「重新载入」，内存里的产线就没了。启动时内存本来就是空的，行为不变。
        /// </para>
        /// <para>
        /// 调用方要么在构造里（还没有别的线程），要么已持有 <see cref="_lock"/>。
        /// </para>
        /// </remarks>
        private bool LoadFromDisk()
        {
            List<LineInfo> loaded = JsonFileStore.Load<LineInfo>(_filePath, out string error);

            if (error != null)
            {
                // 配置损坏不应阻止程序启动。但产线编排是现场一站一站配出来的，
                // 空配置的下一次保存会把它整个盖掉——先把原文件挪去存档，见 ConfigQuarantine
                // 挪文件单独先做，不能写进 _log?.Error(…) 的参数里：没有日志器时 ?. 会连参数一起跳过
                string kept = ConfigQuarantine.MoveAside(_filePath);
                _log?.Error("Line", "载入产线配置失败，保留当前内存中的配置: " + error + kept);
                return false;
            }

            _lines.Clear();
            foreach (LineInfo line in loaded)
            {
                if (line == null) continue;

                // 缺 Id 的条目<b>补一个</b>，不丢掉。
                //
                // 一条线是现场一个工站一个点位配出来的，配一条要十几分钟；
                // 因为少个 Id 就把它整条扔了，人会以为配置丢了，而日志里只有一行。
                // 手工编辑过配置文件、或从别处拷了一段过来，都可能少这个字段。
                //
                // 注意 Id 有默认初始化值，JSON 里<b>没有</b>这个字段时反序列化后
                // 已经是个新 Guid，走不到这里；这里兜的是显式写成空串的那种。
                if (string.IsNullOrWhiteSpace(line.Id))
                {
                    line.Id = Guid.NewGuid().ToString("N").Substring(0, 8);
                    _log?.Warn("Line", "产线「" + (line.Name ?? "") + "」缺少 Id，已补为 " + line.Id);
                }

                // 老配置里没有的集合字段反序列化后是 null，这里一次性补齐，
                // 免得界面和计算处处判空——漏判一处就是一次 NullReference
                Normalize(line);
                _lines.Add(line);
            }

            _log?.Info("Line", string.Format("已载入 {0} 条产线配置", _lines.Count));
            return true;
        }

        /// <summary>写回磁盘。调用方必须已持有 <see cref="_lock"/>。</summary>
        private void FlushToDisk()
        {
            if (!JsonFileStore.Save(_filePath, _lines, out string error))
                // 落盘失败只影响下次启动的恢复能力，不中断当前操作
                _log?.Error("Line", "保存产线配置失败: " + error);
        }

        // ============================================================================
        // 内部工具
        // ============================================================================

        /// <summary>一条产线的内容文本：比较「改没改」与深拷贝共用同一套序列化。</summary>
        internal static string Json(LineInfo line) => System.Text.Json.JsonSerializer.Serialize(line);

        /// <summary>经 json 往返做深拷贝，Id 不变。</summary>
        internal static LineInfo Copy(LineInfo src)
        {
            LineInfo copy = System.Text.Json.JsonSerializer.Deserialize<LineInfo>(Json(src)) ?? new LineInfo();
            Normalize(copy);
            return copy;
        }

        /// <summary>把反序列化后可能为 null 的字段补成空对象/空列表。</summary>
        private static void Normalize(LineInfo line)
        {
            line.State ??= new PointRef();
            line.StateMap ??= new StateMap();
            line.Alarms ??= new List<AlarmRule>();
            line.Params ??= new List<LineParam>();
            line.Stations ??= new List<StationInfo>();
            line.Solo ??= new List<SoloDeviceInfo>();
            line.Output ??= new KpiItem { Unit = "pcs" };
            line.Target ??= new KpiItem();
            line.Yield ??= new KpiItem { Unit = "%" };
            line.Cycle ??= new KpiItem { Unit = "s" };

            foreach (StationInfo st in line.Stations)
            {
                if (st == null) continue;

                st.State ??= new PointRef();
                st.Start ??= new PointRef();
                st.Stop ??= new PointRef();
                st.Reset ??= new PointRef();
                st.Alarms ??= new List<AlarmRule>();
                st.RelatedVariableIds ??= new List<string>();
                st.Params ??= new List<ParamBind>();
            }

            foreach (SoloDeviceInfo solo in line.Solo)
            {
                if (solo != null) solo.FieldVariableIds ??= new List<string>();
            }
        }

        /// <summary>深拷贝一条产线，所有 Id 换新。</summary>
        private static LineInfo CloneLine(LineInfo src)
        {
            LineInfo copy = new LineInfo
            {
                ControllerRouteId = src.ControllerRouteId,
                State = ClonePoint(src.State),
                StateMap = src.StateMap != null ? src.StateMap.Clone() : new StateMap(),
                Output = CloneKpi(src.Output),
                Target = CloneKpi(src.Target),
                Yield = CloneKpi(src.Yield),
                Cycle = CloneKpi(src.Cycle)
            };

            foreach (AlarmRule r in src.Alarms) copy.Alarms.Add(CloneAlarm(r));

            // 参数 Id 换新，同时记下「旧 Id → 新 Id」，
            // 下面工站的绑定要照着改，否则副本的参数一个都绑不上
            Dictionary<string, string> paramIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (LineParam p in src.Params)
            {
                LineParam np = new LineParam { Name = p.Name, Unit = p.Unit, Decimals = p.Decimals };
                paramIdMap[p.Id] = np.Id;
                copy.Params.Add(np);
            }

            foreach (StationInfo st in src.Stations)
            {
                StationInfo ns = new StationInfo
                {
                    RouteId = st.RouteId,
                    State = ClonePoint(st.State),
                    Start = ClonePoint(st.Start),
                    Stop = ClonePoint(st.Stop),
                    Reset = ClonePoint(st.Reset),
                    StateMap = st.StateMap?.Clone(),
                    SubValueVariableId = st.SubValueVariableId,
                    RelatedVariableIds = new List<string>(st.RelatedVariableIds)
                };

                foreach (AlarmRule r in st.Alarms) ns.Alarms.Add(CloneAlarm(r));

                foreach (ParamBind b in st.Params)
                {
                    // 指向已不存在的参数的绑定顺手丢掉，不带进副本
                    if (paramIdMap.TryGetValue(b.ParamId, out string newId))
                        ns.Params.Add(new ParamBind { ParamId = newId, VariableId = b.VariableId });
                }

                copy.Stations.Add(ns);
            }

            foreach (SoloDeviceInfo solo in src.Solo)
            {
                copy.Solo.Add(new SoloDeviceInfo
                {
                    RouteId = solo.RouteId,
                    FieldVariableIds = new List<string>(solo.FieldVariableIds)
                });
            }

            return copy;
        }

        /// <summary>复制一个点位。</summary>
        private static PointRef ClonePoint(PointRef p) =>
            p == null
                ? new PointRef()
                : new PointRef { VariableId = p.VariableId, WriteValue = p.WriteValue, PulseMs = p.PulseMs };

        /// <summary>复制一个 KPI 取值口。</summary>
        private static KpiItem CloneKpi(KpiItem k) =>
            k == null
                ? new KpiItem()
                : new KpiItem { VariableId = k.VariableId, Constant = k.Constant, Unit = k.Unit };

        /// <summary>复制一条报警规则，Id 换新。</summary>
        private static AlarmRule CloneAlarm(AlarmRule r) =>
            new AlarmRule
            {
                VariableId = r.VariableId,
                Op = r.Op,
                Operand = r.Operand,
                Title = r.Title,
                Code = r.Code,
                Critical = r.Critical,
                Advice = r.Advice
            };

        /// <summary>通知订阅方。订阅方的异常不许掀翻存储。</summary>
        private void Raise()
        {
            try { Changed?.Invoke(); } catch { /* 订阅方自己的问题，不连累存储 */ }
        }
    }
}
