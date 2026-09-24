// -----------------------------------------------------------------------------
// 文件: AppIconTests.cs
// 层级: 测试 — WPF 端
// 作用: 锁住「桌面版 exe 带着自己的图标」。
//
// 为什么值得测:
//   托盘、任务栏、Alt+Tab 都从 exe 里取图标（托盘见 WpfTrayIcon.LoadIcon）。
//   csproj 里的 ApplicationIcon 曾经放在「指定了 RuntimeIdentifier 才生效」的属性组里——
//   打安装包的那条路径有图标，dotnet build / VS 里 F5 出来的 exe 没有，
//   托盘右下角显示的是 Windows 默认的空白窗口图标。发布产物是好的，
//   所以打包前的检查也发现不了；没有任何报错，只有人看见了才知道。
//
//   本测试取的是测试输出目录里那份 exe——它就是普通 dotnet build 的产物，
//   正是出过问题的那条路径。
// -----------------------------------------------------------------------------

using System;
using System.Drawing;
using System.IO;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class AppIconTests
{
    [TestMethod]
    public void 普通构建出来的exe_带着程序自己的图标()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "CommunicationKernel.UI.Wpf.exe");
        Assert.IsTrue(File.Exists(exe), "测试输出目录里应当有桌面版的 exe：" + exe);

        string ico = Path.Combine(RepoRoot(), "CommunicationKernel.UI.Wpf", "app.ico");

        using Icon fromExe = Icon.ExtractAssociatedIcon(exe)!;
        using Bitmap actual = fromExe.ToBitmap();
        using Icon expectedIcon = new Icon(ico, actual.Width, actual.Height);
        using Bitmap expected = expectedIcon.ToBitmap();

        Assert.AreEqual(expected.Size, actual.Size);

        // 逐像素比：图标只要没嵌进 exe，取出来的就是系统默认图标，一个像素都对不上
        for (int x = 0; x < expected.Width; x++)
        {
            for (int y = 0; y < expected.Height; y++)
            {
                Assert.AreEqual(expected.GetPixel(x, y).ToArgb(), actual.GetPixel(x, y).ToArgb(),
                    "exe 里的图标不是 app.ico：多半是 csproj 的 ApplicationIcon 被放进了带条件的属性组，"
                    + "普通构建没带上，托盘会显示 Windows 默认图标。");
            }
        }
    }

    /// <summary>从测试输出目录向上找到解决方案根目录。</summary>
    private static string RepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CommunicationKernel.slnx")))
            dir = dir.Parent;

        Assert.IsNotNull(dir, "未能从测试输出目录定位到解决方案根目录");
        return dir!.FullName;
    }
}
