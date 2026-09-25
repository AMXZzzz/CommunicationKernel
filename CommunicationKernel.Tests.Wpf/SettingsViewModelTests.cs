#nullable disable

// -----------------------------------------------------------------------------
// 文件: SettingsViewModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住宿主地址的校验与保存，以及设置页对「引擎从哪来」的说法。
//
// 为什么值得测:
//   地址是整个程序唯一一个「写错了就打不开」的配置：gRPC 客户端在启动时建，
//   地址不合法它的构造函数直接抛，程序起不来，用来改地址的设置页也就打不开。
//   所以两道闸都要钉住——保存时写不进坏地址，读取时跳过坏地址。
//
//   其余几条是说法：本机地址会自带引擎、远端只连接、保存了但没重启——
//   说错的后果是人照着错的说法去排查（比如以为保存即生效，去查网线）。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class SettingsViewModelTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("settings");

    // ============================================================================
    // 假件
    // ============================================================================

    /// <summary>只回答健康检查的假客户端；其余调用一律不该发生。</summary>
    private sealed class HealthOnlyClient : IHostingClient
    {
        public HealthResultDto Health { get; set; } = new HealthResultDto(false, string.Empty, 0);

        public Task<HealthResultDto> HealthAsync(CancellationToken ct = default) => Task.FromResult(Health);

        /// <summary>装配中的路由数，诊断快照里带出去。</summary>
        public int Pending { get; set; }

        public Task<DiagnosticsResultDto> GetDiagnosticsAsync(CancellationToken ct = default) =>
            Task.FromResult(Health.Ok
                ? new DiagnosticsResultDto(true, Health.HostVersion, Health.RouteCount, Pending)
                : DiagnosticsResultDto.Offline());

        public Task<RegisterRouteResultDto> RegisterRouteAsync(string routeId, string protocolId, string transportKind,
            string address, int port, string station, string serialPort = "", int baudRate = 0,
            int minIoIntervalMs = 100, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<RemoveRouteResultDto> RemoveRouteAsync(string routeId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<RouteDto>> QueryRoutesAsync(string routeId = "", string protocolId = "",
            string transportKind = "", string address = "", CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ProtocolDescriptorDto>> QueryProtocolsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<SerialPortDto>> QuerySerialPortsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ReadResultDto> ReadAsync(string routeId, string address, int length, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<WriteResultDto> WriteAsync(string routeId, string address, byte[] data, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task WatchRouteStatusAsync(string routeId, Func<RouteStatusDto, Task> onStatus,
            Func<Task> onDisconnected = null, CancellationToken ct = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>一套现建现用的设置页：临时 settings.json + 假探测 + 就地派发。</summary>
    private sealed class Rig : IDisposable
    {
        public string File { get; }
        public HealthOnlyClient Client { get; } = new HealthOnlyClient();
        public HostingSessionService Session { get; }
        public EngineStatus Engine { get; } = new EngineStatus();
        public List<string> Probed { get; } = new List<string>();
        public (bool Ok, string Version, int Routes) ProbeAnswer { get; set; } = (true, "1.0.0-test", 3);
        public SettingsViewModel Vm { get; }

        public Rig(EngineMode mode = EngineMode.Embedded, string address = "http://localhost:5000", string savedJson = null)
        {
            File = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
            if (savedJson != null) System.IO.File.WriteAllText(File, savedJson);

            Session = new HostingSessionService(Client);
            Engine.Set(mode, "测试说明", new[] { "modbus", "s7" }, address);

            Vm = new SettingsViewModel(Session, Engine, File,
                (addr, ct) => { Probed.Add(addr); return Task.FromResult(ProbeAnswer); },
                work => work());
        }

        public void Dispose()
        {
            Session.Dispose();
            try { System.IO.File.Delete(File); } catch { }
        }
    }

    // ============================================================================
    // 地址规范化
    // ============================================================================

    [TestMethod]
    [DataRow("http://localhost:5000", "http://localhost:5000")]
    [DataRow("  http://localhost:5000/  ", "http://localhost:5000")]
    [DataRow("192.168.1.10:5000", "http://192.168.1.10:5000")]
    [DataRow("localhost:5000", "http://localhost:5000")]
    [DataRow("https://plc-gw:7001", "https://plc-gw:7001")]
    [DataRow("http://[::1]:5000", "http://[::1]:5000")]
    public void 合法地址被规范成_协议_主机_端口(string input, string expected)
    {
        Assert.IsTrue(WpfAppSettings.TryNormalize(input, out string normalized, out string error), error);
        Assert.AreEqual(expected, normalized);
    }

    [TestMethod]
    [DataRow("", "不能为空")]
    [DataRow("   ", "不能为空")]
    [DataRow("http://192.168.1.10", "端口")]
    [DataRow("192.168.1.10", "端口")]
    [DataRow("ftp://h:21", "只支持")]
    [DataRow("http://h:5000/api", "路径")]
    [DataRow("http://h:5000?x=1", "路径")]
    [DataRow("http://:5000", "看不懂")]
    public void 坏地址被拒_并说出错在哪(string input, string fragment)
    {
        Assert.IsFalse(WpfAppSettings.TryNormalize(input, out string normalized, out string error));
        Assert.AreEqual(string.Empty, normalized);
        Assert.Contains(fragment, error);
    }

    [TestMethod]
    [DataRow("http://localhost:5000", true, 5000)]
    [DataRow("http://127.0.0.1:6001", true, 6001)]
    [DataRow("http://[::1]:5000", true, 5000)]
    [DataRow("http://192.168.1.10:5000", false, 0)]
    [DataRow("not a url", false, 0)]
    public void 回环判断(string address, bool loopback, int port)
    {
        Assert.AreEqual(loopback, WpfAppSettings.TryGetLoopbackPort(address, out int p));
        Assert.AreEqual(port, p);
    }

    [TestMethod]
    public void 读取时跳过文件里的坏地址_回落到下一层()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, "{ \"HostAddress\": \"192.168.1.10\" }");

        // 文件里的原文照读得出来……
        Assert.AreEqual("192.168.1.10", WpfAppSettings.TryReadSavedHostAddress(file));
        // ……但它过不了校验，不能拿去建客户端
        Assert.IsFalse(WpfAppSettings.TryNormalize(WpfAppSettings.TryReadSavedHostAddress(file), out _, out _));
    }

    // ============================================================================
    // 保存
    // ============================================================================

    [TestMethod]
    public void 坏地址不落盘()
    {
        using Rig rig = new Rig();
        rig.Vm.HostAddress = "http://192.168.1.10";

        rig.Vm.Save();

        Assert.IsFalse(File.Exists(rig.File), "坏地址写进去，下次启动就打不开了");
        Assert.AreEqual("err", rig.Vm.SaveLevel);
        Assert.Contains("端口", rig.Vm.SaveText);
    }

    [TestMethod]
    public void 保存写入规范化地址_并提示重启后改连()
    {
        using Rig rig = new Rig();
        rig.Vm.HostAddress = "192.168.1.10:5000";

        rig.Vm.Save();

        Assert.AreEqual("http://192.168.1.10:5000", WpfAppSettings.TryReadSavedHostAddress(rig.File));
        Assert.AreEqual("http://192.168.1.10:5000", rig.Vm.HostAddress, "输入框显示规范化后的写法");
        Assert.IsTrue(rig.Vm.PendingRestart);
        Assert.Contains("重启", rig.Vm.SaveText);
        Assert.Contains("192.168.1.10:5000", rig.Vm.PendingText);
        Assert.AreEqual("待重启", rig.Vm.Sections[1].Pill);
    }

    [TestMethod]
    public void 保存成当前在用的地址_不提示重启()
    {
        using Rig rig = new Rig(address: "http://localhost:5000");
        rig.Vm.HostAddress = "localhost:5000";

        rig.Vm.Save();

        Assert.IsFalse(rig.Vm.PendingRestart);
        Assert.Contains("无需重启", rig.Vm.SaveText);
        Assert.AreEqual(":5000", rig.Vm.Sections[1].Pill);
    }

    [TestMethod]
    public void 连远端时地址胶囊写远端()
    {
        using Rig rig = new Rig(EngineMode.Remote, "http://192.168.1.10:5000");

        Assert.AreEqual("远端", rig.Vm.Sections[1].Pill);
    }

    [TestMethod]
    public void 启动后文件里已是新地址_一进页面就显示待重启()
    {
        // 上次保存了新地址但还没重启：这次在用的仍是旧的
        using Rig rig = new Rig(address: "http://localhost:5000",
            savedJson: "{ \"HostAddress\": \"http://192.168.1.10:5000\" }");

        Assert.AreEqual("http://192.168.1.10:5000", rig.Vm.HostAddress);
        Assert.IsTrue(rig.Vm.PendingRestart);
    }

    // ============================================================================
    // 地址说明
    // ============================================================================

    [TestMethod]
    public void 本机地址说明会自带引擎_远端地址说明只连接()
    {
        using Rig rig = new Rig();

        rig.Vm.HostAddress = "http://127.0.0.1:6001";
        Assert.IsTrue(rig.Vm.AddressValid);
        Assert.Contains("6001", rig.Vm.AddressHint);
        Assert.Contains("自己带起引擎", rig.Vm.AddressHint);

        rig.Vm.HostAddress = "http://192.168.1.10:5000";
        Assert.Contains("只连接", rig.Vm.AddressHint);

        rig.Vm.HostAddress = "http://192.168.1.10";
        Assert.IsFalse(rig.Vm.AddressValid);
        Assert.Contains("端口", rig.Vm.AddressHint);
    }

    // ============================================================================
    // 测试连接
    // ============================================================================

    [TestMethod]
    public async Task 测试连接探的是输入框里的新地址_不是在用的旧地址()
    {
        using Rig rig = new Rig(address: "http://localhost:5000");
        rig.Vm.HostAddress = "192.168.1.10:5000";

        await rig.Vm.TestAsync();

        CollectionAssert.AreEqual(new[] { "http://192.168.1.10:5000" }, rig.Probed);
        Assert.AreEqual("ok", rig.Vm.TestLevel);
        Assert.Contains("1.0.0-test", rig.Vm.TestText);
    }

    [TestMethod]
    public async Task 坏地址不去探_直接说错在哪()
    {
        using Rig rig = new Rig();
        rig.Vm.HostAddress = "ftp://h:21";

        await rig.Vm.TestAsync();

        Assert.IsEmpty(rig.Probed);
        Assert.AreEqual("err", rig.Vm.TestLevel);
    }

    [TestMethod]
    public async Task 改了本机端口还没重启时连不上_说明要重启而不是说地址错()
    {
        using Rig rig = new Rig(address: "http://localhost:5000");
        rig.ProbeAnswer = (false, string.Empty, 0);
        rig.Vm.HostAddress = "http://localhost:6001";
        rig.Vm.Save();

        await rig.Vm.TestAsync();

        Assert.AreEqual("err", rig.Vm.TestLevel);
        Assert.Contains("重启", rig.Vm.TestText);
    }

    [TestMethod]
    public async Task 探测抛异常时_显示原因且按钮恢复可点()
    {
        using Rig rig = new Rig();
        SettingsViewModel vm = new SettingsViewModel(rig.Session, rig.Engine, rig.File,
            (addr, ct) => throw new InvalidOperationException("TLS 握手失败"),
            work => work());

        await vm.TestAsync();

        Assert.AreEqual("err", vm.TestLevel);
        Assert.Contains("TLS 握手失败", vm.TestText);
        Assert.IsFalse(vm.IsTesting);
        Assert.IsTrue(vm.TestCommand.CanExecute(null));
    }

    [TestMethod]
    public void 改输入框会清掉上一次的测试结果()
    {
        using Rig rig = new Rig();
        rig.Vm.TestAsync().GetAwaiter().GetResult();
        Assert.AreNotEqual(string.Empty, rig.Vm.TestText);

        rig.Vm.HostAddress = "http://localhost:6001";

        Assert.AreEqual(string.Empty, rig.Vm.TestText, "旧结果对应的是旧地址，留着会误导");
    }

    // ============================================================================
    // 引擎节
    // ============================================================================

    [TestMethod]
    [DataRow(EngineMode.Embedded, "本进程内嵌")]
    [DataRow(EngineMode.Remote, "远端引擎")]
    [DataRow(EngineMode.Shared, "共用本机引擎")]
    [DataRow(EngineMode.Failed, "启动失败")]
    public void 引擎来源的说法(EngineMode mode, string text)
    {
        using Rig rig = new Rig(mode);

        Assert.AreEqual(text, rig.Vm.ModeText);
        Assert.AreEqual(mode == EngineMode.Failed, rig.Vm.ModeIsProblem);
    }

    [TestMethod]
    public void 只有自起引擎时才列协议_否则不写零()
    {
        using Rig embedded = new Rig(EngineMode.Embedded);
        Assert.Contains("modbus", embedded.Vm.ProtocolsText);

        using Rig remote = new Rig(EngineMode.Remote);
        Assert.DoesNotContain("0", remote.Vm.ProtocolsText, "写 0 会让人以为插件没装上");
        Assert.Contains("对端", remote.Vm.ProtocolsText);
    }

    [TestMethod]
    public async Task 会话上线后_引擎节与左栏胶囊跟着变()
    {
        using Rig rig = new Rig();
        Assert.AreEqual("未连接", rig.Vm.Sections[0].Pill);
        Assert.AreEqual("warn", rig.Vm.Sections[0].PillKind);

        TaskCompletionSource<bool> changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Changed += () => changed.TrySetResult(true);
        rig.Client.Health = new HealthResultDto(true, "1.0.0-grpc-v3", 4);
        rig.Session.Start();

        Task done = await Task.WhenAny(changed.Task, Task.Delay(5000));
        Assert.AreSame(changed.Task, done, "5 秒内没等到会话上线");

        Assert.IsTrue(rig.Vm.Online);
        Assert.AreEqual("在线", rig.Vm.Sections[0].Pill);
        Assert.AreEqual("on", rig.Vm.Sections[0].PillKind);
        Assert.AreEqual(4, rig.Vm.RouteCount);
        Assert.AreEqual("Engine 1.0.0-grpc-v3", rig.Vm.EngineBadge);
    }

    /// <summary>
    /// 装配中的路由数来自诊断 RPC——服务端早有这个接口，此前客户端从没调过。
    /// 有卡住的建连时，设置页的路由数下面要写出来；没有时不占地方。
    /// </summary>
    [TestMethod]
    public async Task 有装配中的路由时_路由数下面写出来()
    {
        using Rig rig = new Rig();
        Assert.IsFalse(rig.Vm.HasPendingRoutes, "离线时不该有");
        Assert.AreEqual("", rig.Vm.PendingRouteText);

        TaskCompletionSource<bool> changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Changed += () => changed.TrySetResult(true);
        rig.Client.Health = new HealthResultDto(true, "1.0.0-grpc-v3", 4);
        rig.Client.Pending = 2;
        rig.Session.Start();

        Task done = await Task.WhenAny(changed.Task, Task.Delay(5000));
        Assert.AreSame(changed.Task, done, "5 秒内没等到会话上线");

        Assert.AreEqual(2, rig.Session.PendingRouteCount);
        Assert.IsTrue(rig.Vm.HasPendingRoutes);
        Assert.AreEqual("另有 2 条装配中", rig.Vm.PendingRouteText);
    }

    [TestMethod]
    public void 左栏切节时只显示那一节()
    {
        using Rig rig = new Rig();
        Assert.IsTrue(rig.Vm.ShowEngine);

        rig.Vm.Selected = rig.Vm.Sections[2];

        Assert.IsFalse(rig.Vm.ShowEngine);
        Assert.IsFalse(rig.Vm.ShowAddress);
        Assert.IsTrue(rig.Vm.ShowAbout);
    }
}
