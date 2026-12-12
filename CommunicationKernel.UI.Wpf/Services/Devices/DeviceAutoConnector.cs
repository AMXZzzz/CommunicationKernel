#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Devices/DeviceAutoConnector.cs
// 层级: UI 层 — WPF 服务（设备）
// 作用: 让「本地有配置」的设备一直待在宿主上——后台每 5 秒对账，
//       变量轮询 / MES 下发碰上 RouteNotFound 时按需补注册（IRouteReconciler）。
//
// 规则（与 Web 端 EngineSession 的对账同一套，各写各的）:
//   · 已经在宿主上的：清退避；没人盯状态的补挂状态流；
//   · 人手动断开的：一概不碰，谁都不许替人连回去；
//   · 连不上的：按 10 → 20 → 40 → 60 秒退避，日志只记第 1 次与之后每 10 次；
//   · 后台路径守退避，人按下去的动作（MES 下发前自动连接）不守。
//   这几条路共用一本账（Ledger），同一条路由只有一种重试节奏。
//
// 从设备服务里拆出来的理由:
//   此前它与增删改设备、状态流挤在同一个 1400 行的类里，
//   「在途表」与状态流的表共用一把锁，改退避要通读连接与删除的代码。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;

namespace CommunicationKernel.UI.Wpf.Services.Devices
{
    /// <summary>
    /// 后台自动连接与按需重注册。
    /// </summary>
    public sealed class DeviceAutoConnector : IRouteReconciler, IDisposable
    {
        // ============================================================================
        // 常量与字段
        // ============================================================================

        /// <summary>
        /// 自动连接节拍（秒）。与 Web 端健康节拍一致，两边设备上电后接上的快慢相同。
        /// </summary>
        private const int IntervalSeconds = 5;

        /// <summary>gRPC 客户端。</summary>
        private readonly HostingClient _client;

        /// <summary>设备配置：对账与重注册的唯一依据（宿主侧路由是纯内存的）。</summary>
        private readonly DeviceConfigStore _config;

        /// <summary>状态流：路由注册上之后由它挂流，卡片才会亮。</summary>
        private readonly RouteStatusWatcher _watcher;

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>
        /// 重注册闸门：只负责把同一路由上的<b>并发</b>请求合并成一次。
        /// </summary>
        /// <remarks>
        /// 最小间隔设为零：重试节奏统一归 <see cref="Ledger"/> 管（10 → 60 秒退避）。
        /// 此前这里另有一个 5 秒间隔，与自动连接的退避是两套节奏，谁先到谁算。
        /// </remarks>
        private readonly RouteReconcileGate _gate = new RouteReconcileGate(TimeSpan.Zero);

        /// <summary>
        /// 人点了「连接」、注册还在路上的设备。对账见到它们就让过去，
        /// 不对同一台同时发两次注册（后到的那次只会得到 RouteBusy）。
        /// </summary>
        private readonly HashSet<string> _manualConnecting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>保护 <see cref="_manualConnecting"/>。</summary>
        private readonly object _manualLock = new object();

        /// <summary>循环的取消源；<see cref="Dispose"/> 时触发。</summary>
        private readonly CancellationTokenSource _loopCts = new CancellationTokenSource();

        /// <summary>循环是否已启动，0 = 否，1 = 是。防止起第二个循环。</summary>
        private int _loopStarted;

        /// <summary>
        /// 对账闸门，0 = 空闲，1 = 进行中。
        /// </summary>
        /// <remarks>
        /// 一拍对账里可能有几台设备在等 TCP 超时，耗时会超过节拍间隔；
        /// 不拦的话下一拍会对同一批设备再发一轮注册，宿主侧全是 RouteBusy。
        /// </remarks>
        private int _reconciling;

        /// <summary>循环上一次记下的异常消息；同样的异常不重复记，免得每 5 秒刷一条。</summary>
        private string _lastLoopError;

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        // ============================================================================
        // 事件与属性
        // ============================================================================

        /// <summary>
        /// 对账这一拍注册上了新的路由（后台线程）。
        /// </summary>
        /// <remarks>设备服务据此刷新列表，把这些设备从「仅本地配置」变成「宿主上有」。</remarks>
        public event Action RoutesRegistered;

        /// <summary>
        /// 自动连接的记账：哪些设备被人手动断开了、连不上的退避到什么时候。
        /// </summary>
        /// <remarks>
        /// 设备服务的人为操作直接记在这本账上：点「连接」撤保持并清退避，点「断开」加保持，
        /// 删设备先保持、删完忘掉。账只有一本，后台与人的动作才不会各记各的。
        /// </remarks>
        public RouteAutoConnectTracker Ledger { get; } = new RouteAutoConnectTracker();

        // ============================================================================
        // 构造
        // ============================================================================

