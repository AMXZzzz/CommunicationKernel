#nullable disable

// -----------------------------------------------------------------------------
// 文件: VariableRulesTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住变量表的三条规则：
//   · 读取长度按类型定——此前只有模板同步会算，手动 / 批量 / 导入的 Float、Int32
//     一律是默认的 2 字节，读回来解不出，界面上显示成一串十六进制；
//   · 编辑只改表单管的字段——此前拿表单对象整条替换，改个单位就把开着的轮询关了、
//     模板带来的小数位清零、模板标记丢失；
//   · 落盘失败要记日志——此前 catch { } 整个吞掉，重启后改动凭空消失且无从查起。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class VariableRulesTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("var-rules");

    /// <summary>在指定文件上建一份变量表。</summary>
    private static LocalVariableStore Open(string file, IAppLogger log = null) =>
        // HostingClient 只在 WriteAsync 里用；gRPC 通道是惰性的，构造不会去连
        new LocalVariableStore(
            new CommunicationKernel.Hosting.Sdk.HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore(),
            file,
            log);

    /// <summary>新的临时文件路径。</summary>
    private static string NewFile() => Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");

    // ============================================================================
    // 读取长度
    // ============================================================================

    [TestMethod]
    public void 读取长度_定长类型按类型算_字符串用填的值()
    {
        Assert.AreEqual(1, LocalVariableStore.LengthFor(VariableDataType.Bool, 2));
        Assert.AreEqual(2, LocalVariableStore.LengthFor(VariableDataType.Int16, 8),
            "填了 8 的 Int16 会去读 8 个寄存器，读回来的是隔壁的数据");
        Assert.AreEqual(4, LocalVariableStore.LengthFor(VariableDataType.Float, 2));
        Assert.AreEqual(8, LocalVariableStore.LengthFor(VariableDataType.Double, 2));
        Assert.AreEqual(20, LocalVariableStore.LengthFor(VariableDataType.String, 20));
        Assert.AreEqual(16, LocalVariableStore.LengthFor(VariableDataType.String, 0), "没填给起始值");
        Assert.AreEqual(16, LocalVariableStore.LengthFor(VariableDataType.String, -3));
    }

    [TestMethod]
    public void 手动添加与改类型_长度随类型()
    {
        LocalVariableStore store = Open(NewFile());

        // 编辑面板 / 批量添加给出的对象不带长度，是模型默认的 2
        VariableItem v = new VariableItem { DeviceId = "plc1", Name = "温度", Address = "40001", DataType = VariableDataType.Float };
        store.Add(v);
        Assert.AreEqual(4, store.Variables.Single().Length, "此前 Float 只读 2 字节，界面上显示成十六进制");

        VariableItem edited = store.Variables.Single().EditedBy(
            new VariableItem { Name = "温度", Address = "40001", DataType = VariableDataType.Int16 });
        store.Update(edited);
        Assert.AreEqual(2, store.Variables.Single().Length);
    }

    [TestMethod]
    public async Task 载入老文件_长度按类型纠正_并记一笔()
    {
        string file = NewFile();
        LocalVariableStore first = Open(file);
        first.Add(new VariableItem { Id = "v1", DeviceId = "plc1", Name = "A", Address = "1", DataType = VariableDataType.Float });
        await first.FlushAsync();

        // 模拟早先写下的文件：Float 存的是 2
        string json = File.ReadAllText(file).Replace("\"Length\": 4", "\"Length\": 2");
        StringAssert.Contains(json, "\"Length\": 2");
        File.WriteAllText(file, json);

        MemoryAppLogger log = new MemoryAppLogger();
        LocalVariableStore reopened = Open(file, log);

        Assert.AreEqual(4, reopened.Variables.Single().Length);
        Assert.IsTrue(log.GetRecent().Any(e => e.Message.Contains("纠正 1 条")));
    }

    // ============================================================================
    // 编辑
    // ============================================================================

    [TestMethod]
    public void 编辑_只改表单字段_轮询周期模板标记原样保留()
    {
        VariableItem old = new VariableItem {
            Id = "v1", DeviceId = "plc1", TemplateId = "tpl",
            Name = "温度", Address = "40001", DataType = VariableDataType.Int16, Unit = "",
            Length = 2, Decimals = 1, IsPollingEnabled = true, ScanRateMs = 500,
            LastValue = "23.5",
        };

        // 编辑面板给出的对象只填了表单上有的几项（模板生成的变量，小数位一栏只读，带回的是原值）
        VariableItem form = new VariableItem {
            Id = "v1", Name = "炉温", Address = "40001", DataType = VariableDataType.Int16, Decimals = 1,
            Access = VariableAccess.ReadOnly, Unit = "℃", Category = "测量", Description = "说明",
        };

        VariableItem edited = old.EditedBy(form);

        Assert.AreEqual("炉温", edited.Name);
        Assert.AreEqual("℃", edited.Unit);
        Assert.AreEqual(VariableAccess.ReadOnly, edited.Access);
        Assert.IsTrue(edited.IsPollingEnabled, "此前改个单位，开着的轮询就被悄悄关了");
        Assert.AreEqual(500, edited.ScanRateMs);
        Assert.AreEqual(1, edited.Decimals);
        Assert.AreEqual("tpl", edited.TemplateId, "模板标记丢了，模板删掉这个功能时这行成了孤儿");
        Assert.AreEqual("plc1", edited.DeviceId);
        Assert.AreEqual("23.5", edited.LastValue, "地址、类型、小数位都没变，读值带过来");
        Assert.AreNotSame(old, edited);
        Assert.AreEqual("温度", old.Name, "原对象不动");
    }

    [TestMethod]
    public void 编辑_换成不支持小数的类型清零_换了地址不带旧读值()
    {
        VariableItem old = new VariableItem {
            Name = "A", Address = "1", DataType = VariableDataType.Int16, Decimals = 2, LastValue = "12",
        };

        VariableItem toBool = old.EditedBy(new VariableItem { Name = "A", Address = "1", DataType = VariableDataType.Bool, Decimals = 2 });
        Assert.AreEqual(0, toBool.Decimals, "那一格从界面上消失了，值却还在生效");
        Assert.AreEqual(string.Empty, toBool.LastValue ?? string.Empty, "按另一种类型解出来的旧值是错的数");

        VariableItem moved = old.EditedBy(new VariableItem { Name = "A", Address = "2", DataType = VariableDataType.Int16, Decimals = 2 });
        Assert.AreEqual(2, moved.Decimals);
        Assert.AreEqual(string.Empty, moved.LastValue ?? string.Empty, "旧值读的是另一个寄存器");

        VariableItem rescaled = old.EditedBy(new VariableItem { Name = "A", Address = "1", DataType = VariableDataType.Int16, Decimals = 1 });
        Assert.AreEqual(1, rescaled.Decimals, "小数位由表单决定");
        Assert.AreEqual(string.Empty, rescaled.LastValue ?? string.Empty, "旧值是按 2 位换算的，带过来就差十倍");

        VariableItem clamped = old.EditedBy(new VariableItem { Name = "A", Address = "1", DataType = VariableDataType.Int16, Decimals = 9 });
        Assert.AreEqual(VariableItem.MaxDecimals, clamped.Decimals);
    }

    [TestMethod]
    public void 变量页保存编辑_走原变量_轮询不被关掉()
    {
        LocalVariableStore store = Open(NewFile());
        store.Add(new VariableItem {
            Id = "v1", DeviceId = "plc1", Name = "A", Address = "1",
            DataType = VariableDataType.Int16, IsPollingEnabled = true, ScanRateMs = 300,
        });
        VariablePageViewModel vm = new VariablePageViewModel(store, new DeviceListModel(new NoDevices(), work => work()));

        vm.SaveVariable(new VariableItem { Id = "v1", Name = "A2", Address = "1", DataType = VariableDataType.Int16 }, isNew: false);

        VariableItem saved = store.Variables.Single();
        Assert.AreEqual("A2", saved.Name);
        Assert.IsTrue(saved.IsPollingEnabled);
        Assert.AreEqual(300, saved.ScanRateMs);
    }

    [TestMethod]
    public void 变量页保存编辑_变量已被删_报出来而不是静默()
    {
        LocalVariableStore store = Open(NewFile());
        VariablePageViewModel vm = new VariablePageViewModel(store, new DeviceListModel(new NoDevices(), work => work()));
        string said = null;
        vm.RequestShowInfo += (title, body) => said = body;
        

        vm.SaveVariable(new VariableItem { Id = "gone", DeviceId = "plc1", Name = "A", Address = "1" }, isNew: false);

        StringAssert.Contains(said, "已被删除");
        Assert.IsEmpty(store.Variables);
    }

    // ============================================================================
    // 落盘
    // ============================================================================

    [TestMethod]
    public async Task 落盘失败_记日志而不是静默吞掉()
    {
        // 目标路径是一个目录：写不进去
        string dir = Path.Combine(TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        MemoryAppLogger log = new MemoryAppLogger();
        LocalVariableStore store = Open(dir, log);
        store.Add(new VariableItem { DeviceId = "plc1", Name = "A", Address = "1" });
        await store.FlushAsync();

        Assert.IsTrue(log.GetRecent().Any(e => e.Level == "WARN" && e.Category == "Variable"),
            "磁盘满、没权限、文件被占用时，此前界面照常、日志无字，重启后改动凭空消失");
        Assert.HasCount(1, store.Variables, "内存里的变量表仍然有效");
    }

    [TestMethod]
    public async Task 同一行写入只发送一次_其他行草稿与后输入的值保留()
    {
        var store = new WriteRecorder();
        store.Add(new VariableItem { Id = "A", DataType = VariableDataType.Int16, Decimals = 1 });
        store.Add(new VariableItem { Id = "B", DataType = VariableDataType.Int16 });
        var vm = new VariablePageViewModel(store, new DeviceListModel(new NoDevices(), work => work()));
        var a = vm.WriteStateFor("A");
        var b = vm.WriteStateFor("B");
        a.Draft = "12.3";
        b.Draft = "78";

        Task first = vm.WriteVariableAsync("A", a.Draft);
        await vm.WriteVariableAsync("A", a.Draft);

        Assert.HasCount(1, store.Sent);
        Assert.AreEqual("12.3", store.Sent[0], "工程量原文交给存储层按小数位换算");
        Assert.AreEqual("pending", a.Kind);
        Assert.IsFalse(a.CanSubmit);
        a.Draft = "45.6";
        store.Result.SetResult(HostingOperationResult.Ok());
        await first;
        Assert.IsTrue(a.CanSubmit);
        Assert.AreEqual("ok", a.Kind);
        StringAssert.Contains(a.Message, "12.3");
        Assert.AreEqual("45.6", a.Draft);
        Assert.AreEqual("78", b.Draft);
        await vm.WriteVariableAsync("A", a.Draft);
        Assert.AreEqual("", a.Draft, "没有另填时成功清除本条草稿");
    }

    [TestMethod]
    [DataRow("TIMEOUT", "未收到回执", "unknown", "结果未知")]
    [DataRow("RPC_ERROR", "宿主无响应", "unknown", "结果未知")]
    [DataRow("TransportUnavailable", "端口断开", "unknown", "结果未知")]
    [DataRow("TransportIoError", "写入结果未知：端口断开", "unknown", "写入结果未知：端口断开")]
    [DataRow("RouteBusy", "当前端口已被自由协议占用", "error", "自由协议收发中")]
    [DataRow("RouteBusy", "其他请求占用", "error", "其他请求占用")]
    public async Task 变量写入区分结果未知和明确占用_保留草稿(string code, string reason, string kind, string expected)
    {
        var store = new WriteRecorder();
        store.Add(new VariableItem { Id = "A", DataType = VariableDataType.Int16 });
        store.Result.SetResult(HostingOperationResult.Fail(code, reason));
        var vm = new VariablePageViewModel(store, new DeviceListModel(new NoDevices(), work => work()));
        var state = vm.WriteStateFor("A");
        state.Draft = "7";
        await vm.WriteVariableAsync("A", state.Draft);

        Assert.AreEqual(kind, state.Kind);
        StringAssert.Contains(state.Message, expected);
        Assert.AreEqual("7", state.Draft);
        Assert.IsTrue(state.CanSubmit);
        Assert.HasCount(1, store.Sent);
    }

    [TestMethod]
    public async Task 只读变量_错误格式与模板删除不会触达设备或存储()
    {
        var store = new WriteRecorder();
        store.Add(new VariableItem { Id = "A", DataType = VariableDataType.Int16, TemplateId = "tpl" });
        store.Add(new VariableItem { Id = "B", Access = VariableAccess.ReadOnly });
        var vm = new VariablePageViewModel(store, new DeviceListModel(new NoDevices(), work => work()));

        await vm.WriteVariableAsync("B", "7");
        await vm.WriteVariableAsync("A", "bad integer");
        Assert.IsEmpty(store.Sent);
        Assert.AreEqual("error", vm.WriteStateFor("B").Kind);
        Assert.AreEqual("error", vm.WriteStateFor("A").Kind);
        Assert.IsFalse(vm.DeleteVariable("A"));
        Assert.HasCount(2, store.Variables);
    }

    private sealed class WriteRecorder : IVariableService
    {
        private readonly List<VariableItem> _items = new();
        internal readonly List<object> Sent = new();
        internal readonly TaskCompletionSource<HostingOperationResult> Result = new();
        public IReadOnlyList<VariableItem> Variables => _items;
        public event Action VariablesChanged { add { } remove { } }
        public void Add(VariableItem item) => _items.Add(item);
        public void Update(VariableItem item) => throw new NotSupportedException();
        public void Remove(string id) => _items.RemoveAll(v => v.Id == id);

        public Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct)
        {
            Sent.Add(value);
            return Result.Task;
        }
    }

    /// <summary>一台设备都没有的设备服务：变量页 VM 只需要它存在。</summary>
    private sealed class NoDevices : IDeviceService
    {
        public event Action<string> OperationFailed { add { } remove { } }
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged { add { } remove { } }
        public event Action<DeviceListItem> DeviceUpserted { add { } remove { } }
        public event Action<string> DeviceRemoved { add { } remove { } }
        public event Action<DeviceStatusUpdate> DeviceStatusChanged { add { } remove { } }

        public IReadOnlyList<DeviceListItem> Snapshot() => Array.Empty<DeviceListItem>();
        public void Load() { }
        public void Add(DeviceInfo info) { }
        public void Update(DeviceInfo info) { }
        public void Remove(string id) { }
        public Task ConnectAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public void Disconnect(string id) { }
    }
}
