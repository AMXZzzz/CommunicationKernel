// -----------------------------------------------------------------------------
// 文件: DowntimeTrackerTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住停机时长的三条规则。
//
// 为什么值得测:
//   这个数会被拿去算稼动率，而它错起来<b>不会报错</b>——界面上是个格式完全
//   正确的时长。Web 端出过一次：程序刚起来就看见一条停着的线，拿「第一次看见
//   它没在跑」当起点，于是一条从没配过控制器的产线显示「已停机 01:18:35」，
//   那其实是本程序开了多久。
//
//   另一处同样安静：停了 25 小时格式化成 01:00:00。那不是不精确，是错的，
//   而且错得刚好像「才停了一小时」。
// -----------------------------------------------------------------------------

using System;
using CommunicationKernel.UI.Wpf.Domain.Models;

using CommunicationKernel.UI.Wpf.Services.Mes;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class DowntimeTrackerTests
{
    private static readonly DateTime T0 = new DateTime(2026, 9, 20, 8, 0, 0);

    /// <summary>从没见过它跑，就不敢报数——不知道就是不知道。</summary>
    [TestMethod]
    public void NeverSeenRunning_ReportsNothing()
    {
        DowntimeTracker t = new DowntimeTracker();

        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0));
        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0.AddHours(1)));
    }

    /// <summary>在跑的时候不报停机。</summary>
    [TestMethod]
    public void WhileRunning_ReportsNothing()
    {
        DowntimeTracker t = new DowntimeTracker();

        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: true, T0));
    }

    /// <summary>从掉下来那一刻算起，不是从「第一次看见它停着」算起。</summary>
    [TestMethod]
    public void CountsFromTheDropMoment()
    {
        DowntimeTracker t = new DowntimeTracker();

        t.Tick(running: true, T0);

        Assert.AreEqual("00:00:00", t.Tick(false, T0));
        Assert.AreEqual("00:08:25", t.Tick(false, T0.AddMinutes(8).AddSeconds(25)));
    }

    /// <summary>
    /// 重新跑起来会清掉起点，下一次停是新的一段。
    /// </summary>
    /// <remarks>
    /// 不清的话，第二次停机会把第一次那段也算进去，时长凭空多出一截。
    /// </remarks>
    [TestMethod]
    public void RunningAgain_StartsAFreshSegment()
    {
        DowntimeTracker t = new DowntimeTracker();

        t.Tick(true, T0);
        t.Tick(false, T0);
        t.Tick(false, T0.AddMinutes(10));

        // 又跑起来了
        Assert.AreEqual(DowntimeTracker.None, t.Tick(true, T0.AddMinutes(11)));

        // 再停：从这一刻重新算，不接着上面那 10 分钟
        Assert.AreEqual("00:00:00", t.Tick(false, T0.AddMinutes(11)));
        Assert.AreEqual("00:01:00", t.Tick(false, T0.AddMinutes(12)));
    }

    /// <summary>超过一天要把天数写出来。</summary>
    /// <remarks>
    /// 停了 25 小时显示成 01:00:00 的话，看的人会以为才停了一小时——
    /// 这个错比显示不出来危险得多。
    /// </remarks>
    [TestMethod]
    public void OverADay_ShowsTheDayCount()
    {
        DowntimeTracker t = new DowntimeTracker();

        t.Tick(true, T0);
        t.Tick(false, T0);

        Assert.AreEqual("1.01:00:00", t.Tick(false, T0.AddHours(25)));
    }

    /// <summary>刚好不到一天时仍用时分秒，不提前切到带天数的格式。</summary>
    [TestMethod]
    public void JustUnderADay_StaysInHours()
    {
        DowntimeTracker t = new DowntimeTracker();

        t.Tick(true, T0);
        t.Tick(false, T0);

        Assert.AreEqual("23:59:59", t.Tick(false, T0.AddHours(24).AddSeconds(-1)));
    }

    /// <summary>
    /// 时钟回拨不显示负数时长。
    /// </summary>
    /// <remarks>
    /// 现场机器会对时，也会遇上夏令时。负的时长显示出来只会让人以为程序坏了。
    /// </remarks>
    [TestMethod]
    public void ClockGoingBackwards_ShowsZeroNotNegative()
    {
        DowntimeTracker t = new DowntimeTracker();

        t.Tick(true, T0);
        t.Tick(false, T0);

        Assert.AreEqual("00:00:00", t.Tick(false, T0.AddMinutes(-5)));
    }
    [TestMethod]
    public void 通信中断或状态未知只累计未观测时长()
    {
        DowntimeTracker t = new();
        t.Tick(MesState.Run, T0);
        t.Tick(MesState.Stop, T0.AddMinutes(1));
        t.Tick(MesState.Offline, T0.AddMinutes(3));
        t.Tick(MesState.Unknown, T0.AddMinutes(4));
        t.Tick(MesState.Stop, T0.AddMinutes(10));
        var totals = t.Tick(MesState.Stop, T0.AddMinutes(11));
        Assert.AreEqual("00:03:00", totals.Stopped);
        Assert.AreEqual("00:07:00", totals.Unobserved);
    }


}
