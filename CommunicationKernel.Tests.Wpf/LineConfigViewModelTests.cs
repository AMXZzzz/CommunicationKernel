#nullable disable

// -----------------------------------------------------------------------------
// 文件: LineConfigViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住产线配置页里那些「配错了也看不出来」的规则。
//
// 为什么值得测:
//   这一页产出的是 MES 控制下发的依据。它配错的代价不落在本页上——
//   本页永远是一片正常的绿色，代价要到监控页按下启动、某台 PLC 没动，
//   或者更糟：另一台不该动的 PLC 动了，才会显现。
//
//   下面每一条都对应一个「界面上看不出异常」的失效：
//     · 换线之后工站下标还指着旧线的位置；
//     · 换线主控之后点位还指向旧设备的变量；
//     · 删掉参数之后工站上那条绑定还留着；
//     · 报警规则换了变量，比较方式却还是上一个类型的。
//
//   XAML 本身在这里无法验证（没有桌面自动化），所以规则一律放在 ViewModel 里，
//   由这些用例覆盖。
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
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class LineConfigViewModelTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("line-config");

    // =========================================================================
    // 替身
    // =========================================================================

    /// <summary>一张可以随意添条目的变量表。</summary>
    private sealed class FakeVars : IVariableService
    {
        private readonly List<VariableItem> _items = new();

        public event Action VariablesChanged { add { } remove { } }
        public IReadOnlyList<VariableItem> Variables => _items;

        /// <summary>加一条变量。</summary>
        /// <param name="id">变量 Id。</param>
        /// <param name="routeId">所属设备。</param>
        /// <param name="type">数据类型，决定报警能选哪些比较方式。</param>
        public void Seed(string id, string routeId, VariableDataType type = VariableDataType.Int16) =>
            _items.Add(new VariableItem
            {
                Id = id,
                DeviceId = routeId,
                Name = id,
                Address = "DT100",
                DataType = type,
                Access = VariableAccess.ReadWrite,
            });

        public void Add(VariableItem item) { }
        public void Update(VariableItem item) { }
        public void Remove(string id) { }

        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct) =>
            Task.FromResult(new HostingOperationResult(true, "", ""));
    }

    /// <summary>一张设备表。</summary>
    private sealed class FakeDevs : IDeviceService
    {
        private readonly List<DeviceListItem> _items = new();

        public event Action<string> OperationFailed { add { } remove { } }
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved { add { } remove { } }
        public event Action<DeviceStatusUpdate> DeviceStatusChanged { add { } remove { } }

        public void Seed(string routeId) =>
            _items.Add(new DeviceListItem
            {
                Device = new DeviceInfo { Id = routeId, Name = routeId, IsConnected = true },
                PresentOnHost = true,
            });

        public IReadOnlyList<DeviceListItem> Snapshot() => _items;
        public void Load() { }
        public void Add(DeviceInfo info) { }
        public void Update(DeviceInfo info) { }
        public void Remove(string id) { }
        public Task ConnectAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public void Disconnect(string id) { }
    }

    /// <summary>一套现建现用的配置页环境，用完删掉临时配置文件。</summary>
    private sealed class Rig : IDisposable
    {
        public string File { get; }
        public LineConfigStore Store { get; }
        public FakeVars Vars { get; } = new();
        public FakeDevs Devs { get; } = new();
        public LineConfigViewModel Vm { get; }

        /// <param name="devices">要预置几台设备，命名 dev1..devN。</param>
        public Rig(int devices = 3)
        {
            File = System.IO.Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");

            for (int i = 1; i <= devices; i++)
            {
                string r = "dev" + i;
                Devs.Seed(r);

                // 每台设备给几条变量，点位下拉才有东西可选
                Vars.Seed(r + "-state", r);
                Vars.Seed(r + "-start", r);
                Vars.Seed(r + "-stop", r);
                Vars.Seed(r + "-reset", r);
                Vars.Seed(r + "-coil", r, VariableDataType.Bool);
            }

            Store = new LineConfigStore(null, File);
            Vm = new LineConfigViewModel(Store, Devs, Vars);
        }

        /// <summary>建一条带 n 个工站的线并选中它。</summary>
        /// <param name="stations">工站数。</param>
        /// <returns>建好的产线。</returns>
        public LineInfo NewLine(int stations)
        {
            Vm.AddLineCommand.Execute(null);
            LineInfo line = Vm.SelectedLine;

            for (int i = 1; i <= stations; i++)
            {
                Vm.AddRouteId = "dev" + i;
                Vm.AddStationCommand.Execute(null);
            }

            return line;
        }

        public void Dispose()
        {
            Vm.Dispose();
            try { System.IO.File.Delete(File); } catch { }
        }
    }

    // =========================================================================
    // 产线与工站
    // =========================================================================

    /// <summary>新建产线之后就选中它，且面板回到整线。</summary>
    [TestMethod]
    public void AddLine_SelectsItAndShowsTheLinePanel()
    {
        using Rig r = new();

        r.Vm.AddLineCommand.Execute(null);

        Assert.IsNotNull(r.Vm.SelectedLine);
        Assert.AreEqual(LinePanel.Line, r.Vm.Panel);
        Assert.HasCount(1, r.Vm.Lines);
    }

    /// <summary>
    /// 换一条产线之后，工站下标必须归零。
    /// </summary>
    /// <remarks>
    /// 不归零的话，右侧面板会对着一条越界索引画，或者更糟——
    /// 画出另一条线上恰好同号的那一站，而标题写的是新线的名字。
    /// 在那个界面上改点位，改的是另一条产线的设备。
    /// </remarks>
    [TestMethod]
    public void SwitchingLines_ClearsTheStationIndex()
    {
        using Rig r = new();

        LineInfo first = r.NewLine(3);
        LineInfo second = r.NewLine(1);

        // 回到第一条线，选中它的第 3 站
        r.Vm.SelectedLine = first;
        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[2]);
        Assert.AreEqual(2, r.Vm.SelectedStationIndex);

        // 切到只有一站的第二条线：下标 2 在这里根本不存在
        r.Vm.SelectedLine = second;

        Assert.AreEqual(-1, r.Vm.SelectedStationIndex, "换线之后还指着上一条线的第 3 站");
        Assert.IsNull(r.Vm.SelectedStation);
        Assert.AreEqual(LinePanel.Line, r.Vm.Panel);
    }

    /// <summary>
    /// 同一台设备不能在一条线上加两次。
    /// </summary>
    /// <remarks>
    /// 加两次的话整线启停会给它发两遍。脉冲点位上这意味着第二帧的「写 1」
    /// 可能落在第一帧的「写 0」之后，于是点位被永久置 1，
    /// 下一次上升沿再也来不了——而界面上两张卡片都是正常的绿色。
    /// </remarks>
    [TestMethod]
    public void AddStation_RefusesADeviceAlreadyOnTheLine()
    {
        using Rig r = new();
        r.NewLine(2);

        r.Vm.AddRouteId = "dev1";

        Assert.IsFalse(
            r.Vm.AddStationCommand.CanExecute(null),
            "dev1 已经在这条线上了，还能再加一次");

        r.Vm.AddRouteId = "dev3";
        Assert.IsTrue(r.Vm.AddStationCommand.CanExecute(null), "没在线上的设备该能加");
    }

    /// <summary>前移后移改的就是工艺顺序，且选中跟着那一站走。</summary>
    [TestMethod]
    public void MoveStation_ReordersAndKeepsTheSelectionOnIt()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(3);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[2]);
        StationInfo moved = r.Vm.SelectedStation;

        r.Vm.MoveStationUpCommand.Execute(null);

        Assert.AreEqual(1, r.Vm.SelectedStationIndex, "选中没跟着挪动的那一站走");
        Assert.AreSame(moved, line.Stations[1]);
        Assert.AreSame(moved, r.Vm.SelectedStation);
    }

    /// <summary>拖动：第 1 站拖到第 3 站的位置，工艺顺序跟着变。</summary>
    [TestMethod]
    public void MoveStationTo_ReordersLikeDragAndDrop()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(3);
        StationInfo first = line.Stations[0], second = line.Stations[1], third = line.Stations[2];

        r.Vm.MoveStationTo(0, 2);

        CollectionAssert.AreEqual(new[] { second, third, first }, line.Stations);
        Assert.AreEqual("1", r.Vm.StationCards[0].Seq, "工位号按新顺序重排");
        Assert.IsTrue(r.Vm.Dirty, "拖动改的是配置，要提示保存");
    }

    /// <summary>
    /// 拖的不是选中的那一站：选中仍然是<b>那一台</b>，而不是原来那个序号。
    /// </summary>
    /// <remarks>
    /// 选中第 2 站、把第 1 站拖到最后——原来的第 2 站往前挪成了第 1 站。
    /// 按序号记选中的话，右侧面板会悄悄换成另一台设备，而人正对着它改点位。
    /// </remarks>
    [TestMethod]
    public void MoveStationTo_KeepsTheSameDeviceSelected_WhenAnotherOneIsDragged()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(3);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[1]);
        StationInfo selected = r.Vm.SelectedStation;

        r.Vm.MoveStationTo(0, 2);

        Assert.AreSame(selected, r.Vm.SelectedStation, "选中换成了另一台设备");
        Assert.AreEqual(0, r.Vm.SelectedStationIndex);
    }

    /// <summary>越界、原地放下都不算一次修改。</summary>
    [TestMethod]
    public void MoveStationTo_IgnoresNoOpsAndOutOfRange()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(2);
        r.Vm.SaveCommand.Execute(null);
        StationInfo[] before = line.Stations.ToArray();

        r.Vm.MoveStationTo(1, 1);
        r.Vm.MoveStationTo(-1, 0);
        r.Vm.MoveStationTo(0, 5);

        CollectionAssert.AreEqual(before, line.Stations);
        Assert.IsFalse(r.Vm.Dirty, "什么都没变，不该显示有未保存的修改");
    }

    // =========================================================================
    // 可下发参数
    // =========================================================================

    /// <summary>
    /// 点一次「添加参数」界面就多一行——此前绑的是普通 List，加了也不显示。
    /// </summary>
    [TestMethod]
    public void AddParam_ShowsUpInTheBoundCollectionImmediately()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.AddParamCommand.Execute(null);
        r.Vm.AddParamCommand.Execute(null);

        Assert.HasCount(2, r.Vm.LineParams);
        Assert.AreEqual(2, r.Vm.ParamCount);
        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.ParamHeaderVisibility);

        r.Vm.RemoveParamCommand.Execute(r.Vm.LineParams[0]);
        Assert.HasCount(1, r.Vm.LineParams);
    }

    /// <summary>有参数一个工站都没选变量时要提示：那个参数在 MES 页下发不了。</summary>
    [TestMethod]
    public void ParamUnboundWarning_ShowsUntilSomeStationPicksAVariable()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(2);

        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.ParamUnboundVisibility, "没有参数时不提示");

        r.Vm.AddParamCommand.Execute(null);
        LineParam p = line.Params[0];
        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.ParamUnboundVisibility);

        line.Stations[1].Params.Add(new ParamBind { ParamId = p.Id, VariableId = "dev2-state" });
        r.Vm.Touch();
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.ParamUnboundVisibility,
            "有一站选了变量，这个参数就能下发了");
    }

    /// <summary>第一站不能再往前，最后一站不能再往后。</summary>
    [TestMethod]
    public void MoveStation_StopsAtBothEnds()
    {
        using Rig r = new();
        r.NewLine(2);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        Assert.IsFalse(r.Vm.MoveStationUpCommand.CanExecute(null));

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[1]);
        Assert.IsFalse(r.Vm.MoveStationDownCommand.CanExecute(null));
    }

    /// <summary>
    /// 删完一站之后选中它后面那一站。
    /// </summary>
    /// <remarks>
    /// 一律退回「未选」会把人踢回整线面板，而删工站通常是连着删几个。
    /// </remarks>
    [TestMethod]
    public void RemoveStation_SelectsTheNextOne()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(3);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        StationInfo second = line.Stations[1];

        r.Vm.RemoveStationCommand.Execute(null);

        Assert.HasCount(2, line.Stations);
        Assert.AreSame(second, r.Vm.SelectedStation, "删完第 1 站之后没选中原来的第 2 站");
    }

    /// <summary>删掉最后一站时往前退一位，而不是越界。</summary>
    [TestMethod]
    public void RemovingTheLastStation_StepsBack()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(2);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[1]);
        r.Vm.RemoveStationCommand.Execute(null);

        Assert.AreEqual(0, r.Vm.SelectedStationIndex);
        Assert.AreSame(line.Stations[0], r.Vm.SelectedStation);
    }

    /// <summary>删光之后回到整线面板，且不再有选中工站。</summary>
    [TestMethod]
    public void RemovingEveryStation_FallsBackToTheLinePanel()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        r.Vm.RemoveStationCommand.Execute(null);

        Assert.AreEqual(-1, r.Vm.SelectedStationIndex);
        Assert.IsNull(r.Vm.SelectedStation);
        Assert.AreEqual(LinePanel.Line, r.Vm.Panel);
    }

    // =========================================================================
    // 线主控
    // =========================================================================

    /// <summary>
    /// 换线主控要把整线状态点位和产线报警的变量一并作废。
    /// </summary>
    /// <remarks>
    /// 它们指的是<b>旧那台设备</b>上的变量。留着比清掉更危险：
    /// 界面会显示成已配好，而那个 Id 在新设备上根本不存在——
    /// 监控页读它只会一直读不到，看上去和「设备掉线」一模一样。
    /// </remarks>
    [TestMethod]
    public void ChangingTheController_VoidsPointsThatPointedAtTheOldDevice()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        line.ControllerRouteId = "dev1";
        line.State.VariableId = "dev1-state";
        line.Alarms.Add(new AlarmRule { VariableId = "dev1-start", Title = "整线报警" });

        line.ControllerRouteId = "dev2";
        r.Vm.ChangeController();

        Assert.IsEmpty(line.State.VariableId, "整线状态点位还指着旧线主控的变量");
        Assert.IsEmpty(line.Alarms[0].VariableId, "产线报警还判着旧线主控的变量");
    }

    /// <summary>换完线主控，变量下拉换成新设备的。</summary>
    [TestMethod]
    public void ChangingTheController_RefillsTheVariableList()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        line.ControllerRouteId = "dev2";
        r.Vm.ChangeController();

        // 第一项固定是「— 未选择 —」，其余都必须属于 dev2
        Assert.IsGreaterThan(1, r.Vm.ControllerVariables.Count, "换完线主控之后下拉是空的");
        Assert.IsTrue(
            r.Vm.ControllerVariables.Skip(1).All(v => v.VariableId.StartsWith("dev2-", StringComparison.Ordinal)),
            "下拉里还混着别台设备的变量");
    }

    /// <summary>没选线主控时说「由工站推导」，而不是留一排空下拉。</summary>
    [TestMethod]
    public void WithoutAController_TheHintReplacesThePointRow()
    {
        using Rig r = new();
        r.NewLine(1);

        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.NoControllerHintVisibility);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.ControllerStateVisibility);
    }

    // =========================================================================
    // 可下发参数
    // =========================================================================

    /// <summary>
    /// 删掉参数时，各工站上指向它的绑定要一并清掉。
    /// </summary>
    /// <remarks>
    /// 留着的话，下次新增参数若恰好撞上同一个 Id，这条旧绑定会突然复活，
    /// 把值写到一条谁也没指定过的变量上。
    /// </remarks>
    [TestMethod]
    public void RemovingAParam_AlsoDropsEveryStationBinding()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(2);

        r.Vm.AddParamCommand.Execute(null);
        LineParam p = line.Params[0];

        foreach (StationInfo st in line.Stations)
            st.Params.Add(new ParamBind { ParamId = p.Id, VariableId = st.RouteId + "-start" });

        r.Vm.RemoveParamCommand.Execute(p);

        Assert.IsEmpty(line.Params);
        foreach (StationInfo st in line.Stations)
            Assert.IsEmpty(st.Params, "参数删了，工站上那条绑定还留着");
    }

    // =========================================================================
    // 报警规则
    // =========================================================================

    /// <summary>
    /// 报警规则换了变量之后，不适用的比较方式要自动纠正。
    /// </summary>
    /// <remarks>
    /// 原来判的是一个报警字（「第 3 位 = 1」），改成一个线圈之后那个条件就
    /// 无从谈起了。不纠正的话，下拉里会显示一个不在选项中的值——
    /// WPF 把 SelectedValue 显示成空白，而存下去的仍是旧的 Op，
    /// 界面和配置从此对不上。
    /// </remarks>
    [TestMethod]
    public void PointingARuleAtACoil_FixesAnInapplicableOperator()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        r.Vm.AddStationAlarmCommand.Execute(null);

        AlarmRuleItem item = r.Vm.StationAlarms[0];
        item.Op = AlarmOp.BitSet;

        // dev1-coil 是线圈，位比较对它无从谈起
        item.VariableId = "dev1-coil";

        Assert.AreNotEqual(AlarmOp.BitSet, item.Op, "换成线圈之后还留着位比较");
        Assert.IsTrue(
            AlarmOpInfo.Applies(item.Op, "Bool"),
            "纠正后的比较方式对线圈仍然不适用");
    }

    /// <summary>
    /// 比较方式的可选项跟着变量类型走，不是固定八种。
    /// </summary>
    /// <remarks>
    /// 全列出来会让人给线圈选「值 &lt;」这种永远不成立的条件，
    /// 而配完之后界面上看不出任何异常——要等到现场该报的警一直不报才会发现。
    /// </remarks>
    [TestMethod]
    public void TheOperatorListNarrowsToWhatTheVariableSupports()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        r.Vm.AddStationAlarmCommand.Execute(null);

        AlarmRuleItem item = r.Vm.StationAlarms[0];

        item.VariableId = "dev1-coil";
        Assert.HasCount(2, item.Ops, "线圈只该有接通与断开两种");

        item.VariableId = "dev1-start";
        Assert.IsGreaterThan(2, item.Ops.Count, "整数该比线圈多出位比较与值比较");
    }

    /// <summary>线圈的通断不需要操作数，输入框要收起来。</summary>
    /// <remarks>还留一个空框在那儿，会让人以为漏填了什么。</remarks>
    [TestMethod]
    public void CoilConditions_HideTheOperandBox()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        r.Vm.AddStationAlarmCommand.Execute(null);

        AlarmRuleItem item = r.Vm.StationAlarms[0];
        item.VariableId = "dev1-coil";

        Assert.AreEqual(System.Windows.Visibility.Collapsed, item.OperandVisibility);

        item.VariableId = "dev1-start";
        item.Op = AlarmOp.Greater;
        Assert.AreEqual(System.Windows.Visibility.Visible, item.OperandVisibility);
    }

    /// <summary>
    /// 没选线主控时不能加产线报警：加出来的那一行变量下拉永远是空的。与 Web 端一致。
    /// </summary>
    [TestMethod]
    public void AddLineAlarm_RequiresController()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        Assert.IsFalse(r.Vm.AddLineAlarmCommand.CanExecute(null), "没有线主控，按钮应当不可用");
        r.Vm.AddLineAlarmCommand.Execute(null);
        Assert.IsEmpty(line.Alarms, "绕过按钮直接执行也不能加出一条选不了变量的规则");

        line.ControllerRouteId = "dev1";
        Assert.IsTrue(r.Vm.AddLineAlarmCommand.CanExecute(null));
        r.Vm.AddLineAlarmCommand.Execute(null);
        Assert.HasCount(1, line.Alarms);
    }

    /// <summary>删报警时产线级与工站级都要能删掉。</summary>
    [TestMethod]
    public void RemoveAlarm_HandlesBothLevels()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);
        line.ControllerRouteId = "dev1";   // 产线报警判的是线主控上的变量，先选线主控

        r.Vm.AddLineAlarmCommand.Execute(null);
        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);
        r.Vm.AddStationAlarmCommand.Execute(null);

        Assert.HasCount(1, line.Alarms);
        Assert.HasCount(1, line.Stations[0].Alarms);

        r.Vm.RemoveAlarmCommand.Execute(line.Alarms[0]);
        r.Vm.RemoveAlarmCommand.Execute(line.Stations[0].Alarms[0]);

        Assert.IsEmpty(line.Alarms);
        Assert.IsEmpty(line.Stations[0].Alarms);
    }

    // =========================================================================
    // 变量过滤
    // =========================================================================

    /// <summary>
    /// 工站的点位下拉只列该站自己设备的变量。
    /// </summary>
    /// <remarks>
    /// 按 RouteId 过滤不是为了列表短一点：把别台设备的变量选进来，
    /// 下发时会写到另一台 PLC 上去，而界面上看不出任何异常——
    /// 点位显示「已选」，颜色也是正常的。
    /// </remarks>
    [TestMethod]
    public void StationVariables_AreFilteredToThatStationsDevice()
    {
        using Rig r = new();
        r.NewLine(3);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[1]);

        Assert.IsGreaterThan(1, r.Vm.StationVariables.Count, "第 2 站的变量下拉是空的");
        Assert.IsTrue(
            r.Vm.StationVariables.Skip(1).All(v => v.VariableId.StartsWith("dev2-", StringComparison.Ordinal)),
            "下拉里混进了别台设备的变量");
    }

    /// <summary>
    /// 下拉第一项永远是「未选择」。
    /// </summary>
    /// <remarks>
    /// 没有这一项就没法把一个已选的点位改回未选——而配错了要撤销是常事。
    /// </remarks>
    [TestMethod]
    public void EveryVariableList_StartsWithAnUnselectEntry()
    {
        using Rig r = new();
        r.NewLine(1);

        r.Vm.SelectStationCommand.Execute(r.Vm.StationCards[0]);

        Assert.IsEmpty(r.Vm.StationVariables[0].VariableId);
    }

    // =========================================================================
    // 摘要
    // =========================================================================

    /// <summary>未选点位的提示要说清是哪一站缺什么，不只报个总数。</summary>
    /// <remarks>
    /// 只报总数的话，看完还是得一张张卡片翻过去，
    /// 而现场配线的人手上往往还拿着别的东西。
    /// </remarks>
    [TestMethod]
    public void UnboundWarning_NamesTheStationAndWhatItIsMissing()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        // 只选上状态和启动，留下停止与复位
        line.Stations[0].State.VariableId = "dev1-state";
        line.Stations[0].Start.VariableId = "dev1-start";
        r.Vm.Touch();

        StringAssert.Contains(r.Vm.UnboundWarning, "dev1");
        StringAssert.Contains(r.Vm.UnboundWarning, "停止");
        StringAssert.Contains(r.Vm.UnboundWarning, "复位");
        Assert.DoesNotContain("启动", r.Vm.UnboundWarning, "启动已经选了，不该报它缺");
    }

    /// <summary>四个点位都选好之后不再有未选提示。</summary>
    [TestMethod]
    public void AllPointsBound_ClearsTheWarning()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        StationInfo st = line.Stations[0];
        st.State.VariableId = "dev1-state";
        st.Start.VariableId = "dev1-start";
        st.Stop.VariableId = "dev1-stop";
        st.Reset.VariableId = "dev1-reset";
        r.Vm.Touch();

        Assert.IsEmpty(r.Vm.UnboundWarning);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.UnboundWarningVisibility);
        StringAssert.Contains(r.Vm.LineSummary, "点位已选全");
    }

    /// <summary>设备被删之后，卡片说「已删除」，而不是把这一站悄悄丢掉。</summary>
    /// <remarks>
    /// 设备误删再加回来是常见操作，而工站上那几个点位是一条条选出来的。
    /// 自动删站的话，人加回设备后会发现产线少了一站，且没有任何记录。
    /// </remarks>
    [TestMethod]
    public void AMissingDevice_ShowsAsDeletedInsteadOfDroppingTheStation()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(1);

        line.Stations[0].RouteId = "已经没有这台了";
        r.Vm.Touch();

        Assert.HasCount(1, line.Stations, "设备没了就把工站也删了");
        StringAssert.Contains(r.Vm.StationCards[0].Name, "已删除");
    }

    // =========================================================================
    // 存盘
    // =========================================================================

    /// <summary>改动会标脏，保存之后不再脏。</summary>
    [TestMethod]
    public void Saving_ClearsTheDirtyFlag()
    {
        using Rig r = new();
        r.NewLine(1);

        Assert.IsTrue(r.Vm.Dirty, "加了工站却没标脏");

        r.Vm.SaveCommand.Execute(null);

        Assert.IsFalse(r.Vm.Dirty);
        Assert.IsTrue(System.IO.File.Exists(r.File), "保存之后磁盘上没有配置文件");
    }

    /// <summary>重新载入会丢掉未保存的改动，并保住当前选的那条线。</summary>
    [TestMethod]
    public void Reload_DropsUnsavedEditsButKeepsTheSelectedLine()
    {
        using Rig r = new();
        LineInfo line = r.NewLine(2);
        string id = line.Id;

        r.Vm.SaveCommand.Execute(null);

        // 存盘之后再加一站，然后重新载入
        r.Vm.AddRouteId = "dev3";
        r.Vm.AddStationCommand.Execute(null);
        Assert.HasCount(3, r.Vm.SelectedLine.Stations);

        r.Vm.ReloadCommand.Execute(null);

        Assert.AreEqual(id, r.Vm.SelectedLine.Id, "重新载入之后选到了别的线上");
        Assert.HasCount(2, r.Vm.SelectedLine.Stations, "未保存的那一站没有被丢掉");
        Assert.IsFalse(r.Vm.Dirty);
    }
}
