// -----------------------------------------------------------------------------
// 文件: VariableEditingTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住变量表的改动规则（IWebVariableEditor）与读写入口的护栏（IWebVariableService）。
//
// 为什么值得测:
//   这些规则此前写在变量页的 @code 里，页面之外没有任何东西在看着它们：
//     · 保存时的规范化——去空白、长度与扫描周期下限、模板行的备注与读写方向不许改；
//     · 套用模板必须先展开引用模板，漏了不报错、只是少几个变量；
//     · 只读 / 只写的检查只在页面挡了一次，而注释里写的是「入口还要各挡一次」。
//
// 配置库的路径钉死在 exe 旁的 config 目录（测试进程里就是 bin 目录），
// 与其他用到配置库的测试类共用，所以整类不并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.WebMaster.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class VariableEditingTests
{
    /// <summary>测试进程里的 config 目录。</summary>
    private static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "config");

    [TestInitialize]
    public void Before() => Clean();

    [TestCleanup]
    public void After() => Clean();

    /// <summary>删掉本类用到的配置文件。</summary>
    private static void Clean()
    {
        foreach (string name in new[] { "web-variables.json", "web-devices.json", "web-templates.json" })
        {
            string f = Path.Combine(ConfigDir, name);
            if (File.Exists(f)) File.Delete(f);
        }
    }

    // ========================================================================
    // 保存
    // ========================================================================

    [TestMethod]
    public void 必填项缺一_不保存()
    {
        Rig rig = new();

        VariableSaveResult r = rig.Editor.Save(Draft(name: "  ", address: "40001"));

        Assert.AreEqual(VariableSaveStatus.Invalid, r.Status);
        StringAssert.Contains(r.Error, "必填");
        Assert.IsEmpty(rig.Store.GetAll());
    }

    [TestMethod]
    public void 新增_规范化_去空白_长度与扫描周期有下限()
    {
        Rig rig = new();

        rig.Editor.Save(Draft(name: " 频率给定 ", route: " dev-a ", address: " 40001 ", length: 0, scan: 50, decimals: 1));

        WebVariable v = rig.Store.GetAll().Single();
        Assert.AreEqual("频率给定", v.Name);
        Assert.AreEqual("dev-a", v.RouteId, "末尾空格会让同一条路由被当成两条");
        Assert.AreEqual("40001", v.Address);
        Assert.AreEqual(1, v.Length, "长度 0 会被部分协议判为非法请求");
        Assert.AreEqual(WebVariableEditor.MinScanRateMs, v.ScanRateMs);
        Assert.AreEqual(1, v.Decimals);
    }

    [TestMethod]
    public void 不支持小数位的类型_小数位清零()
    {
        Rig rig = new();

        rig.Editor.Save(Draft(dataType: "Bool", decimals: 2));

        Assert.AreEqual(0, rig.Store.GetAll().Single().Decimals,
            "表单上那一项已隐藏，值却还在的话，存下去就是一个看不见却仍在生效的换算");
    }

    [TestMethod]
    public void 编辑模板行_备注与读写方向不改_其余照改()
    {
        Rig rig = new();
        rig.Store.Add(new WebVariable {
            Name = "启动", RouteId = "dev-a", Address = "", TemplateId = "tpl-1",
            Note = "模板里的备注", Access = VariableAccess.WriteOnly,
        });
        WebVariable row = rig.Store.GetAll().Single();

        rig.Editor.Save(Draft(editingId: row.Id, name: "启动", address: "00001",
            note: "页面上改的备注", access: VariableAccess.ReadWrite, unit: "次"));

        WebVariable after = rig.Store.GetAll().Single();
        Assert.AreEqual("模板里的备注", after.Note, "改了也会被下次同步模板覆盖，白改一次还找不到原因");
        Assert.AreEqual(VariableAccess.WriteOnly, after.Access);
        Assert.AreEqual("00001", after.Address, "地址不归模板管，要能填");
        Assert.AreEqual("次", after.Unit, "单位不归模板管");
    }

    [TestMethod]
    public void 编辑后_旧读值作废()
    {
        Rig rig = new();
        rig.Editor.Save(Draft());
        WebVariable v = rig.Store.GetAll().Single();
        rig.Store.ApplyRead(v.Id, "123", error: false);

        rig.Editor.Save(Draft(editingId: v.Id, address: "40002"));

        Assert.AreEqual("--", rig.Store.GetAll().Single().DisplayValue,
            "地址变了，留着旧值会让人以为那是刚读回来的");
    }

    [TestMethod]
    public void 编辑一条已被删掉的变量_报Gone_不复活它()
    {
        Rig rig = new();

        VariableSaveResult r = rig.Editor.Save(Draft(editingId: "no-such-id"));

        Assert.AreEqual(VariableSaveStatus.Gone, r.Status);
        Assert.IsEmpty(rig.Store.GetAll());
    }

    // ========================================================================
    // 删除
    // ========================================================================

    [TestMethod]
    public void 模板行不能单删()
    {
        Rig rig = new();
        rig.Store.Add(new WebVariable { Name = "启动", RouteId = "dev-a", TemplateId = "tpl-1" });

        VariableRemoveStatus s = rig.Editor.Remove(rig.Store.GetAll().Single().Id);

        Assert.AreEqual(VariableRemoveStatus.FromTemplate, s);
        Assert.HasCount(1, rig.Store.GetAll());
    }

    [TestMethod]
    public void 删一条不存在的_报Gone()
    {
        Assert.AreEqual(VariableRemoveStatus.Gone, new Rig().Editor.Remove("no-such-id"));
    }

    // ========================================================================
    // 路由候选
    // ========================================================================

    [TestMethod]
    public void 路由候选_三个来源合并_本地名字优先_孤儿变量补位()
    {
        IReadOnlyList<VariableRouteChoice> choices = WebVariableEditor.BuildRouteChoices(
            new[] { new RouteDto("dev-a", "modbus-tcp", "Tcp", "127.0.0.1", 502, "1", "", 0) },
            new[]
            {
                new WebDeviceRecord { RouteId = "DEV-A", Name = "一号线主控", ProtocolId = "本地写的协议" },
                new WebDeviceRecord { RouteId = "dev-b", Name = "", ProtocolId = "modbus-rtu" },
            },
            new[]
            {
                new WebVariable { RouteId = "dev-a" },
                new WebVariable { RouteId = "gone-1" },
            });

        VariableRouteChoice a = choices.Single(c => c.RouteId == "dev-a");
        Assert.AreEqual("一号线主控", a.Name, "本地名字覆盖宿主给的裸 RouteId（大小写不同也是同一条）");
        Assert.AreEqual("modbus-tcp", a.ProtocolId, "协议以宿主为准");

        VariableRouteChoice b = choices.Single(c => c.RouteId == "dev-b");
        Assert.AreEqual("dev-b", b.Name, "没起名字的回落到 RouteId，下拉框里不能出现空白项");

        VariableRouteChoice orphan = choices.Single(c => c.RouteId == "gone-1");
        Assert.IsTrue(orphan.Orphan, "设备删了、变量还在的路由要能在左栏看见");
        Assert.HasCount(3, choices);
    }

    // ========================================================================
    // 模板
    // ========================================================================

    [TestMethod]
    public void 套用模板_会带上它引用的模板里的功能()
    {
        Rig rig = new();
        WebDeviceTemplate common = new() { Name = "启停", Slots = { new WebDeviceTemplateSlot { Name = "启动", DataType = "Bool" } } };
        rig.Templates.Add(common);
        WebDeviceTemplate main = new()
        {
            Name = "变频器",
            Includes = { common.Id },
            Slots = { new WebDeviceTemplateSlot { Name = "频率给定", DataType = "UInt16" } },
        };
        rig.Templates.Add(main);

        TemplateSyncResult r = rig.Editor.SyncTemplate("dev-a", main.Id);

        Assert.IsTrue(r.Found);
        CollectionAssert.AreEquivalent(
            new[] { "启动", "频率给定" },
            rig.Store.GetAll().Select(v => v.Name).ToArray(),
            "只用模板自有的槽位会静默漏掉引用进来的功能");
        Assert.AreEqual(main.Id, rig.Editor.BoundTemplateOf("DEV-A"), "路由大小写不同也能认出绑的是哪个模板");
    }

    [TestMethod]
    public void 套用不存在的模板_什么都不做()
    {
        Rig rig = new();

        Assert.IsFalse(rig.Editor.SyncTemplate("dev-a", "no-such-template").Found);
        Assert.IsEmpty(rig.Store.GetAll());
    }

    // ========================================================================
    // 导入预检
    // ========================================================================

    [TestMethod]
    public void 导入预检_与真导入同一套解析()
    {
        Rig rig = new();
        const string json = "[{\"name\":\"a\",\"routeId\":\"dev-a\",\"address\":\"1\"},{\"name\":\"b\",\"routeId\":\"dev-a\",\"address\":\"2\"}]";

        VariableImportPreview p = rig.Editor.PreviewImport(json);
        VariableImportResult r = rig.Editor.Import(json, VariableImportMode.Append, null);

        Assert.AreEqual(string.Empty, p.Error);
        Assert.AreEqual(2, p.Count);
        Assert.AreEqual(p.Count, r.Imported, "预检说几条，真导入就进几条");
    }

    [TestMethod]
    public void 导入预检_读不懂或没有内容_说清楚且不改表()
    {
        Rig rig = new();

        StringAssert.Contains(rig.Editor.PreviewImport("{ 这不是 JSON").Error, "读不懂");
        StringAssert.Contains(rig.Editor.PreviewImport("[]").Error, "没有变量");
        Assert.IsEmpty(rig.Store.GetAll());
    }

    // ========================================================================
    // 读写入口的护栏
    // ========================================================================

    [TestMethod]
    public async Task 只读变量写入_入口拦下_不发IO()
    {
        Rig rig = new();
        WebVariable v = new() { Name = "输出频率", RouteId = "dev-a", Address = "30001", Access = VariableAccess.ReadOnly, WriteText = "5" };

        HostingOperationResult r = await rig.Io.WriteAsync(v);

        Assert.AreEqual("READ_ONLY", r.ErrorCode);
        Assert.AreEqual(0, rig.Client.Writes, "按钮禁用挡不住在方向被改之前就打开着的页面");
    }

    [TestMethod]
    public async Task 只写点位读取_入口拦下_不发IO_也不回填()
    {
        Rig rig = new();
        rig.Store.Add(new WebVariable { Name = "复位", RouteId = "dev-a", Address = "00002", DataType = "Bool", Access = VariableAccess.WriteOnly });
        WebVariable v = rig.Store.GetAll().Single();

        VariableReadOutcome r = await rig.Io.RefreshAsync(v);

        Assert.AreEqual("WRITE_ONLY", r.ErrorCode);
        Assert.AreEqual(0, rig.Client.Reads);
        Assert.AreEqual("--", rig.Store.GetAll().Single().DisplayValue, "填个标红的 WRITE_ONLY 会让人以为它坏了");
    }

    [TestMethod]
    public async Task 批量读取_跳过只写点位_其余回填()
    {
        Rig rig = new();
        rig.Store.Add(new WebVariable { Name = "频率", RouteId = "dev-a", Address = "40001", DataType = "UInt16", Length = 2 });
        rig.Store.Add(new WebVariable { Name = "复位", RouteId = "dev-a", Address = "00002", DataType = "Bool", Access = VariableAccess.WriteOnly });
        rig.Client.ReadData = new byte[] { 0x01, 0xF8 };   // 504

        (int ok, int total) = await rig.Io.RefreshManyAsync(rig.Store.GetAll());

        Assert.AreEqual((1, 1), (ok, total));
        Assert.AreEqual("504", rig.Store.GetAll().Single(v => v.Name == "频率").DisplayValue);
    }

    [TestMethod]
    public async Task 写入成功_留审计日志()
    {
        Rig rig = new();
        WebVariable v = new() { Name = "频率给定", RouteId = "dev-a", Address = "40001", DataType = "UInt16", Length = 2, WriteText = "50" };

        HostingOperationResult r = await rig.Io.WriteAsync(v);

        Assert.IsTrue(r.Success);
        Assert.IsTrue(rig.Log.Snapshot().Any(e => e.Message.Contains("写入 频率给定") && e.Message.Contains("= 50")),
            "改变现场设备状态的操作必须留痕");
    }

    // ========================================================================
    // 辅助
    // ========================================================================

    /// <summary>表单输入的缺省值：一条合法的 Int16 变量。</summary>
    private static VariableDraft Draft(
        string editingId = "", string name = "频率给定", string route = "dev-a", string address = "40001",
        string dataType = "Int16", int length = 2, int decimals = 0, int scan = 1000,
        VariableAccess access = VariableAccess.ReadWrite, string note = "", string unit = "") =>
        new(editingId, name, route, address, dataType, length, decimals, scan, access, note, unit);

    /// <summary>一套现建现用的变量服务：真实的配置库 + 脚本化的通讯客户端。</summary>
    private sealed class Rig
    {
        public AppLogStore Log { get; } = new();
        public IoClient Client { get; } = new();
        public WebVariableStore Store { get; }
        public WebDeviceStore Devices { get; }
        public WebTemplateStore Templates { get; }
        public WebVariableEditor Editor { get; }
        public WebVariableService Io { get; }

        public Rig()
        {
            Store = new WebVariableStore(Log);
            Devices = new WebDeviceStore(Log);
            Templates = new WebTemplateStore(Log);

            EngineSession session = new(
                Client, NullLogger<EngineSession>.Instance,
                new DeviceReconciler(Client, Devices, Log), Log,
                new ConfigurationBuilder().Build());

            Editor = new WebVariableEditor(Store, Devices, Templates, session, Log);
            Io = new WebVariableService(session, Devices, Store, Log);
        }
    }

    /// <summary>只实现读写的通讯替身，记下各发了几次。</summary>
    private sealed class IoClient : IHostingClient
    {
        public int Reads;
        public int Writes;

        /// <summary>读回的字节。</summary>
        public byte[] ReadData { get; set; } = new byte[] { 0x00, 0x00 };

        public Task<ReadResultDto> ReadAsync(string routeId, string address, int length, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(new ReadResultDto(true, string.Empty, string.Empty, ReadData));
        }

        public Task<WriteResultDto> WriteAsync(string routeId, string address, byte[] data, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Writes);
            return Task.FromResult(new WriteResultDto(true, string.Empty, string.Empty));
        }

        public Task<IReadOnlyList<RouteDto>> QueryRoutesAsync(string routeId = "", string protocolId = "",
            string transportKind = "", string address = "", CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RouteDto>>(Array.Empty<RouteDto>());

        public Task<HealthResultDto> HealthAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<DiagnosticsResultDto> GetDiagnosticsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<RegisterRouteResultDto> RegisterRouteAsync(string routeId, string protocolId, string transportKind,
            string address, int port, string station, string serialPort = "", int baudRate = 0,
            int minIoIntervalMs = 100, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<RemoveRouteResultDto> RemoveRouteAsync(string routeId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ProtocolDescriptorDto>> QueryProtocolsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<SerialPortDto>> QuerySerialPortsAsync(CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task WatchRouteStatusAsync(string routeId, Func<RouteStatusDto, Task> onStatus,
            Func<Task>? onDisconnected = null, CancellationToken ct = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
