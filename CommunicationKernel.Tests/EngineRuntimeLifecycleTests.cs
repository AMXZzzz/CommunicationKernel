// -----------------------------------------------------------------------------
// 文件: EngineRuntimeLifecycleTests.cs
// 层级: 测试
// 作用: 覆盖 EngineRuntime 的注册/注销生命周期与状态广播语义。
// 覆盖缺陷:
//   #12 并发注册同一 RouteId 的 TOCTOU 竞态（旧实现会覆盖登记项并泄漏连接）
//   #16 注销后不广播终态，导致其他客户端永远停留在"已连接"
//   #8  每次成功 I/O 都广播"状态变化"，轮询场景下形成事件风暴
//   注销后 RouteId 可被重新注册（更新设备参数依赖此路径）
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.EngineRouter.Abstractions;
using CommunicationKernel.Core.EngineRouter.Models;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Core.EngineRuntime.Models;

namespace CommunicationKernel.Tests;

// 生命周期：注册互斥、注销终态、状态只在变化时广播
[TestClass]
public sealed class EngineRuntimeLifecycleTests
{
    // =========================================================================
    // #12 — 并发注册竞态
    // =========================================================================

    // 同一 RouteId 并发注册必须只成功一个，其余以 RouteBusy 拒绝
    [TestMethod]
    public async Task RegisterRoute_ConcurrentSameRouteId_OnlyOneSucceeds()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 装配服务人为放慢，放大「检查-装配-登记」之间的竞态窗口
        var assembly = new SlowFakeAssemblyService(assembleDelayMs: 50);
        var runtime  = new EngineRuntime(assembly, NewOrchestrator());

        // ============================================================================
        // Act
        // ============================================================================
        // 8 个请求并发注册同一个 RouteId
        Task<OperationResult<string>>[] tasks = Enumerable.Range(0, 8)
            .Select(i => runtime.RegisterRouteAsync(
                NewCommand("route-A", address: $"10.0.0.{i}"), CancellationToken.None))
            .ToArray();

        OperationResult<string>[] results = await Task.WhenAll(tasks);

