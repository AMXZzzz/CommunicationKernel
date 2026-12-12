// Hosting.Sdk · 地址说明由现场宿主已安装的插件提供。
using CommunicationKernel.Hosting.Grpc.V1;
using Grpc.Core;

namespace CommunicationKernel.Hosting.Sdk;

/// <summary>宿主协议插件提供的地址说明。</summary>
public readonly record struct AddressHintDto(string? Text, bool Warning);

/// <summary>查询协议地址的解释，不向设备发送报文。</summary>
public interface IAddressHintService
{
    /// <summary>解释当前地址。宿主不可用或插件不支持提示时返回空说明。</summary>
    Task<AddressHintDto> DescribeAddressAsync(string protocolId, string address, CancellationToken ct = default);
}

public sealed partial class HostingClient : IAddressHintService
{
    /// <inheritdoc />
    public async Task<AddressHintDto> DescribeAddressAsync(string protocolId, string address, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(protocolId)) return default;
        try
        {
            var response = await _stub.DescribeAddressAsync(new DescribeAddressRequest {
                ProtocolId = protocolId, Address = address ?? ""
            }, deadline: DateTime.UtcNow.AddSeconds(QueryDeadlineSeconds), cancellationToken: ct).ConfigureAwait(false);
            return new(response.Text, response.Warning);
        }
        catch (ObjectDisposedException)
        {
            // 客户端关停时，不向已经关闭的地址编辑器报告通信错误。
            return default;
        }
        catch (RpcException)
        {
            // 离线或连接到没有这个可选 RPC 的旧宿主时，编辑器仍可录入地址。
            return default;
        }
    }
}
