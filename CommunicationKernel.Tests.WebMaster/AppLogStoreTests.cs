// 文件: AppLogStoreTests.cs · Web 日志缓冲。
// 多浏览器清空日志时，后台仍会写入；快照必须有序且始终受容量上限约束。
using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class AppLogStoreTests
{
    [TestMethod]
    public void ClearingDuringWritesKeepsSnapshotsOrderedAndBounded()
    {
        var store = new AppLogStore();
        Parallel.For(0, 8, worker =>
        {
            for (int i = 0; i < AppLogStore.Capacity; i++)
            {
                store.Info("test", "采集");
                if (i % 250 != 0) continue;
                if (worker == 0) store.Clear();
                var snapshot = store.Snapshot();
                Assert.IsLessThanOrEqualTo(AppLogStore.Capacity, snapshot.Count);
                Assert.IsTrue(snapshot.Zip(snapshot.Skip(1), (a, b) => a.Seq < b.Seq).All(ordered => ordered));
            }
        });

        for (int i = 0; i < AppLogStore.Capacity; i++) store.Info("end", i.ToString());
        var final = store.Snapshot();
        Assert.HasCount(AppLogStore.Capacity, final);
        Assert.IsTrue(final.All(entry => entry.Category == "end"));
    }
}
