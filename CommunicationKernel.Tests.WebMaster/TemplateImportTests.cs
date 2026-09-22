// -----------------------------------------------------------------------------
// 文件: TemplateImportTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住 Web 端导入模板文件时，读写方向不被换错。
//
// 为什么值得测:
//   读写方向的枚举编号两端不同：本端 ReadWrite=0 / ReadOnly=1 / WriteOnly=2，
//   WPF ReadOnly=0 / WriteOnly=1 / ReadWrite=2。WPF 早先的导出把它写成数字，
//   按本端编号直接读的话，WPF 的「只读」（0）成了「读写」——测量值被当成可写，
//   不报任何错。数据类型也是数字（WPF 的枚举顺序），此前本端干脆读不进来。
//
// 导入会落盘到测试 bin 目录下的 config，与 ConfigQuarantineTests 同一批文件，
// 所以同样整类不并行（DoNotParallelize 的用例在非并行阶段串行执行，彼此不冲突）。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class TemplateImportTests
{
    /// <summary>测试进程里的 config 目录。</summary>
    private static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "config");

    /// <summary>用例前后清掉本类会写的文件。</summary>
    [TestInitialize]
    public void Before() => Clean();

    /// <summary>用例结束后清干净。</summary>
    [TestCleanup]
    public void After() => Clean();

    /// <summary>删掉 config 下的模板文件与其存档。</summary>
    private static void Clean()
    {
        if (!Directory.Exists(ConfigDir)) return;
        foreach (string f in Directory.GetFiles(ConfigDir, "web-templates*"))
            File.Delete(f);
    }

    /// <summary>导入后按名取槽位。</summary>
    private static WebDeviceTemplateSlot Slot(WebTemplateStore store, string name) =>
        store.GetAll().SelectMany(t => t.Slots).First(s => s.Name == name);

    [TestMethod]
    public void 导入WPF旧导出_类型与读写方向按WPF的编号换算()
    {
        WebTemplateStore store = new(new AppLogStore());

        // WPF 早先的写法：两者都是数字，按 WPF 的枚举编号
        const string wpf = """
            { "Schema": "ck.device-template.v1", "Templates": [
              { "Id": "p1", "Name": "变频器", "Includes": [], "Slots": [
                { "Name": "状态",   "DataType": 1, "Access": 0 },
                { "Name": "设定",   "DataType": 3, "Access": 1 },
                { "Name": "启动",   "DataType": 0, "Access": 2 },
                { "Name": "温度",   "DataType": 7, "Access": 0, "Decimals": 1 },
                { "Name": "累计",   "DataType": 8, "Access": 0 } ] } ] }
            """;

        Assert.AreEqual(1, store.ImportJson(wpf, replace: true));

        Assert.AreEqual("Int16", Slot(store, "状态").DataType);
        Assert.AreEqual(VariableAccess.ReadOnly, Slot(store, "状态").Access, "WPF 的 0 是只读，不能读成本端的 0（读写）");
        Assert.AreEqual(VariableAccess.WriteOnly, Slot(store, "设定").Access);
        Assert.AreEqual(VariableAccess.ReadWrite, Slot(store, "启动").Access);
        Assert.AreEqual("Bool", Slot(store, "启动").DataType);
        Assert.AreEqual("Float", Slot(store, "温度").DataType);
        Assert.AreEqual(1, Slot(store, "温度").Decimals);
        Assert.AreEqual("Double", Slot(store, "累计").DataType);
    }

    [TestMethod]
    public void 本端导出_读写方向写成名字_再导入原样回来()
    {
        WebTemplateStore a = new(new AppLogStore());
        a.ImportJson("""
            [ { "Id": "w1", "Name": "温控", "Slots": [
                { "Name": "温度", "DataType": "Float", "Access": "ReadOnly" },
                { "Name": "设定", "DataType": "Int32", "Access": "WriteOnly" } ] } ]
            """, replace: true);

        string exported = a.ExportJson();
        StringAssert.Contains(exported, "\"ReadOnly\"");

        Clean();
        WebTemplateStore b = new(new AppLogStore());
        Assert.AreEqual(1, b.ImportJson(exported, replace: true));
        Assert.AreEqual(VariableAccess.ReadOnly, Slot(b, "温度").Access);
        Assert.AreEqual(VariableAccess.WriteOnly, Slot(b, "设定").Access);
    }

    [TestMethod]
    public void 本端旧导出_数据类型是名字_读写方向数字仍按本端编号()
    {
        WebTemplateStore store = new(new AppLogStore());

        store.ImportJson("""
            { "Schema": "ck.device-template.v1", "Templates": [
              { "Id": "w1", "Name": "旧", "Slots": [ { "Name": "测量", "DataType": "Int16", "Access": 1 } ] } ] }
            """, replace: true);

        Assert.AreEqual(VariableAccess.ReadOnly, Slot(store, "测量").Access);
    }

    [TestMethod]
    public void 空的模板包可以导入_不报错()
    {
        WebTemplateStore store = new(new AppLogStore());

        int n = store.ImportJson("{ \"Schema\": \"ck.device-template.v1\", \"Templates\": [] }", replace: false);

        Assert.AreEqual(0, n);
    }

    [TestMethod]
    public void 槽位的每个字段都能存进去再原样读出来()
    {
        // 按反射逐个可读写属性造一个非默认值：以后给槽位加字段却忘了加进
        // CloneSlot，这里会当场失败，而不是等现场发现「改了保存、一刷新又没了」
        WebDeviceTemplateSlot slot = new() { Name = "温度" };
        var props = typeof(WebDeviceTemplateSlot).GetProperties()
            .Where(p => p.CanRead && p.CanWrite && p.Name != nameof(WebDeviceTemplateSlot.Name))
            .ToList();

        foreach (var p in props)
        {
            object value = p.PropertyType == typeof(string) ? "x-" + p.Name
                : p.PropertyType == typeof(int) ? 3
                : p.PropertyType == typeof(bool) ? true
                : p.PropertyType.IsEnum ? Enum.GetValues(p.PropertyType).Cast<object>().Last()
                : throw new AssertFailedException("没覆盖到的属性类型：" + p.PropertyType + "，请补上");
            p.SetValue(slot, value);
        }

        WebTemplateStore store = new(new AppLogStore());
        store.Add(new WebDeviceTemplate { Id = "t1", Name = "模板", Slots = { slot } });

        WebDeviceTemplateSlot back = store.Get("t1")!.Slots.Single();
        foreach (var p in props)
            Assert.AreEqual(p.GetValue(slot), p.GetValue(back), "字段 " + p.Name + " 没有存进去");

        // 同步到变量表走的是展开结果，同一条通道
        WebDeviceTemplateSlot resolved = store.ResolveSlots("t1").Single();
        Assert.AreEqual(slot.Decimals, resolved.Decimals);
    }

    [TestMethod]
    public void WPF旧导出里认不出的编号_明确报错()
    {
        WebTemplateStore store = new(new AppLogStore());

        InvalidDataException ex = Assert.ThrowsExactly<InvalidDataException>(() => store.ImportJson("""
            [ { "Id": "p1", "Name": "x", "Slots": [ { "Name": "怪", "DataType": 42, "Access": 0 } ] } ]
            """, replace: true));

        StringAssert.Contains(ex.Message, "怪");
        Assert.IsEmpty(store.GetAll());
    }
}
