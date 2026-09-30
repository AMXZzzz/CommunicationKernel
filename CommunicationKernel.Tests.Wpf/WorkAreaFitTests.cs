// -----------------------------------------------------------------------------
// 文件: WorkAreaFitTests.cs
// 层级: 测试 — WPF 端
// 作用: 锁住「主窗口显示前收进工作区」的计算（Views/Shell/WorkAreaFit.Fit）。
//
// 为什么值得测:
//   主窗口默认 1280×900（逻辑像素）。笔记本 1920×1080 开 150% 缩放，工作区只有 1280×688，
//   CenterScreen 只居中不收缩，顶边落在 -106：自绘标题栏整条在屏幕外，窗口拖不回来。
//   开发机屏幕大，这个问题在这里永远看不到，只能在现场的笔记本上被发现。
//   挂接与 Win32 那一半靠真机验证；这里锁住算法本身。
// -----------------------------------------------------------------------------

using System.Windows;
using CommunicationKernel.UI.Wpf.Views.Shell;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class WorkAreaFitTests
{
    [TestMethod]
    public void 笔记本150缩放_窗口比工作区高_收矮并贴住工作区顶边()
    {
        // CenterScreen 按 900 高算出来的位置：顶边在 -106
        Rect window = new(0, -106, 1280, 900);
        Rect work = new(0, 0, 1280, 688);

        Rect fitted = WorkAreaFit.Fit(window, work);

        Assert.AreEqual(new Rect(0, 0, 1280, 688), fitted);
    }

    [TestMethod]
    public void 窗口宽高都超_收小后在工作区里居中()
    {
        Rect window = new(-200, -100, 1600, 1000);
        Rect work = new(0, 0, 1200, 800);

        Assert.AreEqual(new Rect(0, 0, 1200, 800), WorkAreaFit.Fit(window, work));
    }

    [TestMethod]
    public void 只有高度超_宽度与横向位置不动()
    {
        // 1536×824：1920×1080 开 125%
        Rect window = new(128, -38, 1280, 900);
        Rect work = new(0, 0, 1536, 824);

        Assert.AreEqual(new Rect(128, 0, 1280, 824), WorkAreaFit.Fit(window, work));
    }

    [TestMethod]
    public void 放得下的窗口_原样不动()
    {
        Rect window = new(640, 246, 1280, 900);
        Rect work = new(0, 0, 2560, 1392);

        Assert.AreEqual(window, WorkAreaFit.Fit(window, work));
    }

    [TestMethod]
    public void 放得下但出了边_推回工作区()
    {
        Rect window = new(2000, 900, 1280, 900);
        Rect work = new(0, 0, 2560, 1392);

        Assert.AreEqual(new Rect(1280, 492, 1280, 900), WorkAreaFit.Fit(window, work));
    }

    [TestMethod]
    public void 副屏在主屏左边_工作区坐标为负_照样收进去()
    {
        Rect window = new(-1920 - 50, -120, 1280, 900);
        Rect work = new(-1920, 0, 1920, 1040);

        Assert.AreEqual(new Rect(-1920, 0, 1280, 900), WorkAreaFit.Fit(window, work));
    }
}