        /// <param name="client">gRPC 客户端，必填。</param>
        /// <param name="config">设备配置，必填。</param>
        /// <param name="watcher">状态流登记表，必填。</param>
        /// <param name="log">应用日志，可为 null。</param>
        public DeviceAutoConnector(
            HostingClient client, DeviceConfigStore config, RouteStatusWatcher watcher, IAppLogger log = null)
        {
            _client  = client  ?? throw new ArgumentNullException(nameof(client));
            _config  = config  ?? throw new ArgumentNullException(nameof(config));
            _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
            _log     = log;
        }

        // ============================================================================
        // 人点「连接」期间的让路
        // ============================================================================

        /// <summary>人点了「连接」、注册即将发出：对账这期间别对它再发一次。</summary>
        /// <param name="routeId">路由 ID。</param>
        public void BeginManualConnect(string routeId)
        {
            lock (_manualLock) _manualConnecting.Add(routeId);
        }

        /// <summary>人点的那次注册有结果了（成败都算）：对账恢复照常对待它。</summary>
        /// <param name="routeId">路由 ID。</param>
        public void EndManualConnect(string routeId)
        {
            lock (_manualLock) _manualConnecting.Remove(routeId);
        }

        // ============================================================================
        // 后台循环
        // ============================================================================

        /// <summary>
        /// 启动后台自动连接：每 5 秒对账一次。重复调用无副作用。
        /// </summary>
        /// <param name="hostOnline">宿主当前是否在线，取自 HostingSessionService。离线的节拍直接跳过。</param>
        /// <remarks>
        /// 宿主离线时不对账：那时 QueryRoutes 按 SDK 的约定返回<b>空清单</b>，
        /// 看上去就像「宿主上一条路由都没有」，对账会对全部设备发起注册，
        /// 每一条都失败、每一条都记一次退避，宿主回来之后还得等退避走完才接上。
        /// </remarks>
        public void Start(Func<bool> hostOnline)
        {
            if (hostOnline == null) throw new ArgumentNullException(nameof(hostOnline));
            if (_disposed || Interlocked.Exchange(ref _loopStarted, 1) != 0) return;

            CancellationToken ct = _loopCts.Token;
            _ = Task.Run(() => LoopAsync(hostOnline, ct), ct);
        }

