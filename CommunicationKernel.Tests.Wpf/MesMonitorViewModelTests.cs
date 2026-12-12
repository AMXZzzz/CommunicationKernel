#nullable disable

// -----------------------------------------------------------------------------
// 文件: MesMonitorViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住监控页的两类规则：
//         · 每秒刷新时「不该被刷掉的东西」；
//         · 与 Web 端对齐的控制规则——什么时候问、什么时候不问、按钮什么时候灰。
//
// 为什么值得测:
//   刷新写得粗一点，功能看上去全都正常，只有在人正好在操作时才出问题：
//     · 参数输入框被刷新覆盖：打字打到一半字没了，且只在打字慢时出现；
//     · 报警按下标对齐：一条报警插到前面，正在看的详情变成别人的内容；
//     · 产线按下标对齐：删掉中间一条线，第 3 条线上的输入值挪到第 2 条上。
//
//   控制规则写反了则是安全问题：
//     · 按钮因为「点位没配」而置灰——WPF 默认不给禁用控件弹提示，
//       操作员连为什么按不动都看不到，只会反复点；
//     · 启动不确认——点一下整条线就动了；
//     · 停止也要确认——紧急时多一道门。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using CommunicationKernel.UI.Wpf.Domain.Models;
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
        public MesSnapshot Next { get; set; } = new MesSnapshot();
        public List<string> Acked { get; } = new();

        public MesSnapshot Snapshot() => Next;
        public void Acknowledge(string alarmId) => Acked.Add(alarmId);
        public void AcknowledgeLine(string lineName) { }
    }

    /// <summary>一个只记账、不真下发的控制服务。</summary>
    private sealed class FakeControl : IMesControlService
    {
        /// <summary>按先后顺序记下的下发，形如「line1/-1/Start」。</summary>
        public List<string> Sent { get; } = new();

        /// <summary>按先后顺序记下的参数下发，形如「line1/p1=280」。</summary>
        public List<string> Params { get; } = new();

        public bool FailParams { get; set; }
        public List<MesHold> HoldList { get; } = new();

        public event Action Changed { add { } remove { } }
        public IReadOnlyList<MesHold> Holds => HoldList;

        public Task<MesControlOutcome> ExecuteAsync(string lineId, int stationIndex, MesCommand command)
        {
            Sent.Add(lineId + "/" + stationIndex + "/" + command);
            return Task.FromResult(new MesControlOutcome { Level = MesOutcomeLevel.Ok, Message = "已下发" });
        }

        public Task<MesControlOutcome> WriteParamAsync(string lineId, string paramId, string value)
        {
            Params.Add(lineId + "/" + paramId + "=" + value);

            return Task.FromResult(FailParams
                ? new MesControlOutcome { Level = MesOutcomeLevel.Error, Message = "写入失败" }
                : new MesControlOutcome { Level = MesOutcomeLevel.Ok, Message = "已写入" });
        }

        public void CancelHold(string lineId) => HoldList.RemoveAll(h => h.LineId == lineId);
    }

    // =========================================================================
    // 造数据
    // =========================================================================

    /// <summary>一个放行的关口结果。</summary>
    private static MesControlCheck Ok(string why = "写 R100=1") => new MesControlCheck { Allowed = true, Reason = why };

    /// <summary>一个拦下的关口结果。</summary>
    private static MesControlCheck No(MesBlock block, string why) =>
        new MesControlCheck { Allowed = false, Block = block, Reason = why };

    /// <summary>造一条带 n 个工站的线，全部放行。</summary>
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
                Controls = new MesControls { Start = Ok(), Stop = Ok(), Reset = Ok() },
            });
        }

        return new MesLine {
            Id = id,
            Name = id.ToUpperInvariant(),
            State = MesState.Run,
            Stations = list,
            Controls = new MesControls {
                Start = Ok("向 " + stations + " 个工站下发"),
                Stop = Ok("向 " + stations + " 个工站下发"),
                Reset = Ok("向 " + stations + " 个工站下发"),
            },
        };
    }

    /// <summary>造一条报警。</summary>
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

        /// <summary>被问过的确认，按先后顺序。</summary>
        public List<CommandAsk> Asked { get; } = new();

        /// <summary>确认框的回答。</summary>
        public bool Answer { get; set; } = true;

        public Rig(MesSnapshot first = null)
        {
            Src.Next = first ?? new MesSnapshot { Lines = new[] { Line("line1", 3) } };
            Vm = new MesMonitorViewModel(Src, Ctl);
            Vm.Confirm = ask => { Asked.Add(ask); return Answer; };
        }

        /// <summary>第一条线。</summary>
        public LineBlock L0 => Vm.Lines[0];

        /// <summary>换一份快照并刷新。</summary>
        public void Push(MesSnapshot snap)
        {
            Src.Next = snap;
            Vm.Refresh();
        }

        public void Dispose() => Vm.Dispose();
    }

    // =========================================================================
    // 版式：全部产线纵向排列
    // =========================================================================

    /// <summary>一条产线都没有时显示引导，而不是画一条空线。</summary>
    [TestMethod]
    public void WithNoLines_ShowsTheEmptyState()
    {
        using Rig r = new(new MesSnapshot());

        Assert.IsFalse(r.Vm.HasLine);
        Assert.AreEqual(System.Windows.Visibility.Visible, r.Vm.EmptyVisibility);
        Assert.IsEmpty(r.Vm.Lines);
    }

    /// <summary>
    /// 全部产线同时出现在页面上，不做切换。
    /// </summary>
    /// <remarks>
    /// 有两条线的现场，网页上一眼看全，桌面端要来回切——那就不是同一个产品了。
    /// </remarks>
    [TestMethod]
    public void EveryLineIsShownAtOnce()
    {
        using Rig r = new(new MesSnapshot { Lines = new[] { Line("line1", 2), Line("line2", 3) } });

        Assert.HasCount(2, r.Vm.Lines);
        Assert.HasCount(2, r.Vm.Lines[0].Stations);
        Assert.HasCount(3, r.Vm.Lines[1].Stations);
    }

    /// <summary>
    /// 汇总六格与 Web 同一口径：离线包含读值陈旧的离散设备。
    /// </summary>
    /// <remarks>
    /// 此前 WPF 只数离线工站，同一套现场网页上报 3、桌面端报 2，
    /// 看的人会以为有一台只在一边掉线了。
    /// </remarks>
    [TestMethod]
    public void SummaryMatchesTheWebDefinition()
    {
        MesLine l = Line("line1", 3);
        l.Stations[0].State = MesState.Offline;
        l.Solo = new[] {
            new MesSoloDevice { Name = "伺服", Stale = true },
            new MesSoloDevice { Name = "变频器", Stale = false },
        };

        using Rig r = new(new MesSnapshot {
            Lines = new[] { l },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG") },
        });

        Assert.AreEqual(1, r.Vm.LineCount);
        Assert.AreEqual(2, r.Vm.SoloCount);
        Assert.AreEqual(5, r.Vm.DeviceCount, "设备合计 = 工站 + 离散设备");
        Assert.AreEqual(2, r.Vm.RunningCount);
        Assert.AreEqual(2, r.Vm.OfflineCount, "离线工站 1 + 陈旧的离散设备 1");
        Assert.AreEqual(1, r.Vm.ActiveAlarmCount);
        Assert.IsTrue(r.Vm.HasActiveAlarm);
    }

    /// <summary>
    /// 确认过的报警照样算在「活动报警」里。
    /// </summary>
    /// <remarks>
    /// 现场报的问题：点一下「确认」，产线上的报警徽标就没了，可机台的报警灯还亮着，
    /// 人再想处理它，界面上已经找不到入口。
    /// 确认只表示「有人看到了」，条件还成立就得一直显示——
    /// 条件真的不成立时，数据源会把这条整个移除，那时才归零。
    /// </remarks>
    [TestMethod]
    public void 已确认的报警_仍然算活动报警()
    {
        MesAlarm acked = Alarm("a1", "line1", "AOI NG");
        acked.Acked = true;

        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 3) },
            Alarms = new[] { acked },
        });

        Assert.AreEqual(1, r.Vm.ActiveAlarmCount, "确认不等于故障消失");
        Assert.IsTrue(r.Vm.HasActiveAlarm, "确认过也照样标红");
        Assert.AreEqual(1, r.Vm.Lines[0].AlarmCount, "产线徽标不能因为确认过就消失");
    }

    /// <summary>条件不成立时数据源会移除该条，这时才归零。</summary>
    [TestMethod]
    public void 没有报警时_计数归零()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 3) },
            Alarms = Array.Empty<MesAlarm>(),
        });

        Assert.AreEqual(0, r.Vm.ActiveAlarmCount);
        Assert.IsFalse(r.Vm.HasActiveAlarm);
        Assert.AreEqual(0, r.Vm.Lines[0].AlarmCount);
    }

    // =========================================================================
    // 就地刷新
    // =========================================================================

    /// <summary>
    /// 刷新<b>不碰</b>参数输入框。
    /// </summary>
    /// <remarks>
    /// 输入值是用户的状态，被刷掉的表现是「打字打到一半字没了」——
    /// 而且只在打字慢的时候出现，非常难查。
    /// </remarks>
    [TestMethod]
    public void Refreshing_DoesNotTouchWhatTheOperatorIsTyping()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        ParamTile tile = r.L0.Params[0];
        tile.Input = "28";

        for (int i = 0; i < 10; i++) r.Vm.Refresh();

        Assert.AreEqual("28", tile.Input, "输入框被刷新覆盖了");
        Assert.AreSame(tile, r.L0.Params[0], "参数行被整体重建，输入框会跟着换掉");
    }

    /// <summary>刷新只更新回显，回显与输入是两回事。</summary>
    [TestMethod]
    public void Refreshing_UpdatesTheEchoButNotTheInput()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.L0.Params[0].Input = "300";

        MesLine l2 = Line("line1", 2);
        MesParam p2 = Param("p1", "轨道宽度");
        p2.ValueText = "268.4";
        l2.Params = new[] { p2 };
        r.Push(new MesSnapshot { Lines = new[] { l2 } });

        Assert.AreEqual("268.4", r.L0.Params[0].ValueText, "回显没跟着刷新走");
        Assert.AreEqual("300", r.L0.Params[0].Input, "输入被回显覆盖了");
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

        r.L0.Params.First(t => t.Id == "p3").Input = "180";

        MesLine l2 = Line("line1", 1);
        l2.Params = new[] { Param("p1", "宽度"), Param("p3", "温度") };
        r.Push(new MesSnapshot { Lines = new[] { l2 } });

        Assert.HasCount(2, r.L0.Params);
        Assert.AreEqual("180", r.L0.Params.First(t => t.Id == "p3").Input, "输入值被挪到了别的参数上");
        Assert.IsEmpty(r.L0.Params.First(t => t.Id == "p1").Input, "别的参数上凭空多出一个输入值");
    }

    /// <summary>
    /// 产线按 Id 对齐，不按下标。
    /// </summary>
    /// <remarks>
    /// 删掉中间一条线之后，按下标对齐会把第 3 条线上正在输入的参数值挪到第 2 条线上。
    /// </remarks>
    [TestMethod]
    public void LinesAreMatchedById_NotByPosition()
    {
        MesLine a = Line("lineA", 1);
        MesLine b = Line("lineB", 1);
        MesLine c = Line("lineC", 1);
        c.Params = new[] { Param("p1", "宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { a, b, c } });

        LineBlock third = r.Vm.Lines.Single(x => x.Id == "lineC");
        third.Params[0].Input = "280";

        // 删掉中间那条
        MesLine c2 = Line("lineC", 1);
        c2.Params = new[] { Param("p1", "宽度") };
        r.Push(new MesSnapshot { Lines = new[] { Line("lineA", 1), c2 } });

        Assert.HasCount(2, r.Vm.Lines);
        Assert.AreSame(third, r.Vm.Lines.Single(x => x.Id == "lineC"), "产线块被换成了另一个对象");
        Assert.AreEqual("280", third.Params[0].Input);
    }

    /// <summary>
    /// 报警按 Id 对齐：一条新报警插到前面时，正在看的详情不能被顶包。
    /// </summary>
    /// <remarks>
    /// 报警按<b>配置顺序</b>产出，后来才成立的规则会排到已有报警的前面。
    /// 按下标对齐时，人刚点开「飞达缺料」的详情，下一秒同一个面板变成「AOI NG」的内容。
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

        r.Push(new MesSnapshot {
            Lines = new[] { Line("line1", 2) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG"), Alarm("a2", "line1", "飞达缺料") },
        });

        Assert.HasCount(2, r.Vm.Alarms);
        Assert.AreSame(watching, r.Vm.Detail);
        Assert.AreEqual("飞达缺料", r.Vm.Detail.Title, "详情的内容被新报警顶包了");
    }

    /// <summary>正在看的那条报警清除之后，详情要收起来。</summary>
    [TestMethod]
    public void ClearingTheAlarmBeingViewed_ClosesTheDetail()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 1) },
            Alarms = new[] { Alarm("a1", "line1", "AOI NG") },
        });

        r.Vm.Detail = r.Vm.Alarms[0];
        r.Push(new MesSnapshot { Lines = new[] { Line("line1", 1) } });

        Assert.IsNull(r.Vm.Detail, "详情还停在一条已经清除的报警上");
    }

    /// <summary>工站按下标对齐——第 N 站永远是第 N 站，卡片对象不随刷新重建。</summary>
    [TestMethod]
    public void StationsKeepTheirTilesAcrossRefreshes()
    {
        using Rig r = new();

        StationTile first = r.L0.Stations[0];
        r.Vm.Refresh();

        Assert.AreSame(first, r.L0.Stations[0]);
        Assert.AreEqual("line1", first.LineId, "工站卡片不知道自己属于哪条线，单站下发会发错线");
    }

    // =========================================================================
    // 按钮什么时候灰
    // =========================================================================

    /// <summary>
    /// 关口说「不能按」时按钮<b>不置灰</b>，原因照样看得见。
    /// </summary>
    /// <remarks>
    /// 真正的关口在下发之前那一道，按钮的灰只是护栏——拿掉它不会让任何一帧写出去，
    /// 却能把「为什么按不动」从一个要悬停才看得见的提示，变成按一下就出现的一句话。
    /// 何况 WPF 默认不给禁用控件弹提示：灰着的按钮连原因都看不到。
    /// </remarks>
    [TestMethod]
    public void ABlockedLine_KeepsItsButtonsEnabled()
    {
        MesLine l = Line("line1", 2);
        l.Controls.Start = No(MesBlock.Unbound, "2 站未配启动点位");
        l.Controls.Stop = No(MesBlock.Unbound, "2 站未配停止点位");

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        Assert.IsTrue(r.Vm.StartCommand.CanExecute(r.L0), "关口不放行就把启动置灰了");
        Assert.IsTrue(r.Vm.StopCommand.CanExecute(r.L0), "停止被置灰——停止任何时候都必须按得动");
        StringAssert.Contains(r.L0.StartReason, "未配启动点位");
    }

    /// <summary>
    /// 拦下的原因在按下时摆到结果条上，且一帧也不下发。
    /// </summary>
    [TestMethod]
    public void PressingABlockedStart_ExplainsWhyAndSendsNothing()
    {
        MesLine l = Line("line1", 2);
        l.Controls.Start = No(MesBlock.Unbound, "2 站未配启动点位");

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.StartCommand.Execute(r.L0);

        Assert.IsEmpty(r.Ctl.Sent, "关口不放行还是发出去了");
        Assert.IsEmpty(r.Asked, "根本动不了，却还弹确认框问「真要让设备动吗」");
        StringAssert.Contains(r.Vm.Outcome, "未配启动点位");
        Assert.AreEqual(MesOutcomeLevel.Error, r.Vm.OutcomeLevel);
    }

    // =========================================================================
    // 什么时候问
    // =========================================================================

    /// <summary>启动要确认；确认之后才下发。</summary>
    [TestMethod]
    public void Start_AsksFirst_ThenSends()
    {
        using Rig r = new();

        r.Vm.StartCommand.Execute(r.L0);

        Assert.HasCount(1, r.Asked);
        Assert.AreEqual(MesCommand.Start, r.Asked[0].Command);
        Assert.Contains("line1/-1/Start", r.Ctl.Sent);
    }

    /// <summary>确认框里点了取消，一帧也不发。</summary>
    [TestMethod]
    public void DecliningTheConfirmation_SendsNothing()
    {
        using Rig r = new();
        r.Answer = false;

        r.Vm.StartCommand.Execute(r.L0);
        r.Vm.ResetCommand.Execute(r.L0);

        Assert.HasCount(2, r.Asked);
        Assert.IsEmpty(r.Ctl.Sent, "点了取消还是发出去了");
    }

    /// <summary>
    /// 停止<b>不确认</b>，直接下发。
    /// </summary>
    /// <remarks>
    /// 挡住让设备动起来的那两个，绝不给「停」加一道门——
    /// 要停的时候往往是来不及看弹窗的时候。
    /// </remarks>
    [TestMethod]
    public void Stop_NeverAsks()
    {
        using Rig r = new();

        r.Vm.StopCommand.Execute(r.L0);
        r.Vm.StationStopCommand.Execute(r.L0.Stations[1]);

        Assert.IsEmpty(r.Asked, "停止弹了确认框");
        Assert.Contains("line1/-1/Stop", r.Ctl.Sent);
        Assert.Contains("line1/1/Stop", r.Ctl.Sent);
    }

    /// <summary>
    /// 「没连上」不拦，照样问——下发路径会先去连一次再写。
    /// </summary>
    /// <remarks>
    /// Web 端曾经在这里犯过错：「停止」不过弹窗所以能连上，「启动」过弹窗
    /// 反而被自己拦死，「点启动先连接」永远走不到。
    /// </remarks>
    [TestMethod]
    public void AnOfflineLine_StillAsksAndSends()
    {
        MesLine l = Line("line1", 2);
        l.Controls.Start = No(MesBlock.Offline, "2 站未连接");

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.StartCommand.Execute(r.L0);

        Assert.HasCount(1, r.Asked, "离线被当成拦截，确认框没弹");
        Assert.Contains("line1/-1/Start", r.Ctl.Sent);
    }

    /// <summary>
    /// 确认框逐个列出会动的工站，且离线的列为「先连接再动作」而不是「跳过」。
    /// </summary>
    /// <remarks>
    /// 列到跳过里，操作员会以为这几台不会动，而它们连上之后照样动——
    /// 确认框问的正是「这些设备周围有没有人」，答错了就白问了。
    /// </remarks>
    [TestMethod]
    public void TheConfirmation_ListsWhoWillMove()
    {
        MesLine l = Line("line1", 3);
        l.Stations[1].Controls.Start = No(MesBlock.Offline, "未连接");
        l.Stations[2].Controls.Start = No(MesBlock.Unbound, "未配点位");

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.StartCommand.Execute(r.L0);

        CommandAsk ask = r.Asked.Single();
        StringAssert.Contains(ask.Stations, "将动作：工站1");
        StringAssert.Contains(ask.Stations, "先连接再动作：工站2");
        StringAssert.Contains(ask.Stations, "跳过：工站3");
        StringAssert.Contains(ask.Target, "整线");
    }

    /// <summary>启动的确认框必须说清楚「按下之后会一直保持」。</summary>
    /// <remarks>
    /// 一个按完还会自己继续发指令、而且没有期限的按钮，操作员有权在按下前知道。
    /// </remarks>
    [TestMethod]
    public void TheStartConfirmation_WarnsAboutTheHold()
    {
        IReadOnlyList<string> w = MesMonitorViewModel.WarningsFor(MesCommand.Start);

        Assert.IsTrue(w.Any(s => s.Contains("行程")), "没提醒确认现场无人");
        Assert.IsTrue(w.Any(s => s.Contains("一直保持")), "没说清启动会一直保持");
    }

    /// <summary>单站启动也要确认，且下发时带上这一站的序号与所属产线。</summary>
    [TestMethod]
    public void StationStart_AsksAndCarriesTheRightTarget()
    {
        using Rig r = new(new MesSnapshot { Lines = new[] { Line("line1", 1), Line("line2", 3) } });

        r.Vm.StationStartCommand.Execute(r.Vm.Lines[1].Stations[2]);

        Assert.HasCount(1, r.Asked);
        StringAssert.Contains(r.Asked[0].Target, "工站3");
        Assert.IsEmpty(r.Asked[0].Stations, "单站下发不该列整线清单");
        Assert.Contains("line2/2/Start", r.Ctl.Sent, "单站下发发到了别的线或别的站");
    }

    // =========================================================================
    // 状态徽标
    // =========================================================================

    /// <summary>
    /// 徽标优先级：报警 › 保持 › 读回来的状态。
    /// </summary>
    /// <remarks>
    /// 报警排第一是因为它要人到现场，而且报警的工站已经退出了启动保持。
    /// </remarks>
    [TestMethod]
    public void AnAlarmingStation_OverridesTheBadge()
    {
        MesLine l = Line("line1", 2);
        l.Stations[1].State = MesState.Alarm;

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.Ctl.HoldList.Add(new MesHold { LineId = "line1", StartHeld = 2, Elapsed = "00:00:10" });
        r.Vm.Refresh();

        Assert.AreEqual(BadgeKind.Alarm, r.L0.Badge, "保持压过了报警");
        StringAssert.Contains(r.L0.BadgeWhy, "工站2");
    }

    /// <summary>发了启动、还有工站没到位时说「启动中」，全部到位说「已启动」。</summary>
    /// <remarks>
    /// 「发了启动但还没跑起来」和「本来就没发过」必须分得开。
    /// </remarks>
    [TestMethod]
    public void AStartHold_ShowsGoingUntilSettled()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold {
            LineId = "line1", StartHeld = 3, Elapsed = "00:00:05", Pending = new[] { "工站2→启动" },
        });
        r.Vm.Refresh();

        Assert.AreEqual(BadgeKind.Going, r.L0.Badge);
        Assert.AreEqual("启动中", r.L0.BadgeText);

        r.Ctl.HoldList[0].Pending = new List<string>();
        r.Vm.Refresh();

        Assert.AreEqual(BadgeKind.Run, r.L0.Badge);
        Assert.AreEqual("已启动", r.L0.BadgeText);
        Assert.IsTrue(r.L0.StartLit, "保持着启动，启动按钮却没点亮");
        Assert.IsFalse(r.L0.StopLit);
    }

    /// <summary>启停并存时给中性档，逼人去看清是哪一站。</summary>
    [TestMethod]
    public void MixedHolds_ShowAsMixed()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold {
            LineId = "line1", StartHeld = 2, StopHeld = 1, Elapsed = "00:00:05",
            Stations = new Dictionary<int, MesCommand> { [0] = MesCommand.Start, [1] = MesCommand.Stop },
        });
        r.Vm.Refresh();

        Assert.AreEqual(BadgeKind.Mixed, r.L0.Badge);
        Assert.IsTrue(r.L0.Stations[0].StartLit);
        Assert.IsTrue(r.L0.Stations[1].StopLit, "单独按停的那一站没亮「停」");
        Assert.IsFalse(r.L0.Stations[1].StartLit, "单独按停的那一站跟着整线亮了「启」");
    }

    // =========================================================================
    // 为什么按不动
    // =========================================================================

    /// <summary>
    /// 原因按类别说，而且指向该去的那一页。
    /// </summary>
    /// <remarks>
    /// Web 端曾经把所有不能下发的站一律说成「未配点位」，于是一条点位早就配全、
    /// 只是设备没连上的产线，人跑去配置页翻了半天，那里什么都不缺。
    /// </remarks>
    [TestMethod]
    public void TheWhyLine_NamesTheRealCauseAndWhereToFixIt()
    {
        MesLine l = Line("line1", 2);
        l.Controls = new MesControls {
            Start = No(MesBlock.Offline, "x"),
            Stop = No(MesBlock.Offline, "x"),
            Reset = No(MesBlock.Offline, "x"),
        };
        foreach (MesStation s in l.Stations)
            s.Controls.Start = No(MesBlock.Offline, "未连接");

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        StringAssert.Contains(r.L0.WhyText, "未连接");
        Assert.AreEqual(WhyGoto.Devices, r.L0.WhyGoto, "设备没连上却指向了产线配置页");
    }

    /// <summary>能下发的线不显示那句话。</summary>
    [TestMethod]
    public void AHealthyLine_HasNoWhyLine()
    {
        using Rig r = new();

        Assert.IsEmpty(r.L0.WhyText);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.L0.WhyVisibility);
    }

    // =========================================================================
    // 参数下发
    // =========================================================================

    /// <summary>参数下发把值和所属产线交给控制服务，成功后清空输入框。</summary>
    [TestMethod]
    public void WritingAParam_SendsItAndClearsTheInput()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.L0.Params[0].Input = " 280.5 ";

        r.Vm.WriteParamCommand.Execute(r.L0.Params[0]);

        Assert.Contains("line1/p1=280.5", r.Ctl.Params);
        Assert.IsEmpty(r.L0.Params[0].Input);
    }

    /// <summary>失败时<b>留着</b>输入值，改一下就能重发。</summary>
    [TestMethod]
    public void AFailedParamWrite_KeepsTheValueForRetry()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });
        r.Ctl.FailParams = true;
        r.L0.Params[0].Input = "280.5";

        r.Vm.WriteParamCommand.Execute(r.L0.Params[0]);

        Assert.AreEqual("280.5", r.L0.Params[0].Input);
        Assert.AreEqual(MesOutcomeLevel.Error, r.Vm.OutcomeLevel);
    }

    /// <summary>空值不下发，并说清要填哪个参数。</summary>
    [TestMethod]
    public void AnEmptyParamValue_IsRefusedBeforeSending()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度") };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        r.Vm.WriteParamCommand.Execute(r.L0.Params[0]);

        Assert.IsEmpty(r.Ctl.Params);
        StringAssert.Contains(r.Vm.Outcome, "轨道宽度");
    }

    /// <summary>没有工站指定这个参数时不能下发，并说清去哪里指定。</summary>
    [TestMethod]
    public void AParamNoStationUses_CannotBeWritten()
    {
        MesLine l = Line("line1", 2);
        l.Params = new[] { Param("p1", "轨道宽度", bound: 0) };

        using Rig r = new(new MesSnapshot { Lines = new[] { l } });

        Assert.IsFalse(r.L0.Params[0].CanWrite);
        StringAssert.Contains(r.L0.Params[0].WriteHint, "产线配置");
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

    /// <summary>「全部确认」覆盖所有产线的报警。</summary>
    [TestMethod]
    public void AckAll_CoversEveryLine()
    {
        using Rig r = new(new MesSnapshot {
            Lines = new[] { Line("line1", 1), Line("line2", 1) },
            Alarms = new[] { Alarm("a1", "line1", "甲"), Alarm("a2", "line2", "乙") },
        });

        r.Vm.AckAllCommand.Execute(null);

        Assert.Contains("a1", r.Src.Acked);
        Assert.Contains("a2", r.Src.Acked);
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

    /// <summary>保持横幅把启动与停止<b>分开报</b>。</summary>
    [TestMethod]
    public void TheHoldBanner_ReportsStartAndStopSeparately()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold {
            LineId = "line1", StartHeld = 4, StopHeld = 1, Round = 7, Elapsed = "00:00:35",
            Pending = new[] { "工站3→启动" },
        });
        r.Vm.Refresh();

        Assert.IsTrue(r.L0.Holding);
        StringAssert.Contains(r.L0.HoldText, "启动 4 站");
        StringAssert.Contains(r.L0.HoldText, "停止 1 站");
        StringAssert.Contains(r.L0.HoldPending, "工站3→启动");
    }

    /// <summary>没有保持时横幅收起。</summary>
    [TestMethod]
    public void WithNoHold_TheBannerIsHidden()
    {
        using Rig r = new();

        Assert.IsFalse(r.L0.Holding);
        Assert.AreEqual(System.Windows.Visibility.Collapsed, r.L0.HoldVisibility);
    }

    /// <summary>撤销保持之后横幅消失。</summary>
    [TestMethod]
    public void CancellingTheHold_ClearsTheBanner()
    {
        using Rig r = new();

        r.Ctl.HoldList.Add(new MesHold { LineId = "line1", StartHeld = 2, Elapsed = "00:00:10" });
        r.Vm.Refresh();
        Assert.IsTrue(r.L0.Holding);

        r.Vm.CancelHoldCommand.Execute(r.L0);

        Assert.IsFalse(r.L0.Holding);
    }

    /// <summary>一条线的保持只出现在那一条线上。</summary>
    [TestMethod]
    public void AHold_ShowsOnlyOnItsOwnLine()
    {
        using Rig r = new(new MesSnapshot { Lines = new[] { Line("line1", 1), Line("line2", 1) } });

        r.Ctl.HoldList.Add(new MesHold { LineId = "line2", StartHeld = 1, Elapsed = "00:00:05" });
        r.Vm.Refresh();

        Assert.IsFalse(r.Vm.Lines[0].Holding, "显示的是另一条产线的保持");
        Assert.IsTrue(r.Vm.Lines[1].Holding);
    }
}
