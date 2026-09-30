// -----------------------------------------------------------------------------
// 文件: SingleInstanceTests.cs
// 层级: 测试 — WPF 端
// 作用: 锁住桌面版单实例的互斥量规则（Views/Shell/SingleInstance）。
//
// 为什么值得测:
//   此前桌面版能开任意多份：关窗口只是收进托盘，再双击就多一份，
//   几份各跑一套轮询与 MES 保持、交替覆盖写同一份 config\。
//   单实例里容易写错的是边角：互斥量「已存在」不等于有人在跑（别的进程可能只开着句柄）；
//   上一份崩溃后互斥量是「遗弃」状态，下一份必须能接手，否则崩一次之后就再也打不开。
//
// 互斥量归线程所有：同一线程重复拿会成功（可重入），所以「另一份」一律放在另一个线程上模拟。
// 用的是真实的互斥量名：本机桌面版正开着时它占着这个名字，用例跳过而不是误报。
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Threading;
using CommunicationKernel.UI.Wpf.Views.Shell;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class SingleInstanceTests
{
    [TestMethod]
    public void 已有一份在跑_第二份抢不到_第一份崩溃后下一份能接手()
    {
        if (Process.GetProcessesByName("CommunicationKernel.UI.Wpf").Length > 0)
            Assert.Inconclusive("本机桌面版正在运行，占着同名互斥量，跳过");

        // 第一份：持有线程一直活着，直到放行
        using ManualResetEventSlim acquired = new();
        using ManualResetEventSlim release = new();
        SingleInstance? first = null;
        Thread holder = new(() => {
            first = SingleInstance.TryAcquire();
            acquired.Set();
            release.Wait();
        });
        holder.Start();
        Assert.IsTrue(acquired.Wait(TimeSpan.FromSeconds(5)));

        SingleInstance? third = null;
        try {
            Assert.IsNotNull(first, "没有别的桌面版在跑，第一份应当抢到");

            SingleInstance? second = OnOtherThread(SingleInstance.TryAcquire);
            Assert.IsNull(second, "第一份还在，第二份不该抢到");

            // 持有线程不释放就结束，等同于进程崩溃：互斥量被遗弃，而第一份的句柄还开着（名字仍存在）
            release.Set();
            holder.Join();

            third = OnOtherThread(SingleInstance.TryAcquire);
            Assert.IsNotNull(third, "上一份崩溃后下一份必须能接手，否则崩一次就再也打不开");
        } finally {
            release.Set();
            third?.Dispose();
            first?.Dispose();
        }
    }

    /// <summary>在一个新线程上执行并取回结果——模拟「另一份」。</summary>
    private static T OnOtherThread<T>(Func<T> func)
    {
        T result = default!;
        Thread t = new(() => result = func());
        t.Start();
        t.Join();
        return result;
    }
}
