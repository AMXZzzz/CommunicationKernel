using System.Collections.Concurrent;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Core.EngineRuntime.Models;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Plugins.Protocol.Modbus.Core;
using CommunicationKernel.Plugins.Protocol.Modbus.Rtu;
using CommunicationKernel.Plugins.Protocol.Modbus.Tcp;
using CommunicationKernel.Plugins.Protocol.Siemens.S7;

namespace CommunicationKernel.Tests;

[TestClass]
public class RouteConnectionLifecycleTests {
    private static readonly CancellationToken None = CancellationToken.None;
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [TestMethod]
    public async Task SerialStationsShareOpenPortAndGateUntilLastStationLeaves() {
        var started = Signal();
        var finishFirst = Signal();
        var calls = new ConcurrentQueue<byte>();
        var factory = new TransportFactory(TransportKind.Serial, async (_, request) => {
            byte station = request[0];
            calls.Enqueue(station);
            if (station == 1) {
                started.TrySetResult();
                await finishFirst.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            return OperationResult<byte[]>.Ok(ModbusRtuFraming.Wrap(station, [3, 2, 0, station]));
        });
        await using var runtime = Engine(factory, new ModbusRtuProtocolDriverFactory());
        var registrations = await Task.WhenAll(
            runtime.RegisterRouteAsync(Serial("first", "1"), None),
            runtime.RegisterRouteAsync(Serial("second", "2"), None));
        Assert.IsTrue(registrations.All(r => r.Success));
        Assert.HasCount(1, factory.Created);
        var transport = factory.Created.Single();
        Assert.AreEqual(1, transport.Connections);

        Assert.AreEqual(KernelErrorCode.RouteConflict,
            (await runtime.RegisterRouteAsync(Serial("duplicate", "1"), None)).ErrorCode);
        Assert.AreEqual(KernelErrorCode.RouteConflict,
            (await runtime.RegisterRouteAsync(Serial("different-speed", "3", 19200), None)).ErrorCode);
        Assert.AreEqual(0, transport.Disposals);

        var read1 = runtime.ReadByRouteIdAsync("first", "40001", 2, None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var read2 = runtime.ReadByRouteIdAsync("second", "40001", 2, None);
        Assert.HasCount(1, calls);
        finishFirst.SetResult();
        var results = await Task.WhenAll(read1, read2);
        CollectionAssert.AreEqual(new byte[] { 0, 1 }, results[0].Value);
        CollectionAssert.AreEqual(new byte[] { 0, 2 }, results[1].Value);

        var raw = await runtime.UseRawChannelAsync("first", async (_, ct) => {
            var busy = await runtime.ReadByRouteIdAsync("second", "40001", 2, ct);
            Assert.AreEqual(KernelErrorCode.RouteBusy, busy.ErrorCode);
        }, None);
        Assert.IsTrue(raw.Success);
        Assert.IsTrue((await runtime.UnregisterRouteAsync("first", None)).Success);
        Assert.AreEqual(0, transport.Disposals);
        Assert.IsTrue((await runtime.ReadByRouteIdAsync("second", "40001", 2, None)).Success);
        Assert.IsTrue((await runtime.UnregisterRouteAsync("second", None)).Success);
        Assert.AreEqual(1, transport.Disposals);
        Assert.IsTrue((await runtime.RegisterRouteAsync(Serial("new", "1", 19200), None)).Success);
        Assert.HasCount(2, factory.Created);
    }

    [TestMethod]
    public async Task WriteWithLostAcknowledgementIsSentOnceAndNextTransactionUsesRecoveredLink() {
        int writes = 0;
        var factory = new TransportFactory(TransportKind.Tcp, (_, request) => {
            if (request[7] == 3) return Task.FromResult(TcpReadReply(request));
            Interlocked.Increment(ref writes);
            return Task.FromResult(OperationResult<byte[]>.Fail("response lost", KernelErrorCode.Timeout));
        });
        await using var runtime = Engine(factory, new ModbusTcpProtocolDriverFactory());
        await runtime.RegisterRouteAsync(Tcp("modbus-tcp"), None);

        var result = await runtime.WriteByRouteIdAsync("device", "40001", [0, 1], None);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(KernelErrorCode.Timeout, result.ErrorCode);
        StringAssert.Contains(result.ErrorMessage, "结果未知");
        Assert.AreEqual(1, writes);
        Assert.AreEqual(2, factory.Created.Single().Connections);
        Assert.IsTrue((await runtime.ReadByRouteIdAsync("device", "40001", 2, None)).Success);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateIoCannotResurrectRouteOrReplaceNewRegistrationsStatus(bool registerAgain) {
        var started = Signal();
        var finishOld = Signal();
        var factory = new TransportFactory(TransportKind.Tcp, async (client, request) => {
            if (client.Sequence != 1) return TcpReadReply(request);
            started.TrySetResult();
            await finishOld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return OperationResult<byte[]>.Fail("old operation", KernelErrorCode.TransportIoError);
        });
        await using var runtime = Engine(factory, new ModbusTcpProtocolDriverFactory());
        var command = Tcp("modbus-tcp");
        await runtime.RegisterRouteAsync(command, None);
        var oldRead = runtime.ReadByRouteIdAsync("device", "40001", 2, None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queuedWrite = runtime.WriteByRouteIdAsync("device", "40001", [0, 1], None);
        await runtime.UnregisterRouteAsync("device", None);
        try {
            if (registerAgain) {
                Assert.IsTrue((await runtime.RegisterRouteAsync(command, None)).Success);
                var newRead = await runtime.ReadByRouteIdAsync("device", "40001", 2, None)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                Assert.IsTrue(newRead.Success, newRead.ErrorMessage);
            }
        } finally { finishOld.TrySetResult(); }

        Assert.IsFalse((await oldRead).Success);
        Assert.AreEqual(KernelErrorCode.RouteNotFound, (await queuedWrite).ErrorCode);
        var statuses = runtime.SnapshotStatuses("device");
        Assert.HasCount(registerAgain ? 1 : 0, statuses);
        if (registerAgain) Assert.IsTrue(statuses[0].Online);
    }

    [TestMethod]
    public async Task PatrolReconnectStartsNewS7SessionWithCotpBeforeApplicationFrames() {
        var newSession = new ConcurrentQueue<byte>();
        var newRead = Signal();
        var factory = new TransportFactory(TransportKind.Tcp, (client, request) => {
            if (client.Connections > 1) {
                byte operation = request[5] == 0xE0 ? (byte)0xE0 : request[17];
                newSession.Enqueue(operation);
                if (operation == 4) newRead.TrySetResult();
            }
            if (request[5] == 0xE0) {
                byte[] cc = new byte[22];
                cc[5] = 0xD0;
                return Task.FromResult(OperationResult<byte[]>.Ok(cc));
            }
            if (request.Length > 17 && request[17] == 0xF0) {
                byte[] ack = new byte[27];
                ack[8] = 3;
                ack[19] = 0xF0;
                return Task.FromResult(OperationResult<byte[]>.Ok(ack));
            }
            // 对端拒绝地址，但链路和已建立的协议会话均有效。
            return Task.FromResult(OperationResult<byte[]>.Fail("PLC rejected address", KernelErrorCode.ProtocolError));
        });
        await using var runtime = Engine(factory, new SiemensS7_1200ProtocolDriverFactory(), patrolMs: 40);
        await runtime.RegisterRouteAsync(Tcp("siemens-s7-1200"), None);
        var first = await runtime.ReadByRouteIdAsync("device", "MB0", 1, None);
        Assert.AreEqual("PLC rejected address", first.ErrorMessage);
        factory.Created.Single().Alive = false;
        await newRead.Task.WaitAsync(TimeSpan.FromSeconds(4));
        CollectionAssert.AreEqual(new byte[] { 0xE0, 0xF0, 4 }, newSession.Take(3).ToArray());
    }

    private static EngineRuntime Engine(TransportFactory transport, IProtocolDriverFactory protocol, int patrolMs = 0) =>
        new(new StaticRouteAssemblyService([transport], [protocol], defaultSerialMinIoIntervalMs: 0),
            new RouterOrchestrator(new ConnectionRouter(), new ReadCoordinator()), linkCheckIntervalMs: patrolMs);

    private static RegisterRouteCommand Tcp(string protocol) => new() {
        RouteId = "device", ProtocolId = protocol, TransportKind = "Tcp", Address = "test", Port = 102, Station = "1"
    };

    private static RegisterRouteCommand Serial(string id, string station, int baud = 9600) => new() {
        RouteId = id, ProtocolId = "modbus-rtu", TransportKind = "Serial", SerialPort = "COM3", BaudRate = baud, Station = station
    };

    private static OperationResult<byte[]> TcpReadReply(byte[] request) =>
        OperationResult<byte[]>.Ok([request[0], request[1], 0, 0, 0, 5, request[6], 3, 2, 0, 42]);

    private sealed class TransportFactory(TransportKind kind, Func<Client, byte[], Task<OperationResult<byte[]>>> exchange)
        : ITransportFactory {
        internal readonly ConcurrentQueue<Client> Created = new();
        private int _sequence;
        public string TransportId => "test";
        public TransportKind Kind => kind;
        public int PluginApiVersion => 1;
        public ITransportClient CreateClient() {
            var client = new Client(Interlocked.Increment(ref _sequence), kind, exchange);
            Created.Enqueue(client);
            return client;
        }
    }

    private sealed class Client(int sequence, TransportKind kind, Func<Client, byte[], Task<OperationResult<byte[]>>> exchange)
        : ITransportClient, IRawByteTransport {
        internal int Sequence => sequence;
        internal volatile bool Alive;
        internal int Connections;
        internal int Disposals;
        public string TransportId => "test";
        public TransportKind Kind => kind;
        public bool IsConnectionAlive => Alive;
        public Task<OperationResult> ConnectAsync(TransportEndpoint endpoint, CancellationToken ct) {
            Interlocked.Increment(ref Connections);
            Alive = true;
            return Task.FromResult(OperationResult.Ok);
        }
        public Task<OperationResult<byte[]>> SendAndReceiveAsync(byte[] request, TryGetFrameLength frameLength, CancellationToken ct)
            => exchange(this, request);
        public Task<OperationResult> DisconnectAsync(CancellationToken ct) {
            Alive = false;
            return Task.FromResult(OperationResult.Ok);
        }
        public ValueTask DisposeAsync() {
            Alive = false;
            Interlocked.Increment(ref Disposals);
            return ValueTask.CompletedTask;
        }
        public Task<OperationResult<byte[]>> ReadAvailableAsync(int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> SendBytesAsync(byte[] bytes, CancellationToken ct) => throw new NotSupportedException();
    }
}
