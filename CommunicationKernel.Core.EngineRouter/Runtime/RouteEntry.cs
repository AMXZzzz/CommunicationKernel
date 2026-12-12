// -----------------------------------------------------------------------------
// 文件: RouteEntry.cs
// 层级: Core.EngineRouter / Runtime
// 作用: 路由条目，持有传输客户端、协议驱动，以及读写共用的独占 I/O 门控。
//
// 为什么在 Runtime/ 而不是 Abstractions/：
//   本类不是契约，是<b>有状态的实现</b>——持有 SemaphoreSlim 门控、
//   记录上次 I/O 完成时刻、实现 IAsyncDisposable 管理连接生命周期。
//   Abstractions/ 只放不含状态与实现的契约（三个 I 开头的接口）。
//
//   命名空间取根 CommunicationKernel.Core.EngineRouter，与同目录的
//   ConnectionRouter / ReadCoordinator / RouterOrchestrator 一致：
//   本项目的约定是 Abstractions/ → .Abstractions，Models/ → .Models，
//   Runtime/ 不加后缀。
//
//   代价是 Abstractions 里的两个接口需要 using 根命名空间——
//   这无法避免：IConnectionRouter 的方法签名本就以 RouteEntry 为参数，
//   契约天然依赖这个类型，搬到哪个命名空间都一样。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Core.EngineRouter.Models;

namespace CommunicationKernel.Core.EngineRouter;

/// <summary>
/// -----------------------------------------------------------------------------
/// 文件: RouteEntry.cs
/// 层级: Core.EngineRouter / Runtime
/// 作用: 路由条目，持有特定路由的传输客户端、协议驱动与独占 I/O 门控。
/// 说明:
/// - 实现 IAsyncDisposable：路由注销时必须调用 DisposeAsync 释放 TransportClient，
///   否则底层 TCP socket / SerialPort 句柄泄漏。
/// - 调用方（EngineRuntime.UnregisterRouteAsync）负责在 TryRemove 后调用 DisposeAsync。
/// -----------------------------------------------------------------------------
/// </summary>
public sealed class RouteEntry : IAsyncDisposable {
    // 同一串口的各站共享连接、帧间静默和透传占用。
    internal RouteIoGate IoGate { get; init; } = new();
    internal Func<ValueTask>? ReleaseConnection { get; init; }
    private long _observedGeneration;
    private int _disposed;

    internal bool RawChannelInUse => Volatile.Read(ref IoGate.RawOwner) is not null;
    internal bool AcquireRawChannel() => Interlocked.CompareExchange(ref IoGate.RawOwner, this, null) is null;
    internal void ReleaseRawChannel() => Interlocked.CompareExchange(ref IoGate.RawOwner, null, this);

    // 重连持有物理连接门控。其余站在下一次取得门控时同步自身会话。
    internal void ConnectionReopened() {
        IoGate.Generation++;
        SynchronizeProtocolSession();
    }

    private void SynchronizeProtocolSession() {
        if (_observedGeneration == IoGate.Generation) return;
        ProtocolDriver.OnConnectionReopened();
        _observedGeneration = IoGate.Generation;
    }

    /// <summary>路由键。</summary>
    public required RouteKey Key { get; init; }

    /// <summary>传输客户端（socket / 串口）。</summary>
    public required ITransportClient TransportClient { get; init; }

    /// <summary>协议驱动。</summary>
    public required IProtocolDriver ProtocolDriver { get; init; }

    /// <summary>
    /// 本路由要求的最小 I/O 间隔（毫秒）。
    /// 串口链路需要帧间静默窗口；TCP 链路通常为 0。
    /// </summary>
    public int MinIoIntervalMs { get; init; }

    /// <summary>上一次 I/O 完成时刻（UTC ticks），用于最小间隔节流。</summary>
    private long _lastIoCompletedUtcTicks = DateTimeOffset.MinValue.UtcTicks;

