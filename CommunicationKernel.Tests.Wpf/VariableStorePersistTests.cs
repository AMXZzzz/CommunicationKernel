#nullable disable

// -----------------------------------------------------------------------------
// 文件: VariableStorePersistTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住变量表落盘的先后顺序，以及「按设备删变量」。
//
// 为什么值得测:
//   变量表每改一次就在后台整表写一次盘。此前这些写盘互不等待、共用一个临时文件：
//   连着改几下，要么后一次撞上前一次的临时文件被占用（异常被吞），
//   要么先快照的后写完、把新文件盖回旧内容。界面上一切正常，
//   重启之后最后那几下改动凭空消失——现场会以为是自己没保存。
//
//   按设备删变量是删设备时的连带动作。删少了留下挂在不存在路由下的残留行，
//   删多了就是把别的设备上现场一条条填的地址抹掉。
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class VariableStorePersistTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("var-persist");

    /// <summary>在指定文件上建一份变量表。</summary>
    /// <param name="file">持久化文件。</param>
    /// <returns>变量表。</returns>
    private static LocalVariableStore Open(string file) =>
        // HostingClient 只在 WriteAsync 里用；gRPC 通道是惰性的，构造不会去连
        new LocalVariableStore(
            new CommunicationKernel.Hosting.Sdk.HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore(),
            file);

    /// <summary>造一条变量。</summary>
    /// <param name="name">变量名。</param>
    /// <param name="routeId">所属设备。</param>
    /// <returns>变量。</returns>
    private static VariableItem Var(string name, string routeId) => new VariableItem {
        Id = Guid.NewGuid().ToString("N"),
        Name = name,
        DeviceId = routeId,
        Address = "DT100",
        DataType = VariableDataType.Int16,
    };

    /// <summary>新的临时文件路径。</summary>
    /// <returns>路径。</returns>
    private static string NewFile() => Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");

    // ============================================================================
    // 落盘顺序
    // ============================================================================

    [TestMethod]
    public async Task 连续改动之后_盘上是最后的状态()
    {
        string file = NewFile();
        LocalVariableStore store = Open(file);

        // 一口气加 60 条再删掉其中 20 条：每一下都排一次整表落盘
        VariableItem[] items = Enumerable.Range(0, 60).Select(i => Var("V" + i, "dev1")).ToArray();
        foreach (VariableItem v in items) store.Add(v);
        foreach (VariableItem v in items.Take(20)) store.Remove(v.Id);

        await store.FlushAsync();

        // 重新从盘上读：必须正好是剩下的 40 条
        LocalVariableStore reopened = Open(file);
        Assert.HasCount(40, reopened.Variables);
        CollectionAssert.AreEquivalent(
            items.Skip(20).Select(v => v.Id).ToArray(),
            reopened.Variables.Select(v => v.Id).ToArray());
    }

    [TestMethod]
    public async Task 没有改动时_FlushAsync立即完成()
    {
        LocalVariableStore store = Open(NewFile());

        Task flush = store.FlushAsync();

        Assert.AreSame(flush, await Task.WhenAny(flush, Task.Delay(1000)));
    }

    [TestMethod]
    public async Task 读不出来的变量表先挪去存档_之后的改动不会盖掉它()
    {
        string file = NewFile();
        const string broken = "[ { \"Id\": \"a\", \"Name\": \"半截";
        File.WriteAllText(file, broken);

        LocalVariableStore store = Open(file);
        Assert.IsEmpty(store.Variables);

        // 人看到变量全没了，随手加一条——这一下会落盘
        store.Add(Var("新加的", "dev1"));
        await store.FlushAsync();

        string[] kept = Directory.GetFiles(Path.GetDirectoryName(file), Path.GetFileName(file) + ".bad-*");
        Assert.HasCount(1, kept);
        Assert.AreEqual(broken, File.ReadAllText(kept[0]));
    }

    // ============================================================================
    // 按设备删变量
    // ============================================================================

    [TestMethod]
    public async Task 按设备删变量_只删那一台的_不分大小写()
    {
        string file = NewFile();
        LocalVariableStore store = Open(file);
        store.Add(Var("A", "dev1"));
        store.Add(Var("B", "DEV1"));
        store.Add(Var("C", "dev2"));

        int removed = store.RemoveByRoute("dev1");

        Assert.AreEqual(2, removed);
        Assert.HasCount(1, store.Variables);
        Assert.AreEqual("dev2", store.Variables[0].DeviceId);

        await store.FlushAsync();
        Assert.HasCount(1, Open(file).Variables, "删除要落盘，重启后不能复活");
    }

    [TestMethod]
    public void 按设备删变量_只通知一次()
    {
        LocalVariableStore store = Open(NewFile());
        for (int i = 0; i < 5; i++) store.Add(Var("V" + i, "dev1"));

        int notified = 0;
        store.VariablesChanged += () => notified++;

        store.RemoveByRoute("dev1");

        Assert.AreEqual(1, notified, "逐条通知会让轮询服务重建五轮任务");
    }

    [TestMethod]
    public void 按设备删变量_没有匹配时不通知也不落盘()
    {
        LocalVariableStore store = Open(NewFile());
        store.Add(Var("A", "dev1"));

        int notified = 0;
        store.VariablesChanged += () => notified++;

        Assert.AreEqual(0, store.RemoveByRoute("dev9"));
        Assert.AreEqual(0, store.RemoveByRoute(""));
        Assert.AreEqual(0, notified);
    }

    [TestMethod]
    public void 接口默认实现_计数与逐条删除()
    {
        // 走接口的默认实现（假件里没有自己的 RemoveByRoute）
        IVariableService vars = new ListOnlyVars();
        vars.Add(Var("A", "dev1"));
        vars.Add(Var("B", "Dev1"));
        vars.Add(Var("C", "dev2"));

        Assert.AreEqual(2, vars.CountByRoute("dev1"));
        Assert.AreEqual(2, vars.RemoveByRoute("dev1"));
        Assert.AreEqual(0, vars.CountByRoute("dev1"));
        Assert.AreEqual(1, vars.CountByRoute("dev2"));
    }

    /// <summary>只实现接口必需成员的变量表，用来走默认实现。</summary>
    private sealed class ListOnlyVars : IVariableService
    {
        private readonly System.Collections.Generic.List<VariableItem> _items = new();

        public event Action VariablesChanged { add { } remove { } }

        public System.Collections.Generic.IReadOnlyList<VariableItem> Variables => _items.ToArray();

        public void Add(VariableItem item) => _items.Add(item);

        public void Update(VariableItem item) { }

        public void Remove(string id) => _items.RemoveAll(v => v.Id == id);

        public Task<CommunicationKernel.Hosting.Sdk.HostingOperationResult> WriteAsync(
            string id, object value, System.Threading.CancellationToken ct) => throw new NotSupportedException();
    }
}
