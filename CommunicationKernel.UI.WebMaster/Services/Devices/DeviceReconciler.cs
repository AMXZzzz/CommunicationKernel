// -----------------------------------------------------------------------------
// 文件: Services/Devices/DeviceReconciler.cs
// 层级: UI 层 — Web 服务
// 作用: 让「本地有配置」的设备一直待在宿主上：把配置里有、宿主上没有的路由注册回去，
//       并持有「手动断开」与退避的那本账。
//
// 规则:
//   · 已经在宿主上的：清退避，下次掉线从最短间隔重新开始；
//   · 人手动断开的：一概不碰，要等人再点「连接」；
//   · 连不上的：按 10 → 20 → 40 → 60 秒退避，日志只记第 1 次与之后每 10 次。
//   没有退避的话，一台拔了网线的设备会让每个节拍都卡在 TCP 连接超时上。
//
// 从 EngineSession 里拆出来的理由:
//   会话管的是「宿主在不在、每条路由通不通、路由清单是什么」，是只读的观察；
//   对账是写操作——真的去注册、去建链。两者挤在一个类里，
//   设备服务要动退避的账得经由会话（Session.AutoConnect），页面也跟着这么写，
//   会话成了所有人都往里伸手的地方。
// 调用方:
//   EngineSession 每个健康节拍调一次 TryRunAsync；设备服务「一键连接」调 RunNowAsync。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>
/// 一次对账的结果。
/// </summary>
/// <param name="Live">对账开始时从宿主拉到的路由清单。</param>
/// <param name="Registered">这一次是否发起过注册；是则 <paramref name="Live"/> 已过期，调用方应重新拉取。</param>
public sealed record ReconcilePass(IReadOnlyList<RouteDto> Live, bool Registered);

/// <summary>
/// 设备对账器：配置里有、宿主上没有的设备，由它一直去连。
/// </summary>
public sealed class DeviceReconciler : IDisposable
{
    /// <summary>进程内引擎客户端。</summary>
    private readonly IHostingClient _client;

    /// <summary>本地设备配置库：对账的唯一依据（宿主侧路由是纯内存的）。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>面向操作员的日志。</summary>
    private readonly AppLogStore _log;

    /// <summary>
    /// 同一时刻只跑一次对账。
    /// </summary>
    /// <remarks>
    /// 并发对账会对同一批设备重复发起注册，宿主侧表现为大量 RouteBusy。
    /// 用信号量而不是「占不到就返回」的标志位，是因为两类调用方要的不一样：
    /// 后台节拍占不到就让过去（下一拍再来），人按「一键连接」则要<b>排在后面再跑一次</b>——
    /// 此前两者共用一个标志位，正赶上后台那一拍在跑时，一键连接直接返回，
    /// 什么也没做，横幅却报「一键连接完成」。
    /// </remarks>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="client">进程内引擎客户端。</param>
    /// <param name="devices">本地设备配置库。</param>
    /// <param name="log">操作员日志。</param>
    public DeviceReconciler (IHostingClient client, WebDeviceStore devices, AppLogStore log) {
        _client  = client  ?? throw new ArgumentNullException(nameof(client));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _log     = log     ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// 自动连接的记账：哪些设备被人手动断开了、连不上的退避到什么时候。
    /// </summary>
    /// <remarks>
    /// 设备服务的人为操作直接记在这本账上：点「连接」撤保持并清退避，点「断开」加保持，
    /// 删设备先保持、删完由对账的 Prune 忘掉，改参数清退避。账只有一本，
    /// 后台与人的动作才不会各记各的——点了「断开」的设备下一拍又被连回去，就是两本账的后果。
    /// </remarks>
    public RouteAutoConnectTracker Ledger { get; } = new();

    /// <summary>
    /// 后台节拍用：上一次还没跑完（有设备在等 TCP 超时）就让过去。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>这一次的结果；让过去了、或对账出错时为 null。</returns>
    public async Task<ReconcilePass?> TryRunAsync (CancellationToken ct) {
        if (!_gate.Wait(0)) return null;
        try {
            return await RunCoreAsync(ct).ConfigureAwait(false);
        } finally {
            _gate.Release();
        }
    }

    /// <summary>
    /// 人按下去的（「一键连接」）：排在正在跑的那一次后面，再完整跑一次。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>这一次的结果；对账出错时为 null。</returns>
    public async Task<ReconcilePass?> RunNowAsync (CancellationToken ct) {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            return await RunCoreAsync(ct).ConfigureAwait(false);
        } finally {
            _gate.Release();
        }
    }

