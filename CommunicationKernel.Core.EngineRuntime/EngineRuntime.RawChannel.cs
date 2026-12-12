using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.Transport.Abstractions;

namespace CommunicationKernel.Core.EngineRuntime;

public sealed partial class EngineRuntime
{
    private const string RawChannelBusy = "该设备正在使用自由协议";

    /// <summary>仅占用卡片已注册的物理连接，流结束后恢复该路由的协议读写和巡检。</summary>
    public async Task<OperationResult> UseRawChannelAsync(string routeId,
        Func<IRawByteTransport, CancellationToken, Task> exchange, CancellationToken ct)
    {
        if (!_registrationsByRouteId.TryGetValue(routeId, out var registration))
            return OperationResult.Fail("请先在设备卡片连接设备", KernelErrorCode.RouteNotFound);
        var entry = registration.RouteEntry;
        if (entry.TransportClient is not IRawByteTransport transport)
            return OperationResult.Fail("该传输不支持原始字节收发", KernelErrorCode.InvalidArgument);

        // 等当前协议事务完整收尾，再交给透传；已有读者时不竞争同一份输入。
        var acquired = await entry.ExecuteExclusiveAsync(_ =>
        {
            if (!entry.TransportClient.IsConnectionAlive || !IsCurrent(registration))
                return Task.FromResult(OperationResult.Fail("设备已断开", KernelErrorCode.TransportUnavailable));
            if (!entry.AcquireRawChannel())
                return Task.FromResult(OperationResult.Fail(RawChannelBusy, KernelErrorCode.RouteBusy));
            if (IsCurrent(registration)) return Task.FromResult(OperationResult.Ok);
            entry.ReleaseRawChannel();
            return Task.FromResult(OperationResult.Fail("设备已断开", KernelErrorCode.RouteNotFound));
        }, ct).ConfigureAwait(false);
        if (!acquired.Success) return acquired;
        try
        {
            await exchange(new RawRouteTransport(registration, transport, () => IsCurrent(registration)), ct).ConfigureAwait(false);
            return OperationResult.Ok;
        }
        finally { entry.ReleaseRawChannel(); }

    }

    // 捕获具体登记项。卡片断开后，即使同名设备重新注册，旧页面也无法写到新连接。
    private sealed class RawRouteTransport(RouteRuntimeRegistration registration, IRawByteTransport transport,
        Func<bool> isCurrent) : IRawByteTransport
    {
        public Task<OperationResult<byte[]>> ReadAvailableAsync(int limit, CancellationToken ct) =>
            registration.RouteEntry.ExecuteExclusiveAsync(token => isCurrent()
                ? transport.ReadAvailableAsync(limit, token)
                : Task.FromResult(OperationResult<byte[]>.Fail("设备已断开", KernelErrorCode.RouteNotFound)), ct);

        public Task<OperationResult> SendBytesAsync(byte[] bytes, CancellationToken ct) =>
            registration.RouteEntry.ExecuteExclusiveAsync(token => isCurrent()
                ? transport.SendBytesAsync(bytes, token)
                : Task.FromResult(OperationResult.Fail("设备已断开", KernelErrorCode.RouteNotFound)), ct);
    }
}
