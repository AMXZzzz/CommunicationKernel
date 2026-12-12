// -----------------------------------------------------------------------------
// 文件: RouteRegistrationCodeTests.cs
// 层级: 测试 — WPF UI
// 作用: 注册错误码的解释。三种「占位被占着」的码结论互不相同，混为一谈就会谎报。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.Wpf.Services.Devices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CommunicationKernel.Tests.Wpf;

/// <summary>
/// 注册被拒时，这个码到底说明了什么。
/// </summary>
/// <remarks>
/// 三种码看着都像「这条路由已经有人管了」，给调用方的结论却完全相反：
/// <list type="bullet">
///   <item><b>RouteBusy</b> — 它此刻就在宿主上。按成功处理。</item>
///   <item><b>RouteRegistering</b> — 另一次注册正卡在建链上，还没出结果。什么都没证明。</item>
///   <item><b>RouteConflict</b> — 端点被<b>另一台</b>设备占着，这一台不在。真失败。</item>
/// </list>
/// 前两种曾共用 RouteBusy 并一律按成功处理，于是现场出现过
/// 「横幅说已连接、卡片说离线」：后台正在试一台连不通的 PLC，
/// 人这一瞬间点了「连接」，界面当场报成功，那次尝试几秒后失败。
/// </remarks>
[TestClass]
public sealed class RouteRegistrationCodeTests
{
    [TestMethod]
    public void RouteBusy_MeansItIsOnHostRightNow()
    {
        Assert.IsTrue(RouteRegistration.IsAlreadyOnHost("RouteBusy"));
        Assert.IsFalse(RouteRegistration.IsRegistrationInFlight("RouteBusy"));
    }

    [TestMethod]
    public void RouteRegistering_IsNotTreatedAsConnected()
    {
        Assert.IsTrue(RouteRegistration.IsRegistrationInFlight("RouteRegistering"));

        // 这一条是整个修复的要害：它一旦被当成「已经在宿主上」，界面就会报已连接
        Assert.IsFalse(RouteRegistration.IsAlreadyOnHost("RouteRegistering"),
            "那一次注册可能正在连一台连不通的 PLC，几秒后失败——不能替它保证会成功");
    }

    [TestMethod]
    public void RouteConflict_IsNeitherOfThem()
    {
        Assert.IsFalse(RouteRegistration.IsAlreadyOnHost("RouteConflict"));
        Assert.IsFalse(RouteRegistration.IsRegistrationInFlight("RouteConflict"));
    }

    /// <summary>错误码经 gRPC 以字符串传来，大小写不该改变判断。</summary>
    [TestMethod]
    [DataRow("routeregistering")]
    [DataRow("ROUTEREGISTERING")]
    public void CodeComparison_IgnoresCase(string code)
    {
        Assert.IsTrue(RouteRegistration.IsRegistrationInFlight(code));
    }

    /// <summary>
    /// 「正在连接中」要说成还没出结果，不能说成失败。
    /// </summary>
    /// <remarks>
    /// 措辞决定操作员下一步干什么：说失败，他会去查线路、查参数——
    /// 而那边可能正连得好好的。该让他去看设备列表里的状态。
    /// </remarks>
    [TestMethod]
    public void InFlight_IsDescribedAsPendingNotFailure()
    {
        string text = RouteRegistration.Describe("RouteRegistering", "route_id registration already in progress: plc-1");

        StringAssert.Contains(text, "后台", "要让人知道已经有一次在试了，别重复点");
        Assert.DoesNotContain("失败", text, StringComparison.Ordinal);
    }
}
