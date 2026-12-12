// Hosting.Sdk · 远程控制令牌只发往明确指定且证书验证成功的 HTTPS 宿主。
using Grpc.Core;
using Grpc.Net.Client;

namespace CommunicationKernel.Hosting.Sdk;

public sealed partial class HostingClient
{
    private static GrpcChannel CreateChannel(string serverAddress)
    {
        var address = new Uri(serverAddress);
        var token = Environment.GetEnvironmentVariable("CK_GRPC_TOKEN");
        if (address.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(token) ||
            !Uri.TryCreate(Environment.GetEnvironmentVariable("CK_GRPC_SERVER"), UriKind.Absolute, out var trusted) ||
            Uri.Compare(address, trusted, UriComponents.SchemeAndServer,
                UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) != 0)
            return GrpcChannel.ForAddress(address);

        var credential = CallCredentials.FromInterceptor((_, metadata) => {
            metadata.Add("authorization", "Bearer " + token);
            return Task.CompletedTask;
        });
        return GrpcChannel.ForAddress(address, new GrpcChannelOptions {
            Credentials = ChannelCredentials.Create(new SslCredentials(), credential)
        });
    }
}