        /// <summary>自动连接循环，直到令牌取消。</summary>
        /// <remarks>
        /// 任何异常都不退出循环：循环一旦停摆，之后上电的设备再也不会自己接上，
        /// 而界面上没有任何迹象。同样的异常只记一次，免得每 5 秒刷一条。
        /// </remarks>
        private async Task LoopAsync(Func<bool> hostOnline, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (hostOnline())
                    {
                        await ReconcileAllAsync(ct).ConfigureAwait(false);
                        _lastLoopError = null;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    // 退出途中通道已释放
                    return;
                }
                catch (Exception ex)
                {
                    if (!string.Equals(ex.Message, _lastLoopError, StringComparison.Ordinal))
                    {
                        _lastLoopError = ex.Message;
                        _log?.Warn("Device", "自动连接对账出错（稍后重试）: " + ex.Message);
                    }
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(IntervalSeconds), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// 对账一次：本地配置里、宿主上没有的设备注册回去；宿主上有、但没人盯状态的挂上状态流。
        /// </summary>
        /// <param name="ct">取消令牌。</param>
        /// <remarks>
        /// 注册是逐台串行的：几十台同时去建连接，宿主侧会有一波并发 I/O；
        /// 这里不赶时间，串行更稳，日志里的先后也看得懂。
        /// </remarks>
        internal async Task ReconcileAllAsync(CancellationToken ct)
        {
            // 上一拍还没跑完（有设备在等 TCP 超时）：这一拍让过去
            if (Interlocked.CompareExchange(ref _reconciling, 1, 0) != 0) return;
            try
            {
                var snapshot = await _client.QueryRouteSnapshotAsync(ct).ConfigureAwait(false);
                bool pausesChanged = Ledger.ApplyHostPauses(snapshot.PausedRouteIds);
                IReadOnlyList<RouteDto> live = snapshot.Routes;
                var present = new HashSet<string>(live.Select(r => r.RouteId), StringComparer.OrdinalIgnoreCase);

                IReadOnlyList<DeviceConfigStore.DeviceRecord> records = _config.GetAll();

                // 配置里已经没有的设备，保持与退避一并忘掉（删设备、导入替换都走这里兜底）
                Ledger.Prune(records.Select(r => r.Id).Where(id => !string.IsNullOrWhiteSpace(id)));

                bool registered = false;

                foreach (DeviceConfigStore.DeviceRecord record in records)
                {
                    ct.ThrowIfCancellationRequested();

                    string id = record.Id;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    // 人手动断开的：不注册，也不挂状态流
                    if (Ledger.IsHeld(id)) continue;

                    if (present.Contains(id))
                    {
                        Ledger.NoteSuccess(id);

                        // 路由在，但没人盯它的状态：程序刚起而宿主是别的进程带起来的、
                        // 变量轮询 / MES 下发替它注册的、或上一条状态流已经结束。
                        // 不挂的话它明明连着，卡片却一直写「未连接」
                        if (!_watcher.IsWatching(id)) _watcher.Start(id);
                        continue;
                    }

                    // 人刚点了「连接」、注册还在路上：让它自己完成，这一拍别再发一次
                    lock (_manualLock)
                    {
                        if (_manualConnecting.Contains(id)) continue;
                    }

                    // 还在退避窗口里的，这一拍不碰
                    if (!Ledger.IsDue(id)) continue;

                    (bool ok, string code, string msg) =
                        await RouteRegistration.RegisterAsync(_client, record, ct).ConfigureAwait(false);

                    // RouteBusy = 拉清单之后别处刚把它注册上了。路由已经在，不是失败。
                    // 端点被另一台设备占着是 RouteConflict，落进下面的失败分支、照常退避
                    bool already = RouteRegistration.IsAlreadyOnHost(code);

                    // RouteRegistering = 另一次注册（多半是人刚点了「连接」）正卡在建链上。
                    // 这一拍什么都没做成、也什么都没证明，两边都不记：记成功会把该有的
                    // 退避清零，记失败会给一台可能正连得好好的设备平白加上退避。下一拍再看
                    if (code == "RoutePaused") { Ledger.Hold(id); continue; }
                    if (RouteRegistration.IsRegistrationInFlight(code))
                        continue;

                    if (ok && await WithdrawIfHeldAsync(id).ConfigureAwait(false))
                        continue;

                    if (ok || already)
                    {
                        registered = true;
                        int tries = Ledger.NoteSuccess(id);
                        if (ok)
                        {
                            _log?.Info("Device", string.Format("已自动连接 {0}{1}", _config.NameForLog(id),
                                tries > 0 ? "（自动重试第 " + (tries + 1) + " 次）" : string.Empty));
                        }

                        // 宿主上的路由是新建的，旧的状态流（若有）跟着换新
                        _watcher.Start(id);
                    }
                    else
                    {
                        // 连不上：卡片保持原样（「未连接」），不弹框——这是后台在试，不是人点的
                        NoteFailure(id, "[" + code + "] " + msg);
                    }
                }

                // 刚注册上的设备要从「仅本地配置」变成「宿主上有」，让设备服务刷新一次列表
                if (registered || pausesChanged) RoutesRegistered?.Invoke();
            }
            finally
            {
                Interlocked.Exchange(ref _reconciling, 0);
            }
        }

        // ============================================================================
        // IRouteReconciler
        // ============================================================================

        /// <inheritdoc />
        public Task<bool> EnsureRouteAsync(string routeId, CancellationToken ct)
            => EnsureCoreAsync(routeId, respectBackoff: true, ct);

        /// <inheritdoc />
        public Task<bool> ConnectNowAsync(string routeId, CancellationToken ct)
            => EnsureCoreAsync(routeId, respectBackoff: false, ct);

        /// <inheritdoc />
        public bool IsManuallyDisconnected(string routeId) => Ledger.IsHeld(routeId);

        /// <summary>两个对账入口的共同实现，只差「守不守退避」。</summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="respectBackoff">后台路径为 true；人按下去的动作为 false。</param>
        /// <param name="ct">取消令牌。</param>
        private Task<bool> EnsureCoreAsync(string routeId, bool respectBackoff, CancellationToken ct)
        {
            // 空 ID 无法对账
            if (string.IsNullOrWhiteSpace(routeId))
                return Task.FromResult(false);

            // 本地没有这台设备的配置——可能是操作员刚删掉的，不要复活它
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null)
                return Task.FromResult(false);

            // 人在设备页点过「断开」。变量轮询、MES 下发都不许替人连回去——
            // 断开往往是为了检修时让上位机松开串口，后台偷偷抢回去比不能断开更糟
            if (Ledger.IsHeld(routeId))
                return Task.FromResult(false);

            // 后台路径守退避，与自动连接循环同一本账。
            // 此前这条路另有一个 5 秒闸门：一台拔了线的设备，自动连接已经退避到 60 秒，
            // 变量轮询这边照样每 5 秒撞一次、每次都记一条警告——同一条路由两套重试节奏
            if (respectBackoff && !Ledger.IsDue(routeId))
                return Task.FromResult(false);

            // 并发合并由闸门负责：一台设备上挂几十个变量时，
            // 宿主重启会让它们同时收到 RouteNotFound，逐个发起会打爆宿主
            return _gate.RunAsync(routeId, () => ReregisterAsync(routeId, record, ct));
        }

        /// <summary>实际执行一次重新注册。</summary>
        private async Task<bool> ReregisterAsync(
            string routeId, DeviceConfigStore.DeviceRecord record, CancellationToken ct)
        {
            try
            {
                // ct 必须传到底：注册会真的去建连接，串口打不开或 TCP 握手超时
                // 时这一步能耗掉数秒。不传的话，应用退出或对账被取消时这里
                // 仍在阻塞，关停要多等一条路由的建连超时——几十台设备就是几十倍。
                (bool success, string code, string msg) =
                    await RouteRegistration.RegisterAsync(_client, record, ct).ConfigureAwait(false);

                // RouteBusy：后台自动连接赶在前面把它注册上了。路由已经在，就是想要的结果
                if (!success && RouteRegistration.IsAlreadyOnHost(code))
                {
                    Ledger.NoteSuccess(routeId);
                    if (!_watcher.IsWatching(routeId)) _watcher.Start(routeId);
                    return true;
                }

                // RouteRegistering：另一次注册正卡在建链上。本次连发都没发出去，
                // 记进退避账等于拿别人那次的耗时惩罚这条路由
                if (code == "RoutePaused") { Ledger.Hold(routeId); return false; }
                if (!success && RouteRegistration.IsRegistrationInFlight(code))
                    return false;

                if (!success)
                {
                    // 重注册失败（宿主未起、PLC 不可达、端点冲突）：记进同一本退避账，日志按同样的节奏限流
                    NoteFailure(routeId, "[" + code + "] " + msg);
                    return false;
                }

                // 注册途中人点了「断开」：那一下注销扑了空，替人撤掉
                if (await WithdrawIfHeldAsync(routeId).ConfigureAwait(false))
                    return false;

                int tries = Ledger.NoteSuccess(routeId);
                _log?.Info("Device", string.Format("已重新注册 {0}{1}", _config.NameForLog(routeId),
                    tries > 0 ? "（第 " + (tries + 1) + " 次尝试）" : string.Empty));

                // 宿主上的路由是新建的：状态流跟着换新，卡片马上跟上，不必等自动连接那一拍。
                // 刻意不在这里改卡片状态：重新注册只证明「路由存在」，
                // 不证明「与 PLC 通讯正常」，状态一律由状态流依据实际链路事件驱动。
                _watcher.Start(routeId);
                return true;
            }
            catch (OperationCanceledException)
            {
                // 轮询任务已取消，不再重试
                return false;
            }
            catch (Exception ex)
            {
                // 宿主整个连不上时会走到这里；同样记账、限流
                NoteFailure(routeId, ex.Message);
                return false;
            }
        }

        // ============================================================================
        // 内部
        // ============================================================================

        /// <summary>
        /// 记一次重连失败并按统一的节奏写日志：第一次与之后每 10 次各一条。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="reason">失败原因。</param>
        /// <remarks>
        /// 自动连接循环、变量轮询触发的重注册、MES 下发前的自动连接都走这里——
        /// 此前后两条路每失败一次就记一条警告，三台关机的设备一夜能刷出几千条。
        /// </remarks>
        private void NoteFailure(string routeId, string reason)
        {
            int failures = Ledger.NoteFailure(routeId);
            if (RouteAutoConnectTracker.ShouldLog(failures))
            {
                _log?.Warn("Device", string.Format(
                    "{0} 连接失败（第 {1} 次，稍后自动重试）{2}", _config.NameForLog(routeId), failures, reason));
            }
        }

        /// <summary>
        /// 注册刚成功，但人在注册途中点了「断开」：替人把它撤掉。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <returns>撤掉了（调用方应按「没连」处理）则 true。</returns>
        /// <remarks>
        /// 人点断开时路由还没建好，那一下注销回的是 RouteNotFound，扑了空；
        /// 等这边注册完成，它又在宿主上了。不撤的话，断开就只断了一半。
        /// </remarks>
        private async Task<bool> WithdrawIfHeldAsync(string routeId)
        {
            if (!Ledger.IsHeld(routeId)) return false;
            if (Ledger.HostTracksPauses) return true;

            await _client.RemoveRouteAsync(routeId).ConfigureAwait(false);
            _log?.Info("Device", _config.NameForLog(routeId) + " 在自动连接途中被手动断开，已撤回");
            return true;
        }

        /// <summary>停掉后台循环。幂等。</summary>
        /// <remarks>
        /// 要在状态流收口<b>之前</b>停：它若在收口之后又跑一拍，会给刚清空的表挂上新流。
        /// 状态流那边释放后也不再接受新流，两头都挡住了，谁先释放都不出错。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _loopCts.Cancel();
                _loopCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }
        }
    }
}