    /// <summary>
    /// 在本路由的独占门控下执行一次 I/O。
    /// </summary>
    /// <remarks>
    /// 进入门控后先补足 <see cref="MinIoIntervalMs"/> 要求的静默间隔，
    /// 再执行 <paramref name="ioAction"/>；无论成功失败都会归还门控并记录完成时刻。
    /// 节流等待期间若被取消，门控在此方法内部归还，不会泄漏。
    /// </remarks>
    /// <typeparam name="TResult">I/O 操作的返回类型。</typeparam>
    /// <param name="ioAction">受门控保护的实际 I/O 操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<TResult> ExecuteExclusiveAsync<TResult>(
        Func<CancellationToken, Task<TResult>> ioAction,
        CancellationToken cancellationToken) {

        // 拒绝空委托：否则拿到门控后无法执行，会空占物理连接
        ArgumentNullException.ThrowIfNull(ioAction);

        // 抢占本路由的独占门控：同一 NetworkStream / 串口上读写必须串行
        await IoGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            // 串口从站需要帧间静默窗口；TCP 的 MinIoIntervalMs 通常为 0，跳过
            int interval = Math.Max(MinIoIntervalMs, IoGate.LastIntervalMs);
            if (interval > 0) {
                // 距上次 I/O 完成已过多久；从未执行过则视为间隔已足够
                int elapsed = ElapsedMs(IoGate.LastCompletedUtcTicks);
                int delay   = interval - elapsed;
                // 静默窗口尚未结束：补足剩余毫秒，避免从站把连续帧当粘包
                if (delay > 0)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            // 在独占期内执行真正的协议读写（SendAndReceive）
            SynchronizeProtocolSession();
            return await ioAction(cancellationToken).ConfigureAwait(false);
        } finally {
            // 无论成功、失败还是取消，都记下完成时刻并归还门控，避免后续 I/O 永久阻塞
            IoGate.LastCompletedUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
            IoGate.LastIntervalMs = MinIoIntervalMs;
            Interlocked.Exchange(ref _lastIoCompletedUtcTicks, IoGate.LastCompletedUtcTicks);
            IoGate.Semaphore.Release();
        }
    }

    /// <summary>距上一次 I/O 完成经过的毫秒数；从未执行过时返回 <see cref="int.MaxValue"/>。</summary>
    private static int ElapsedMs(long ticks) {
        // 哨兵值：本路由尚未做过任何 I/O，无需等待静默窗口
        if (ticks == DateTimeOffset.MinValue.UtcTicks)
            return int.MaxValue;

        // 把 UTC ticks 转成已过毫秒，并钳位到 int 范围供 Delay 使用
        TimeSpan elapsed = DateTimeOffset.UtcNow - new DateTimeOffset(ticks, TimeSpan.Zero);
        return (int)Math.Clamp(elapsed.TotalMilliseconds, 0, int.MaxValue);
    }

    /// <summary>
    /// 本路由是否刚做过 I/O（含心跳）。用于跳过多余探活，避免轮询中的路由再打一枪。
    /// </summary>
    public bool HasCompletedIoWithin(int milliseconds)
    {
        if (milliseconds <= 0) return false;
        int elapsed = ElapsedMs(Interlocked.Read(ref _lastIoCompletedUtcTicks));
        return elapsed < milliseconds;
    }

    /// <summary>
    /// 释放传输客户端底层资源（socket / 串口句柄）。
    /// 必须在路由从路由表移除后调用。
    /// </summary>
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ReleaseRawChannel();
        try {
            if (ReleaseConnection is not null) {
                await ReleaseConnection().ConfigureAwait(false);
                return;
            }
            // 关闭 TCP socket / 串口句柄；必须在摘表之后，避免并发读写拿到已释放的客户端
            await TransportClient.DisposeAsync().ConfigureAwait(false);
        } catch (Exception) {
            // 释放阶段异常不应传播：已移除的路由资源最大努力释放即可。
        }
    }
}

internal sealed class RouteIoGate {
    internal readonly SemaphoreSlim Semaphore = new(1, 1);
    internal RouteEntry? RawOwner;
    internal long Generation;
    internal long LastCompletedUtcTicks = DateTimeOffset.MinValue.UtcTicks;
    internal int LastIntervalMs;
}
