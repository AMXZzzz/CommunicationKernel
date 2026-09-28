#nullable disable

// -----------------------------------------------------------------------------
// 文件: MesLiveAndSoloTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住 MES 页的「开始监控 / 停止」、离散设备折叠，以及添加 / 编辑离散设备。
//
// 为什么值得测:
//   · 停止监控冻住的是<b>定时刷新</b>，不是人自己的操作。冻住后点「确认报警」
//     那条却还红着，人会以为没点上再点一次；反过来，定时刷新没冻住，
//     「已暂停」的标记就是在说假话。
//   · 折叠状态要挺过每秒一次的刷新——每秒被弹开一次，折叠等于没有。
//   · 离散设备写的是产线编排：候选里混进工艺流上的设备，一屏会有两张卡画着
//     同一个值；换设备不清空字段，保存下去就是一张显示别人读数的卡。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.Services.Mes;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class MesLiveAndSoloTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("mes-solo");

    // =========================================================================
    // 假件
    // =========================================================================

    private sealed class FakeSource : IMesDataSource
    {
        public MesSnapshot Next { get; set; } = new MesSnapshot();
        public int Taken { get; private set; }

        public MesSnapshot Snapshot() { Taken++; return Next; }
        public void Acknowledge(string alarmId) { }
        public void AcknowledgeLine(string lineName) { }
    }

    private sealed class FakeControl : IMesControlService
    {
        public event Action Changed { add { } remove { } }
        public IReadOnlyList<MesHold> Holds { get; } = new List<MesHold>();

        public Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command) =>
            Task.FromResult(new MesControlOutcome { Level = MesOutcomeLevel.Ok, Message = "ok" });

        public Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value) =>
            Task.FromResult(new MesControlOutcome { Level = MesOutcomeLevel.Ok, Message = "ok" });

        public void CancelHold(string lineId) { }
    }

    private static MesSnapshot Snap(int solo, params string[] lineIds) => new MesSnapshot {
        Lines = lineIds.Select(id => new MesLine {
            Id = id,
            Name = id,
            Stations = new List<MesStation>(),
            Solo = Enumerable.Range(0, solo)
                .Select(i => new MesSoloDevice { Id = id + "-solo" + i, Name = "离散" + i })
                .ToList(),
        }).ToList(),
    };

    private static (FakeSource Src, MesMonitorViewModel Vm) NewVm(MesSnapshot first)
    {
        FakeSource src = new FakeSource { Next = first };
        return (src, new MesMonitorViewModel(src, new FakeControl()));
    }

    // =========================================================================
    // 开始监控 / 停止
    // =========================================================================

    [TestMethod]
    public void 停止之后定时刷新不再取快照_开始时立即补一次()
    {
        (FakeSource src, MesMonitorViewModel vm) = NewVm(Snap(1, "L1"));
        vm.StopLiveCommand.Execute(null);
        int before = src.Taken;

        src.Next = Snap(3, "L1");
        vm.Refresh();

        Assert.AreEqual(before, src.Taken, "暂停时定时器每秒来一次，不能去取快照");
        Assert.HasCount(1, vm.Lines[0].Solo, "画面冻在暂停那一刻");

        vm.StartLiveCommand.Execute(null);

        Assert.HasCount(3, vm.Lines[0].Solo, "恢复时立即补一次，不必等下一个节拍");
    }

    [TestMethod]
    public void 两个按钮互斥_暂停时指示显著标出()
    {
        MesSnapshot live = Snap(0, "L1");
        live.Feed = MesFeed.Live;
        live.LastDataAt = new DateTime(2026, 9, 25, 8, 30, 59);
        (_, MesMonitorViewModel vm) = NewVm(live);

        Assert.IsFalse(vm.StartLiveCommand.CanExecute(null));
        Assert.IsTrue(vm.StopLiveCommand.CanExecute(null));
        Assert.AreEqual("实时", vm.FeedLabel);
        Assert.AreEqual("ok", vm.FeedTone);
        Assert.AreEqual("08:30:59", vm.FeedTime, "时刻是最新读值，不是页面重算的时刻");

        vm.StopLiveCommand.Execute(null);

        Assert.IsTrue(vm.StartLiveCommand.CanExecute(null));
        Assert.IsFalse(vm.StopLiveCommand.CanExecute(null));
        Assert.AreEqual("⏸ 已暂停", vm.FeedLabel, "暂停必须显著标出来");
        Assert.AreEqual("warn", vm.FeedTone);
        Assert.AreEqual("", vm.FeedTime, "冻住的画面不再报时刻");
    }

    [TestMethod]
    public void 指示只按数据说话_没开轮询不叫实时_数据停了说停更()
    {
        // 此前的「实时」只看有没有点停止：一个点位都没开轮询时它也亮着
        MesSnapshot none = Snap(0, "L1");
        none.Feed = MesFeed.None;
        (FakeSource src, MesMonitorViewModel vm) = NewVm(none);

        Assert.AreEqual("未采集", vm.FeedLabel);
        Assert.AreEqual("idle", vm.FeedTone);

        MesSnapshot stale = Snap(0, "L1");
        stale.Feed = MesFeed.Stale;
        stale.LastDataAt = new DateTime(2026, 9, 25, 8, 29, 40);
        src.Next = stale;
        vm.Refresh();

        Assert.AreEqual("数据停更 · 最后", vm.FeedLabel);
        Assert.AreEqual("warn", vm.FeedTone);
        Assert.AreEqual("08:29:40", vm.FeedTime);
    }

    [TestMethod]
    public void 一条产线都没有时收起指示_暂停时照样显示()
    {
        (_, MesMonitorViewModel vm) = NewVm(new MesSnapshot());

        Assert.AreEqual(System.Windows.Visibility.Collapsed, vm.FeedVisibility, "页面正中已经是「还没有产线」");

        vm.StopLiveCommand.Execute(null);
        Assert.AreEqual(System.Windows.Visibility.Visible, vm.FeedVisibility);
    }

    [TestMethod]
    public void 暂停期间人自己的操作照样立即反映()
    {
        (FakeSource src, MesMonitorViewModel vm) = NewVm(Snap(1, "L1"));
        vm.OpenSoloEditor = (line, route) => true;
        vm.StopLiveCommand.Execute(null);

        src.Next = Snap(2, "L1");
        vm.AddSoloCommand.Execute(vm.Lines[0]);

        Assert.HasCount(2, vm.Lines[0].Solo, "刚加的设备要马上出现，否则人会以为没加上");
    }

    // =========================================================================
    // 折叠
    // =========================================================================

    [TestMethod]
    public void 折叠状态挺过刷新_新加的产线默认展开()
    {
        (FakeSource src, MesMonitorViewModel vm) = NewVm(Snap(1, "L1"));

        vm.ToggleSoloCommand.Execute(vm.Lines[0]);
        Assert.IsTrue(vm.Lines[0].SoloCollapsed);

        src.Next = Snap(1, "L1", "L2");
        vm.Refresh();

        Assert.IsTrue(vm.Lines.Single(l => l.Id == "L1").SoloCollapsed, "每秒刷新一次，不能被弹开");
        Assert.IsFalse(vm.Lines.Single(l => l.Id == "L2").SoloCollapsed);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, vm.Lines.Single(l => l.Id == "L1").SoloBodyVisibility);
    }

    [TestMethod]
    public void 产线被删掉_折叠状态不留给日后同名的新线()
    {
        (FakeSource src, MesMonitorViewModel vm) = NewVm(Snap(1, "L1", "L2"));

        vm.ToggleSoloCommand.Execute(vm.Lines.Single(l => l.Id == "L1"));
        Assert.IsTrue(vm.Lines.Single(l => l.Id == "L1").SoloCollapsed);

        // 配置页里把 L1 删了
        src.Next = Snap(1, "L2");
        vm.Refresh();

        // 日后有人用同一个 Id 新建一条线
        src.Next = Snap(1, "L1", "L2");
        vm.Refresh();

        Assert.IsFalse(vm.Lines.Single(l => l.Id == "L1").SoloCollapsed, "这条线谁都没有收起过");
    }

    [TestMethod]
    public void 全部收起与全部展开()
    {
        (_, MesMonitorViewModel vm) = NewVm(Snap(1, "L1", "L2"));

        vm.CollapseAllSoloCommand.Execute(null);
        Assert.IsTrue(vm.Lines.All(l => l.SoloCollapsed));

        vm.ExpandAllSoloCommand.Execute(null);
        Assert.IsTrue(vm.Lines.All(l => !l.SoloCollapsed));
    }

    // =========================================================================
    // 卡片与入口
    // =========================================================================

    [TestMethod]
    public void 卡片区末尾固定一张添加卡_计数不含它()
    {
        (_, MesMonitorViewModel vm) = NewVm(Snap(2, "L1"));

        LineBlock l = vm.Lines[0];
        Assert.HasCount(3, l.SoloCards);
        Assert.AreSame(SoloAddMarker.Instance, l.SoloCards[2]);
        Assert.AreEqual(2, l.SoloCount);
    }

    [TestMethod]
    public void 编辑入口把产线与设备交给弹窗()
    {
        (_, MesMonitorViewModel vm) = NewVm(Snap(1, "L1"));
        List<(string Line, string Route)> opened = new List<(string, string)>();
        vm.OpenSoloEditor = (line, route) => { opened.Add((line, route)); return false; };

        vm.AddSoloCommand.Execute(vm.Lines[0]);
        vm.EditSoloCommand.Execute(vm.Lines[0].Solo[0]);

        CollectionAssert.AreEqual(
            new[] { ("L1", (string)null), ("L1", "L1-solo0") },
            opened.ToArray());
    }

    // =========================================================================
    // 离散设备编辑器
    // =========================================================================

    private sealed class FakeDevices : IDeviceService
    {
        public List<DeviceInfo> Items { get; } = new List<DeviceInfo>();

        public event Action<string> OperationFailed { add { } remove { } }
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved { add { } remove { } }
        public event Action<DeviceStatusUpdate> DeviceStatusChanged { add { } remove { } }

        public IReadOnlyList<DeviceListItem> Snapshot() => Items.Select(d => new DeviceListItem { Device = d }).ToList();
        public void Load() { }
        public void Add(DeviceInfo info) { }
        public void Update(DeviceInfo info) { }
        public void Remove(string id) { }
        public Task ConnectAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public void Disconnect(string id) { }
    }

    private sealed class FakeVars : IVariableService
    {
        public List<VariableItem> Items { get; } = new List<VariableItem>();

        public event Action VariablesChanged { add { } remove { } }
        public IReadOnlyList<VariableItem> Variables => Items.ToArray();
        public void Add(VariableItem item) => Items.Add(item);
        public void Update(VariableItem item) { }
        public void Remove(string id) { }
        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>一条线：工站 st1，离散 solo1；设备 st1 / solo1 / free1 / free2，各带两条变量。</summary>
    private static (LineConfigStore Lines, SoloEditorViewModel Ed, string LineId, string File) NewEditor()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        LineConfigStore lines = new LineConfigStore(null, file);
        LineEditSession edit = lines.BeginEdit();
        LineInfo line = edit.AddLine("一号线");
        line.Stations.Add(new StationInfo { RouteId = "st1" });
        line.Solo.Add(new SoloDeviceInfo { RouteId = "solo1", FieldVariableIds = new List<string> { "solo1-v0" } });
        edit.Save();

        FakeDevices devices = new FakeDevices();
        FakeVars vars = new FakeVars();
        foreach (string id in new[] { "st1", "solo1", "free1", "free2" }) {
            devices.Items.Add(new DeviceInfo { Id = id, Name = "设备" + id, Protocol = "modbus-tcp", Ip = "127.0.0.1", Port = 502, TransportKind = "Tcp" });
            vars.Add(new VariableItem { Id = id + "-v0", Name = "温度", DeviceId = id, Address = "D0" });
            vars.Add(new VariableItem { Id = id + "-v1", Name = "转速", DeviceId = id, Address = "D1" });
        }

        return (lines, new SoloEditorViewModel(lines, devices, vars), line.Id, file);
    }

    [TestMethod]
    public void 候选排除本线已用的设备_编辑时把自己放在最前()
    {
        (_, SoloEditorViewModel ed, string lineId, _) = NewEditor();

        ed.Begin(lineId, null);
        CollectionAssert.AreEquivalent(new[] { "free1", "free2" }, ed.Candidates.Select(c => c.Id).ToArray());
        Assert.IsFalse(ed.CanSave);

        ed.Begin(lineId, "solo1");
        Assert.AreEqual("solo1", ed.Candidates[0].Id);
        Assert.AreEqual("solo1-v0", ed.Fields[0].VariableId, "编辑时回填已选字段");
        Assert.IsFalse(ed.CanChangeDevice);
    }

    [TestMethod]
    public void 换设备清空四格_变量下拉跟着换()
    {
        (_, SoloEditorViewModel ed, string lineId, _) = NewEditor();
        ed.Begin(lineId, null);

        ed.SelectedRouteId = "free1";
        ed.Fields[0].VariableId = "free1-v0";

        ed.SelectedRouteId = "free2";

        Assert.AreEqual("", ed.Fields[0].VariableId, "留着上一台的变量，保存下去就是一张显示别人读数的卡");
        CollectionAssert.AreEqual(new[] { "", "free2-v0", "free2-v1" }, ed.VariableOptions.Select(o => o.Id).ToArray());

        // 下拉绑的是选项对象：必须是「新列表里那一项」本身，旧列表的实例下拉框认不出，格子就是空的
        foreach (SoloField f in ed.Fields)
            Assert.AreSame(ed.VariableOptions[0], f.Selected, f.Label + " 应落在新列表的「— 不显示 —」上");
    }

    [TestMethod]
    public void 编辑时字段指向的变量已被删除_落回不显示()
    {
        (LineConfigStore lines, SoloEditorViewModel ed, string lineId, _) = NewEditor();
        lines.UpdateLine(lineId, l => l.Solo.Single().FieldVariableIds = new List<string> { "已删除的变量", "solo1-v1" });

        ed.Begin(lineId, "solo1");

        Assert.AreSame(ed.VariableOptions[0], ed.Fields[0].Selected, "选不中的 Id 显示成「不显示」，而不是空格子");
        Assert.AreEqual("solo1-v1", ed.Fields[1].VariableId);

        Assert.IsNull(ed.Save());
        CollectionAssert.AreEqual(new[] { "solo1-v1" }, lines.Get(lineId).Solo.Single().FieldVariableIds,
            "保存时丢掉悬空的 Id——卡片上那一格本来也画不出东西");
    }

    [TestMethod]
    public void 添加_落盘_空格不存()
    {
        (LineConfigStore lines, SoloEditorViewModel ed, string lineId, string file) = NewEditor();
        ed.Begin(lineId, null);
        ed.SelectedRouteId = "free1";
        ed.Fields[1].VariableId = "free1-v1";

        Assert.IsNull(ed.Save());

        SoloDeviceInfo added = new LineConfigStore(null, file).Get(lineId).Solo.Single(s => s.RouteId == "free1");
        CollectionAssert.AreEqual(new[] { "free1-v1" }, added.FieldVariableIds);
    }

    [TestMethod]
    public void 编辑只改字段_移除只解除归属()
    {
        (LineConfigStore lines, SoloEditorViewModel ed, string lineId, string file) = NewEditor();

        ed.Begin(lineId, "solo1");
        ed.Fields[0].VariableId = "solo1-v1";
        Assert.IsNull(ed.Save());
        CollectionAssert.AreEqual(new[] { "solo1-v1" }, lines.Get(lineId).Solo.Single().FieldVariableIds);

        ed.Begin(lineId, "solo1");
        Assert.IsNull(ed.Remove());

        Assert.IsEmpty(new LineConfigStore(null, file).Get(lineId).Solo);
    }

    [TestMethod]
    public void 弹窗开着时同一台被别处加进本线_不重复添加()
    {
        (LineConfigStore lines, SoloEditorViewModel ed, string lineId, _) = NewEditor();
        ed.Begin(lineId, null);
        ed.SelectedRouteId = "free1";

        lines.UpdateLine(lineId, l => l.Solo.Add(new SoloDeviceInfo { RouteId = "free1" }));

        Assert.IsNotNull(ed.Save());
        Assert.AreEqual(1, lines.Get(lineId).Solo.Count(s => s.RouteId == "free1"));
    }
}
