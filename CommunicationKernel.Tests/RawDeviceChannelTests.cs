using System.Net;
using System.Net.Sockets;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Core.EngineRuntime.Models;
using CommunicationKernel.Plugins.Protocol.FreeProtocol;
using CommunicationKernel.Plugins.Protocol.Modbus.Tcp;
using CommunicationKernel.Plugins.Transport.Tcp;

namespace CommunicationKernel.Tests;

[TestClass]
public class RawDeviceChannelTests
{
    [TestMethod]
    [DataRow("modbus-tcp")]
    [DataRow("raw-tcp")]
    public async Task TerminalUsesTheCardSocketAndReturnsItToTheProtocol(string protocol)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var assembly = new StaticRouteAssemblyService([new TcpTransportFactory()],
            [new ModbusTcpProtocolDriverFactory(), new FreeProtocolFactory()]);
        await using var runtime = new EngineRuntime(assembly,
            new RouterOrchestrator(new ConnectionRouter(), new ReadCoordinator()), linkCheckIntervalMs: 0);
        var registered = await runtime.RegisterRouteAsync(new RegisterRouteCommand {
            RouteId = "card", ProtocolId = protocol, TransportKind = "Tcp", Address = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port, Station = "1"
        }, ct);
        Assert.IsTrue(registered.Success, registered.ErrorMessage);
        using var device = await listener.AcceptTcpClientAsync(ct);
        var stream = device.GetStream();
        var use = await runtime.UseRawChannelAsync("card", async (raw, token) =>
        {
            var duplicate = await runtime.UseRawChannelAsync("card", (_, _) => Task.CompletedTask, token);
            Assert.AreEqual(KernelErrorCode.RouteBusy, duplicate.ErrorCode);
            var busy = await runtime.ReadByRouteIdAsync("card", "40001", 2, token);
            Assert.AreEqual(KernelErrorCode.RouteBusy, busy.ErrorCode);
            byte[] packet = [0, 255, 13, 10];
            Assert.IsTrue((await raw.SendBytesAsync(packet, token)).Success);
            byte[] seen = new byte[packet.Length];
            await stream.ReadExactlyAsync(seen, token);
            CollectionAssert.AreEqual(packet, seen);
            await stream.WriteAsync(packet, token);
            List<byte> received = [];
            while (received.Count < packet.Length) {
                var part = await raw.ReadAvailableAsync(3, token);
                Assert.IsTrue(part.Success, part.ErrorMessage);
                received.AddRange(part.Value!);
                if (part.Value!.Length == 0) await Task.Delay(5, token);
            }
            CollectionAssert.AreEqual(packet, received.ToArray());
        }, ct);
        Assert.IsTrue(use.Success, use.ErrorMessage);
        Assert.AreEqual(1, runtime.RouteCount);
        Assert.IsFalse(listener.Pending());
        if (protocol == "modbus-tcp")
        {
            var read = runtime.ReadByRouteIdAsync("card", "40001", 2, ct);
            byte[] request = new byte[12];
            await stream.ReadExactlyAsync(request, ct);
            Assert.AreEqual((byte)3, request[7]);
            byte[] reply = [request[0], request[1], 0, 0, 0, 5, 1, 3, 2, 0x12, 0x34];
            await stream.WriteAsync(reply, ct);
            var result = await read;
            Assert.IsTrue(result.Success, result.ErrorMessage);
            CollectionAssert.AreEqual(new byte[] { 0x12, 0x34 }, result.Value);
        }
    }
}
