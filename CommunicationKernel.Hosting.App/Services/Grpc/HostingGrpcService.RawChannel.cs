using CommunicationKernel.Hosting.Grpc.V1;
using Google.Protobuf;
using Grpc.Core;

namespace CommunicationKernel.Hosting.App.Services;

public sealed partial class HostingGrpcService
{
    /// <inheritdoc />
    public override async Task RawChannel(IAsyncStreamReader<RawChannelRequest> input,
        IServerStreamWriter<ReadResponse> output, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        if (!await input.MoveNext(ct) || string.IsNullOrWhiteSpace(input.Current.RouteId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "请选择设备"));

        var result = await _hostRuntime.UseRawChannelAsync(input.Current.RouteId, async (raw, token) =>
        {
            await output.WriteAsync(new ReadResponse { Success = true }, token);
            while (await input.MoveNext(token))
            {
                var request = input.Current;
                ReadResponse reply;
                switch (request.OperationCase)
                {
                    case RawChannelRequest.OperationOneofCase.ReadLimit when request.ReadLimit is > 0 and <= 65536:
                        var read = await raw.ReadAvailableAsync(request.ReadLimit, token);
                        reply = new ReadResponse { Success = read.Success, ErrorMessage = read.ErrorMessage,
                            ErrorCode = read.ErrorCode.ToString(), Data = ByteString.CopyFrom(read.Value ?? []) };
                        break;
                    case RawChannelRequest.OperationOneofCase.Payload:
                        var write = await raw.SendBytesAsync(request.Payload.ToByteArray(), token);
                        reply = new ReadResponse { Success = write.Success, ErrorCode = write.ErrorCode.ToString(), ErrorMessage = write.ErrorMessage };
                        break;
                    default:
                        throw new RpcException(new Status(StatusCode.InvalidArgument, "原始收发请求无效"));
                }
                await output.WriteAsync(reply, token);
                if (!reply.Success) break;
            }
        }, ct);
        if (!result.Success)
            await output.WriteAsync(new ReadResponse { ErrorCode = result.ErrorCode.ToString(), ErrorMessage = result.ErrorMessage }, ct);
    }
}
