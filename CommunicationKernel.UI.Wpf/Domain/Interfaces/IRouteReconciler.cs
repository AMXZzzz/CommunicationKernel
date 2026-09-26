#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Interfaces/IRouteReconciler.cs
// 层级: UI 层 — WPF 领域契约
// 作用: 按需把本地设备配置重新推给 Hosting.App，使丢失的内存路由恢复可用。
// -----------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace CommunicationKernel.UI.Wpf.Domain.Interfaces
{
    /// <summary>
    /// 路由对账器：确保某条路由在 Hosting.App 侧确实存在。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hosting.App 的路由是纯内存对象，进程重启即全部丢失。此时上位机侧
    /// 所有读写都会收到 <c>RouteNotFound</c>，并且不会自行恢复——
    /// 轮询循环只会一直退避重试同一个必然失败的请求。
    /// </para>
    /// <para>
    /// 实现方须自行处理两件事，否则会比不重注册更糟：
    /// </para>
    /// <list type="number">
    ///   <item>
    ///     <b>并发合并</b>——一台设备上通常挂着几十个变量，宿主重启会让它们
    ///     在同一瞬间全部收到 RouteNotFound。若逐个发起注册，宿主会在一秒内
    ///     收到几十次同一条路由的 RegisterRoute。
    ///   </item>
    ///   <item>
    ///     <b>退避</b>——PLC 拔线时重注册同样会失败。不退避的话，
    ///     每个轮询周期都会再打一次，把失败放大成持续的请求风暴。
    ///     退避与后台自动连接用<b>同一本账</b>（10 → 20 → 40 → 60 秒），
    ///     日志也同样只记第一次与之后每 10 次——同一条路由不该有两套重试节奏。
    ///   </item>
    /// </list>
    /// <para>
    /// 两个入口的差别只在退避：后台路径（变量轮询）守退避，
    /// 人按下去的动作（MES 下发前自动连接）不守——和人点「连接」一样，要的是立刻试一次。
    /// 两者都不会替人把手动断开的设备连回去。
    /// </para>
    /// </remarks>
    public interface IRouteReconciler
    {
        /// <summary>
        /// 后台路径：确保指定路由在 Hosting.App 侧存在，必要时用本地留存的配置重新注册。
        /// 守退避——还在退避窗口里就直接返回 false，不发请求。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>
        /// 路由现已可用返回 true；本地没有该设备的配置、被人手动断开、处于退避窗口内、
        /// 或重新注册失败均返回 false。
        /// </returns>
        Task<bool> EnsureRouteAsync(string routeId, CancellationToken ct);

        /// <summary>
        /// 人发起的动作：立刻尝试让路由可用，不等退避。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>同 <see cref="EnsureRouteAsync"/>，只是不看退避窗口。</returns>
        /// <remarks>
        /// 用于 MES 下发前的「就差没连上」自动连接：操作员按下启动，
        /// 要是因为这条路由刚好退避到 40 秒而被一句「连不上」挡回去，他只会再按一次、
        /// 再被挡一次。结果照样记进退避账，后台据此接着排期。
        /// </remarks>
        Task<bool> ConnectNowAsync(string routeId, CancellationToken ct);

        /// <summary>
        /// 这台设备是不是被人在设备页手动断开了。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <returns>是则两个入口都一律不替它注册。</returns>
        /// <remarks>
        /// 供调用方给出准确的提示：同样是返回 false，
        /// 「PLC 连不上」要去查现场，「人手动断开了」要去设备页点连接，动作完全不同。
        /// 默认实现返回 false，只做对账、不管断开的实现（测试替身）不必改。
        /// </remarks>
        bool IsManuallyDisconnected(string routeId) => false;
    }
}
