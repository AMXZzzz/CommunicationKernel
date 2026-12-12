// -----------------------------------------------------------------------------
// 文件: S7HandshakeSessionTests.cs
// 层级: 测试
// 作用: 验证 S7 驱动的 ISO 握手状态与 TCP 连接生命周期绑定：
//       传输级失败后必须重新握手；协议级失败不得重做握手。
// 背景: 引擎重连（EngineRuntime.TryReconnectAsync）复用同一驱动实例，只做
//       Disconnect → Connect。若驱动把「已握手」永久记在实例上，重连后的新连接
//       上会直接发 ReadVar，PLC 不认，路由在 PLC 重启一次后永远恢复不了。
// -----------------------------------------------------------------------------

using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Plugins.Protocol.Siemens.S7;

namespace CommunicationKernel.Tests;

[TestClass]
public sealed class S7HandshakeSessionTests {

    // 传输超时 → 下一次读取必须重新发 COTP CR
    [TestMethod]
    public async Task ReadAsync_AfterTransportTimeout_RedoesHandshake() {
        // ============================================================================
        // Arrange
        // ============================================================================
        var transport = new ScriptedTransport();
        IProtocolDriver driver = new SiemensS7_1200ProtocolDriverFactory().CreateDriver();

        // 第一轮：握手成功，读帧超时（模拟 PLC 掉线）
        transport.Enqueue(CotpConnectConfirm());
        transport.Enqueue(SetupCommunicationAck());
        transport.Enqueue(OperationResult<byte[]>.Fail("timeout", KernelErrorCode.Timeout));

        // 第二轮（引擎已重连同一个 transport）：必须再次握手
        transport.Enqueue(CotpConnectConfirm());
        transport.Enqueue(SetupCommunicationAck());
        transport.Enqueue(OperationResult<byte[]>.Fail("timeout", KernelErrorCode.Timeout));

        // ============================================================================
        // Act
        // ============================================================================
        await driver.ReadAsync(transport, "MB0", 1, CancellationToken.None);
        await driver.ReadAsync(transport, "MB0", 1, CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.AreEqual(2, transport.CotpConnectRequests,
            "传输级失败后未重新握手：重连后的新连接上会直接发 ReadVar");
    }

    // 协议级失败（PLC 回了错误）→ 会话仍有效，不得重做握手
    [TestMethod]
    public async Task ReadAsync_AfterProtocolError_KeepsSession() {
        // ============================================================================
        // Arrange
        // ============================================================================
        var transport = new ScriptedTransport();
        IProtocolDriver driver = new SiemensS7_1200ProtocolDriverFactory().CreateDriver();

        transport.Enqueue(CotpConnectConfirm());
        transport.Enqueue(SetupCommunicationAck());
        transport.Enqueue(OperationResult<byte[]>.Fail("plc said no", KernelErrorCode.ProtocolError));
        transport.Enqueue(OperationResult<byte[]>.Fail("plc said no", KernelErrorCode.ProtocolError));

        // ============================================================================
        // Act
        // ============================================================================
        await driver.ReadAsync(transport, "MB0", 1, CancellationToken.None);
        await driver.ReadAsync(transport, "MB0", 1, CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.AreEqual(1, transport.CotpConnectRequests,
            "PLC 回了话说明会话是通的，一次协议错误不应触发重新握手");
    }

    // ============================================================================
    // 伪造响应帧
    // ============================================================================

    /// <summary>COTP CC：TPKT + COTP，[5] = 0xD0。</summary>
    private static OperationResult<byte[]> CotpConnectConfirm() {
        byte[] f = new byte[22];
        f[0] = 0x03; f[2] = 0x00; f[3] = 22;
        f[5] = 0xD0;
        return OperationResult<byte[]>.Ok(f);
    }

    /// <summary>Setup Communication 应答：[8]=0x03，[17..18]=0，[19]=0xF0。</summary>
    private static OperationResult<byte[]> SetupCommunicationAck() {
        byte[] f = new byte[27];
        f[0] = 0x03; f[2] = 0x00; f[3] = 27;
        f[8] = 0x03;
        f[19] = 0xF0;
        return OperationResult<byte[]>.Ok(f);
    }

    // ============================================================================
    // 按脚本应答的伪传输
    // ============================================================================

    private sealed class ScriptedTransport : ITransportClient {
        private readonly Queue<OperationResult<byte[]>> _script = new();

        /// <summary>收到的 COTP CR（[5] = 0xE0）次数。</summary>
        public int CotpConnectRequests { get; private set; }

        public void Enqueue(OperationResult<byte[]> response) => _script.Enqueue(response);

        public string TransportId => "scripted";
        public TransportKind Kind => TransportKind.Tcp;
        public bool IsConnectionAlive => true;

        public Task<OperationResult> ConnectAsync(TransportEndpoint endpoint, CancellationToken cancellationToken)
            => Task.FromResult(OperationResult.Ok);

        public Task<OperationResult<byte[]>> SendAndReceiveAsync(
            byte[] request, TryGetFrameLength tryGetFrameLength, CancellationToken cancellationToken) {
            if (request.Length > 5 && request[5] == 0xE0)
                CotpConnectRequests++;

            Assert.IsNotEmpty(_script, "驱动发出了脚本之外的请求");
            return Task.FromResult(_script.Dequeue());
        }

        public Task<OperationResult> DisconnectAsync(CancellationToken cancellationToken)
            => Task.FromResult(OperationResult.Ok);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
