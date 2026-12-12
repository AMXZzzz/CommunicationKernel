// -----------------------------------------------------------------------------
// 文件: MesDataSourceTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住「此刻这条线什么样」是怎么算出来的。
//
// 为什么值得测:
//   这些判定<b>错了都不会抛异常</b>，只会在界面上显示成另一种状态，
//   而操作员会照着它去现场。Web 端在这几条上各踩过一次：
//     · 固定 10 秒判陈旧，把 20 秒一读的慢点位判得来回跳 RUN/OFFLINE，
//       现场看到的是一台时好时坏的设备，实际什么事都没有；
//     · 「读不出状态」一律给 OFFLINE，于是设备卡写着在线、工站显示离线，
//       人跑去查一条根本没毛病的网线；
//     · 参数回显把「读不到」也算进「各站不一致」，一条线上永远挂着假警报。
//
//   这里用假的变量表与设备表，把每条规则单独摆出来。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.Services.Mes;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class MesDataSourceTests
{
    // =========================================================================
    // 假的依赖
    // =========================================================================

    /// <summary>只读的变量表，够 MesDataSource 用。</summary>
    private sealed class FakeVariables : IVariableService
    {
        private readonly List<VariableItem> _items = new();

        public event Action VariablesChanged { add { } remove { } }

        public IReadOnlyList<VariableItem> Variables => _items;

        public void Seed(VariableItem v) => _items.Add(v);

        public void Add(VariableItem item) => _items.Add(item);
        public void Update(VariableItem item) { }
        public void Remove(string id) { }

        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct) =>
            throw new NotSupportedException("本测试不写设备");
    }

    /// <summary>只读的设备表。</summary>
    private sealed class FakeDevices : IDeviceService
    {
        private readonly List<DeviceListItem> _items = new();

        public event Action<string> OperationFailed { add { } remove { } }
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved { add { } remove { } }
        public event Action<DeviceStatusUpdate> DeviceStatusChanged { add { } remove { } }

        public void Seed(string routeId, string name, bool connected) =>
            _items.Add(new DeviceListItem
            {
                Device = new DeviceInfo
                {
                    Id = routeId,
                    Name = name,
                    Protocol = "panasonic-mewtocol",
                    TransportKind = "Tcp",
                    Ip = "127.0.0.1",
                    Port = 9094,
                    IsConnected = connected,
                },
                PresentOnHost = connected,
            });

        public IReadOnlyList<DeviceListItem> Snapshot() => _items;

        public void Load() { }
        public void Add(DeviceInfo info) { }
        public void Update(DeviceInfo info) { }
        public void Remove(string id) { }
        public Task ConnectAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public void Disconnect(string id) { }
    }

    /// <summary>一条新鲜的、开着轮询的变量。</summary>
    private static VariableItem Fresh(string id, string value, int scanMs = 200) => new VariableItem
    {
        Id = id,
        Name = id,
        Address = "DT400",
        Unit = "",
        Access = VariableAccess.ReadWrite,
        IsPollingEnabled = true,
        ScanRateMs = scanMs,
        LastValue = value,
        LastError = "",
        LastReadAt = DateTime.Now,
        LastGoodAt = DateTime.Now,
    };

    /// <summary>临时的产线配置文件，用完即删。</summary>
    private static string TempFile() =>
        System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "ck-mes-" + Guid.NewGuid().ToString("N") + ".json");

    /// <summary>搭一条只有一个工站的线，状态点位指向 <paramref name="stateVarId"/>。</summary>
    private static LineInfo OneStation(LineConfigStore store, string stateVarId)
    {
        LineEditSession edit = store.BeginEdit();
        LineInfo line = edit.AddLine("SMT");
        line.Stations.Add(new StationInfo
        {
            RouteId = "r1",
            State = { VariableId = stateVarId },
        });
        edit.Save();
        return line;
    }

    // =========================================================================
    // 工站状态
    // =========================================================================

    [TestMethod]
    public void 重连后必须取得新状态采样才确认停机()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            OneStation(lines, "state");
            FakeVariables vars = new();
            VariableItem v = Fresh("state", "0");
            vars.Seed(v);
            FakeDevices devs = new();
            devs.Seed("r1", "工站", true);
            var src = new MesDataSource(lines, vars, devs);
            Assert.AreEqual(MesState.Stop, src.Snapshot().Lines.Single().State);
            devs.Snapshot().Single().Device.IsConnected = false;
            Assert.AreEqual(MesState.Offline, src.Snapshot().Lines.Single().State);
            devs.Snapshot().Single().Device.IsConnected = true;
            Assert.AreEqual(MesState.Unknown, src.Snapshot().Lines.Single().State);
            v.LastReadAt = v.LastGoodAt = DateTime.Now.AddMilliseconds(1);
            Assert.AreEqual(MesState.Stop, src.Snapshot().Lines.Single().State);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>连不上就是离线，此时状态点位上的值是过期的，不能拿去判 RUN。</summary>
    [TestMethod]
    public void OfflineRoute_IsOffline()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("v-state", "1"));
            devs.Seed("r1", "测试PLC", connected: false);
            OneStation(lines, "v-state");

            MesStation st = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0];

            Assert.AreEqual(MesState.Offline, st.State);
            Assert.IsFalse(st.Online);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 连得上但状态不确定时，显示状态未知。
    /// </summary>
    /// <remarks>
    /// 显示成离线的话，设备卡写着在线、工站写着离线，两个指标在说同一台设备，
    /// 而操作员只会读成「它掉线了」，然后去查一条根本没毛病的网线。
    /// 原因不吞掉，写在状态下面那行。
    /// </remarks>
    [TestMethod]
    public void OnlineButUnknownState_ShowsTheReason()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "");   // 没绑状态点位

            MesStation st = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0];

            Assert.AreEqual(MesState.Unknown, st.State);
            Assert.IsTrue(st.Online, "连得上却被算成不在线");
            Assert.AreEqual("未绑定状态点位", st.SubText);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>状态值按映射翻成运行。</summary>
    [TestMethod]
    public void MappedValue_BecomesRun()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("v-state", "1"));
            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "v-state");   // 默认映射 RUN=1

            Assert.AreEqual(MesState.Run, new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0].State);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 未映射的状态值显示为未知，并给出原值。
    /// </summary>
    /// <remarks>
    /// 不写出来的话，「映射填错」和「设备真停着」长得一模一样。
    /// 也不能给 RUN——那才是真正危险的猜测。
    /// </remarks>
    [TestMethod]
    public void UnmappedValue_IsUnknownAndShowsTheValue()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("v-state", "77"));
            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "v-state");

            MesStation st = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0];

            Assert.AreEqual(MesState.Unknown, st.State);
            StringAssert.Contains(st.SubText, "77");
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>没开轮询的点位一律算陈旧：那个值只可能来自某次手动读取，之后再不会更新。</summary>
    [TestMethod]
    public void NotPolling_IsStale_AndSaysSo()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-state", "1");
            v.IsPollingEnabled = false;
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "v-state");

            MesStation st = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0];

            Assert.AreEqual(MesState.Unknown, st.State, "没开轮询却按读到的值判成运行");
            Assert.AreEqual("状态点位未开轮询", st.SubText);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 陈旧判据跟着点位自己的扫描周期走，不是固定 10 秒。
    /// </summary>
    /// <remarks>
    /// 固定 10 秒会把 20 秒一读的慢点位判残：每个周期里有一半时间
    /// 「距上次读取已超过 10 秒」，卡片就在 RUN 和待机之间来回跳。
    /// 20 秒周期 × 3 = 60 秒判据，15 秒前读的仍然算新鲜。
    /// </remarks>
    [TestMethod]
    public void StaleLimit_FollowsTheScanRate()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem slow = Fresh("v-state", "1", scanMs: 20000);
            slow.LastReadAt = DateTime.Now.AddSeconds(-15);
            vars.Seed(slow);
            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "v-state");

            Assert.AreEqual(
                MesState.Run,
                new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0].State,
                "20 秒周期的点位，15 秒前读的不该算陈旧");
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>快点位超过下限就算陈旧。</summary>
    [TestMethod]
    public void FastPointPastTheFloor_IsStale()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem fast = Fresh("v-state", "1", scanMs: 200);
            fast.LastReadAt = DateTime.Now.AddSeconds(-30);
            vars.Seed(fast);
            devs.Seed("r1", "测试PLC", connected: true);
            OneStation(lines, "v-state");

            MesStation st = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Stations[0];

            Assert.AreEqual(MesState.Unknown, st.State);
            Assert.AreEqual("状态已陈旧", st.SubText);
        }
        finally { System.IO.File.Delete(file); }
    }

    // =========================================================================
    // 可下发参数的回显
    // =========================================================================

    /// <summary>两站读出不同的值 → 标为不一致。</summary>
    /// <remarks>
    /// 整线下发时有几台恰好离线，就会半条线新设定、半条线旧设定。
    /// 不摆出来，要等产品尺寸对不上才有人发现。
    /// </remarks>
    [TestMethod]
    public void DifferentValuesAcrossStations_IsMixed()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("w1", "340"));
            vars.Seed(Fresh("w2", "338"));
            devs.Seed("r1", "甲", true);
            devs.Seed("r2", "乙", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            LineParam p = new LineParam { Name = "一轨宽度", Unit = "mm" };
            line.Params.Add(p);

            StationInfo a = new StationInfo { RouteId = "r1" };
            a.BindParam(p.Id, "w1");
            StationInfo b = new StationInfo { RouteId = "r2" };
            b.BindParam(p.Id, "w2");
            line.Stations.Add(a);
            line.Stations.Add(b);
            edit.Save();

            MesParam got = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Params[0];

            Assert.IsTrue(got.Mixed, "两站值不同却没报不一致");
            Assert.AreEqual("不一致", got.ValueText);
            Assert.AreEqual(2, got.BoundCount);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 读不到的那一站<b>不参与</b>一致性判断——不知道不等于不一样。
    /// </summary>
    /// <remarks>
    /// 算进去的话，一条有设备离线的线会永远挂着「不一致」这个假警报。
    /// </remarks>
    [TestMethod]
    public void UnreadableStation_DoesNotCountAsDisagreement()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("w1", "340"));
            vars.Seed(Fresh("w2", "338"));
            devs.Seed("r1", "甲", true);
            devs.Seed("r2", "乙", connected: false);   // 这一站读不到

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            LineParam p = new LineParam { Name = "一轨宽度", Unit = "mm" };
            line.Params.Add(p);

            StationInfo a = new StationInfo { RouteId = "r1" };
            a.BindParam(p.Id, "w1");
            StationInfo b = new StationInfo { RouteId = "r2" };
            b.BindParam(p.Id, "w2");
            line.Stations.Add(a);
            line.Stations.Add(b);
            edit.Save();

            MesParam got = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Params[0];

            Assert.IsFalse(got.Mixed, "离线那一站被算进了不一致");
            Assert.AreEqual("340 mm", got.ValueText);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 小数位由参数统一定，避免两站格式不同被误判成不一致。
    /// </summary>
    /// <remarks>
    /// 同一个 340：甲站变量读出 340.0、乙站读出 340.00，直接比字符串就会
    /// 报一次根本不存在的不一致。
    /// </remarks>
    [TestMethod]
    public void ParamDecimals_NormalizeBeforeComparing()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("w1", "340.0"));
            vars.Seed(Fresh("w2", "340.00"));
            devs.Seed("r1", "甲", true);
            devs.Seed("r2", "乙", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            LineParam p = new LineParam { Name = "一轨宽度", Unit = "mm", Decimals = 1 };
            line.Params.Add(p);

            StationInfo a = new StationInfo { RouteId = "r1" };
            a.BindParam(p.Id, "w1");
            StationInfo b = new StationInfo { RouteId = "r2" };
            b.BindParam(p.Id, "w2");
            line.Stations.Add(a);
            line.Stations.Add(b);
            edit.Save();

            MesParam got = new MesDataSource(lines, vars, devs).Snapshot().Lines[0].Params[0];

            Assert.IsFalse(got.Mixed, "同一个值因为小数位写法不同被判成不一致");
            Assert.AreEqual("340.0 mm", got.ValueText);
        }
        finally { System.IO.File.Delete(file); }
    }

    // =========================================================================
    // 报警
    // =========================================================================

    /// <summary>条件成立就报，确认之后跨快照保持已确认。</summary>
    /// <remarks>
    /// 不保持的话，确认过的报警下一次刷新又冒出来，操作员要反复点。
    /// </remarks>
    [TestMethod]
    public void Acknowledge_SurvivesTheNextSnapshot()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("v-alarm", "1"));
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm",
                Op = AlarmOp.Equal,
                Operand = "1",
                Title = "安全门打开",
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs);

            MesAlarm first = src.Snapshot().Alarms.Single();
            Assert.IsFalse(first.Acked);

            src.Acknowledge(first.Id);

            Assert.IsTrue(src.Snapshot().Alarms.Single().Acked, "确认过的报警又变回未确认");
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 条件不再成立时报警消失，而且<b>不继承</b>上一次的确认。
    /// </summary>
    /// <remarks>
    /// 继承的话，同一个故障第二次发生时一出现就是「已确认」，没人会去看它。
    /// </remarks>
    [TestMethod]
    public void AlarmClearing_ResetsTheAcknowledgement()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-alarm", "1");
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm",
                Op = AlarmOp.Equal,
                Operand = "1",
                Title = "安全门打开",
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs);
            src.Acknowledge(src.Snapshot().Alarms.Single().Id);

            // 故障排除
            v.LastValue = "0";
            Assert.IsEmpty(src.Snapshot().Alarms, "条件不成立了报警还在");

            // 又发生一次：这是新的一次，不该带着上回的确认
            v.LastValue = "1";
            Assert.IsFalse(src.Snapshot().Alarms.Single().Acked, "新一次报警继承了上回的确认");
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 报警恢复后要留下一条记录。
    /// </summary>
    /// <remarks>
    /// 现场报的问题：报警一排除，列表就空了，事后想查「刚才那条是什么、响了多久」
    /// 已经无从查起。活动列表该空照样空，但记录要留着。
    /// </remarks>
    [TestMethod]
    public void 报警恢复后_留下一条记录()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-alarm", "1");
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm",
                Op = AlarmOp.Equal,
                Operand = "1",
                Title = "安全门打开",
                Code = "E-012",
                Critical = true,
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs);

            // 正报着：活动里有、记录里还没有
            Assert.HasCount(1, src.Snapshot().Alarms);
            Assert.IsEmpty(src.Snapshot().History, "还在报的不该进记录");

            // 故障排除
            v.LastValue = "0";
            MesSnapshot after = src.Snapshot();

            Assert.IsEmpty(after.Alarms, "条件不成立了报警还在");
            Assert.HasCount(1, after.History, "报警恢复后没留下记录");

            MesAlarmLog log = after.History[0];
            Assert.AreEqual("安全门打开", log.Title);
            Assert.AreEqual("E-012", log.Code);
            Assert.AreEqual(MesSeverity.Critical, log.Severity);
            Assert.AreEqual("条件不再成立", log.Reason);
            Assert.IsGreaterThanOrEqualTo(log.RaisedAt, log.ClearedAt, "恢复时刻早于报出时刻");

            // 再读一次快照不能把记录重复写一遍：清掉的那一帧才写，之后它已经不在 _active 里
            Assert.HasCount(1, src.Snapshot().History, "每刷新一次就多出一条记录");

            // 又发生一次再恢复：记录累加，新的在前
            v.LastValue = "1";
            src.Snapshot();
            v.LastValue = "0";
            Assert.HasCount(2, src.Snapshot().History, "第二次恢复没进记录");
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>
    /// 报警记录要落盘：重启之后还查得到。
    /// </summary>
    /// <remarks>
    /// 只在内存里的话，真正要查它的时候（往往已经是下一班、上位机早重启过）
    /// 什么都没有。顺带锁住时刻存的是真日期而不是一句 <c>HH:mm:ss</c>——
    /// 跨天之后光有时分秒说明不了是哪天的。
    /// </remarks>
    [TestMethod]
    public void 报警记录_落盘后重新载入还在()
    {
        string file = TempFile();
        string logFile = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-alarm", "1");
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm",
                Op = AlarmOp.Equal,
                Operand = "1",
                Title = "安全门打开",
                Code = "E-012",
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs, logFile);
            src.Snapshot();

            // 故障排除 → 进记录。写盘有 2 秒限流，首次必定落盘（上次写盘时刻是 MinValue）
            v.LastValue = "0";
            MesSnapshot after = src.Snapshot();
            Assert.HasCount(1, after.History);

            DateTime raised = after.History[0].RaisedAt;

            // 换一个数据源，等同于重启
            MesDataSource restarted = new(lines, vars, devs, logFile);
            MesSnapshot reloaded = restarted.Snapshot();

            Assert.HasCount(1, reloaded.History, "重启之后报警记录没了");
            Assert.AreEqual("安全门打开", reloaded.History[0].Title);
            Assert.AreEqual("E-012", reloaded.History[0].Code);
            Assert.AreEqual(raised, reloaded.History[0].RaisedAt, "时刻没按真日期存");
        }
        finally
        {
            System.IO.File.Delete(file);
            System.IO.File.Delete(logFile);
        }
    }

    /// <summary>
    /// 不给落盘位置时只留在内存里。
    /// </summary>
    /// <remarks>
    /// 默认必须是「不落盘」：测试会直接 new 出好几个数据源，
    /// 默认写真实路径的话，每跑一次用例都往用户的 config 目录里塞记录，
    /// 用例之间也会互相污染。
    /// </remarks>
    [TestMethod]
    public void 不给落盘位置时_不写任何文件()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-alarm", "1");
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm", Op = AlarmOp.Equal, Operand = "1", Title = "安全门打开",
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs);
            src.Snapshot();
            v.LastValue = "0";

            // 内存里有，但换一个数据源就什么都没有——说明确实没落盘
            Assert.HasCount(1, src.Snapshot().History);
            Assert.IsEmpty(new MesDataSource(lines, vars, devs).Snapshot().History);
        }
        finally { System.IO.File.Delete(file); }
    }

    [TestMethod]
    [DataRow("offline")]
    [DataRow("stale")]
    [DataRow("invalid")]
    public void 活动报警失去观测后保留_仅新鲜正常值解除(string cause)
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            VariableItem v = Fresh("v-alarm", "1");
            vars.Seed(v);
            devs.Seed("r1", "测试PLC", true);

            LineEditSession edit = lines.BeginEdit();
            LineInfo line = edit.AddLine("SMT");
            line.Stations.Add(new StationInfo { RouteId = "r1" });
            line.Stations[0].Alarms.Add(new AlarmRule
            {
                VariableId = "v-alarm",
                Op = AlarmOp.Equal,
                Operand = "1",
                Title = "安全门打开",
            });
            edit.Save();

            MesDataSource src = new(lines, vars, devs);
            MesAlarm original = src.Snapshot().Alarms.Single();
            src.Acknowledge(original.Id);
            if (cause == "offline") devs.Snapshot().Single().Device.IsConnected = false;
            else if (cause == "stale") v.LastReadAt = DateTime.Now.AddMinutes(-1);
            else v.LastValue = "--";

            MesSnapshot lost = src.Snapshot();
            MesAlarm held = lost.Alarms.Single();
            Assert.AreEqual(original.RaisedAt, held.RaisedAt);
            Assert.IsTrue(held.Acked);
            StringAssert.Contains(held.Observation, "恢复待确认");
            Assert.IsEmpty(lost.History);

            devs.Snapshot().Single().Device.IsConnected = true;
            v.LastReadAt = DateTime.Now;
            v.LastValue = "0";
            StringAssert.Contains(src.Snapshot().Alarms.Single().Observation, "等待新采样");
            v.LastGoodAt = DateTime.Now.AddMilliseconds(1);
            MesSnapshot restored = src.Snapshot();
            Assert.IsEmpty(restored.Alarms);
            Assert.AreEqual("条件不再成立", restored.History.Single().Reason);
        }
        finally { System.IO.File.Delete(file); }
    }

    /// <summary>报警会把工站状态带成 ALARM，并让整线也报警。</summary>
    [TestMethod]
    public void StationAlarm_PropagatesToTheLine()
    {
        string file = TempFile();
        try
        {
            LineConfigStore lines = new(null, file);
            FakeVariables vars = new();
            FakeDevices devs = new();

            vars.Seed(Fresh("v-state", "2"));   // 默认映射 ALARM=2
            devs.Seed("r1", "测试PLC", true);
            OneStation(lines, "v-state");

            MesLine line = new MesDataSource(lines, vars, devs).Snapshot().Lines[0];

            Assert.AreEqual(MesState.Alarm, line.Stations[0].State);
            Assert.AreEqual(MesState.Alarm, line.State, "有工站报警，整线却不报警");
        }
        finally { System.IO.File.Delete(file); }
    }

    // =========================================================================
    // 工具条的数据指示
    // =========================================================================

    /// <summary>
    /// 页面上一个点位都没开轮询时不能说「实时」——此前那个胶囊照亮，
    /// 旁边却写着「周期 未轮询」。
    /// </summary>
    [TestMethod]
    public void Feed_没有开轮询的点位_是未采集()
    {
        VariableItem manual = Fresh("v1", "1");
        manual.IsPollingEnabled = false;

        Assert.AreEqual(MesFeed.None, MesDataSource.FeedOf(new List<VariableItem>()));
        Assert.AreEqual(MesFeed.None, MesDataSource.FeedOf(new[] { manual }));
    }

    /// <summary>有一条新鲜就是实时：掉线的那几台在各自卡片上另有标记。</summary>
    [TestMethod]
    public void Feed_有一条新鲜读值_就是实时()
    {
        VariableItem old = Fresh("v1", "1");
        old.LastGoodAt = DateTime.Now.AddMinutes(-5);

        Assert.AreEqual(MesFeed.Live, MesDataSource.FeedOf(new[] { old, Fresh("v2", "2") }));
    }

    /// <summary>
    /// 开着轮询却全都读不上来（设备或引擎断了）：必须说停更，
    /// 不能再挂着一个「实时」让人以为数据还在来。从没读成功过也算停更。
    /// </summary>
    [TestMethod]
    public void Feed_全部超时或从没读成功_是停更()
    {
        VariableItem old = Fresh("v1", "1");
        old.LastGoodAt = DateTime.Now.AddMinutes(-5);
        VariableItem never = Fresh("v2", "2");
        never.LastGoodAt = null;

        Assert.AreEqual(MesFeed.Stale, MesDataSource.FeedOf(new[] { old, never }));
    }

    /// <summary>
    /// 设备掉线后轮询还在每秒读、每秒失败，LastReadAt 一直在走——
    /// 那不是数据在进来。实测踩过：拔掉 PLC 十几秒后指示仍写「实时」。
    /// </summary>
    [TestMethod]
    public void Feed_一直在读但一直失败_是停更()
    {
        VariableItem failing = Fresh("v1", "1");
        failing.LastGoodAt = DateTime.Now.AddMinutes(-1);
        failing.LastReadAt = DateTime.Now;
        failing.LastError = "TransportIoError";

        Assert.AreEqual(MesFeed.Stale, MesDataSource.FeedOf(new[] { failing }));
    }
}
