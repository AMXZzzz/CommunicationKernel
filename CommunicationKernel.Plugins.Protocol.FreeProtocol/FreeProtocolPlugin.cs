// 层级：协议插件。将路由读写映射为独立字节流操作，不产生查询帧或心跳。
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Plugin.Context.Abstractions;

namespace CommunicationKernel.Plugins.Protocol.FreeProtocol;

public sealed class FreeProtocolManifest : IPluginManifest
{
    public PluginDescriptor Descriptor { get; } = new()
    {
        PluginId = "raw-tcp", DisplayName = "自由协议", Kind = PluginKind.Protocol,
        ApiVersion = 1, Version = "1.0.0", EntryType = typeof(FreeProtocolManifest).FullName
    };
}

public sealed class FreeProtocolFactory : IProtocolDriverFactory
{
    public ProtocolMetadata Metadata { get; } = new()
    {
        ProtocolId = "raw-tcp", DisplayName = "自由协议",
        SupportedTransports = new[] { TransportKind.Tcp }, PluginApiVersion = 1,
        AllowAutomaticReconnect = false
    };

    public IProtocolDriver CreateDriver(ProtocolDriverContext? context = null) => new RawDriver(Metadata);
}

internal sealed class RawDriver(ProtocolMetadata metadata) : IProtocolDriver
{
    public ProtocolMetadata Metadata => metadata;

    /// <summary>接收被动上报时没有请求报文。</summary>
    public OperationResult<byte[]> BuildReadFrame(string address, int length) =>
        OperationResult<byte[]>.Ok(Array.Empty<byte>());
    public OperationResult<byte[]> BuildWriteFrame(string address, byte[] payload) =>
        OperationResult<byte[]>.Ok(payload);

    public Task<OperationResult<byte[]>> ReadAsync(ITransportClient client, string address, int length, CancellationToken ct) =>
        client is IRawByteTransport raw ? raw.ReadAvailableAsync(length, ct)
            : Task.FromResult(OperationResult<byte[]>.Fail("传输不支持独立收发", KernelErrorCode.InvalidArgument));

    public Task<OperationResult> WriteAsync(ITransportClient client, string address, byte[] payload, CancellationToken ct) =>
        client is IRawByteTransport raw ? raw.SendBytesAsync(payload, ct)
            : Task.FromResult(OperationResult.Fail("传输不支持独立收发", KernelErrorCode.InvalidArgument));
}
