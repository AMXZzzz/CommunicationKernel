// -----------------------------------------------------------------------------
// 文件: MesFeedTests.cs
// 层级: 测试
// 作用: 锁住 MES 页工具栏那个数据指示的判定——它只能按数据本身说话。
//
// 为什么值得测:
//   此前那里是一个呼吸的「实时」胶囊：只要没点停止、引擎在线就亮，
//   哪怕本页一个点位都没开轮询（旁边写着「周期 未轮询」），或设备全掉线、读数停了半分钟。
//   操作员会据此以为数据还在进来。判错了不会报任何错，只会让人对着旧数据下判断。
//   与桌面版 MesDataSourceTests 里的 Feed_* 三条同一口径。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class MesFeedTests
{
    /// <summary>一条开着轮询、刚读过的变量。</summary>
    private static WebVariable Fresh(string id, int scanMs = 200) => new()
    {
        Id = id,
        Name = id,
        Polling = true,
        ScanRateMs = scanMs,
        LastReadAt = DateTime.Now,
        LastGoodAt = DateTime.Now,
    };

    [TestMethod]
    public void 没有开轮询的点位_是未采集()
    {
        WebVariable manual = Fresh("v1");
        manual.Polling = false;

        Assert.AreEqual(MesFeed.None, MesDataSource.FeedOf(new List<WebVariable>()));
        Assert.AreEqual(MesFeed.None, MesDataSource.FeedOf(new[] { manual }));
    }

    [TestMethod]
    public void 有一条新鲜读值_就是实时()
    {
        WebVariable old = Fresh("v1");
        old.LastGoodAt = DateTime.Now.AddMinutes(-5);

        Assert.AreEqual(MesFeed.Live, MesDataSource.FeedOf(new[] { old, Fresh("v2") }));
    }

    [TestMethod]
    public void 全部超时或从没读成功_是停更()
    {
        WebVariable old = Fresh("v1");
        old.LastGoodAt = DateTime.Now.AddMinutes(-5);
        WebVariable never = Fresh("v2");
        never.LastGoodAt = null;

        Assert.AreEqual(MesFeed.Stale, MesDataSource.FeedOf(new[] { old, never }));
    }

    /// <summary>设备掉线后轮询每秒读、每秒失败，LastReadAt 一直在走——那不是数据在进来。</summary>
    [TestMethod]
    public void 一直在读但一直失败_是停更()
    {
        WebVariable failing = Fresh("v1");
        failing.LastGoodAt = DateTime.Now.AddMinutes(-1);
        failing.LastReadAt = DateTime.Now;
        failing.IsError = true;

        Assert.AreEqual(MesFeed.Stale, MesDataSource.FeedOf(new[] { failing }));
    }
}