    /// <summary>
    /// 对账一次。调用方已持有 <see cref="_gate"/>。
    /// </summary>
    /// <remarks>
    /// 注册是逐台串行的：几十台同时去建连接，宿主侧会有一波并发 I/O；
    /// 这里不赶时间，串行更稳，日志里的先后也看得懂。
    /// </remarks>
    private async Task<ReconcilePass?> RunCoreAsync (CancellationToken ct) {
        try {
            var snapshot = await _client.QueryRouteSnapshotAsync(ct).ConfigureAwait(false);
            Ledger.ApplyHostPauses(snapshot.PausedRouteIds);
            IReadOnlyList<RouteDto> live = snapshot.Routes;
            HashSet<string> present = new(live.Select(r => r.RouteId), StringComparer.OrdinalIgnoreCase);
            bool registered = false;

            IReadOnlyList<WebDeviceRecord> records = _devices.GetAll();

            // 配置里已经没有的设备，它的保持与退避一并忘掉。见 Prune 的说明：
            // 删除流程只保持不忘，由这里兜底
            Ledger.Prune(records.Select(r => r.RouteId));

            foreach (WebDeviceRecord rec in records) {
                if (string.IsNullOrWhiteSpace(rec.RouteId)) continue;

                // 已经在线：清掉退避记录，下次掉线时从最短间隔重新开始
                if (present.Contains(rec.RouteId)) {
                    Ledger.NoteSuccess(rec.RouteId);
                    continue;
                }

                // 被人手动断开的、还在退避窗口里的，这一拍都不碰
                if (!Ledger.IsDue(rec.RouteId)) continue;

                registered = true;
                var (ok, code, msg, _) = await _client.RegisterRouteAsync(
                    new RouteConnectOptions(rec.Parity, rec.DataBits, rec.StopBits),
                    rec.RouteId,
                    rec.ProtocolId,
                    rec.TransportKind,
                    rec.Address,
                    rec.Port,
                    rec.Station,
                    rec.SerialPort,
                    rec.BaudRate,
                    rec.MinIoIntervalMs,
                    ct).ConfigureAwait(false);

                // RouteBusy = 这一拍拉清单之后，别处（人点了「连接」）刚把它注册上。
                // 路由已经在了，正是想要的结果，不是失败。
                // 端点被另一台设备占着是 RouteConflict：落进失败分支，照常退避——
                // 当成功的话它永远不在宿主上、又永远不退避，每一拍都去真机上建一次链再回滚
                bool busy = string.Equals(code, "RouteBusy", StringComparison.OrdinalIgnoreCase);

                // RouteRegistering = 另一次注册（多半是人刚点了「连接」）正卡在建链上。
                // 这一拍什么都没做成，也什么都没证明，所以两边都不记：
                // 记成功会把该有的退避清零，下一拍又去撞一次；
                // 记失败会给一台可能正连得好好的设备平白加上退避。下一拍再看。
                if (string.Equals(code, "RouteRegistering", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (code == "RoutePaused") {
                    Ledger.Hold(rec.RouteId);
                    continue;
                }
                if (ok && !Ledger.HostTracksPauses && Ledger.IsHeld(rec.RouteId)) {
                    // 注册还在路上时人点了「断开」：那一下注销扑了空（路由还没建好），
                    // 等这里注册完成它又在宿主上了。替人把它撤掉，断开才算数
                    await _client.RemoveRouteAsync(rec.RouteId, ct).ConfigureAwait(false);
                    _log.Info("Reconcile", rec.RouteId + " 在自动连接途中被手动断开，已撤回");
                } else if (ok || busy) {
                    int tries = Ledger.NoteSuccess(rec.RouteId);
                    if (ok) {
                        _log.Info(
                            "Reconcile",
                            "已连接 " + rec.RouteId + (tries > 0 ? "（自动重试第 " + (tries + 1) + " 次）" : string.Empty));
                    }
                } else {
                    int failures = Ledger.NoteFailure(rec.RouteId, string.IsNullOrWhiteSpace(msg) ? code : msg);
                    if (RouteAutoConnectTracker.ShouldLog(failures)) {
                        _log.Warn(
                            "Reconcile",
                            rec.RouteId + " 连接失败（第 " + failures + " 次，稍后自动重试）: [" + code + "] " + msg);
                    }
                }
            }

            return new ReconcilePass(live, registered);
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            _log.Warn("Reconcile", "对账失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>释放信号量。</summary>
    public void Dispose () => _gate.Dispose();
}
