#nullable disable

// -----------------------------------------------------------------------------
// 文件: MesControlServiceTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住下发与「指令保持」的那几条硬边界。
//
// 为什么值得测:
//   这是 WPF 端唯一会让设备真动起来的地方，而保持循环会<b>反复</b>往机器发指令。
//   这里每一条边界写错都不会抛异常，代价却是现场事故：
//     · 按下停止之后若没撤掉「启动保持」，循环几秒后又把设备拉起来——
//       而操作员正站在它旁边；
//     · 报警的工站若只是「这一轮跳过」而不退出保持，设备会在报警消失的
//       那一刻自己动起来，那时人可能刚把手伸进去；
//     · 脉冲没写回 0，上升沿设备下一次按就再没有反应。
//
//   保持循环本身是 5 秒一拍的后台任务，这里不等它——按下那一刻的意图
//   （Holds 的内容）就是循环的输入，把输入钉住即可。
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
public class MesControlServiceTests
{
    // =========================================================================
    // 假的依赖
    // =========================================================================

    /// <summary>记下每一次写入的变量表。</summary>
    private sealed class FakeVars : IVariableService
    {
        private readonly List<VariableItem> _items = new();

        /// <summary>按先后顺序记下的「变量 Id = 值」。</summary>
        public List<string> Writes { get; } = new();

        /// <summary>写入是否一律失败，用来验失败路径。</summary>
        public bool FailWrites { get; set; }

        public event Action VariablesChanged { add { } remove { } }
        public IReadOnlyList<VariableItem> Variables => _items;

        public void Seed(string id) => _items.Add(new VariableItem
        {
            Id = id,
            Name = id,
            Address = "DT100",
            Access = VariableAccess.ReadWrite,
            IsPollingEnabled = true,
            ScanRateMs = 200,
            LastValue = "0",
            LastError = "",
            LastReadAt = DateTime.Now,
        });

