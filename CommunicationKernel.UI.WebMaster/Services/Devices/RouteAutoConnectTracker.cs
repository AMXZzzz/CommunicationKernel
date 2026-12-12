// -----------------------------------------------------------------------------
// 文件: Services/Devices/RouteAutoConnectTracker.cs
// 层级: UI 层 — Web 服务（设备）
// 作用: 后台自动连接的记账：哪些路由被人手动断开了（不许自动连），
//       以及连不上的路由各自退避到什么时候再试。
//
// 为什么单独成类:
//   退避节奏与「人手动断开之后不许再自动连」只与时序有关，与 Blazor、gRPC 都无关，
//   单独成类才能注入假时钟、脱离界面直接测。DeviceReconciler 持有唯一一份，
//   设备服务的人为操作（连接 / 断开 / 删除 / 改参数）记在同一本账上。
//   WPF 端有自己的一份，规则相同、代码不共用（两端是独立产品）。
//
// 「手动断开」为什么必须单独记:
//   对账每个节拍都会把「本地有配置、宿主上没有」的路由注册回去。
//   而「断开」做的恰恰是从宿主上注销路由——不记下来的话，人刚点完断开，
//   下一个节拍（几秒后）它就自己连回去了。现场检修时要让上位机松开串口，
//   结果它反复抢回去，比不能断开更糟。
//
// 本地缓存用于卡片显示和重试，宿主统一维护暂停状态并将其持久化。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace CommunicationKernel.UI.WebMaster.Services
{
    /// <summary>尚未注册的设备最近一次连接错误及下次自动尝试的时间，均为 UTC。</summary>
    public sealed record ConnectionFailure(string Reason, DateTime At, DateTime NextAt);

    /// <summary>
    /// 后台自动连接的记账：人工断开的保持，与连不上时的退避。线程安全。
    /// </summary>
    public sealed class RouteAutoConnectTracker
    {
        /// <summary>时间源：生产用 UtcNow，测试注入假时钟即可验证退避，无需真等。</summary>
        private readonly Func<DateTime> _clock;

        /// <summary>保护下面两张表；检查与改写必须在同一把锁内。</summary>
        private readonly object _gate = new object();

        /// <summary>被人手动断开的路由。在这里的一律不自动连。</summary>
        private readonly HashSet<string> _held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>连不上的路由各自的重试状态，Key = 路由 ID。</summary>
        private readonly Dictionary<string, Retry> _retry = new Dictionary<string, Retry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>一条连不上的路由的重试状态。</summary>
        private sealed class Retry
        {
            /// <summary>连续失败次数，决定退避多久，也决定这一次要不要写日志。</summary>
            public int Failures;

            /// <summary>下一次可以再试的时刻。</summary>
            public ConnectionFailure Last = default!;
        }

        /// <param name="clock">时间源，默认 <see cref="DateTime.UtcNow"/>。</param>
        public RouteAutoConnectTracker(Func<DateTime>? clock = null)
        {
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        // ============================================================================
        // 人工断开的保持
        // ============================================================================

        public bool HostTracksPauses { get; private set; }

        /// <summary>成功查询到支持暂停的宿主后，用它的状态替换客户端缓存。</summary>
        public bool ApplyHostPauses(IReadOnlyList<string> paused)
        {
            lock (_gate)
            {
                HostTracksPauses = paused != null;
                if (paused == null) return false;
                if (_held.SetEquals(paused)) return false;
                _held.Clear();
                foreach (var id in paused)
                {
                    _held.Add(id);
                    _retry.Remove(id);
                }
                return true;
            }
        }

        /// <summary>这条路由是不是被人手动断开了。</summary>
        /// <param name="routeId">路由 ID；空值一律 false。</param>
        public bool IsHeld(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return false;
            lock (_gate) return _held.Contains(routeId);
        }

        /// <summary>
        /// 人点了「断开」：此后不再自动连它，直到 <see cref="Resume"/>。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <remarks>
        /// 调用方要在<b>注销路由之前</b>调它：先注销再记的话，中间那一下后台对账
        /// 恰好看见「宿主上没有、也没被保持」，当场又注册回去。
        /// </remarks>
        public void Hold(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return;
            lock (_gate)
            {
                _held.Add(routeId);
                _retry.Remove(routeId);
            }
        }

        /// <summary>
        /// 只撤掉保持，不动退避。用于「本想断开 / 删除、结果没做成」时恢复原状。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        public void Unhold(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return;
            lock (_gate) _held.Remove(routeId);
        }

        /// <summary>
        /// 人点了「连接」：解除保持，并清掉退避——下一次对账立刻就试，不必等。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        public void Resume(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return;
            lock (_gate)
            {
                _held.Remove(routeId);
                _retry.Remove(routeId);
            }
        }

        /// <summary>「一键连接」：解除全部保持、清空全部退避。</summary>
        public void ResumeAll()
        {
            lock (_gate)
            {
                _held.Clear();
                _retry.Clear();
            }
        }

        /// <summary>设备删掉了：它的保持与退避一并忘掉。</summary>
        /// <param name="routeId">路由 ID。</param>
        /// <remarks>
        /// 不忘的话，将来同一个 ID 再建（导入旧配置时会发生）会被当成
        /// 「人手动断开过」，永远不自动连，而且界面上看不出为什么。
        /// </remarks>
        public void Forget(string routeId) => Resume(routeId);

        /// <summary>
        /// 只留下 <paramref name="keep"/> 里还有的路由，其余的保持与退避一并忘掉。
        /// </summary>
        /// <param name="keep">当前本地配置里的全部路由 ID。</param>
        /// <remarks>
        /// 由对账每个节拍调一次，兜住所有删配置的路径（删设备、导入替换、手改文件）。
        /// 删除流程里不能<b>先</b>忘再删配置：两步之间若赶上一次对账，
        /// 它看见「有配置、宿主上没有、没被保持」，就把刚注销的设备又注册回去。
        /// 所以删除时只保持，等配置真的没了，由这里顺手清掉。
        /// </remarks>
        public void Prune(IEnumerable<string> keep)
        {
            var alive = new HashSet<string>(keep ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            lock (_gate)
            {
                if (!HostTracksPauses)
                    _held.RemoveWhere(id => !alive.Contains(id));
                foreach (string id in new List<string>(_retry.Keys))
                {
                    if (!alive.Contains(id)) _retry.Remove(id);
                }
            }
        }

        // ============================================================================
        // 退避
        // ============================================================================

        /// <summary>
        /// 连接参数改了：清掉退避，下一次对账就按新参数试。保持不动。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <remarks>
        /// 不清的话，一台已经退避到 60 秒的设备改好了 IP，还得干等将近一分钟，
        /// 人会以为改了没用。
        /// </remarks>
        public void ResetBackoff(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return;
            lock (_gate) _retry.Remove(routeId);
        }

        /// <summary>
        /// 这条路由现在该不该由后台去连。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <returns>没被保持、且不在退避窗口内时为 true。空值一律 false。</returns>
        public bool IsDue(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return false;
            lock (_gate)
            {
                if (_held.Contains(routeId)) return false;

                // 没有记录 = 头一回见它不在线，立刻试
                return !_retry.TryGetValue(routeId, out Retry? r) || _clock() >= r.Last.NextAt;
            }
        }

        /// <summary>
        /// 记一次连接失败，并把下次重试往后推。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="reason">给设备卡片显示的失败原因。</param>
        /// <returns>连续失败次数（含这一次），交给 <see cref="ShouldLog"/> 决定写不写日志。</returns>
        public int NoteFailure(string routeId, string reason = "")
        {
            if (string.IsNullOrWhiteSpace(routeId)) return 0;
            lock (_gate)
            {
                if (!_retry.TryGetValue(routeId, out Retry? r))
                {
                    r = new Retry();
                    _retry[routeId] = r;
                }

                r.Failures++;
                var now = _clock();
                r.Last = new(reason, now, now + BackoffFor(r.Failures));
                return r.Failures;
            }
        }

        /// <summary>同一次失败的原因和时间须一起读，防止页面把两次尝试拼在一起。</summary>
        public ConnectionFailure? GetFailure(string routeId)
        {
            lock (_gate) return _retry.TryGetValue(routeId, out var retry) ? retry.Last : null;
        }

        /// <summary>
        /// 记一次连上（或本来就在线）：清掉退避，下次掉线时从最短间隔重新开始。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <returns>这之前连续失败了几次；日志里用来写「自动重试第 N 次」。</returns>
        public int NoteSuccess(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId)) return 0;
            lock (_gate)
            {
                int before = _retry.TryGetValue(routeId, out Retry? r) ? r.Failures : 0;
                _retry.Remove(routeId);
                return before;
            }
        }

        /// <summary>
        /// 连续失败 <paramref name="failures"/> 次之后等多久再试。
        /// </summary>
        /// <param name="failures">连续失败次数，从 1 起。</param>
        /// <returns>10 → 20 → 40 → 60 秒封顶。</returns>
        /// <remarks>
        /// <para>
        /// 要退避：一台拔了网线的设备，每次注册都要卡满一个 TCP 连接超时，
        /// 每个节拍都去撞会让对账循环跟着停摆，别的设备也等着。
        /// </para>
        /// <para>
        /// 要封顶：现场设备可能整天关着，指数涨上去会变成几小时才试一次，
        /// 人把它上电之后要等很久才自己接上，那就又回到「得去点连接」了。
        /// </para>
        /// </remarks>
        public static TimeSpan BackoffFor(int failures) => TimeSpan.FromSeconds(failures switch
        {
            <= 1 => 10,
            2    => 20,
            3    => 40,
            _    => 60,
        });

        /// <summary>
        /// 这一次失败要不要写日志：只写第一次，以及之后每 10 次一条。
        /// </summary>
        /// <param name="failures">连续失败次数（含这一次）。</param>
        /// <remarks>
        /// 每次都写的话，三台关机的设备一夜之间能刷出几千条一模一样的告警，
        /// 把真正的故障淹掉。
        /// </remarks>
        public static bool ShouldLog(int failures) => failures == 1 || (failures > 0 && failures % 10 == 0);
    }
}
