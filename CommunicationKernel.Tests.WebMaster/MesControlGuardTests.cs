// -----------------------------------------------------------------------------
// 文件: MesControlGuardTests.cs
// 层级: 测试
// 作用: 锁住「这个控制按钮能不能按」这道关口。
//
// 为什么值得测:
//   这是整个工程里唯一挡在「写 PLC」前面的一道判断。放行错了，
//   一台不该动的设备会动起来；而<b>现场没有任何提示</b>——设备动了就是动了。
//
//   四条规则的<b>顺序</b>同样要锁住。它决定了操作员看到哪一句提示，
//   进而决定他下一步去哪儿改。顺序错了不会有人报错，只会让人到处乱找。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class MesControlGuardTests
{
    // =========================================================================
    // 构造
    // =========================================================================

    /// <summary>一个配好的启动点位：绑了变量，写 1，脉冲 300 ms。</summary>
    private static WebPointRef Point(string varId = "v1", string write = "1", int pulse = 300) =>
        new() { VariableId = varId, WriteValue = write, PulseMs = pulse };

    /// <summary>一条可写的变量。</summary>
    private static WebVariable Var(
        string name = "启动", string addr = "coil:0", VariableAccess access = VariableAccess.ReadWrite) =>
        new() { Id = "v1", Name = name, Address = addr, DataType = "Bool", Access = access };

    // =========================================================================
    // 放行
    // =========================================================================

    /// <summary>四条都过时才放行。</summary>
    [TestMethod]
    public void AllGood_Allows()
    {
        MesControlCheck c = MesControlGuard.Check(Point(), Var(), routeOnline: true);

        Assert.IsTrue(c.Allowed);
    }

    /// <summary>
    /// 放行时那句提示写的是<b>这次会做什么</b>。
    /// </summary>
    /// <remarks>
    /// 按钮的 title 直接用它。按之前看不见要写哪条点位的话，
    /// 配错了只能等设备有反应（或者没反应）才发现。
    /// </remarks>
    [TestMethod]
    public void AllGood_ReasonDescribesTheWrite()
    {
        MesControlCheck c = MesControlGuard.Check(
            Point(write: "1", pulse: 300), Var("启动", "coil:0"), routeOnline: true);

        StringAssert.Contains(c.Reason, "启动");
        StringAssert.Contains(c.Reason, "coil:0");
        StringAssert.Contains(c.Reason, "1");
        StringAssert.Contains(c.Reason, "300");
    }

    /// <summary>不脉冲时要说清是「保持」，那是完全不同的一种行为。</summary>
    [TestMethod]
    public void NoPulse_SaysItHolds()
    {
        MesControlCheck c = MesControlGuard.Check(Point(pulse: 0), Var(), routeOnline: true);

        Assert.IsTrue(c.Allowed);
        StringAssert.Contains(c.Reason, "保持");
    }

    // =========================================================================
    // 拦截
    // =========================================================================

    /// <summary>没绑点位。最常见的一种，也是唯一一种「本来就该灰着」。</summary>
    [TestMethod]
    public void Unbound_Blocks()
    {
        MesControlCheck c = MesControlGuard.Check(
            new WebPointRef(), variable: null, routeOnline: true);

        Assert.IsFalse(c.Allowed);
        StringAssert.Contains(c.Reason, "未绑定");
    }

    /// <summary>点位本身为 null（配置残缺）时同样拦下，而不是抛异常。</summary>
    [TestMethod]
    public void NullPoint_Blocks()
    {
        MesControlCheck c = MesControlGuard.Check(null!, variable: null, routeOnline: true);

        Assert.IsFalse(c.Allowed);
    }

    /// <summary>
    /// 绑了，但那条变量后来被删了。
    /// </summary>
    /// <remarks>
    /// 这一条比「没绑」更要紧：点位看起来是配好的，按钮也就亮着，
    /// 按下去却指向空处。必须拦在下发之前。
    /// </remarks>
    [TestMethod]
    public void VariableDeleted_Blocks()
    {
        MesControlCheck c = MesControlGuard.Check(Point(), variable: null, routeOnline: true);

        Assert.IsFalse(c.Allowed);
        StringAssert.Contains(c.Reason, "已被删除");
    }

    /// <summary>
    /// 变量被设成只读。
    /// </summary>
    /// <remarks>
    /// PLC 侧多半也会拒，但不该走到那一步——发出去再被拒，
    /// 日志里会多一条看着像通讯故障的写入失败。
    /// </remarks>
    [TestMethod]
    public void ReadOnlyVariable_Blocks()
    {
        MesControlCheck c = MesControlGuard.Check(
            Point(), Var(access: VariableAccess.ReadOnly), routeOnline: true);

        Assert.IsFalse(c.Allowed);
        StringAssert.Contains(c.Reason, "只读");
    }

    /// <summary>
    /// 设备不在线。
    /// </summary>
    /// <remarks>
    /// 此时下发只会等到超时，而超时之后<b>没人说得清那一帧到底有没有到设备</b>。
    /// 这种不确定性落在启动点位上，比落在读值上严重得多。
    /// </remarks>
    [TestMethod]
    public void RouteOffline_Blocks()
    {
        MesControlCheck c = MesControlGuard.Check(Point(), Var(), routeOnline: false);

        Assert.IsFalse(c.Allowed);
        StringAssert.Contains(c.Reason, "未连接");
    }

    // =========================================================================
    // 顺序
    // =========================================================================

    /// <summary>
    /// 多个条件同时不满足时，报最靠前的那一条。
    /// </summary>
    /// <remarks>
    /// 顺序是：没配 → 变量没了 → 只读 → 设备没连上。
    /// 从「根本没开始配」一路查到「配好了但现在连不上」，
    /// 这个次序对应操作员该去修的先后。
    /// <para>
    /// 倒过来报的话，一个根本没绑点位的按钮会提示「设备未连接」，
    /// 人就会跑去设备管理页反复点连接——那里什么问题都没有。
    /// </para>
    /// </remarks>
    [TestMethod]
    public void Precedence_ReportsTheFirstFailure()
    {
        // 没绑 + 离线 → 说没绑
        MesControlCheck a = MesControlGuard.Check(new WebPointRef(), null, routeOnline: false);
        StringAssert.Contains(a.Reason, "未绑定");

        // 变量没了 + 离线 → 说变量没了
        MesControlCheck b = MesControlGuard.Check(Point(), null, routeOnline: false);
        StringAssert.Contains(b.Reason, "已被删除");

        // 只读 + 离线 → 说只读
        MesControlCheck c = MesControlGuard.Check(
            Point(), Var(access: VariableAccess.ReadOnly), routeOnline: false);
        StringAssert.Contains(c.Reason, "只读");
    }

    /// <summary>只读的提示里要带上变量名，否则不知道该去改哪一条。</summary>
    [TestMethod]
    public void ReadOnlyReason_NamesTheVariable()
    {
        MesControlCheck c = MesControlGuard.Check(
            Point(), Var("急停复位", access: VariableAccess.ReadOnly), routeOnline: true);

        StringAssert.Contains(c.Reason, "急停复位");
    }

    // =========================================================================
    // 整线合成
    // =========================================================================

    /// <summary>
    /// 只要还有一台能下发就放行。
    /// </summary>
    /// <remarks>
    /// 这是「连不上的控制器就不管他，要保持整线启动」那条规矩。
    /// 为了两台掉线的设备把另外八台也拦下，等于让整条线陪着一起停。
    /// </remarks>
    [TestMethod]
    public void Aggregate_OneReadyIsEnough()
    {
        MesControlCheck ok = MesControlGuard.Check(Point(), Var(), true);
        MesControlCheck off = MesControlGuard.Check(Point(), Var(), false);

        MesControlCheck a = MesControlGuard.Aggregate(new[] { off, off, ok, off });

        Assert.IsTrue(a.Allowed);
    }

    /// <summary>
    /// 有工站被跳过时，提示里必须说出来。
    /// </summary>
    /// <remarks>
    /// 按钮是亮的、按下去只动了一半，而操作员以为整条线都起来了——
    /// 那比按钮灰着危险得多。
    /// </remarks>
    [TestMethod]
    public void Aggregate_SaysHowManyWillMoveAndHowManySkip()
    {
        MesControlCheck ok = MesControlGuard.Check(Point(), Var(), true);
        MesControlCheck off = MesControlGuard.Check(Point(), Var(), false);

        MesControlCheck a = MesControlGuard.Aggregate(new[] { ok, ok, off });

        StringAssert.Contains(a.Reason, "2");        // 会下发 2 站
        StringAssert.Contains(a.Reason, "1 站跳过"); // 跳过 1 站
        StringAssert.Contains(a.Reason, "不会整条起来");
    }

    /// <summary>全部就绪时不提跳过，只说一共几站。</summary>
    [TestMethod]
    public void Aggregate_AllReady_SaysTotal()
    {
        MesControlCheck ok = MesControlGuard.Check(Point(), Var(), true);

        MesControlCheck a = MesControlGuard.Aggregate(new[] { ok, ok, ok });

        Assert.IsTrue(a.Allowed);
        StringAssert.Contains(a.Reason, "全部 3 站");
        Assert.DoesNotContain("跳过", a.Reason, "全都能下发时不该提跳过");
    }

    /// <summary>一台都下发不了时拦下，并带上具体原因。</summary>
    [TestMethod]
    public void Aggregate_NoneReady_Blocks()
    {
        MesControlCheck off = MesControlGuard.Check(Point(), Var(), false);

        MesControlCheck a = MesControlGuard.Aggregate(new[] { off, off });

        Assert.IsFalse(a.Allowed);
        StringAssert.Contains(a.Reason, "未连接");
    }

    /// <summary>一个工站都没有的线，说的是「没有工站」而不是「没绑点位」。</summary>
    /// <remarks>提示要指向真正该做的下一步：先把设备加进工艺流。</remarks>
    [TestMethod]
    public void Aggregate_NoStations_SaysSo()
    {
        MesControlCheck a = MesControlGuard.Aggregate(Array.Empty<MesControlCheck>());

        Assert.IsFalse(a.Allowed);
        StringAssert.Contains(a.Reason, "还没有工站");
    }

    /// <summary>每一条不放行的提示都要说清下一步去哪儿，不能只说「不可用」。</summary>
    [TestMethod]
    public void EveryBlockReason_PointsSomewhere()
    {
        MesControlCheck[] blocked =
        {
            MesControlGuard.Check(new WebPointRef(), null, true),
            MesControlGuard.Check(Point(), null, true),
            MesControlGuard.Check(Point(), Var(access: VariableAccess.ReadOnly), true),
            MesControlGuard.Check(Point(), Var(), false),
        };

        foreach (MesControlCheck c in blocked)
        {
            Assert.IsFalse(c.Allowed);

            // 「产线配置」「变量配置」「设备管理」——总得指向一个页面
            bool guides = c.Reason.Contains("产线配置")
                || c.Reason.Contains("变量配置")
                || c.Reason.Contains("设备管理");

            Assert.IsTrue(guides, "提示没有指向任何页面: " + c.Reason);
        }
    }

    // =========================================================================
    // 原因分类
    // =========================================================================

    /// <summary>
    /// 每一种拦截都要带上自己的分类。
    /// </summary>
    /// <remarks>
    /// 界面靠这一项<b>归类计数</b>。此前只有一个布尔，界面就把「不能按」
    /// 一律当成「没配点位」——于是一条点位早已配全、只是设备没连上的产线，
    /// 被提示成「3 站未配启停点位，逐站去配」。人跑去配置页翻了半天，
    /// 那里什么都不缺，而真正要做的是去把设备连上。
    /// </remarks>
    [TestMethod]
    public void EachBlock_CarriesItsOwnCategory()
    {
        Assert.AreEqual(
            MesBlock.Unbound,
            MesControlGuard.Check(new WebPointRef(), null, true).Block);

        Assert.AreEqual(
            MesBlock.VariableGone,
            MesControlGuard.Check(Point(), null, true).Block);

        Assert.AreEqual(
            MesBlock.ReadOnly,
            MesControlGuard.Check(Point(), Var(access: VariableAccess.ReadOnly), true).Block);

        Assert.AreEqual(
            MesBlock.Offline,
            MesControlGuard.Check(Point(), Var(), false).Block);
    }

    /// <summary>放行时不带分类。</summary>
    [TestMethod]
    public void Allowed_HasNoBlock()
    {
        Assert.AreEqual(MesBlock.None, MesControlGuard.Check(Point(), Var(), true).Block);
    }

    /// <summary>
    /// 点位配全、只是设备没连上时，分类必须是「没连上」。
    /// </summary>
    /// <remarks>
    /// 这一条就是那个 bug 的原样复现：三站全都配好了启动点位，三台全都离线。
    /// 分类若给成 Unbound，界面就会去催人配一个早就配好的东西。
    /// </remarks>
    [TestMethod]
    public void ConfiguredButOffline_IsOffline_NotUnbound()
    {
        MesControlCheck off = MesControlGuard.Check(Point(), Var(), routeOnline: false);

        Assert.AreEqual(MesBlock.Offline, off.Block);
        Assert.AreNotEqual(MesBlock.Unbound, off.Block);

        MesControlCheck line = MesControlGuard.Aggregate(new[] { off, off, off });

        Assert.IsFalse(line.Allowed);
        Assert.AreEqual(MesBlock.Offline, line.Block);
    }

    /// <summary>
    /// 一站都不能下发时，报<b>能动手改的</b>那一类，而不是数量最多的那一类。
    /// </summary>
    /// <remarks>
    /// 两站没配点位、三站掉线时说「未配点位」：那是人现在就能改的。
    /// 说「未连接」会让人去查一条其实没毛病的网线，而且线接通之后
    /// 按钮仍然是灰的，等于白跑一趟。
    /// </remarks>
    [TestMethod]
    public void Aggregate_PrefersTheFixableCategory()
    {
        MesControlCheck unbound = MesControlGuard.Check(new WebPointRef(), null, true);
        MesControlCheck off = MesControlGuard.Check(Point(), Var(), false);

        MesControlCheck a = MesControlGuard.Aggregate(new[] { off, off, off, unbound, unbound });

        Assert.AreEqual(MesBlock.Unbound, a.Block);
    }

    /// <summary>没有工站时也有自己的分类。</summary>
    [TestMethod]
    public void NoStation_HasItsOwnCategory()
    {
        Assert.AreEqual(
            MesBlock.NoStation, MesControlGuard.Aggregate(Array.Empty<MesControlCheck>()).Block);
    }
}
