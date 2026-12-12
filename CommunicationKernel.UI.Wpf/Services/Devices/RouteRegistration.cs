#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Devices/RouteRegistration.cs
// 层级: UI 层 — WPF 服务（设备）
// 作用: 按本地留存的设备配置向宿主注册路由，并集中解释注册 / 注销返回的错误码。
//
// 为什么单独成类:
//   注册一条路由的参数拼法（空介质按 Tcp、站号回落 StationNo、minIoIntervalMs 必须显式传）
//   此前在设备服务里写了两份：添加 / 更新按 DeviceInfo 拼一份，连接与自动连接按配置记录
//   拼一份。改漏一处，同一台设备「添加时」和「重连时」注册的参数就不一样，而且不报任何错。
//   错误码怎么解释（RouteBusy 算不算成功、RouteNotFound 算不算注销成功）也散在各处。
//   现在设备服务、自动连接两方都从这里走。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;

namespace CommunicationKernel.UI.Wpf.Services.Devices
{
    /// <summary>
    /// 路由注册的参数拼装与错误码解释。
    /// </summary>
    internal static class RouteRegistration
    {
        /// <summary>
        /// RouteBusy：宿主上<b>此刻就有</b>这个 RouteId。各处按成功处理。
        /// </summary>
        /// <remarks>
        /// 端点被<b>另一台</b>设备占着是 <see cref="RouteConflictCode"/>，不在此列——
        /// 它照常走失败分支、照常退避。两者曾共用 RouteBusy，那时撞了端点的设备
        /// 会被当成「已连接」：界面报成功、设备其实不在宿主上，后台每一拍还去真机上建一次链再回滚。
        /// <para>
        /// 「另一次注册正在进行」曾经也挤在这个码里，同样被按成功处理，
        /// 结果是同一类谎报，见 <see cref="RouteRegisteringCode"/>。
        /// </para>
        /// </remarks>
        private const string RouteBusyCode = "RouteBusy";

        /// <summary>
        /// RouteRegistering：同一条路由另有一次注册正卡在建链上，结果未知。
        /// </summary>
        /// <remarks>
        /// 不能按成功处理：那一次可能正在连一台连不通的 PLC，几秒后失败把路由还回去，
        /// 而界面已经报过「已连接」了。也不该按失败退避——本次请求根本没发起。
        /// 调用方应当说「正在连接中」，并以设备列表里的实际状态为准。
        /// </remarks>
        private const string RouteRegisteringCode = "RouteRegistering";

        /// <summary>RouteConflict：端点被另一台设备占着。配置问题，只在给人看的原因里单独翻译。</summary>
        private const string RouteConflictCode = "RouteConflict";

        /// <summary>RouteNotFound：宿主上没有这条路由。</summary>
        private const string RouteNotFoundCode = "RouteNotFound";

        /// <summary>按本地留存的配置注册一条路由。</summary>
        /// <param name="client">gRPC 客户端。</param>
        /// <param name="record">设备配置。</param>
        /// <param name="ct">取消令牌，必须传到底：注册会真的去建连接，超时能耗掉数秒。</param>
        /// <returns>(是否成功, 错误码, 错误描述)。</returns>
        /// <remarks>
        /// minIoIntervalMs 必须显式传：省略会落到 SDK 签名上的默认值 100，
        /// 而引擎只要收到正数就原样采用，TCP 路由也会被塞进 100ms 帧间静默，
        /// 把链路限死在 10 次 I/O／秒。传 0 才是「按介质取引擎默认」。
        /// </remarks>
        internal static async Task<(bool Ok, string Code, string Message)> RegisterAsync(
            HostingClient client, DeviceConfigStore.DeviceRecord record, CancellationToken ct, bool resumeManually = false)
        {
            // 空介质按 Tcp。必须用 IsNullOrWhiteSpace 判断——界面对象的字符串字段默认是
            // string.Empty 而非 null，用 ?? 兜底会失效（历史缺陷即源于此）
            string transportKind = string.IsNullOrWhiteSpace(record.TransportKind)
                ? "Tcp"
                : record.TransportKind.Trim();

            // 站号优先用字符串形式，否则回落 StationNo，两者都没有传空串
            string station = !string.IsNullOrWhiteSpace(record.Station)
                ? record.Station.Trim()
                : (record.StationNo > 0 ? record.StationNo.ToString() : string.Empty);

            (bool success, string code, string msg, string _) =
                await client.RegisterRouteAsync(
                    new RouteConnectOptions(record.Parity, record.DataBits, record.StopBits, resumeManually),
                    record.Id,
                    record.Protocol ?? string.Empty,
                    transportKind,
                    record.Ip ?? string.Empty,
                    record.Port,
                    station,
                    record.SerialPort ?? string.Empty,
                    record.BaudRate,
                    record.MinIoIntervalMs,
                    ct
                ).ConfigureAwait(false);

            return (success, code, msg);
        }

        /// <summary>注册被拒的原因是不是「这个 RouteId 已经在宿主上了」。</summary>
        /// <param name="errorCode">RegisterRoute 返回的错误码字面量。</param>
        /// <returns>是则调用方按成功处理——「已经在」正是注册想要的结果。</returns>
        internal static bool IsAlreadyOnHost(string errorCode)
            => string.Equals(errorCode, RouteBusyCode, StringComparison.OrdinalIgnoreCase);

        /// <summary>注册被拒的原因是不是「另一次注册正在进行、还没出结果」。</summary>
        /// <param name="errorCode">RegisterRoute 返回的错误码字面量。</param>
        /// <returns>
        /// 是则本次什么都没做成、也什么都没证明：别报成功，也别据此退避或删配置。
        /// </returns>
        internal static bool IsRegistrationInFlight(string errorCode)
            => string.Equals(errorCode, RouteRegisteringCode, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 服务端是不是「本来就没有这条路由」。
        /// </summary>
        /// <param name="errorCode">RemoveRoute 返回的错误码字面量。</param>
        /// <returns>是则注销可以照常往下走。</returns>
        /// <remarks>
        /// 注销的目的就是「这条路由不在服务端上」，它本来就不在，等于目的已达成。
        /// </remarks>
        internal static bool IsRouteAbsent(string errorCode)
            => string.Equals(errorCode, RouteNotFoundCode, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 把一次注册失败说成给人看的原因。
        /// </summary>
        /// <param name="code">RegisterRoute 返回的错误码字面量。</param>
        /// <param name="msg">RegisterRoute 返回的错误描述。</param>
        /// <returns>一句原因；拿不出更好的说法时原样给出描述（描述为空则给错误码）。</returns>
        /// <remarks>
        /// 端点撞车单独说人话：原文是一串 RouteKey，操作员要知道的只是
        /// 「和另一台设备指向了同一台 PLC」，以及该去改哪里。
        /// </remarks>
        internal static string Describe(string code, string msg)
        {
            if (string.Equals(code, RouteConflictCode, StringComparison.OrdinalIgnoreCase))
                return "它和另一台设备的协议、地址、端口、站号完全相同，宿主不允许两条路由指向同一台物理设备。"
                     + "请编辑参数，或删掉重复的那台（" + msg + "）";

            // 这一条不是失败，只是还没出结果。措辞要让人去看列表状态，
            // 而不是去查一个可能并不存在的问题
            if (IsRegistrationInFlight(code))
                return "后台已经在试这台设备了，本次没有重复发起。结果以设备列表里的状态为准。";

            return string.IsNullOrWhiteSpace(msg) ? code : msg;
        }
    }
}
