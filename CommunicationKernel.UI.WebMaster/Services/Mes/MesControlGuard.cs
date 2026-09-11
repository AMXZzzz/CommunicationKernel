// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesControlGuard.cs
// 层级: UI 层 — MES 控制的准入判断
// 作用: 回答一个问题——这个控制点位，现在能不能按？
//
// 为什么单独成一处：
//   这条规则有<b>两个</b>调用方，且两次都必须一致：
//     · MesDataSource  —— 算快照时决定按钮灰不灰、鼠标悬上去说什么
//     · MesControlService —— 真正下发之前再挡一次
//   两处各写一份的话，迟早会出现「按钮是亮的，按下去说不让按」，
//   或者更糟——「按钮该灰没灰，按下去真写了」。
//
//   第二次检查不是多余的：快照是上一帧算的，从渲染到点击之间，
//   路由可能掉线、变量可能被删、方向可能被改成只读。
//   按钮的灰是<b>界面护栏</b>，这里的拦截才是<b>关口</b>。
//
// 本类不发任何 I/O，只看配置与会话里已有的状态。
// -----------------------------------------------------------------------------

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>
/// 不能下发的原因分类。
/// </summary>
/// <remarks>
/// 光有一句人话不够，界面还要能<b>按原因归类计数</b>：
/// 「3 站未配点位」和「3 站未连接」是完全不同的两件事，前者要去配置，
/// 后者要去接线。
/// <para>
/// 这一项是补上去的：此前只有 <c>Allowed</c> 一个布尔，界面拿不到原因，
/// 就把「不能按」一律当成「没配」——于是一条<b>点位早就配全、只是设备没连上</b>
/// 的产线，被提示成「3 站未配启停点位，逐站去配」，人跑去配置页翻了半天，
/// 那里什么都不缺。
/// </para>
/// </remarks>
public enum MesBlock
{
    /// <summary>能按。</summary>
    None = 0,

    /// <summary>没选点位。</summary>
    Unbound,

    /// <summary>选了，但那条变量已被删除。</summary>
    VariableGone,

    /// <summary>变量是只读的。</summary>
    ReadOnly,

    /// <summary>设备没连上。</summary>
    Offline,

    /// <summary>这条线还没有工站。</summary>
    NoStation,
}

/// <summary>一个控制点位当前能否下发。</summary>
/// <param name="Allowed">能不能按。</param>
/// <param name="Reason">
/// 不能按的原因，直接用作按钮的 title；能按时是这次要写什么，同样用作 title——
/// 按下去会发生什么，应当在按之前就看得见。
/// </param>
/// <param name="Block">不能按的原因分类，供界面归类计数；能按时为 <see cref="MesBlock.None"/>。</param>
public readonly record struct MesControlCheck(
    bool Allowed, string Reason, MesBlock Block = MesBlock.None);

/// <summary>控制点位的准入规则。无状态。</summary>
public static class MesControlGuard
{
    /// <summary>
    /// 判断一个控制点位现在能不能下发。
    /// </summary>
    /// <param name="point">点位选择，来自产线配置。</param>
    /// <param name="variable">该点位指向的变量；已被删除时传 null。</param>
    /// <param name="routeOnline">该设备的路由此刻通不通。</param>
    /// <remarks>
    /// 顺序即优先级，从「配都没配」一路查到「能写但设备不在线」。
    /// 每一条都对应一种现场真会遇到的情况，提示语要说清下一步该去哪儿改，
    /// 只说「不可用」等于让人自己猜。
    /// </remarks>
    public static MesControlCheck Check(WebPointRef point, WebVariable? variable, bool routeOnline)
    {
        // 没配点位。这是最常见的一种，也是唯一一种「本来就该是灰的」
        if (point is null || !point.Bound)
            return new MesControlCheck(
                false, "未绑定点位。到「产线配置」里选一条变量。", MesBlock.Unbound);

        // 配了，但那条变量后来被删了。留着一个指向空处的按钮比灰着更危险——
        // 它看起来是能按的
        if (variable is null)
            return new MesControlCheck(
                false, "点位指向的变量已被删除。到「产线配置」重新选一条。", MesBlock.VariableGone);

        // 方向被改成只读。PLC 侧多半也会拒，但不该让它走到那一步：
        // 发出去再被拒，日志里会多一条没必要的通讯失败
        if (!variable.CanWrite)
            return new MesControlCheck(
                false,
                "变量「" + variable.Name + "」是只读的。到「变量配置」改读写方向。",
                MesBlock.ReadOnly);

        // 设备不在线。此时下发只会等到超时，而超时之后没人说得清那一帧到底有没有到设备。
        // 控制点位上的这种不确定性比读值上的严重得多
        if (!routeOnline)
            return new MesControlCheck(
                false, "设备未连接。到「设备管理」点「连接」。", MesBlock.Offline);

        return new MesControlCheck(true, Describe(point, variable));
    }

