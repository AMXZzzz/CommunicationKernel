// -----------------------------------------------------------------------------
// 文件: DowntimeTrackerTests.cs
// 层级: 测试
// 作用: 锁住停机时长的计时规则。
//
// 为什么值得测:
//   这里出过一次错，而且是<b>不会报任何异常</b>的那种错——
//   界面上是一个格式完全正确的 01:18:35，只不过那是本程序开了多久，
//   不是产线停了多久。一条从没配过控制器的线也照样显示着它。
//
//   这种数字会被抄进日报、拿去算稼动率。宁可缺着，也不能是编的。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class DowntimeTrackerTests
{
    /// <summary>一个固定的起点时刻，免得用例受真实时钟影响。</summary>
    private static readonly DateTime T0 = new(2026, 9, 11, 8, 0, 0, DateTimeKind.Local);

    // =========================================================================
    // 没有起点时不报数
    // =========================================================================

    /// <summary>
    /// 从没见过它跑，就永远是短横。
    /// </summary>
    /// <remarks>
    /// 这条是这个文件存在的理由。此前的实现拿「第一次看见它没在跑」当起点，
    /// 于是程序开着开着，一条从没配过控制器的产线就长出了停机时长。
    /// </remarks>
    [TestMethod]
    public void NeverRan_StaysBlank()
    {
        DowntimeTracker t = new();

        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0));
        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0.AddSeconds(1)));
        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0.AddMinutes(78)));
        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: false, T0.AddHours(9)));
    }

    /// <summary>在跑的时候没有停机时长可言。</summary>
    [TestMethod]
    public void Running_IsBlank()
    {
        DowntimeTracker t = new();

        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: true, T0));
        Assert.AreEqual(DowntimeTracker.None, t.Tick(running: true, T0.AddMinutes(30)));
    }

    // =========================================================================
    // 有起点之后
    // =========================================================================

    /// <summary>见过它跑，再停下来，就从掉下来那一刻算起。</summary>
    [TestMethod]
    public void AfterRunning_CountsFromTheDrop()
    {
        DowntimeTracker t = new();

        t.Tick(running: true, T0);

        Assert.AreEqual("00:00:00", t.Tick(false, T0.AddMinutes(10)));
        Assert.AreEqual("00:00:30", t.Tick(false, T0.AddMinutes(10).AddSeconds(30)));
        Assert.AreEqual("00:05:00", t.Tick(false, T0.AddMinutes(15)));
        Assert.AreEqual("01:18:35", t.Tick(false, T0.AddMinutes(88).AddSeconds(35)));
    }

    /// <summary>
    /// 起点是<b>掉下来那一刻</b>，不是本进程启动那一刻。
    /// </summary>
    /// <remarks>
    /// 这两个差多少，就是当初那个 bug 报错了多少。
    /// </remarks>
    [TestMethod]
    public void Origin_IsTheDrop_NotTheFirstTick()
    {
        DowntimeTracker t = new();

        // 程序起来之后先跑了两小时
        t.Tick(true, T0);
        t.Tick(true, T0.AddHours(2));

        // 两小时零一分时停下
        t.Tick(false, T0.AddHours(2).AddMinutes(1));

        // 再过五分钟，应当是 5 分钟，而不是 2 小时 6 分
        Assert.AreEqual("00:05:00", t.Tick(false, T0.AddHours(2).AddMinutes(6)));
    }

    /// <summary>重新跑起来就清零；下一次停机是新的一段，不接着上一段算。</summary>
    [TestMethod]
    public void RestartingClearsTheClock()
    {
        DowntimeTracker t = new();

        t.Tick(true, T0);

        // 第一段停机：起点是<b>看见它停</b>的那一刻，所以这一拍是 0
        Assert.AreEqual("00:00:00", t.Tick(false, T0.AddMinutes(10)));
        Assert.AreEqual("00:05:00", t.Tick(false, T0.AddMinutes(15)));

        // 又跑起来了
        Assert.AreEqual(DowntimeTracker.None, t.Tick(true, T0.AddMinutes(20)));

        // 再停：从这一次掉下来算，不接着上一段的 5 分钟往上加
        t.Tick(false, T0.AddMinutes(30));
        Assert.AreEqual("00:02:00", t.Tick(false, T0.AddMinutes(32)));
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

    // =========================================================================
    // 时钟
    // =========================================================================

    /// <summary>
    /// 时钟回拨时给 00:00:00，不给负数。
    /// </summary>
    /// <remarks>
    /// 对时或夏令时会让 now 往回跳。负号时长显示出来只会让人以为程序坏了。
    /// </remarks>
    [TestMethod]
    public void ClockGoingBackwards_DoesNotShowNegative()
    {
        DowntimeTracker t = new();

        t.Tick(true, T0);
        t.Tick(false, T0.AddMinutes(10));

        Assert.AreEqual("00:00:00", t.Tick(false, T0.AddMinutes(5)));
    }

    /// <summary>
    /// 超过一天要把天数写出来。
    /// </summary>
    /// <remarks>
    /// TimeSpan 的 <c>hh</c> 给的是「一天之内的小时数」，停了 25 小时会格式化成
    /// <c>01:00:00</c>。那不是不精确，是错的——而且错得刚好像「才停了一小时」，
    /// 一条停了一天多的线在早会上会被当成刚停。
    /// </remarks>
    [TestMethod]
    public void OverADay_ShowsTheDays()
    {
        DowntimeTracker t = new();

        t.Tick(true, T0);
        t.Tick(false, T0);

        Assert.AreEqual("1.01:00:00", t.Tick(false, T0.AddHours(25)));
        Assert.AreEqual("2.03:04:05", t.Tick(false, T0.AddHours(51).AddMinutes(4).AddSeconds(5)));

        // 不到一天仍是紧凑格式
        DowntimeTracker u = new();
        u.Tick(true, T0);
        u.Tick(false, T0);
        Assert.AreEqual("23:59:59", u.Tick(false, T0.AddHours(23).AddMinutes(59).AddSeconds(59)));
    }
}
