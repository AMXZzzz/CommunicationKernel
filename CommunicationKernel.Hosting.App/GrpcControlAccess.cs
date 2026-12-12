// Hosting.App · 对每个 gRPC 端点执行同一控制权限检查，包括流式调用。
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace CommunicationKernel.Hosting.App;

internal sealed class GrpcControlAccess(int? embeddedPort, string? remoteToken)
{
    private readonly byte[]? _expected = string.IsNullOrWhiteSpace(remoteToken)
        ? null : SHA256.HashData(Encoding.UTF8.GetBytes(remoteToken));

    internal Task DispatchAsync(HttpContext context, RequestDelegate handle)
    {
        // LocalPort/LocalIpAddress 来自已接受的套接字，和客户端声明的 Host 无关。
        bool local = IsLoopback(context.Connection.LocalIpAddress) && IsLoopback(context.Connection.RemoteIpAddress);
        if (embeddedPort.HasValue) {
            if (local && context.Connection.LocalPort == embeddedPort) return handle(context);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        if (local) return handle(context);

        // 远程控制只接受真实 TLS 连接。反代给出的 https 转发头不能替代加密。
        if (_expected != null && context.Features.Get<ITlsConnectionFeature>() != null &&
            System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var auth) &&
            string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) && auth.Parameter is { Length: > 0 } token &&
            CryptographicOperations.FixedTimeEquals(_expected, SHA256.HashData(Encoding.UTF8.GetBytes(token))))
            return handle(context);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private static bool IsLoopback(IPAddress? ip) =>
        ip != null && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
}
