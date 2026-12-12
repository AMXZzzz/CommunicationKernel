using CommunicationKernel.Hosting.Grpc.V1;
using Google.Protobuf;
using Grpc.Core;

namespace CommunicationKernel.Hosting.Sdk;

/// <summary>按卡片路由 ID 借用已连接的设备。释放通道仅结束原始收发。</summary>
public interface IRawChannelClient
{
    /// <summary>借用现有卡片路由。取消令牌有效期覆盖整个收发会话。</summary>
    Task<RawDeviceChannel> OpenRawChannelAsync(string routeId, CancellationToken ct);
}

public sealed partial class HostingClient
{
    /// <inheritdoc />
    public async Task<RawDeviceChannel> OpenRawChannelAsync(string routeId, CancellationToken ct)
    {
        var channel = new RawDeviceChannel(_stub.RawChannel(cancellationToken: ct), ct);
        try
        {
            await channel.SelectAsync(routeId).ConfigureAwait(false);
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }
}

/// <summary>已借用的原始收发通道。读写确认按顺序对应。</summary>
public sealed class RawDeviceChannel : IDisposable
{
    private readonly AsyncDuplexStreamingCall<RawChannelRequest, ReadResponse> _call;
    private readonly CancellationToken _token;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal RawDeviceChannel(AsyncDuplexStreamingCall<RawChannelRequest, ReadResponse> call, CancellationToken token)
        => (_call, _token) = (call, token);

    internal Task SelectAsync(string id) => ExchangeAsync(new RawChannelRequest { RouteId = id });
    /// <summary>取出已经到达的字节；暂无数据时返回空数组。</summary>
    public Task<byte[]> ReceiveAsync() => ExchangeAsync(new RawChannelRequest { ReadLimit = 16384 });
    /// <summary>在原连接上按原样发送完整的字节序列。</summary>
    public Task SendAsync(byte[] data) => ExchangeAsync(new RawChannelRequest { Payload = ByteString.CopyFrom(data) });

    // 每个请求对应一条应答，避免发送确认被接收轮询取走。
    private async Task<byte[]> ExchangeAsync(RawChannelRequest request)
    {
        await _gate.WaitAsync(_token).ConfigureAwait(false);
        try
        {
            await _call.RequestStream.WriteAsync(request, _token).ConfigureAwait(false);
            if (!await _call.ResponseStream.MoveNext(_token).ConfigureAwait(false))
                throw new IOException("设备收发已结束");
            var reply = _call.ResponseStream.Current;
            if (!reply.Success) throw new IOException(reply.ErrorMessage);
            return reply.Data.ToByteArray();
        }
        catch (RpcException ex)
        {
            _token.ThrowIfCancellationRequested();
            throw new IOException(ex.Status.Detail, ex);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public void Dispose() => _call.Dispose();
}
