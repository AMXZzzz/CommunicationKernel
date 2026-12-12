// 层级：传输契约。独立收发原始字节，调用方由路由门控串行化。
using CommunicationKernel.Core.Abstractions.Results;

namespace CommunicationKernel.Core.Transport.Abstractions;

public interface IRawByteTransport
{
    /// <summary>读取至多指定数量的已到字节。连接正常但暂无数据时返回空数组。</summary>
    Task<OperationResult<byte[]>> ReadAvailableAsync(int limit, CancellationToken ct);

    /// <summary>只写入，不冲掉已有输入，不等待响应。</summary>
    Task<OperationResult> SendBytesAsync(byte[] bytes, CancellationToken ct);
}