    /// <summary>
    /// 把各工站的判断合成整线那一个按钮的可用性。
    /// </summary>
    /// <param name="perStation">每个工站的判断结果，按工艺流顺序。</param>
    /// <remarks>
    /// 一条产线就是由一个个控制器组成的，整线启动＝把启动写给每一台。
    /// 因此只要<b>还有一台能下发</b>就放行——为了两台掉线的设备把另外八台
    /// 也拦下，等于让整条线陪着一起停。这正是「连不上的就不管他」那条规矩。
    /// <para>
    /// 但提示里必须写清会下发几站、跳过几站。按钮是亮的、按下去只动了一半，
    /// 而操作员以为整条线都起来了——那比按钮灰着危险得多。
    /// </para>
    /// </remarks>
    public static MesControlCheck Aggregate(IReadOnlyList<MesControlCheck> perStation)
    {
        if (perStation is null || perStation.Count == 0)
            return new MesControlCheck(
                false, "这条线还没有工站。到「产线配置」里添加。", MesBlock.NoStation);

        int ready = 0;
        foreach (MesControlCheck c in perStation)
        {
            if (c.Allowed) ready++;
        }

        int skipped = perStation.Count - ready;

        // 一台都下发不了。此时按钮该灰
        if (ready == 0)
        {
            MesBlock block = Dominant(perStation);

            // 取第一条同类原因作为人话——同类的措辞一样，挑哪条都行
            string first = perStation.First(c => c.Block == block).Reason;

            return new MesControlCheck(
                false, perStation.Count + " 个工站都不能下发。" + first, block);
        }

        string text = "向 " + ready + " 个工站下发";

        return new MesControlCheck(
            true,
            skipped == 0
                ? text + "（全部 " + perStation.Count + " 站）"
                : text + "；" + skipped + " 站跳过（未连接或未绑定点位），这条线不会整条起来");
    }

    /// <summary>
    /// 一组工站里，哪一类阻塞最该先说。
    /// </summary>
    /// <remarks>
    /// 按<b>可处理性</b>排，不按数量排：配置问题排在连接问题前面。
    /// 两站没配点位、一站掉线时，说「未配点位」是对的——那是人现在就能动手改的；
    /// 说「未连接」则会让人去查一条其实没毛病的网线，而且线接通之后
    /// 按钮仍然是灰的，等于白跑一趟。
    /// </remarks>
    private static MesBlock Dominant(IReadOnlyList<MesControlCheck> perStation)
    {
        MesBlock[] order =
        {
            MesBlock.Unbound, MesBlock.VariableGone, MesBlock.ReadOnly, MesBlock.Offline,
        };

        foreach (MesBlock b in order)
        {
            foreach (MesControlCheck c in perStation)
            {
                if (c.Block == b) return b;
            }
        }

        return MesBlock.Offline;
    }

    /// <summary>
    /// 把这次下发会做什么写成一句话，用作按钮 title。
    /// </summary>
    /// <remarks>
    /// 写的是哪条变量、哪个地址、什么值、脉冲多久——按之前就该看得见。
    /// 只写「启动」的话，点位配错了也要等到设备有反应（或没反应）才发现。
    /// </remarks>
    public static string Describe(WebPointRef point, WebVariable variable)
    {
        string head = "写 " + variable.Name + " (" + variable.Address + ") = " + point.WriteValue;

        return point.PulseMs > 0
            ? head + "，" + point.PulseMs + " ms 后自动写 0"
            : head + "，保持不复位";
    }
}
