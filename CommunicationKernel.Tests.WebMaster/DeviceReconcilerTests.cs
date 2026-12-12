// -----------------------------------------------------------------------------
// 文件: DeviceReconcilerTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住设备对账的几条规则，尤其是「一键连接」与后台节拍撞在一起时的行为。
//
// 背景（真实复现过）:
//   后台节拍与「一键连接」曾共用一个「占不到就返回」的标志位。正赶上后台那一拍在跑时，
//   一键连接直接返回、什么也没做，横幅却按那一刻的清单报「一键连接完成：2 / 3」。
//   现在后台照旧让过去，人按下去的则排在后面再完整跑一次。
//
// 配置库的路径钉死在 exe 旁的 config 目录（测试进程里就是 bin 目录），
// 与 ConfigQuarantineTests 共用，所以整类不并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class DeviceReconcilerTests
{
    /// <summary>测试进程里的 config 目录。</summary>
    private static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "config");

    /// <summary>每一处等待的上限：对账器若真卡死，用例失败而不是把整个测试进程挂住。</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [TestInitialize]
    public void Before() => Clean();

    [TestCleanup]
    public void After() => Clean();

    /// <summary>删掉设备表，不给别的用例留东西。</summary>
    private static void Clean()
    {
        string f = Path.Combine(ConfigDir, "web-devices.json");
        if (File.Exists(f)) File.Delete(f);
    }

    // ========================================================================
    // 基本规则
    // ========================================================================

    [TestMethod]
    public async Task 宿主上没有的注册回去_手动断开的不碰()
    {
        Rig rig = new("dev-a", "dev-b");
        rig.Reconciler.Ledger.Hold("dev-b");

        ReconcilePass? pass = await rig.Reconciler.TryRunAsync(CancellationToken.None);

        Assert.IsNotNull(pass);
        Assert.IsTrue(pass.Registered);
        CollectionAssert.AreEqual(new[] { "dev-a" }, rig.Client.Registered.ToArray(),
            "人手动断开的设备，后台不许替人连回去");
    }

    [TestMethod]
    public async Task 另一端暂停和恢复应同步_查询失败不触发注册()
    {
        var rig = new Rig("device");
        rig.Client.HostPauses = ["device"];
        await rig.Reconciler.TryRunAsync(CancellationToken.None);
        Assert.IsEmpty(rig.Client.Registered);
        Assert.IsTrue(rig.Reconciler.Ledger.IsHeld("device"));

        rig.Client.QueryFails = true;
        rig.Client.HostPauses = [];
        Assert.IsNull(await rig.Reconciler.TryRunAsync(CancellationToken.None));
        Assert.IsTrue(rig.Reconciler.Ledger.IsHeld("device"));
        Assert.IsEmpty(rig.Client.Registered);

        rig.Client.QueryFails = false;
        await rig.Reconciler.TryRunAsync(CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "device" }, rig.Client.Registered);
    }

    [TestMethod]
    public async Task 查询失败保留上一次路由快照_成功的空快照才清空()
    {
        var rig = new Rig("device");
        await using var session = new EngineSession(rig.Client,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EngineSession>.Instance,
            rig.Reconciler, new AppLogStore(), new WebRuntimeInfo(5001, 5000, true));
        rig.Client.Live.Add("device");
        await session.RefreshRoutesAsync();
        Assert.AreEqual("device", session.Routes.Single().RouteId);
        rig.Client.Live.Clear();
        rig.Client.QueryFails = true;
        await session.RefreshRoutesAsync();
        Assert.AreEqual(1, session.RouteCount);
        Assert.AreEqual("device", session.Routes.Single().RouteId);
        rig.Client.QueryFails = false;
        await session.RefreshRoutesAsync();
        Assert.IsEmpty(session.Routes);
        Assert.AreEqual(0, session.RouteCount);
    }

    [TestMethod]
    public async Task 旧客户端实现只能确认断开()
    {
        var legacy = new ScriptedClient();
        legacy.Live.Add("plc");
        var pause = await ((IHostingClient)legacy).PauseRouteAsync("plc");
        Assert.IsEmpty(legacy.Live);
        Assert.IsFalse(pause.Success);
        Assert.AreEqual("LOCAL_PAUSE_ONLY", pause.ErrorCode);
    }

    [TestMethod]
    public async Task 已在宿主上的不再注册_也不算注册过()
    {
        Rig rig = new("dev-a");
        rig.Client.Live.Add("dev-a");

        ReconcilePass? pass = await rig.Reconciler.TryRunAsync(CancellationToken.None);

        Assert.IsNotNull(pass);
        Assert.IsFalse(pass.Registered, "没发过注册，调用方直接发布拉到的清单即可");
        Assert.IsEmpty(rig.Client.Registered);
    }

    [TestMethod]
    public async Task 端点冲突是失败_照常退避_下一拍不再撞()
    {
        Rig rig = new("dev-a");
        rig.Client.RegisterAnswer = _ => new RegisterRouteResultDto(
            false, "RouteConflict", "route key ... already used by route 'dev-b'", string.Empty);

        await rig.Reconciler.TryRunAsync(CancellationToken.None);
        await rig.Reconciler.TryRunAsync(CancellationToken.None);

        Assert.HasCount(1, rig.Client.Registered,
            "RouteConflict 当成功的话它永远不在宿主上、又永远不退避，每一拍都去真机上建一次链再回滚");
        Assert.IsFalse(rig.Reconciler.Ledger.IsDue("dev-a"), "应已进入退避");
    }

    [TestMethod]
    public async Task RouteBusy_是已经在了_按成功处理()
    {
        Rig rig = new("dev-a");
        rig.Client.RegisterAnswer = _ => new RegisterRouteResultDto(
            false, "RouteBusy", "route_id already registered: dev-a", string.Empty);

        await rig.Reconciler.TryRunAsync(CancellationToken.None);

        Assert.IsTrue(rig.Reconciler.Ledger.IsDue("dev-a"), "不该被记成失败而进入退避");
    }

    /// <summary>
    /// RouteRegistering = 另一次注册正卡在建链上。这一拍什么都没做成、也什么都没证明，
    /// 两边都不记：记成功会把该有的退避清零，记失败会给一台可能正连得好好的设备加退避。
    /// </summary>
    [TestMethod]
    public async Task RouteRegistering_既不记成功也不记失败()
    {
        Rig rig = new("dev-a");

        // 先攒出一次真失败，让它进退避——这样「有没有被当成功清零」才看得出来
        rig.Client.RegisterAnswer = _ => new RegisterRouteResultDto(
            false, "TransportIoError", "connect timed out", string.Empty);
        await rig.Reconciler.TryRunAsync(CancellationToken.None);
        Assert.IsFalse(rig.Reconciler.Ledger.IsDue("dev-a"), "前置条件：这一台已经在退避里");

        // 退避期内人点了「连接」，后台这一拍撞上它
        rig.Reconciler.Ledger.Resume("dev-a");
        rig.Client.RegisterAnswer = _ => new RegisterRouteResultDto(
            false, "RouteRegistering", "route_id registration already in progress: dev-a", string.Empty);

        await rig.Reconciler.TryRunAsync(CancellationToken.None);

        Assert.IsTrue(rig.Reconciler.Ledger.IsDue("dev-a"),
            "本次连发都没发出去，不该拿别人那次的耗时给这条路由记上退避");
    }

    // ========================================================================
    // 并发：后台让过去，人按下去的排队
    // ========================================================================

    [TestMethod]
    public async Task 后台节拍_上一次没跑完就让过去()
    {
        Rig rig = new("dev-a");
        rig.Client.HoldNextQuery();

        Task<ReconcilePass?> first = rig.Reconciler.TryRunAsync(CancellationToken.None);
        await rig.Client.QueryEntered.Task.WaitAsync(Patience);

        ReconcilePass? second = await rig.Reconciler.TryRunAsync(CancellationToken.None);
        Assert.IsNull(second, "上一次还卡在建链上，这一拍应当让过去，而不是并发再发一轮注册");

        rig.Client.ReleaseQuery();
        Assert.IsNotNull(await first.WaitAsync(Patience));
    }

    [TestMethod]
    public async Task 一键连接_正赶上后台那一拍_排在后面再完整跑一次()
    {
        Rig rig = new("dev-a");
        rig.Reconciler.Ledger.Hold("dev-a");

        // 后台那一拍开跑，卡在拉清单上
        rig.Client.HoldNextQuery();
        Task<ReconcilePass?> tick = rig.Reconciler.TryRunAsync(CancellationToken.None);
        await rig.Client.QueryEntered.Task.WaitAsync(Patience);

        // 人按「一键连接」
        rig.Reconciler.Ledger.ResumeAll();
        Task<ReconcilePass?> now = rig.Reconciler.RunNowAsync(CancellationToken.None);

        await Task.Delay(100);
        Assert.IsFalse(now.IsCompleted, "后台那一拍还没跑完，一键连接不能先返回——那时它什么都没做");

        rig.Client.ReleaseQuery();
        await tick.WaitAsync(Patience);
        ReconcilePass? pass = await now.WaitAsync(Patience);

        Assert.IsNotNull(pass);
        Assert.AreEqual(2, rig.Client.QueryCount, "一键连接要自己完整跑一次，而不是借用别人那一拍");
        CollectionAssert.Contains(rig.Client.Registered.ToArray(), "dev-a");
    }

    // ========================================================================
    // 辅助
    // ========================================================================

    /// <summary>一套现建现用的对账器：几台设备的配置 + 脚本化的客户端。</summary>
    private sealed class Rig
    {
        public ScriptedClient Client { get; } = new();
        public DeviceReconciler Reconciler { get; }

        public Rig(params string[] routeIds)
        {
            AppLogStore log = new();
            WebDeviceStore store = new(log);
            foreach (string id in routeIds)
            {
                store.Upsert(new WebDeviceRecord {
                    RouteId = id, Name = id, ProtocolId = "modbus-tcp", TransportKind = "Tcp",
                    Address = "127.0.0.1", Port = 502, Station = "1",
                });
            }

            Reconciler = new DeviceReconciler(Client, store, log);
        }
    }

    /// <summary>
    /// 只实现对账用得到的三个调用：拉清单、注册、注销。拉清单可以被「卡住」，
    /// 用来模拟后台那一拍正等在 TCP 超时上。
    /// </summary>
    private sealed class ScriptedClient : IHostingClient
    {
        /// <summary>宿主上当前有的路由。</summary>
        public HashSet<string> Live { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>收到过注册请求的路由，按先后。</summary>
        public List<string> Registered { get; } = new();

        /// <summary>注册的应答；默认成功。</summary>
        public Func<string, RegisterRouteResultDto> RegisterAnswer { get; set; } =
            id => new RegisterRouteResultDto(true, string.Empty, string.Empty, id);

        /// <summary>拉过几次清单。</summary>
        public int QueryCount;
        public IReadOnlyList<string>? HostPauses { get; set; }
        public bool QueryFails { get; set; }

        public async Task<RouteListSnapshot> QueryRouteSnapshotAsync(CancellationToken ct = default)
        {
            if (QueryFails) throw new IOException("宿主查询中断");
            return new(await QueryRoutesAsync(ct: ct), HostPauses!);
        }

        /// <summary>被卡住的那一次拉清单已经进来了。</summary>
        public TaskCompletionSource QueryEntered { get; private set; } = NewSignal();

        /// <summary>下一次拉清单要卡住它；取走后置空，只卡一次。</summary>
        private TaskCompletionSource? _armed;

        /// <summary>正卡着的那一次的放行信号。与 <see cref="_armed"/> 分开存，取走之后仍能放行。</summary>
        private TaskCompletionSource? _release;

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>下一次拉清单卡住，直到 <see cref="ReleaseQuery"/>。</summary>
        public void HoldNextQuery()
        {
            QueryEntered = NewSignal();
            _release = NewSignal();
            _armed = _release;
        }

        /// <summary>放行被卡住的那一次。</summary>
        public void ReleaseQuery() => _release?.TrySetResult();

        public async Task<IReadOnlyList<RouteDto>> QueryRoutesAsync(string routeId = "", string protocolId = "",
            string transportKind = "", string address = "", CancellationToken ct = default)
        {
            Interlocked.Increment(ref QueryCount);

            TaskCompletionSource? gate = Interlocked.Exchange(ref _armed, null);
            if (gate is not null)
            {
                QueryEntered.TrySetResult();

                // 兜底超时：替身写错时让用例失败，而不是把整个测试进程挂住
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            lock (Live)
                return Live.Select(id => new RouteDto(id, "modbus-tcp", "Tcp", "127.0.0.1", 502, "1", string.Empty, 0)).ToList();
        }

        public Task<RegisterRouteResultDto> RegisterRouteAsync(string routeId, string protocolId, string transportKind,
            string address, int port, string station, string serialPort = "", int baudRate = 0,
            int minIoIntervalMs = 100, CancellationToken ct = default)
        {
            lock (Registered) Registered.Add(routeId);
            RegisterRouteResultDto answer = RegisterAnswer(routeId);
            if (answer.Success)
                lock (Live) Live.Add(routeId);
            return Task.FromResult(answer);
        }

        public Task<RemoveRouteResultDto> RemoveRouteAsync(string routeId, CancellationToken ct = default)
        {
            lock (Live) Live.Remove(routeId);
            return Task.FromResult(new RemoveRouteResultDto(true, string.Empty, string.Empty));
        }

        public Task<HealthResultDto> HealthAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<DiagnosticsResultDto> GetDiagnosticsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProtocolDescriptorDto>> QueryProtocolsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<SerialPortDto>> QuerySerialPortsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ReadResultDto> ReadAsync(string routeId, string address, int length, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<WriteResultDto> WriteAsync(string routeId, string address, byte[] data, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task WatchRouteStatusAsync(string routeId, Func<RouteStatusDto, Task> onStatus,
            Func<Task>? onDisconnected = null, CancellationToken ct = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
