using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;

namespace CommunicationKernel.Plugins.Transport.SerialPort;

public sealed partial class SerialPortTransportClient
{
    /// <summary>只取已经到达串口的字节，空闲轮询不阻塞、不发请求帧。</summary>
    public Task<OperationResult<byte[]>> ReadAvailableAsync(int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) return Task.FromResult(OperationResult<byte[]>.Fail("读取长度必须为正数", KernelErrorCode.InvalidArgument));
        try
        {
            var port = _port;
            if (port?.IsOpen != true || _desynced)
                return Task.FromResult(OperationResult<byte[]>.Fail("串口未就绪", KernelErrorCode.TransportUnavailable));
            int count = Math.Min(limit, port.BytesToRead);
            if (count == 0) return Task.FromResult(OperationResult<byte[]>.Ok([]));
            byte[] data = new byte[count];
            int received = port.Read(data, 0, count);
            if (received != count) Array.Resize(ref data, received);
            return Task.FromResult(OperationResult<byte[]>.Ok(data));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            return Task.FromResult(OperationResult<byte[]>.Fail(ex.Message, KernelErrorCode.TransportIoError));
        }
    }

    /// <inheritdoc />
    public async Task<OperationResult> SendBytesAsync(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var port = _port;
            if (port?.IsOpen != true || _desynced)
                return OperationResult.Fail("串口未就绪", KernelErrorCode.TransportUnavailable);
            await port.BaseStream.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
            return OperationResult.Ok;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            return OperationResult.Fail(ex.Message, KernelErrorCode.TransportIoError);
        }
    }
}