        // ============================================================================
        // Assert
        // ============================================================================
        int succeeded = results.Count(r => r.Success);
        Assert.AreEqual(1, succeeded,
            "同一 RouteId 并发注册应当只有一个成功，其余以 RouteBusy 拒绝");
        Assert.HasCount(1, runtime.SnapshotRoutes());
    }

    // 落败的并发装配必须回滚释放 TransportClient，否则 socket 成为孤儿
    [TestMethod]
    public async Task RegisterRoute_LosersDoNotLeakTransportClients()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var assembly = new SlowFakeAssemblyService(assembleDelayMs: 50);
        var runtime  = new EngineRuntime(assembly, NewOrchestrator());

        // ============================================================================
        // Act
        // ============================================================================
        Task<OperationResult<string>>[] tasks = Enumerable.Range(0, 8)
            .Select(i => runtime.RegisterRouteAsync(
                NewCommand("route-A", address: $"10.0.0.{i}"), CancellationToken.None))
            .ToArray();

        await Task.WhenAll(tasks);

        // ============================================================================
        // Assert
        // ============================================================================
        // 每次装配都会创建一个 TransportClient；未能登记的那些必须被回滚释放，
        // 否则 socket 成为无人引用的孤儿（旧实现正是如此泄漏的）。
        int created  = assembly.CreatedClients.Count;
        int disposed = assembly.CreatedClients.Count(c => c.Disposed);

        Assert.AreEqual(created - 1, disposed,
            $"应有 {created - 1} 个落败装配被回滚释放，实际 {disposed}");
    }

    // 装配失败必须释放占位，否则该 RouteId 被永久占死
    [TestMethod]
    public async Task RegisterRoute_FailedAssembly_ReleasesReservation()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var assembly = new SlowFakeAssemblyService(assembleDelayMs: 0) { FailAssembly = true };
        var runtime  = new EngineRuntime(assembly, NewOrchestrator());

        // ============================================================================
        // Act
        // ============================================================================
        OperationResult<string> first = await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None);
        Assert.IsFalse(first.Success);

        // 装配失败必须释放占位，否则该 RouteId 被永久占死、再也注册不上
        assembly.FailAssembly = false;
        OperationResult<string> second = await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsTrue(second.Success, "装配失败后占位应已释放，允许重新注册");
    }

    // 相同 protocol+address+port+station 构成相同 RouteKey，重复必须拒绝并回滚
    [TestMethod]
    public async Task RegisterRoute_DuplicateRouteKey_IsRejectedAndRolledBack()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var assembly = new SlowFakeAssemblyService(assembleDelayMs: 0);
        var runtime  = new EngineRuntime(assembly, NewOrchestrator());

        // ============================================================================
        // Act
        // ============================================================================
        // 相同 protocol+address+port+station 构成相同 RouteKey
        Assert.IsTrue((await runtime.RegisterRouteAsync(
            NewCommand("route-A", address: "10.0.0.1"), CancellationToken.None)).Success);

        OperationResult<string> dup = await runtime.RegisterRouteAsync(
            NewCommand("route-B", address: "10.0.0.1"), CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsFalse(dup.Success, "指向同一物理设备的重复路由应被拒绝");

        // 是 RouteConflict 不是 RouteBusy：注册时的 RouteBusy 表示"这个 RouteId 已经在了"，
        // 客户端会按成功处理。这里 route-B 并不在宿主上，报成 RouteBusy 就是报喜不报忧
        Assert.AreEqual(KernelErrorCode.RouteConflict, dup.ErrorCode);
        StringAssert.Contains(dup.ErrorMessage, "route-A", "应报出占着端点的是哪条路由");
        Assert.IsTrue(assembly.CreatedClients[1].Disposed, "被拒绝的装配必须回滚释放连接");
    }

    // =========================================================================
    // 占位被占着的两种情况：结论相反，必须分开报
    // =========================================================================

    /// <summary>
    /// 这条路由<b>此刻就在</b>宿主上 → RouteBusy。调用方按成功处理是对的。
    /// </summary>
    [TestMethod]
    public async Task RegisterRoute_WhenAlreadyRegistered_ReportsBusy()
    {
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());

        Assert.IsTrue((await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None)).Success);

        OperationResult<string> again = await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None);

        Assert.IsFalse(again.Success);
        Assert.AreEqual(KernelErrorCode.RouteBusy, again.ErrorCode,
            "路由确实在宿主上，这种占位冲突才允许被当成「已经连上了」");
    }

    /// <summary>
    /// 另一次注册<b>正卡在建链上</b> → RouteRegistering，不是 RouteBusy。
    /// </summary>
    /// <remarks>
    /// 这是现场那条 bug 的回归测试：后台对账正在试一台连不通的 PLC，占位被拿着，
    /// 这一瞬间人点了「连接」。两种占位冲突曾共用 RouteBusy，而 RouteBusy 各处
    /// 按成功处理，于是界面报「已连接」——那次后台尝试随后失败，设备从未上过宿主，
    /// 横幅说已连接、卡片说离线。
    /// </remarks>
    [TestMethod]
    public async Task RegisterRoute_WhileAnotherIsAssembling_ReportsRegistering()
    {
        // ============================================================================
        // Arrange — 把第一次注册按在建链那一步，占位已拿、登记表还空着
        // ============================================================================
        var assembly = new SlowFakeAssemblyService(0) {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var runtime = new EngineRuntime(assembly, NewOrchestrator());

        Task<OperationResult<string>> inFlight =
            runtime.RegisterRouteAsync(NewCommand("route-A"), CancellationToken.None);

        // 等它真的走进装配，而不是 sleep 一段时间赌它进去了
        await assembly.Entered.Task;

        // ============================================================================
        // Act — 这一瞬间有人点了「连接」
        // ============================================================================
        OperationResult<string> second = await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsFalse(second.Success);
        Assert.AreEqual(KernelErrorCode.RouteRegistering, second.ErrorCode,
            "那一次还没出结果，报成 RouteBusy 就等于替它保证会成功");

        assembly.Gate!.SetResult();
        Assert.IsTrue((await inFlight).Success);
    }

    /// <summary>
    /// 并发那次最终<b>失败</b>时，被拒的调用方不能已经被告知「连上了」。
    /// </summary>
    /// <remarks>
    /// 这是谎报的完整链路：第二个调用方拿到的码，决定了界面说什么。
    /// 跑完之后宿主上一条路由都没有——当时界面却是绿的。
    /// </remarks>
    [TestMethod]
    public async Task RegisterRoute_WhenInFlightAttemptFails_SecondCallerIsNotToldItConnected()
    {
        var assembly = new SlowFakeAssemblyService(0) {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            FailAssembly = true,   // 这台 PLC 连不通
        };
        var runtime = new EngineRuntime(assembly, NewOrchestrator());

        Task<OperationResult<string>> inFlight =
            runtime.RegisterRouteAsync(NewCommand("route-A"), CancellationToken.None);
        await assembly.Entered.Task;

        OperationResult<string> second = await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None);

        assembly.Gate!.SetResult();
        Assert.IsFalse((await inFlight).Success, "这台连不通，那一次注册该是失败的");

        Assert.AreEqual(KernelErrorCode.RouteRegistering, second.ErrorCode);
        Assert.IsEmpty(runtime.SnapshotRoutes(),
            "两次都没成，宿主上不该有任何路由——界面当时却报了「已连接」");
    }

    // =========================================================================
    // 注销与重注册
    // =========================================================================

    // 「更新设备参数」= 先注销再注册，占位未释放就会失败
    [TestMethod]
    public async Task UnregisterRoute_AllowsReRegisteringSameRouteId()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());

        Assert.IsTrue((await runtime.RegisterRouteAsync(
            NewCommand("route-A"), CancellationToken.None)).Success);

        // ============================================================================
        // Act
        // ============================================================================
        Assert.IsTrue((await runtime.UnregisterRouteAsync(
            "route-A", CancellationToken.None)).Success);

        // 「更新设备参数」= 先注销再注册，若占位未释放此处会失败
        OperationResult<string> again = await runtime.RegisterRouteAsync(
            NewCommand("route-A", address: "10.9.9.9"), CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsTrue(again.Success, "注销后同名 RouteId 应可重新注册");
    }

    // 注销不存在的路由必须返回 RouteNotFound，而不是静默成功
    [TestMethod]
    public async Task UnregisterRoute_NotFound_ReturnsRouteNotFound()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());

        // ============================================================================
        // Act
        // ============================================================================
        OperationResult result = await runtime.UnregisterRouteAsync(
            "missing", CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsFalse(result.Success);
        Assert.AreEqual(KernelErrorCode.RouteNotFound, result.ErrorCode);
    }

    // =========================================================================
    // #16 — 注销广播终态
    // =========================================================================

    // 注销必须广播一次离线终态，否则其他客户端会永远显示该设备在线
    [TestMethod]
    public async Task UnregisterRoute_BroadcastsFinalOfflineEvent()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());
        var events  = new List<RouteStatusSnapshot>();

        await runtime.RegisterRouteAsync(NewCommand("route-A"), CancellationToken.None);
        runtime.RouteStatusChanged += s => { lock (events) events.Add(s); };

        // ============================================================================
        // Act
        // ============================================================================
        await runtime.UnregisterRouteAsync("route-A", CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.HasCount(1, events, "注销应恰好广播一次终态事件");
        Assert.AreEqual("route-A", events[0].RouteId);
        Assert.IsFalse(events[0].Online,
            "终态必须是离线，否则其他客户端会永远显示该设备在线");
    }

    // 已注销路由不得在状态快照中留下幽灵条目
    [TestMethod]
    public async Task UnregisterRoute_RemovesStatusSnapshot()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());

        await runtime.RegisterRouteAsync(NewCommand("route-A"), CancellationToken.None);
        Assert.HasCount(1, runtime.SnapshotStatuses("route-A"));

        // ============================================================================
        // Act
        // ============================================================================
        await runtime.UnregisterRouteAsync("route-A", CancellationToken.None);

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsEmpty(runtime.SnapshotStatuses("route-A"),
            "已注销路由不应在状态快照中留下幽灵条目");
    }

    // =========================================================================
    // #8 — 状态仅在变化时广播
    // =========================================================================

    // 连续成功读取不得刷状态事件，否则轮询会淹没所有订阅客户端
    [TestMethod]
    public async Task RepeatedSuccessfulReads_DoNotFloodStatusEvents()
    {
        // ============================================================================
        // Arrange
        // ============================================================================
        var runtime = new EngineRuntime(new SlowFakeAssemblyService(0), NewOrchestrator());
        await runtime.RegisterRouteAsync(NewCommand("route-A"), CancellationToken.None);

        int eventCount = 0;
        runtime.RouteStatusChanged += _ => Interlocked.Increment(ref eventCount);

        // ============================================================================
        // Act
        // ============================================================================
        // 连续 20 次成功读取，状态始终为「在线」，不应产生任何状态变化事件
        for (int i = 0; i < 20; i++)
        {
            OperationResult<byte[]> read = await runtime.ReadByRouteIdAsync(
                "route-A", "40001", 2, CancellationToken.None);
            Assert.IsTrue(read.Success);
        }

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.AreEqual(0, eventCount,
            "状态未变化时不得广播事件——否则轮询场景下会淹没所有订阅客户端");
    }

    // =========================================================================
    // 测试替身
    // =========================================================================

    /// <summary>构造一套真实子组件的编排器（子组件本身是纯内存实现，无需替身）。</summary>
    private static IRouterOrchestrator NewOrchestrator()
        => new RouterOrchestrator(new ConnectionRouter(), new ReadCoordinator());

    private static RegisterRouteCommand NewCommand(
        string routeId, string address = "127.0.0.1") =>
        new() {
            RouteId       = routeId,
            ProtocolId    = "fake-protocol",
            TransportKind = "Tcp",
            Address       = address,
            Port          = 502,
            Station       = "1"
        };

    /// <summary>
    /// 可控延迟的装配服务替身，用于放大注册竞态窗口并记录创建的传输客户端。
    /// </summary>
    private sealed class SlowFakeAssemblyService : IRouteAssemblyService
    {
        private readonly int _assembleDelayMs;

        public SlowFakeAssemblyService(int assembleDelayMs) => _assembleDelayMs = assembleDelayMs;

        /// <summary>置 true 时所有装配请求返回失败。</summary>
        public bool FailAssembly { get; set; }

        /// <summary>
        /// 装配进来后要等的闸门；为 null 时不等。
        /// 用来把一次注册<b>按住</b>在建链这一步——真机上那是「TCP 连一台连不通的 PLC，
        /// 等到超时」，几秒起步，占位在这期间一直被拿着。
        /// </summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>有请求走进装配时完成，供测试确认「占位已经被拿走了」，不必靠 sleep 猜。</summary>
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>记录每次装配创建的传输客户端，用于校验回滚是否释放。</summary>
        public ConcurrentBag<TrackedTransportClient> CreatedClientsBag { get; } = new();

        /// <summary>按创建顺序返回客户端列表。</summary>
        public IReadOnlyList<TrackedTransportClient> CreatedClients =>
            CreatedClientsBag.OrderBy(c => c.Sequence).ToList();

        private int _sequence;

        public IReadOnlyList<ProtocolMetadata> GetAvailableProtocols() =>
            new[] { new ProtocolMetadata { ProtocolId = "fake-protocol", DisplayName = "Fake" } };

        /// <summary>本替身不涉及串口，返回空清单（这也是纯以太网现场的真实取值）。</summary>
        public IReadOnlyList<SerialPortInfo> GetAvailableSerialPorts() =>
            Array.Empty<SerialPortInfo>();

        public async Task<OperationResult<RouteAssemblyResult>> AssembleAsync(
            RegisterRouteCommand command, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();

            if (_assembleDelayMs > 0)
                await Task.Delay(_assembleDelayMs, cancellationToken).ConfigureAwait(false);

            if (Gate is not null)
                await Gate.Task.ConfigureAwait(false);

            if (FailAssembly)
                return OperationResult<RouteAssemblyResult>.Fail(
                    "assembly failed", KernelErrorCode.TransportUnavailable);

            var client = new TrackedTransportClient(Interlocked.Increment(ref _sequence));
            CreatedClientsBag.Add(client);

            var routeKey = new RouteKey(
                command.ProtocolId, TransportKind.Tcp,
                command.Address ?? string.Empty, command.Port, command.Station);

            var endpoint = new TransportEndpoint {
                Kind = TransportKind.Tcp,
                Address = command.Address ?? string.Empty,
                Port = command.Port
            };

            return OperationResult<RouteAssemblyResult>.Ok(new RouteAssemblyResult {
                RouteKey        = routeKey,
                Endpoint        = endpoint,
                TransportId     = "fake-transport",
                IsSerialRoute   = false,
                MinIoIntervalMs = 0,
                RouteEntry      = new RouteEntry {
                    Key             = routeKey,
                    TransportClient = client,
                    ProtocolDriver  = new NoopProtocolDriver()
                },
                RollbackAsync   = async ct => await client.DisposeAsync().ConfigureAwait(false)
            });
        }
    }

    /// <summary>记录是否被释放的传输客户端替身。</summary>
    private sealed class TrackedTransportClient : ITransportClient
    {
        public TrackedTransportClient(int sequence) => Sequence = sequence;

        public int  Sequence { get; }
        public bool Disposed { get; private set; }

        public string TransportId => "fake-transport";
        public TransportKind Kind => TransportKind.Tcp;

        /// <summary>释放后即视为不可用，供心跳相关断言使用。</summary>
        public bool IsConnectionAlive => !Disposed;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public Task<OperationResult> ConnectAsync(TransportEndpoint endpoint, CancellationToken ct)
            => Task.FromResult(OperationResult.Ok);

        public Task<OperationResult<byte[]>> SendAndReceiveAsync(byte[] request, TryGetFrameLength tryGetFrameLength, CancellationToken ct)
            => Task.FromResult(OperationResult<byte[]>.Ok(Array.Empty<byte>()));

        public Task<OperationResult> DisconnectAsync(CancellationToken ct)
            => Task.FromResult(OperationResult.Ok);
    }

    /// <summary>始终成功的协议驱动替身。</summary>
    private sealed class NoopProtocolDriver : IProtocolDriver
    {
        public ProtocolMetadata Metadata { get; } =
            new() { ProtocolId = "fake-protocol", DisplayName = "Fake", PluginApiVersion = 1 };

        public OperationResult<byte[]> BuildReadFrame(string address, int length)
            => OperationResult<byte[]>.Ok(Array.Empty<byte>());

        public OperationResult<byte[]> BuildWriteFrame(string address, byte[] payload)
            => OperationResult<byte[]>.Ok(Array.Empty<byte>());

        public Task<OperationResult<byte[]>> ReadAsync(
            ITransportClient client, string address, int length, CancellationToken ct)
            => Task.FromResult(OperationResult<byte[]>.Ok(new byte[] { 0x00, 0x01 }));

        public Task<OperationResult> WriteAsync(
            ITransportClient client, string address, byte[] payload, CancellationToken ct)
            => Task.FromResult(OperationResult.Ok);
    }
}
