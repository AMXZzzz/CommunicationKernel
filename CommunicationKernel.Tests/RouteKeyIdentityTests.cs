// -----------------------------------------------------------------------------
// 文件: RouteKeyIdentityTests.cs
// 层级: 测试
// 作用: 验证「哪两条路由算指向同一台物理设备」的判定，走真实的装配器。
//
// 背景（真实复现过）：
//   1) 串口路由的唯一键曾只取 Address + Port——串口设备这两项分别是空串和 0，
//      串口名根本不在键里。于是 COM3 上的 1 号站与 COM4 上的 1 号站被判成同一台，
//      第二台永远注册不上。两条独立 485 总线各挂一个 1 号站，是现场最常见的接法。
//   2) 端点撞车曾与「同一 RouteId 已在」共用 RouteBusy。客户端把后者当成功，
//      连带把撞车也当了成功：界面报「已连接」、设备其实不在宿主上，
//      后台对账又不退避，每一拍都去真机上建一次链再回滚。
// -----------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Core.EngineRuntime.Models;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Plugins.Protocol.Modbus.Rtu;
using CommunicationKernel.Plugins.Protocol.Modbus.Tcp;

namespace CommunicationKernel.Tests;

[TestClass]
public class RouteKeyIdentityTests {

    // =========================================================================
    // 串口：串口名是身份的一部分
    // =========================================================================

    /// <summary>不同串口上的同号从站是两台设备，必须都能注册。</summary>
    [TestMethod]
    public async Task Serial_SameStationOnDifferentPorts_AreDistinctDevices() {
        await using EngineRuntime engine = NewEngine();

        OperationResult<string> a = await engine.RegisterRouteAsync(Serial("line-a", "COM3", "1"), CancellationToken.None);
        OperationResult<string> b = await engine.RegisterRouteAsync(Serial("line-b", "COM4", "1"), CancellationToken.None);

        Assert.IsTrue(a.Success, a.ErrorMessage);
        Assert.IsTrue(b.Success,
            "COM4 上的 1 号站被当成了 COM3 上那台——串口名没进唯一键：" + b.ErrorCode + " " + b.ErrorMessage);
    }

    /// <summary>同一串口、同一站号就是同一台设备，第二条以 RouteConflict 拒绝。</summary>
    [TestMethod]
    public async Task Serial_SamePortAndStation_IsConflict() {
        await using EngineRuntime engine = NewEngine();

        Assert.IsTrue((await engine.RegisterRouteAsync(Serial("line-a", "COM3", "1"), CancellationToken.None)).Success);
        OperationResult<string> dup = await engine.RegisterRouteAsync(Serial("line-a2", "COM3", "1"), CancellationToken.None);

        Assert.IsFalse(dup.Success);
        Assert.AreEqual(KernelErrorCode.RouteConflict, dup.ErrorCode);
        StringAssert.Contains(dup.ErrorMessage, "line-a", "应报出占着端点的是哪条路由");
    }

    /// <summary>串口名大小写、首尾空白不同，仍是同一个口（Windows 的 COM 名不分大小写）。</summary>
    [TestMethod]
    public async Task Serial_PortNameComparison_IgnoresCaseAndWhitespace() {
        await using EngineRuntime engine = NewEngine();

        Assert.IsTrue((await engine.RegisterRouteAsync(Serial("line-a", "COM3", "1"), CancellationToken.None)).Success);
        OperationResult<string> dup = await engine.RegisterRouteAsync(Serial("line-a2", " com3 ", "1"), CancellationToken.None);

        Assert.AreEqual(KernelErrorCode.RouteConflict, dup.ErrorCode);
    }

    // =========================================================================
    // TCP 与 RouteId
    // =========================================================================

    /// <summary>TCP 同端点同站号、不同 RouteId：RouteConflict，而不是 RouteBusy。</summary>
    [TestMethod]
    public async Task Tcp_SameEndpointDifferentRouteId_IsConflictNotBusy() {
        await using EngineRuntime engine = NewEngine();

        Assert.IsTrue((await engine.RegisterRouteAsync(Tcp("dev-b", "127.0.0.1", 502), CancellationToken.None)).Success);
        OperationResult<string> dup = await engine.RegisterRouteAsync(Tcp("dev-a", "127.0.0.1", 502), CancellationToken.None);

        Assert.AreEqual(KernelErrorCode.RouteConflict, dup.ErrorCode,
            "撞了端点报成 RouteBusy，客户端会当它「已经在宿主上」");
        StringAssert.Contains(dup.ErrorMessage, "dev-b");
    }

    /// <summary>同一 RouteId 再注册一次：RouteBusy——客户端据此按「已经在」处理。</summary>
    [TestMethod]
    public async Task SameRouteIdAgain_IsBusy() {
        await using EngineRuntime engine = NewEngine();

        Assert.IsTrue((await engine.RegisterRouteAsync(Tcp("dev-a", "127.0.0.1", 502), CancellationToken.None)).Success);
        OperationResult<string> again = await engine.RegisterRouteAsync(Tcp("dev-a", "127.0.0.1", 502), CancellationToken.None);

        Assert.AreEqual(KernelErrorCode.RouteBusy, again.ErrorCode);
    }

    // ========================================================================
    // 辅助
    // ========================================================================

    private static EngineRuntime NewEngine() =>
        new(new StaticRouteAssemblyService(
                new ITransportFactory[] { new OkTransportFactory(TransportKind.Serial), new OkTransportFactory(TransportKind.Tcp) },
                new IProtocolDriverFactory[] { new ModbusRtuProtocolDriverFactory(), new ModbusTcpProtocolDriverFactory() }),
            new RouterOrchestrator(new ConnectionRouter(), new ReadCoordinator()),
            logger: null,
            linkCheckIntervalMs: 0);

    private static RegisterRouteCommand Serial(string routeId, string port, string station) => new() {
        RouteId       = routeId,
        ProtocolId    = "modbus-rtu",
        TransportKind = "Serial",
        SerialPort    = port,
        BaudRate      = 9600,
        Station       = station,
    };

    private static RegisterRouteCommand Tcp(string routeId, string address, int port) => new() {
        RouteId       = routeId,
        ProtocolId    = "modbus-tcp",
        TransportKind = "Tcp",
        Address       = address,
        Port          = port,
        Station       = "1",
    };

    /// <summary>建链一律成功的传输替身：本组测试只关心唯一键，不关心链路。</summary>
    private sealed class OkTransportFactory(TransportKind kind) : ITransportFactory {
        public string TransportId => "fake-ok-" + kind;
        public TransportKind Kind => kind;
        public int PluginApiVersion => 1;
        public ITransportClient CreateClient() => new OkTransportClient(kind);
    }

    private sealed class OkTransportClient(TransportKind kind) : ITransportClient {
        public string TransportId => "fake-ok-" + kind;
        public TransportKind Kind => kind;
        public bool IsConnectionAlive => true;

        public Task<OperationResult> ConnectAsync(TransportEndpoint e, CancellationToken ct)
            => Task.FromResult(OperationResult.Ok);

        public Task<OperationResult> DisconnectAsync(CancellationToken ct)
            => Task.FromResult(OperationResult.Ok);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<OperationResult<byte[]>> SendAndReceiveAsync(
            byte[] request, TryGetFrameLength probe, CancellationToken ct)
            => Task.FromResult(OperationResult<byte[]>.Ok(System.Array.Empty<byte>()));
    }
}
