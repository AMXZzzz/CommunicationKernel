#nullable disable

// -----------------------------------------------------------------------------
// 文件: MesMonitorViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住监控页每秒刷新时「不该被刷掉的东西」。
//
// 为什么值得测:
//   这一页每秒重取一次快照。刷新写得粗一点，功能看上去全都正常，
//   只有在人正好在操作时才出问题——而那恰恰是唯一要紧的时刻：
//     · 参数输入框被刷新覆盖：打字打到一半字没了，且只在打字慢时出现；
//     · 报警按下标对齐：一条报警清除之后，剩下那条的详情变成别人的内容，
//       而标题看起来没变，人照着错的详情去处理；
//     · 参数按下标对齐：配置页删掉中间一个参数，第 3 个参数的输入值
//       会被移花接木到第 2 个上，然后写进 PLC。
//
//   这些都不会抛异常，也不会在日志里留下任何痕迹。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using CommunicationKernel.UI.Wpf.Core.Models;
using CommunicationKernel.UI.Wpf.Services.Mes;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class MesMonitorViewModelTests
{
    // =========================================================================
    // 替身
    // =========================================================================

    /// <summary>一份可以随意摆布的快照。</summary>
    private sealed class FakeSource : IMesDataSource
    {
        /// <summary>下一次 Snapshot() 要返回的内容。</summary>
        public MesSnapshot Next { get; set; } = new MesSnapshot();

        /// <summary>被确认过的报警 Id。</summary>
        public List<string> Acked { get; } = new();

        /// <summary>被整线确认过的产线名。</summary>
        public List<string> AckedLines { get; } = new();

        public MesSnapshot Snapshot() => Next;
        public void Acknowledge(string alarmId) => Acked.Add(alarmId);
        public void AcknowledgeLine(string lineName) => AckedLines.Add(lineName);
    }

    /// <summary>一个只记账、不真下发的控制服务。</summary>
    private sealed class FakeControl : IMesControlService
    {
        /// <summary>按先后顺序记下的下发，形如「line1/-1/Start」。</summary>
        public List<string> Sent { get; } = new();

        /// <summary>按先后顺序记下的参数下发，形如「p1=280」。</summary>
        public List<string> Params { get; } = new();

        /// <summary>参数下发是否一律失败，用来验失败路径。</summary>
        public bool FailParams { get; set; }

        /// <summary>当前保持；由用例直接摆布。</summary>
        public List<MesHold> HoldList { get; } = new();

        public event Action Changed { add { } remove { } }
        public IReadOnlyList<MesHold> Holds => HoldList;

        public Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command)
        {
            Sent.Add(lineId + "/" + stationIndex + "/" + command);

            return Task.FromResult(new MesControlOutcome {
                Level = MesOutcomeLevel.Ok,
                Message = "已下发",
            });
        }

        public Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value)
        {
            Params.Add(paramId + "=" + value);

            return Task.FromResult(FailParams
                ? new MesControlOutcome { Level = MesOutcomeLevel.Error, Message = "写入失败" }
                : new MesControlOutcome { Level = MesOutcomeLevel.Ok, Message = "已写入" });
        }

        public void CancelHold(string lineId) => HoldList.RemoveAll(h => h.LineId == lineId);
    }

    // =========================================================================
    // 造数据
    // =========================================================================

    /// <summary>造一条带 n 个工站的线。</summary>
    /// <param name="id">产线 Id。</param>
    /// <param name="stations">工站数。</param>
    /// <returns>产线快照。</returns>
    private static MesLine Line(string id, int stations)
    {
        List<MesStation> list = new();
        for (int i = 0; i < stations; i++)
        {
            list.Add(new MesStation {
                Id = id + "-st" + i,
                Index = i,
                Name = "工站" + (i + 1),
                State = MesState.Run,
                Online = true,
                Controls = new MesControls {
                    Start = new MesControlCheck { Allowed = true, Reason = "写 DT100" },
                    Stop = new MesControlCheck { Allowed = true, Reason = "写 DT101" },
                    Reset = new MesControlCheck { Allowed = true, Reason = "写 DT102" },
                },
            });
        }

        return new MesLine {
            Id = id,
            Name = id.ToUpperInvariant(),
            State = MesState.Run,
            Stations = list,
            Controls = new MesControls {
                Start = new MesControlCheck { Allowed = true, Reason = "向 " + stations + " 个工站下发" },
                Stop = new MesControlCheck { Allowed = true, Reason = "向 " + stations + " 个工站下发" },
                Reset = new MesControlCheck { Allowed = true, Reason = "向 " + stations + " 个工站下发" },
            },
        };
    }

    /// <summary>造一条报警。</summary>
    /// <param name="id">报警 Id。</param>
    /// <param name="lineId">所属产线。</param>
    /// <param name="title">标题。</param>
    /// <returns>报警快照。</returns>
    private static MesAlarm Alarm(string id, string lineId, string title) => new MesAlarm {
        Id = id,
        LineId = lineId,
        LineName = lineId.ToUpperInvariant(),
        Title = title,
        Severity = MesSeverity.Critical,
        StationIndex = 0,
        StationName = "工站1",
        RaisedAt = "08:30:00",
        DurationText = "00:01:00",
    };

    /// <summary>造一个参数。</summary>
    /// <param name="id">参数 Id。</param>
    /// <param name="name">参数名。</param>
    /// <param name="bound">指定了它的工站数。</param>
    /// <returns>参数快照。</returns>
    private static MesParam Param(string id, string name, int bound = 2) => new MesParam {
        Id = id,
        Name = name,
        Unit = "mm",
        BoundCount = bound,
        ValueText = "250.0",
    };

    /// <summary>一套现建现用的监控页环境。</summary>
    private sealed class Rig : IDisposable
    {
        public FakeSource Src { get; } = new();
        public FakeControl Ctl { get; } = new();
        public MesMonitorViewModel Vm { get; }

        public Rig(MesSnapshot first = null)
        {
            Src.Next = first ?? new MesSnapshot { Lines = new[] { Line("line1", 3) } };
            Vm = new MesMonitorViewModel(Src, Ctl);
        }

        /// <summary>换一份快照并刷新。</summary>
        /// <param name="snap">新快照。</param>
        public void Push(MesSnapshot snap)
        {
            Src.Next = snap;
            Vm.Refresh();
        }

        public void Dispose() => Vm.Dispose();
    }

    // =========================================================================
    // 空状态
    // =========================================================================

    /// <summary>一条产线都没有时显示引导，而不是画一条空线。</summary>
    /// <remarks>
    /// 上一版这里摆着一整条虚构的 SMT 线，屏幕上没有任何线索表明它是假的。
    /// </remarks>
    [TestMethod]
    public void WithNoLines_ShowsTheEmptyState()
    {
        using Rig r = new(new MesSnapshot());

        Assert.IsFalse(r.Vm.HasLine);
        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.EmptyVisibility);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.BodyVisibility);
        Assert.IsEmpty(r.Vm.Stations);
    }

    /// <summary>只有一条线时不显示产线选择器。</summary>
    [TestMethod]
    public void WithASingleLine_TheLineTabsAreHidden()
    {
        using Rig r = new();

        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.LineTabsVisibility);

        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 1), Line("line2", 1) } });

        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.LineTabsVisibility);
    }

    // =========================================================================
    // 就地刷新
    // =========================================================================

    /// <summary>
    /// 刷新<b>不碰</b>参数输入框。
    /// </summary>
    /// <remarks>
    /// 这一页每秒刷一次。输入值是用户的状态，被刷掉的表现是
    /// 「打字打到一半字没了」——而且只在打字慢的时候出现，非常难查。
    /// </remarks>
    [TestMethod]
    public void Refreshing_DoesNotTouchWhatTheOperatorIsTyping()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        ParamTile tile = r.Vm.Params[0];
        tile.Input = "28";

        // 十次刷新，模拟人打字打了十秒
        for (int i = 0; i < 10; i++) r.Vm.Refresh();

        Assert.AreEqual("28", tile.Input, "输入框被刷新覆盖了");
        Assert.AreSame(tile, r.Vm.Params[0], "参数行被整体重建，输入框会跟着换掉");
    }

    /// <summary>刷新只更新回显，回显与输入是两回事。</summary>
    [TestMethod]
    public void Refreshing_UpdatesTheEchoButNotTheInput()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.Vm.Params[0].Input = "300";

        MesLine l2 = Line("line1", 2);
        MesParam p2 = Param("p1", "轨道宽度");
        p2.ValueText = "268.4";
        l2.Params = new[] { p2 };
        r.Push(new MesSnapshot { Lines = new[] { l2 } });

        Assert.AreEqual("268.4", r.Vm.Params[0].ValueText, "回显没跟着刷新走");
        Assert.AreEqual("300", r.Vm.Params[0].Input, "输入被回显覆盖了");
    }

    /// <summary>
    /// 参数按 Id 对齐，不按下标。
    /// </summary>
    /// <remarks>
    /// 配置页删掉中间一个参数之后，按下标对齐会把第 3 个参数的输入值
    /// 移花接木到第 2 个上——然后那个值会被写进 PLC。
    /// </remarks>
    [TestMethod]
    public void ParamsAreMatchedById_NotByPosition()
    {
        MesLine l = Line("line1", 1);
        l.Params = new[] { Param("p1", "宽度"), Param("p2", "速度"), Param("p3", "温度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.Params.First(t => t.Id == "p3").Input = "180";

        // 删掉中间那个
        MesLine l2 = Line("line1", 1);
        l2.Params = new[] { Param("p1", "宽度"), Param("p3", "温度") };
        r.Push(new MesSnapshot { Lines = new[] { l2 } });

        Assert.HasCount(2, r.Vm.Params);

        ParamTile p3 = r.Vm.Params.First(t => t.Id == "p3");
        Assert.AreEqual("180", p3.Input, "输入值被挪到了别的参数上");

        ParamTile p1 = r.Vm.Params.First(t => t.Id == "p1");
        Assert.IsEmpty(p1.Input, "别的参数上凭空多出一个输入值");
    }

    /// <summary>
    /// 报警按 Id 对齐，不按下标。
    /// </summary>
    /// <remarks>
    /// 按下标的话，一条报警清除之后，剩下那条的详情会变成别人的内容，
    /// 而标题看起来没变——人照着错的详情去处理。
    /// </remarks>
    [TestMethod]
    public void AlarmsAreMatchedById_NotByPosition()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG"), Alarm("a2", "line1", "飞达缺料") },
        });

        AlarmTile second = r.Vm.Alarms.First(a => a.Id == "a2");

        // 第一条清除了
        r.Push(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { Alarm("a2", "line1", "飞达缺料") },
        });

        Assert.HasCount(1, r.Vm.Alarms);
        Assert.AreSame(second, r.Vm.Alarms[0], "剩下那条报警被换成了另一个对象");
        Assert.AreEqual("飞达缺料", r.Vm.Alarms[0].Title);
    }

    /// <summary>
    /// 一条新报警插到前面时，正在看的那条详情不能被顶包。
    /// </summary>
    /// <remarks>
    /// 报警按<b>配置顺序</b>产出，不是按发生时间——同一个工站上配在前面的规则
    /// 后来才成立时，新报警就会出现在已有报警的<b>前面</b>。
    /// <para>
    /// 按下标对齐时，那条已有报警的对象会被就地改写成新报警的内容。
    /// 人刚点开「飞达缺料」的详情，下一秒同一个面板上变成了「AOI NG」的内容，
    /// 而他并不知道自己看的已经不是刚才那条了——照着这份详情去处理的是另一台设备。
    /// </para>
    /// </remarks>
    [TestMethod]
    public void ANewAlarmJumpingAhead_DoesNotHijackTheOneBeingViewed()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { Alarm("a2", "line1", "飞达缺料") },
        });

        AlarmTile watching = r.Vm.Alarms.Single();
        r.Vm.Detail = watching;

        // a1 后来才成立，而它配在 a2 前面，于是排到了前面
        r.Push(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG"), Alarm("a2", "line1", "飞达缺料") },
        });

        Assert.HasCount(2, r.Vm.Alarms);
        Assert.AreSame(watching, r.Vm.Detail, "正在看的详情被换成了另一个对象");
        Assert.AreEqual("a2", r.Vm.Detail.Id, "详情的 Id 变了");
        Assert.AreEqual("飞达缺料", r.Vm.Detail.Title, "详情的内容被新报警顶包了");
    }

    /// <summary>
    /// 报警入口说的是最严重的那条，不是最早的那条。
    /// </summary>
    /// <remarks>
    /// 一条预警配在前面时，后来发生的严重报警会被压在下面——
    /// 而入口这一行往往是操作员唯一会看的地方。
    /// </remarks>
    [TestMethod]
    public void TheAlarmHeadline_ShowsTheMostSevereOne()
    {
        MesAlarm warn = Alarm("a1", "line1", "飞达缺料预警");
        warn.Severity = MesSeverity.Warning;

        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { warn, Alarm("a2", "line1", "AOI NG报警") },
        });

        Assert.AreEqual("AOI NG报警", r.Vm.AlarmHeadline);
        StringAssert.Contains(r.Vm.AlarmSummary, "严重 1");
        StringAssert.Contains(r.Vm.AlarmSummary, "预警 1");
    }

    /// <summary>工站按下标对齐——第 N 站永远是第 N 站，那就是工艺顺序。</summary>
    [TestMethod]
    public void StationsKeepTheirTilesAcrossRefreshes()
    {
        using Rig r = new();

        StationTile first = r.Vm.Stations[0];
        r.Vm.Refresh();

        Assert.AreSame(first, r.Vm.Stations[0], "工站卡片被整体重建");
        Assert.HasCount(3, r.Vm.Stations);
    }

    /// <summary>工站变多变少时集合跟着增减。</summary>
    [TestMethod]
    public void StationCountFollowsTheSnapshot()
    {
        using Rig r = new();
        Assert.HasCount(3, r.Vm.Stations);

        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 5) } });
        Assert.HasCount(5, r.Vm.Stations);

        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 1) } });
        Assert.HasCount(1, r.Vm.Stations);
    }

    /// <summary>
    /// 正在看的那条报警清除之后，详情要收起来。
    /// </summary>
    /// <remarks>
    /// 不收的话，面板会一直停在一条已经不存在的报警上，
    /// 而「确认」按钮点下去什么也不会发生。
    /// </remarks>
    [TestMethod]
    public void ClearingTheAlarmBeingViewed_ClosesTheDetail()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 1) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG") },
        });

        r.Vm.Detail = r.Vm.Alarms[0];
        Assert.IsNotNull(r.Vm.Detail);

        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 1) } });

        Assert.IsNull(r.Vm.Detail, "详情还停在一条已经清除的报警上");
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.DetailVisibility);
    }

    /// <summary>只显示当前产线的报警。</summary>
    [TestMethod]
    public void OnlyTheSelectedLinesAlarmsAreListed()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 1), Line("line2", 1) },
            Alarms = new[] { Alarm("a1", "line1", "甲线报警"), Alarm("a2", "line2", "乙线报警") },
        });

        Assert.HasCount(1, r.Vm.Alarms);
        Assert.AreEqual("a1", r.Vm.Alarms[0].Id);

        r.Vm.LineId = "line2";

        Assert.HasCount(1, r.Vm.Alarms);
        Assert.AreEqual("a2", r.Vm.Alarms[0].Id);
    }

    /// <summary>选中的产线被删之后，落到还在的那一条上，而不是空白。</summary>
    [TestMethod]
    public void RemovingTheSelectedLine_FallsBackToAnExistingOne()
    {
        using Rig r = new(new MesSnapshot { Lines = new[] { Line("line1", 1), Line("line2", 1) } });
        r.Vm.LineId = "line2";

        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 1) } });

        Assert.AreEqual("line1", r.Vm.LineId);
        Assert.IsTrue(r.Vm.HasLine);
    }

    // =========================================================================
    // 下发
    // =========================================================================

    /// <summary>整线下发带的是 -1，单站带的是该站序号。</summary>
    [TestMethod]
    public async Task LineAndStationCommandsCarryTheRightTarget()
    {
        using Rig r = new();

        r.Vm.StartCommand.Execute(null);
        r.Vm.StationStopCommand.Execute(r.Vm.Stations[2]);

        await Task.Yield();

        Assert.Contains("line1/-1/Start", r.Ctl.Sent);
        Assert.Contains("line1/2/Stop", r.Ctl.Sent);
    }

    /// <summary>关口说不能按时，按钮就不该能按。</summary>
    /// <remarks>
    /// 灰不灰由 MesControlGuard 说了算，本类不自己判——
    /// 自己判就是两套规则，监控页说能按，下发时关口说不行。
    /// </remarks>
    [TestMethod]
    public void BlockedControls_DisableTheButtons()
    {
        MesLine l = Line("line1", 2);
        l.Controls.Start = new MesControlCheck { Allowed = false, Reason = "3 站未配启停点位", Block = MesBlock.Unbound };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        Assert.IsFalse(r.Vm.StartCommand.CanExecute(null));
        Assert.IsTrue(r.Vm.StopCommand.CanExecute(null));
        StringAssert.Contains(r.Vm.StartReason, "未配启停点位");
    }

    /// <summary>参数下发把值交给控制服务，成功后清空输入框。</summary>
    /// <remarks>
    /// 不清的话那个值会一直留在框里，看起来像「当前设定值」——
    /// 而它其实只是上一次输入的残留。
    /// </remarks>
    [TestMethod]
    public async Task WritingAParam_SendsItAndClearsTheInput()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.Vm.Params[0].Input = " 280.5 ";

        r.Vm.WriteParamCommand.Execute(r.Vm.Params[0]);
        await Task.Yield();

        Assert.Contains("p1=280.5", r.Ctl.Params, "值没有去掉首尾空格就发出去了");
        Assert.IsEmpty(r.Vm.Params[0].Input);
    }

    /// <summary>
    /// 参数下发失败时<b>留着</b>输入值。
    /// </summary>
    /// <remarks>
    /// 清掉的话，人要对着回显把那个值重新敲一遍才能重试。
    /// </remarks>
    [TestMethod]
    public async Task AFailedParamWrite_KeepsTheValueForRetry()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.Ctl.FailParams = true;
        r.Vm.Params[0].Input = "280.5";

        r.Vm.WriteParamCommand.Execute(r.Vm.Params[0]);
        await Task.Yield();

        Assert.AreEqual("280.5", r.Vm.Params[0].Input, "失败之后把人刚填的值清掉了");
        Assert.AreEqual(MesOutcomeLevel.Error, r.Vm.OutcomeLevel);
    }

    /// <summary>空值不下发，并说清要填哪个参数。</summary>
    [TestMethod]
    public void AnEmptyParamValue_IsRefusedBeforeSending()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.WriteParamCommand.Execute(r.Vm.Params[0]);

        Assert.IsEmpty(r.Ctl.Params, "空值也发出去了");
        StringAssert.Contains(r.Vm.Outcome, "轨道宽度");
    }

    /// <summary>没有工站指定这个参数时不能下发，并说清去哪里指定。</summary>
    [TestMethod]
    public void AParamNoStationUses_CannotBeWritten()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度", bound: 0) };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        Assert.IsFalse(r.Vm.Params[0].CanWrite);
        StringAssert.Contains(r.Vm.Params[0].WriteHint, "产线配置");
    }

    // =========================================================================
    // 报警确认
    // =========================================================================

    /// <summary>确认一条报警时把它的 Id 交给数据源。</summary>
    [TestMethod]
    public void AckingAnAlarm_PassesItsId()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 1) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG") },
        });

        r.Vm.AckAlarmCommand.Execute(r.Vm.Alarms[0]);

        Assert.Contains("a1", r.Src.Acked);
    }

    /// <summary>没有报警时「全部确认」不该能按。</summary>
    [TestMethod]
    public void WithNoAlarms_AckAllIsDisabled()
    {
        using Rig r = new();

        Assert.IsFalse(r.Vm.AckAllCommand.CanExecute(null));
    }

    // =========================================================================
    // 指令保持
    // =========================================================================

    /// <summary>
    /// 保持横幅把启动与停止<b>分开报</b>。
    /// </summary>
    /// <remarks>
    /// 合成一个「保持 N 站」会让操作员以为整条线都在往同一个方向走，
    /// 而整线按了启动、又把其中一站单独按停之后，这条线上同时存在两种
    /// 相反的意图。
    /// </remarks>
    [TestMethod]
    public void TheHoldBanner_ReportsStartAndStopSeparately()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold {
            LineId = "line1",
            LineName = "LINE1",
            StartHeld = 4,
            StopHeld = 1,
            Round = 7,
            Elapsed = "00:00:35",
            Pending = new[] { "工站3→启动" },
        });

        r.Vm.Refresh();

        Assert.IsTrue(r.Vm.Holding);
        StringAssert.Contains(r.Vm.HoldText, "启动 4 站");
        StringAssert.Contains(r.Vm.HoldText, "停止 1 站");
        StringAssert.Contains(r.Vm.HoldPending, "工站3→启动");
    }

    /// <summary>没有保持时横幅收起，撤销按钮也不能按。</summary>
    [TestMethod]
    public void WithNoHold_TheBannerIsHidden()
    {
        using Rig r = new();

        Assert.IsFalse(r.Vm.Holding);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.HoldVisibility);
        Assert.IsFalse(r.Vm.CancelHoldCommand.CanExecute(null));
    }

    /// <summary>全部到位时不显示「未到位」那一行。</summary>
    [TestMethod]
    public void WhenEverythingHasSettled_ThePendingLineIsHidden()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold {
            LineId = "line1", LineName = "LINE1",
            StartHeld = 3, Round = 20, Elapsed = "00:01:40",
            Pending = new List<string>(),
        });

        r.Vm.Refresh();

        Assert.IsEmpty(r.Vm.HoldPending);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.Vm.HoldPendingVisibility);
    }

    /// <summary>撤销保持之后横幅消失。</summary>
    [TestMethod]
    public void CancellingTheHold_ClearsTheBanner()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold { LineId = "line1", LineName = "LINE1", StartHeld = 2, Elapsed = "00:00:10" });
        r.Vm.Refresh();
        Assert.IsTrue(r.Vm.Holding);

        r.Vm.CancelHoldCommand.Execute(null);

        Assert.IsFalse(r.Vm.Holding);
    }

    /// <summary>别的产线在保持时，本线的横幅不该亮。</summary>
    [TestMethod]
    public void AnotherLinesHold_DoesNotShowOnThisLine()
    {
        using Rig r = new(new MesSnapshot { Lines = new[] { Line("line1", 1), Line("line2", 1) } });

        r.Ctl.HoldList.Add(new MesHold { LineId = "line2", LineName = "LINE2", StartHeld = 1, Elapsed = "00:00:05" });
        r.Vm.Refresh();

        Assert.IsFalse(r.Vm.Holding, "显示的是另一条产线的保持");

        r.Vm.LineId = "line2";
        Assert.IsTrue(r.Vm.Holding);
    }
}
