// Hosting.App · 通过已安装的工厂解释地址，不使用设备路由或传输。
using CommunicationKernel.Hosting.Grpc.V1;
using Grpc.Core;

namespace CommunicationKernel.Hosting.App.Services;

public sealed partial class HostingGrpcService
{
    /// <inheritdoc />
    public override Task<DescribeAddressResponse> DescribeAddress(DescribeAddressRequest request, ServerCallContext context)
    {
        var hint = _routeAssemblyService.DescribeAddress(request.ProtocolId, request.Address);
        return Task.FromResult(new DescribeAddressResponse { Text = hint.Text ?? "", Warning = hint.Warning });
    }
}
