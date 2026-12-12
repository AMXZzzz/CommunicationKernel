// 真实 TCP 回环：模拟扫码枪主动发包，验证独立读写、二进制透明和关闭语义。
using System.Net;
using System.Net.Sockets;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Plugins.Protocol.FreeProtocol;
using CommunicationKernel.Plugins.Transport.Tcp;

namespace CommunicationKernel.Tests;

[TestClass]
public sealed class RawTcpLoopbackTests
{
    [TestMethod]
    public async Task PushBeforeWriteRemainsReadableAndPeerCloseIsReported()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var tcp = new TcpTransportClient();
        var driver = new FreeProtocolFactory().CreateDriver();
        var connected = await tcp.ConnectAsync(new TransportEndpoint {
            Kind = TransportKind.Tcp, Address = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndpoint).Port
        }, token);
        Assert.IsTrue(connected.Success, connected.ErrorMessage);
        using var peer = await server.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        var idle = await driver.ReadAsync(tcp, "stream", 100, token);
        Assert.IsTrue(idle.Success);
        Assert.IsEmpty(idle.Value);
        byte[] push = [2, 65, 13, 10, 0, 255, 13, 10];
        await stream.WriteAsync(push, token);
        byte[] command = [255, 0, 2];
        Assert.IsTrue((await driver.WriteAsync(tcp, "stream", command, token)).Success);
        byte[] onWire = new byte[command.Length];
        await stream.ReadExactlyAsync(onWire, token);
        CollectionAssert.AreEqual(command, onWire);
        List<byte> received = [];
        while (received.Count < push.Length)
        {
            var result = await driver.ReadAsync(tcp, "stream", 3, token);
            Assert.IsTrue(result.Success, result.ErrorMessage);
            received.AddRange(result.Value);
            if (result.Value.Length == 0) await Task.Delay(5, token);
        }
        CollectionAssert.AreEqual(push, received.ToArray());
        peer.Close();
        while ((await driver.ReadAsync(tcp, "stream", 1, token)).Success) await Task.Delay(5, token);
        Assert.IsFalse(token.IsCancellationRequested);
    }
}
