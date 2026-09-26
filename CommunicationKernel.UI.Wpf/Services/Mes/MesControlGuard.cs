#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Mes/MesControlGuard.cs
// 层级: UI 层 — WPF MES 控制关口
// 作用: 回答一个问题——「这个启停按钮现在能不能按，不能的话为什么」。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Mes/MesControlGuard.cs，判定逐条一致。
//
// 为什么单独一个类：
//   这个判断要用在两处——界面渲染按钮时，以及真正下发之前再挡一次。
//   两处各写一遍的话，迟早出现「界面是亮的、按下去却被拒」，
//   或者更糟：界面拦住了，而下发路径没拦。
//
// 纯函数，不碰界面、不碰 I/O，因此可以直接测。
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services.Mes
{
    /// <summary>控制关口。纯函数。</summary>
    public static class MesControlGuard
    {
        /// <summary>
        /// 判断一个点位此刻能不能下发。
        /// </summary>
        /// <param name="point">点位配置。</param>
        /// <param name="variable">点位指向的变量；已被删除时传 null。</param>
        /// <param name="routeOnline">这台设备的链路通不通。</param>
        /// <remarks>
        /// 判断顺序是<b>按可处理性</b>排的，不是随手排的：先说人现在就能动手改的
        /// （没配、变量没了、方向错了），最后才说连接。顺序反过来的话，
        /// 一个既没配点位又没连上的工站会被提示成「设备未连接」，
        /// 人接好线回来一看按钮还是灰的。
        /// </remarks>
        public static MesControlCheck Check(PointRef point, VariableItem variable, bool routeOnline)
        {
            // 没配点位。这是最常见的一种，也是唯一一种「本来就该是灰的」
            if (point == null || !point.Bound)
                return Fail("未绑定点位。到「产线配置」里选一条变量。", MesBlock.Unbound);

            // 配了，但那条变量后来被删了。留着一个指向空处的按钮比灰着更危险——
            // 它看起来是能按的
            if (variable == null)
                return Fail("点位指向的变量已被删除。到「产线配置」重新选一条。", MesBlock.VariableGone);

            // 方向被改成只读。PLC 侧多半也会拒，但不该让它走到那一步：
            // 发出去再被拒，日志里会多一条没必要的通讯失败
            if (variable.Access == VariableAccess.ReadOnly)
                return Fail(
                    "变量「" + variable.Name + "」是只读的。到「变量配置」改读写方向。",
                    MesBlock.ReadOnly);

            // 设备不在线。此时下发只会等到超时，而超时之后没人说得清那一帧到底有没有到设备。
            // 控制点位上的这种不确定性比读值上的严重得多
            if (!routeOnline)
                return Fail("设备未连接。到「设备管理」点「连接」。", MesBlock.Offline);

            return new MesControlCheck { Allowed = true, Reason = Describe(point, variable) };
        }

        /// <summary>
        /// 把各工站的判断合成整线那一个按钮的可用性。
        /// </summary>
        /// <param name="perStation">每个工站的判断结果，按工艺流顺序。</param>
        /// <remarks>
        /// 一条产线就是由一个个控制器组成的，整线启动＝把启动写给每一台。
        /// 因此只要<b>还有一台能下发</b>就放行——为了两台掉线的设备把另外八台
        /// 也拦下，等于让整条线陪着一起停。
        /// <para>
        /// 但提示里必须写清会下发几站、跳过几站。按钮是亮的、按下去只动了一半，
        /// 而操作员以为整条线都起来了——那比按钮灰着危险得多。
        /// </para>
        /// </remarks>
        public static MesControlCheck Aggregate(IReadOnlyList<MesControlCheck> perStation)
        {
            if (perStation == null || perStation.Count == 0)
                return Fail("这条线还没有工站。到「产线配置」里添加。", MesBlock.NoStation);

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

                return Fail(perStation.Count + " 个工站都不能下发。" + first, block);
            }

            string text = "向 " + ready + " 个工站下发";

            return new MesControlCheck
            {
                Allowed = true,
                Reason = skipped == 0
                    ? text + "（全部 " + perStation.Count + " 站）"
                    : text + "；" + skipped + " 站跳过（未连接或未绑定点位），这条线不会整条起来"
            };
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
        /// 把这次下发会做什么写成一句话，用作按钮提示。
        /// </summary>
        /// <remarks>
        /// 写的是哪条变量、哪个地址、什么值、脉冲多久——按之前就该看得见。
        /// 只写「启动」的话，点位配错了也要等到设备有反应（或没反应）才发现。
        /// </remarks>
        public static string Describe(PointRef point, VariableItem variable)
        {
            string head = "写 " + variable.Name + " (" + variable.Address + ") = " + point.WriteValue;

            return point.PulseMs > 0
                ? head + "，" + point.PulseMs + " ms 后自动写 0"
                : head + "，保持不复位";
        }

        /// <summary>拼一个「不能按」的结果。</summary>
        private static MesControlCheck Fail(string reason, MesBlock block) =>
            new MesControlCheck { Allowed = false, Reason = reason, Block = block };
    }
}
