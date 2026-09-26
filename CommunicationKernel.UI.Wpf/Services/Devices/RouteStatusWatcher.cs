#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Devices/RouteStatusWatcher.cs
// 层级: UI 层 — WPF 服务（设备）
// 作用: 为每台在宿主上的设备挂一条 WatchRouteStatus 长流，把链路状态翻成卡片状态发出去。
//
// 从设备服务里拆出来的理由:
//   状态流有自己一整套生命周期问题——换流（同一台两条流会争着推状态）、
//   流自己结束时只摘自己那条（摘错了下一拍会再挂一条）、关窗口时统一收口
//   （每台连着的设备都卡着一条 gRPC 读取，不收口进程要等它们超时）。
//   这些与「增删改设备」「后台自动连接」是三件事，此前挤在同一个 1400 行的类里，
//   共用一把锁、一张表，改哪件都得通读全部。
// 调用方:
//   设备服务（人点的连接 / 断开 / 删除）与自动连接（对账时补挂、注册后换新）。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services.Devices
{
    /// <summary>
    /// 设备状态流的登记表：每台设备至多一条 WatchRouteStatus 流。
    /// </summary>
    /// <remarks>
    /// 本类<b>不注册、不注销路由，也不改「手动断开」的保持</b>——只管流。
    /// 状态经 <see cref="StatusChanged"/> 在后台线程发出，切回 UI 线程是订阅方的事。
    /// </remarks>
    public sealed class RouteStatusWatcher : IDisposable
    {
        // ============================================================================
        // 字段
        // ============================================================================

        /// <summary>gRPC 客户端，用于 WatchRouteStatus。</summary>
        private readonly HostingClient _client;

        /// <summary>设备配置，只用来在日志里写设备名。</summary>
        private readonly DeviceConfigStore _config;

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>每台设备当前那条流的取消源，Key = RouteId。</summary>
        private readonly Dictionary<string, CancellationTokenSource> _streams
            = new Dictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>保护 <see cref="_streams"/>。</summary>
        private readonly object _lock = new object();

        /// <summary>
        /// 是否已释放。释放后 <see cref="Start"/> 一律不再挂流——
        /// 自动连接若在收口之后又跑一拍，不能给刚清空的表挂上新流。
        /// </summary>
        private volatile bool _disposed;

        // ============================================================================
        // 事件
        // ============================================================================

        /// <summary>状态流推来了一台设备的新状态（后台线程）。</summary>
        public event Action<DeviceStatusUpdate> StatusChanged;

        // ============================================================================
        // 构造
        // ============================================================================

        /// <param name="client">gRPC 客户端，必填。</param>
        /// <param name="config">设备配置，必填（只用于日志里的设备名）。</param>
        /// <param name="log">应用日志，可为 null。</param>
        public RouteStatusWatcher(HostingClient client, DeviceConfigStore config, IAppLogger log = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _log    = log;
        }

        // ============================================================================
        // 公开操作
        // ============================================================================

        /// <summary>
        /// 为一台设备挂上状态流（旧的若有则换掉）。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="prepare">
        /// 挂流之前要做的事（例如先注册路由），返回 false 则不挂流。为 null 表示路由已在宿主上、直接挂。
        /// 它拿到的令牌就是这条流的令牌：流被换掉或停掉时，它也跟着取消。
        /// </param>
        /// <param name="ct">外部取消令牌，与这条流绑在一起。</param>
        /// <remarks>
        /// 同步返回，工作都在后台。先换流、后准备，顺序不能反：
        /// 人点「连接」后紧跟着点「断开」时，断开要能取消掉还在准备（注册）中的这一次。
        /// </remarks>
        public void Start(string id, Func<CancellationToken, Task<bool>> prepare = null, CancellationToken ct = default)
        {
            if (_disposed || string.IsNullOrWhiteSpace(id)) return;

            CancellationTokenSource cts = Replace(id, ct);
            CancellationToken token = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (prepare != null && !await prepare(token).ConfigureAwait(false))
                        return;

                    await RunAsync(id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 被换掉、被断开或程序退出：正常收尾
                }
                catch (ObjectDisposedException)
                {
                    // 退出途中通道已释放：正常收尾
                }
                catch (Exception ex)
                {
                    _log?.Warn("Device", string.Format("{0} 的状态流异常结束: {1}", _config.NameForLog(id), ex.Message));
                }
                finally
                {
                    // 流结束了就从表里摘掉，下一拍对账看见「在宿主上、没人盯」会重新挂
                    Release(id, cts);
                }
            });
        }

        /// <summary>这台设备眼下有没有状态流在跑（含还在准备中的）。</summary>
        /// <param name="id">路由 ID。</param>
        public bool IsWatching(string id)
        {
            lock (_lock) return _streams.ContainsKey(id);
        }

        /// <summary>停掉一台设备的状态流（若有）；还在准备中的一并取消。</summary>
        /// <param name="id">路由 ID。</param>
        public void Stop(string id)
        {
            CancellationTokenSource cts = null;
            lock (_lock)
            {
                if (_streams.TryGetValue(id, out cts))
                    _streams.Remove(id);
            }

            CancelQuietly(cts);
        }

        /// <summary>
        /// 取消所有仍在运行的状态流，此后不再挂新流。幂等。
        /// </summary>
        /// <remarks>
        /// 每台连着的设备都挂着一条 WatchRouteStatus 长流，只有「断开」会把它撤下来。
        /// 用户直接关窗口时没人点断开，于是有几台设备就剩几条流卡在 gRPC 读取上：
        ///   · 进程要等这些后台任务连同 HTTP/2 连接一起超时，关闭明显拖慢；
        ///   · 流中断回调还会在关闭途中继续发状态，订阅方此时可能已经拆了。
        /// 所以这里统一收口。不 Cancel 而只 Dispose 是不够的——Dispose 不会叫醒
        /// 正卡在 await 上的读取。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // 先把表整个取走再逐个取消：Cancel 会同步跑延续，
            // 而那些延续（Release）会回头拿锁，在锁里调用就会自锁
            List<CancellationTokenSource> pending;
            lock (_lock)
            {
                pending = _streams.Values.ToList();
                _streams.Clear();
            }

            foreach (CancellationTokenSource cts in pending)
                CancelQuietly(cts);
        }

        // ============================================================================
        // 内部
        // ============================================================================

        /// <summary>
        /// 消费一台设备的 WatchRouteStatus 流，直到令牌取消。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        private Task RunAsync(string id, CancellationToken ct)
            => _client.WatchRouteStatusAsync(id, dto =>
            {
                // 在线绿灯；离线时无错误码视为正常断开，有错误码标红
                Publish(
                    dto.RouteId,
                    dto.Online,
                    dto.Online
                        ? DeviceStatusType.Success
                        : string.IsNullOrEmpty(dto.ErrorCode)
                            ? DeviceStatusType.Offline
                            : DeviceStatusType.Error);

                return Task.CompletedTask;
            },
            // 流中断回调：立刻把设备置为错误态，避免界面残留虚假的「已连接」绿灯。
            // 客户端会自动退避重连，恢复后状态流会推来真实状态。
            onDisconnected: () =>
            {
                Publish(id, connected: false, DeviceStatusType.Error);
                return Task.CompletedTask;
            },
            ct: ct);

        /// <summary>发一条状态。状态流推来的更新都不带「手动断开」，那一项保持不变。</summary>
        private void Publish(string routeId, bool connected, DeviceStatusType status)
            => StatusChanged?.Invoke(new DeviceStatusUpdate {
                RouteId = routeId, IsConnected = connected, Status = status, Held = null,
            });

        /// <summary>
        /// 换上一个新的取消源；旧的（若有）取消并释放。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="ct">外部取消令牌，与新取消源绑在一起。</param>
        /// <returns>新的取消源，已登记在表里。</returns>
        private CancellationTokenSource Replace(string id, CancellationToken ct)
        {
            CancellationTokenSource fresh = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationTokenSource old;
            lock (_lock)
            {
                _streams.TryGetValue(id, out old);
                _streams[id] = fresh;
            }

            // 在锁外取消：Cancel 会同步跑延续，那些延续会回头拿锁
            CancelQuietly(old);
            return fresh;
        }

        /// <summary>
        /// 一条流自己结束了：若表里登记的还是它，摘掉并释放。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="cts">这条流的取消源。</param>
        /// <remarks>
        /// 只摘「还是它」的那一条：流在被换掉之后才走到这里时，表里已经是新的那条，
        /// 摘错了会让新流失去登记，下一拍对账再挂一条，同一台设备两条流。
        /// 被换掉的旧取消源由换它的人释放，这里不重复释放。
        /// </remarks>
        private void Release(string id, CancellationTokenSource cts)
        {
            bool mine;
            lock (_lock)
            {
                mine = _streams.TryGetValue(id, out CancellationTokenSource current)
                       && ReferenceEquals(current, cts);
                if (mine) _streams.Remove(id);
            }

            if (mine) cts.Dispose();
        }

        /// <summary>取消并释放一个取消源；已释放的忽略。</summary>
        /// <param name="cts">取消源，可为 null。</param>
        private static void CancelQuietly(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // 已释放过：它的流早就结束了
            }
        }
    }
}