        public void Add(VariableItem item) { }
        public void Update(VariableItem item) { }
        public void Remove(string id) { }

        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct)
        {
            lock (Writes) Writes.Add(id + "=" + value);

            return Task.FromResult(FailWrites
                ? new HostingOperationResult(false, "IO", "写入失败")
                : new HostingOperationResult(true, "", ""));
        }
    }

    /// <summary>全部在线的设备表。</summary>
    private sealed class FakeDevs : IDeviceService
    {
        private readonly List<DeviceListItem> _items = new();

        public event Action<string> OperationFailed { add { } remove { } }
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved { add { } remove { } }
        public event Action<DeviceStatusUpdate> DeviceStatusChanged { add { } remove { } }

        public void Seed(string routeId, bool connected = true) =>
            _items.Add(new DeviceListItem
            {
                Device = new DeviceInfo { Id = routeId, Name = routeId, IsConnected = connected },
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

    /// <summary>永远连得上的对账器。</summary>
    private sealed class FakeRoutes : IRouteReconciler
    {
        public Task<bool> EnsureRouteAsync(string routeId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ConnectNowAsync(string routeId, CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>可以摆布状态的假快照。</summary>
    private sealed class FakeMes : IMesDataSource
    {
        /// <summary>工站序号 → 状态。没列出来的按待机。</summary>
        public Dictionary<int, MesState> States { get; } = new();

        /// <summary>要伪造的产线 Id 与工站数。</summary>
        public string LineId { get; set; } = "";
        public int StationCount { get; set; }

        public MesSnapshot Snapshot()
        {
            List<MesStation> stations = new();
            for (int i = 0; i < StationCount; i++)
            {
                MesState s;
                stations.Add(new MesStation
                {
                    Index = i,
                    Name = "st" + i,
                    State = States.TryGetValue(i, out s) ? s : MesState.Stop,
                    Online = true,
                });
            }

            return new MesSnapshot
            {
                Lines = new List<MesLine> { new MesLine { Id = LineId, Name = "SMT", Stations = stations } },
            };
        }

        public void Acknowledge(string alarmId) { }
        public void AcknowledgeLine(string lineName) { }
    }

    // =========================================================================
    // 搭台
    // =========================================================================

    private sealed class Rig : IDisposable
    {
        public string File { get; }
        public LineConfigStore Lines { get; }
        public FakeVars Vars { get; } = new();
        public FakeDevs Devs { get; } = new();
        public FakeMes Mes { get; } = new();
        public MesControlService Svc { get; }

        /// <summary>搭线用的编辑会话——与产线配置页同一条路：改草稿、再保存。</summary>
        public LineEditSession Edit { get; }

        /// <summary>这条线的草稿。改完调 <c>Edit.Save()</c> 才生效。</summary>
        public LineInfo Line { get; }

        /// <summary>搭一条 <paramref name="stations"/> 站的线，每站启停复位与状态点位都配好。</summary>
        public Rig(int stations, int pulseMs = 0)
        {
            File = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "ck-ctl-" + Guid.NewGuid().ToString("N") + ".json");

            Lines = new LineConfigStore(null, File);
            Edit = Lines.BeginEdit();
            Line = Edit.AddLine("SMT");

            for (int i = 0; i < stations; i++)
            {
                string r = "r" + i;
                Devs.Seed(r);
                Vars.Seed(r + "-start");
                Vars.Seed(r + "-stop");
                Vars.Seed(r + "-reset");
                Vars.Seed(r + "-state");

                StationInfo st = new StationInfo { RouteId = r };
                st.Start.VariableId = r + "-start";
                st.Start.WriteValue = "1";
                st.Start.PulseMs = pulseMs;
                st.Stop.VariableId = r + "-stop";
                st.Stop.PulseMs = pulseMs;
                st.Reset.VariableId = r + "-reset";
                st.Reset.PulseMs = pulseMs;
                st.State.VariableId = r + "-state";
                Line.Stations.Add(st);
            }

            Edit.Save();

            Mes.LineId = Line.Id;
            Mes.StationCount = stations;

            Svc = new MesControlService(Lines, Vars, Devs, new FakeRoutes(), Mes);
        }

        /// <summary>这条线当前的保持；没有时为 null。</summary>
        public MesHold Hold => Svc.Holds.Count > 0 ? Svc.Holds[0] : null;

        public void Dispose()
        {
            // 把后台保持循环停掉，免得它在别的用例跑着时还在转。
            //
            // 这里刻意走 Svc.Dispose() 而不是 CancelHold(Line.Id)：production 里
            // 关闭应用走的就是这条路，用例顺带把它踩一遍。CancelHold 只停一条线，
            // 哪天用例开了第二条线，漏掉的那条会在后台一直转到进程结束。
            Svc.Dispose();
            try { System.IO.File.Delete(File); } catch { }
        }
    }

    // =========================================================================
    // 保持的建立
    // =========================================================================

    [TestMethod]
    [DataRow(MesState.Unknown)]
    [DataRow(MesState.Offline)]
    public async Task 启动保持等待状态读回(MesState state)
    {
        using Rig r = new(1);
        r.Mes.States[0] = state;
        await r.Svc.ExecuteAsync(r.Line.Id, 0, MesCommand.Start);
        Assert.AreEqual(1, r.Hold.StartHeld);
        StringAssert.Contains(r.Hold.Pending.Single(), "等待状态读回");
        int operatorWrites = r.Vars.Writes.Count;
        await Task.Delay(TimeSpan.FromMilliseconds(5500));
        Assert.HasCount(operatorWrites, r.Vars.Writes);
    }

    /// <summary>整线启动把每一站都保持成「启动」。</summary>
    [TestMethod]
    public async Task WholeLineStart_HoldsEveryStation()
    {
        using Rig r = new(3);

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);

        Assert.IsNotNull(r.Hold);
        Assert.AreEqual(3, r.Hold.StartHeld);
        Assert.AreEqual(0, r.Hold.StopHeld);
    }

    /// <summary>
    /// 按下停止，同范围里保持着的「启动」必须当场失效。
    /// </summary>
    /// <remarks>
    /// 这是最硬的一条联锁：没有它，操作员按下停止、设备停了，
    /// 循环几秒后又把它拉起来——而他正站在设备旁边。
    /// </remarks>
    [TestMethod]
    public async Task Stop_CancelsTheStartHold()
    {
        using Rig r = new(3);

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Stop);

        Assert.AreEqual(0, r.Hold.StartHeld, "按了停止，却还保持着启动");
        Assert.AreEqual(3, r.Hold.StopHeld);
    }

    /// <summary>
    /// 单站按停只动那一站，其余站的启动保持不受影响。
    /// </summary>
    /// <remarks>
    /// 现场停一台去处理料是常事。跟着整线走的话，那一站会被循环重新拉起来——
    /// 而它恰恰是唯一一台旁边站着人的设备。
    /// </remarks>
    [TestMethod]
    public async Task StoppingOneStation_LeavesTheOthersHeld()
    {
        using Rig r = new(3);

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
        await r.Svc.ExecuteAsync(r.Line.Id, 1, MesCommand.Stop);

        Assert.AreEqual(2, r.Hold.StartHeld);
        Assert.AreEqual(1, r.Hold.StopHeld);
        Assert.AreEqual(MesCommand.Stop, r.Hold.Stations[1]);
        Assert.AreEqual(MesCommand.Start, r.Hold.Stations[0]);
    }

    /// <summary>
    /// 停止点位没配的工站，按下停止之后也必须<b>退出启动保持</b>。
    /// </summary>
    /// <remarks>
    /// 这是「先撤后设」里那个「无条件」的真正理由，也是最危险的一种：
    /// 这一站保持不成「停止」（点位没配，发不出去），但它原来正保持着「启动」。
    /// 只在能设上新意图时才撤的话，这一站会继续挂着启动保持——
    /// 操作员按了停止，五秒后那台机器又被循环拉起来，而他正站在旁边。
    /// <para>
    /// 停止点位配好的那些站会被新意图覆盖掉，所以那几条用例验不出这一点。
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task StopOnAStationWithoutStopPoint_StillDropsTheStartHold()
    {
        using Rig r = new(2);

        r.Line.Stations[0].Stop.VariableId = "";   // 这一站停不了
        r.Edit.Save();

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
        Assert.AreEqual(2, r.Hold.StartHeld, "前提不成立：两站本该都保持着启动");

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Stop);

        Assert.IsFalse(
            r.Hold.Stations.ContainsKey(0),
            "停止点位没配的那一站仍挂着启动保持——五秒后它会被重新拉起来");
        Assert.AreEqual(0, r.Hold.StartHeld);
        Assert.AreEqual(1, r.Hold.StopHeld, "另一站该保持着停止");
    }

    /// <summary>复位不保持，并且撤掉同范围的保持。</summary>
    /// <remarks>按复位的人多半正要去动那台设备。</remarks>
    [TestMethod]
    public async Task Reset_HoldsNothingAndClearsTheScope()
    {
        using Rig r = new(2);

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Reset);

        Assert.IsNull(r.Hold, "复位之后还留着保持");
    }

    /// <summary>
    /// 没绑状态点位的工站不参与保持。
    /// </summary>
    /// <remarks>
    /// 判不出到没到位，保持就成了无限次盲发——每 5 秒往一台永远「没到位」的
    /// 设备发一次启动，直到有人发现。
    /// </remarks>
    [TestMethod]
    public async Task StationWithoutStatePoint_IsNotHeld()
    {
        using Rig r = new(2);

        r.Line.Stations[0].State.VariableId = "";   // 这一站判不出成败
        r.Edit.Save();

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);

        Assert.AreEqual(1, r.Hold.StartHeld, "没绑状态点位的工站被保持了");
        Assert.IsFalse(r.Hold.Stations.ContainsKey(0));
    }

    // =========================================================================
    // 写入的形状
    // =========================================================================

    /// <summary>不脉冲的点位只写一次，写进去就留着。</summary>
    [TestMethod]
    public async Task NoPulse_WritesOnce()
    {
        using Rig r = new(1, pulseMs: 0);

        await r.Svc.ExecuteAsync(r.Line.Id, 0, MesCommand.Start);

        Assert.HasCount(1, r.Vars.Writes);
        Assert.AreEqual("r0-start=1", r.Vars.Writes[0]);
    }

    /// <summary>
    /// 脉冲点位写完值之后必须写回 0。
    /// </summary>
    /// <remarks>
    /// 不写回的话，上升沿触发的 PLC 下一次按就没有任何反应，
    /// 而界面上什么都看不出来。
    /// </remarks>
    [TestMethod]
    public async Task Pulse_WritesValueThenZero()
    {
        using Rig r = new(1, pulseMs: 10);

        await r.Svc.ExecuteAsync(r.Line.Id, 0, MesCommand.Start);

        CollectionAssert.AreEqual(
            new[] { "r0-start=1", "r0-start=0" },
            r.Vars.Writes.ToArray());
    }

    /// <summary>首帧失败就到此为止，不再补写 0。</summary>
    /// <remarks>设备根本没收到 1，再补一个 0 只是多打扰一次，还会在日志里留下看不懂的写入。</remarks>
    [TestMethod]
    public async Task FirstWriteFails_DoesNotWriteZero()
    {
        using Rig r = new(1, pulseMs: 10);
        r.Vars.FailWrites = true;

        MesControlOutcome o = await r.Svc.ExecuteAsync(r.Line.Id, 0, MesCommand.Start);

        Assert.IsFalse(o.Success);
        Assert.HasCount(1, r.Vars.Writes, "首帧都失败了还去写 0");
    }

    // =========================================================================
    // 参数下发
    // =========================================================================

    /// <summary>参数写给每个绑了它的工站，且<b>不脉冲</b>。</summary>
    /// <remarks>脉冲会在几百毫秒后把刚发下去的设定清成 0。</remarks>
    [TestMethod]
    public async Task Param_WritesToBoundStationsWithoutPulsing()
    {
        using Rig r = new(2);

        r.Vars.Seed("w0");
        r.Vars.Seed("w1");

        LineParam p = new LineParam { Name = "一轨宽度", Unit = "mm" };
        r.Line.Params.Add(p);
        r.Line.Stations[0].BindParam(p.Id, "w0");
        r.Line.Stations[1].BindParam(p.Id, "w1");
        r.Edit.Save();

        MesControlOutcome o = await r.Svc.WriteParamAsync(r.Line.Id, p.Id, "340");

        Assert.IsTrue(o.Success, o.Message);
        CollectionAssert.AreEquivalent(new[] { "w0=340", "w1=340" }, r.Vars.Writes.ToArray());
    }

    /// <summary>没绑这个参数的工站直接跳过，不算失败。</summary>
    /// <remarks>一条线上「每台设备都有宽度设定」本来就不成立。</remarks>
    [TestMethod]
    public async Task Param_SkipsStationsThatDoNotHaveIt()
    {
        using Rig r = new(2);

        r.Vars.Seed("w0");

        LineParam p = new LineParam { Name = "一轨宽度" };
        r.Line.Params.Add(p);
        r.Line.Stations[0].BindParam(p.Id, "w0");   // 只有第一站有
        r.Edit.Save();

        MesControlOutcome o = await r.Svc.WriteParamAsync(r.Line.Id, p.Id, "340");

        Assert.IsTrue(o.Success);
        CollectionAssert.AreEqual(new[] { "w0=340" }, r.Vars.Writes.ToArray());
    }

    /// <summary>空值挡在发出去之前。</summary>
    /// <remarks>空串到了下游会变成 0，而「把宽度设成 0」和「我什么都没填」是两回事。</remarks>
    [TestMethod]
    public async Task Param_EmptyValueIsRejectedBeforeAnyWrite()
    {
        using Rig r = new(1);

        LineParam p = new LineParam { Name = "一轨宽度" };
        r.Line.Params.Add(p);
        r.Line.Stations[0].BindParam(p.Id, "r0-start");
        r.Edit.Save();

        MesControlOutcome o = await r.Svc.WriteParamAsync(r.Line.Id, p.Id, "   ");

        Assert.IsFalse(o.Success);
        Assert.IsEmpty(r.Vars.Writes);
    }

    /// <summary>参数下发<b>不</b>建立保持。</summary>
    /// <remarks>设定值现场常要在 HMI 上微调，保持会把人刚调好的值改回去。</remarks>
    [TestMethod]
    public async Task Param_DoesNotCreateAHold()
    {
        using Rig r = new(1);

        r.Vars.Seed("w0");
        LineParam p = new LineParam { Name = "一轨宽度" };
        r.Line.Params.Add(p);
        r.Line.Stations[0].BindParam(p.Id, "w0");
        r.Edit.Save();

        await r.Svc.WriteParamAsync(r.Line.Id, p.Id, "340");

        Assert.IsNull(r.Hold, "参数下发建立了保持");
    }

    // =========================================================================
    // 关口
    // =========================================================================

    /// <summary>只读变量不会被写。</summary>
    [TestMethod]
    public async Task ReadOnlyPoint_IsNotWritten()
    {
        using Rig r = new(1);

        r.Vars.Variables.First(v => v.Id == "r0-start").Access = VariableAccess.ReadOnly;

        MesControlOutcome o = await r.Svc.ExecuteAsync(r.Line.Id, 0, MesCommand.Start);

        Assert.IsFalse(o.Success);
        Assert.IsEmpty(r.Vars.Writes);
    }

    /// <summary>撤销保持之后就不再有保持。</summary>
    [TestMethod]
    public async Task CancelHold_RemovesIt()
    {
        using Rig r = new(2);

        await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
        Assert.IsNotNull(r.Hold);

        r.Svc.CancelHold(r.Line.Id);

        Assert.IsNull(r.Hold);
    }

    // =========================================================================
    // 关闭
    // =========================================================================

    /// <summary>
    /// Dispose 必须撤掉所有保持循环。
    /// </summary>
    /// <remarks>
    /// 保持循环<b>没有自然终点</b>——「全部到位也不退出」正是它的职责。
    /// 关闭应用时若没人收口，它会在进程拆除的过程中继续往 PLC 写启动帧，
    /// 而此时变量表和 gRPC 通道可能已经先一步释放了。
    /// <para>
    /// 这条用例防的是一类很难在现场复现的故障：关窗口的瞬间产线动了一下。
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task Dispose_StopsEveryHold()
    {
        Rig r = new(3);
        try
        {
            await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);
            Assert.IsNotNull(r.Hold, "前置条件不成立：整线启动之后应当有保持");

            r.Svc.Dispose();

            Assert.IsEmpty(r.Svc.Holds, "退出时还留着保持循环，它会继续对 PLC 下发");
        }
        finally
        {
            r.Dispose();
        }
    }

    /// <summary>
    /// Dispose 可以重复调用。
    /// </summary>
    /// <remarks>
    /// 容器会在关闭时调一次；将来若有人在 OnExit 里再显式调一次就是第二次。
    /// 不幂等的话第二次会踩到已释放的 CancellationTokenSource，
    /// 抛出的 ObjectDisposedException 正好落在退出路径上——最难查的位置。
    /// </remarks>
    [TestMethod]
    public async Task Dispose_IsIdempotent()
    {
        Rig r = new(2);
        try
        {
            await r.Svc.ExecuteAsync(r.Line.Id, -1, MesCommand.Start);

            r.Svc.Dispose();
            r.Svc.Dispose();

            Assert.IsEmpty(r.Svc.Holds);
        }
        finally
        {
            r.Dispose();
        }
    }
}
