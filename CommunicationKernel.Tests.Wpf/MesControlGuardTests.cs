// -----------------------------------------------------------------------------
// 文件: MesControlGuardTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住「这个启停按钮能不能按，不能的话说什么」。
//
// 为什么值得测:
//   这道关口用在两处——界面渲染按钮时，以及真正下发之前再挡一次。
//   判错的两个方向都不会抛异常：
//     · 该拦没拦 —— 一帧写入发给了一台没连上的设备，等到超时，
//       而超时之后没人说得清那一帧到底有没有到 PLC；
//     · 不该拦拦了 —— 按钮灰着，操作员反复点，点到怀疑程序卡了。
//
//   原因分类（MesBlock）同样要锁：Web 端出过一次「点位早就配全、只是设备没连上」
//   被提示成「3 站未配启停点位」，人跑去配置页翻了半天，那里什么都不缺。
// -----------------------------------------------------------------------------

using System.Collections.Generic;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services.Mes;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class MesControlGuardTests
{
    /// <summary>一条可写、已绑的正常变量。</summary>
    private static VariableItem Writable() => new VariableItem
    {
        Id = "v1",
        Name = "启动",
        Address = "DT100",
        Access = VariableAccess.ReadWrite,
    };

    /// <summary>一个绑好的脉冲点位。</summary>
    private static PointRef Bound() => new PointRef
    {
        VariableId = "v1",
        WriteValue = "1",
        PulseMs = 300,
    };

    // =========================================================================
    // 单个点位
    // =========================================================================

    /// <summary>四个条件都满足时放行，并把「会写什么」说出来。</summary>
    [TestMethod]
    public void EverythingReady_Allows_AndSaysWhatItWillWrite()
    {
        MesControlCheck c = MesControlGuard.Check(Bound(), Writable(), routeOnline: true);

        Assert.IsTrue(c.Allowed);
        Assert.AreEqual(MesBlock.None, c.Block);
        StringAssert.Contains(c.Reason, "DT100", "提示里没说写哪个地址");
        StringAssert.Contains(c.Reason, "300", "提示里没说脉冲多久");
    }

    /// <summary>没绑点位。</summary>
    [TestMethod]
    public void NoPoint_IsUnbound()
    {
        MesControlCheck c = MesControlGuard.Check(new PointRef(), Writable(), routeOnline: true);

        Assert.IsFalse(c.Allowed);
        Assert.AreEqual(MesBlock.Unbound, c.Block);
    }

    /// <summary>
    /// 绑了，但那条变量后来被删了。
    /// </summary>
    /// <remarks>
    /// 这一条必须与「没绑」分开：留着一个指向空处的按钮比灰着更危险——
    /// 它在界面上看起来是能按的。
    /// </remarks>
    [TestMethod]
    public void VariableDeleted_IsItsOwnReason()
    {
        MesControlCheck c = MesControlGuard.Check(Bound(), null, routeOnline: true);

        Assert.IsFalse(c.Allowed);
        Assert.AreEqual(MesBlock.VariableGone, c.Block);
    }

    /// <summary>只读变量不许下发；WriteOnly 可以。</summary>
    /// <remarks>
    /// 发出去再被 PLC 拒，日志里会多一条看不懂的通讯失败。
    /// 而 WriteOnly 是能写的，把它一起拦掉就是误伤。
    /// </remarks>
    [TestMethod]
    public void ReadOnlyBlocked_WriteOnlyAllowed()
    {
        VariableItem ro = Writable();
        ro.Access = VariableAccess.ReadOnly;
        MesControlCheck blocked = MesControlGuard.Check(Bound(), ro, routeOnline: true);

        Assert.IsFalse(blocked.Allowed);
        Assert.AreEqual(MesBlock.ReadOnly, blocked.Block);

        VariableItem wo = Writable();
        wo.Access = VariableAccess.WriteOnly;

        Assert.IsTrue(
            MesControlGuard.Check(Bound(), wo, routeOnline: true).Allowed,
            "WriteOnly 是能写的，不该被拦");
    }

    /// <summary>设备没连上。</summary>
    [TestMethod]
    public void OfflineRoute_IsBlocked()
    {
        MesControlCheck c = MesControlGuard.Check(Bound(), Writable(), routeOnline: false);

        Assert.IsFalse(c.Allowed);
        Assert.AreEqual(MesBlock.Offline, c.Block);
    }

    /// <summary>
    /// 既没配点位又没连上时，先说「没配点位」。
    /// </summary>
    /// <remarks>
    /// 顺序反过来的话，人接好线回来一看按钮还是灰的——白跑一趟。
    /// 配置问题是他现在就能动手改的。
    /// </remarks>
    [TestMethod]
    public void UnboundAndOffline_ReportsTheFixableOne()
    {
        MesControlCheck c = MesControlGuard.Check(new PointRef(), null, routeOnline: false);

        Assert.AreEqual(MesBlock.Unbound, c.Block);
    }

    // =========================================================================
    // 整线合成
    // =========================================================================

    /// <summary>只要还有一台能下发，整线按钮就放行——但要说清跳过几站。</summary>
    /// <remarks>
    /// 为了两台掉线的设备把另外八台也拦下，等于让整条线陪着一起停。
    /// 而按钮亮着、按下去只动了一半却不说，比按钮灰着更危险。
    /// </remarks>
    [TestMethod]
    public void SomeStationsReady_AllowsAndSaysHowManyAreSkipped()
    {
        List<MesControlCheck> per = new List<MesControlCheck>
        {
            MesControlGuard.Check(Bound(), Writable(), routeOnline: true),
            MesControlGuard.Check(Bound(), Writable(), routeOnline: false),
            MesControlGuard.Check(Bound(), Writable(), routeOnline: false),
        };

        MesControlCheck line = MesControlGuard.Aggregate(per);

        Assert.IsTrue(line.Allowed);
        StringAssert.Contains(line.Reason, "1 个工站");
        StringAssert.Contains(line.Reason, "2 站跳过");
    }

    /// <summary>全部就绪时不提「跳过」。</summary>
    [TestMethod]
    public void AllReady_DoesNotMentionSkipping()
    {
        List<MesControlCheck> per = new List<MesControlCheck>
        {
            MesControlGuard.Check(Bound(), Writable(), routeOnline: true),
            MesControlGuard.Check(Bound(), Writable(), routeOnline: true),
        };

        MesControlCheck line = MesControlGuard.Aggregate(per);

        Assert.IsTrue(line.Allowed);
        Assert.DoesNotContain("跳过", line.Reason, "全部就绪却说有站被跳过");
    }

    /// <summary>一台都下发不了时才灰，且按可处理性挑原因。</summary>
    /// <remarks>
    /// 两站没配点位、一站掉线时说「未配点位」：那是人现在就能动手改的。
    /// 说「未连接」会让人去查一条其实没毛病的网线。
    /// </remarks>
    [TestMethod]
    public void NoneReady_BlocksAndPrefersTheFixableReason()
    {
        List<MesControlCheck> per = new List<MesControlCheck>
        {
            MesControlGuard.Check(new PointRef(), null, routeOnline: true),
            MesControlGuard.Check(new PointRef(), null, routeOnline: true),
            MesControlGuard.Check(Bound(), Writable(), routeOnline: false),
        };

        MesControlCheck line = MesControlGuard.Aggregate(per);

        Assert.IsFalse(line.Allowed);
        Assert.AreEqual(MesBlock.Unbound, line.Block);
        StringAssert.Contains(line.Reason, "3 个工站都不能下发");
    }

    /// <summary>一个工站都没有的线，说的是「去加工站」，不是「没配点位」。</summary>
    [TestMethod]
    public void EmptyLine_SaysAddStations()
    {
        MesControlCheck line = MesControlGuard.Aggregate(new List<MesControlCheck>());

        Assert.IsFalse(line.Allowed);
        Assert.AreEqual(MesBlock.NoStation, line.Block);
    }

    // =========================================================================
    // 三个按钮的合成
    // =========================================================================

    /// <summary>三个都按不了时 None 为 true，界面据此把原因摆到按钮旁边。</summary>
    [TestMethod]
    public void Controls_None_IsTrueOnlyWhenAllThreeAreBlocked()
    {
        MesControlCheck blocked = MesControlGuard.Check(new PointRef(), null, true);
        MesControlCheck ok = MesControlGuard.Check(Bound(), Writable(), true);

        Assert.IsTrue(new MesControls { Start = blocked, Stop = blocked, Reset = blocked }.None);
        Assert.IsFalse(new MesControls { Start = blocked, Stop = ok, Reset = blocked }.None);
    }
}
