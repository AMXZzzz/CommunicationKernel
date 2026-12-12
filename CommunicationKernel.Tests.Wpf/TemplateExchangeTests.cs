#nullable disable

// -----------------------------------------------------------------------------
// 文件: TemplateExchangeTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住模板文件在两端之间交换时，读写方向不被换错；以及读不出来的模板文件不被覆盖。
//
// 为什么值得测:
//   读写方向在两端的编号不一样：Web 是 ReadWrite=0 / ReadOnly=1 / WriteOnly=2，
//   本端是 ReadOnly=0 / WriteOnly=1 / ReadWrite=2。按数字交换的话，
//   Web 的「只读」到这边成了「只写」——测量值变成只能写、读不回来，
//   而导入时不报任何错，要到现场看见值一直是空的才会去查。
//
//   模板文件读坏后以空库继续，下一次保存会把原文件整个盖掉；
//   一个模板是一条条功能敲出来的，盖掉就没了。
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class TemplateExchangeTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("template-exchange");

    /// <summary>一个新的空模板库。</summary>
    /// <returns>库与它的文件。</returns>
    private static (TemplateStore Store, string File) NewStore()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        return (new TemplateStore(null, file), file);
    }

    /// <summary>导入后按名取槽位。</summary>
    private static TemplateSlot Slot(TemplateStore store, string name) =>
        store.GetAll().SelectMany(t => t.Slots).First(s => s.Name == name);

    // ============================================================================
    // 跨端导入
    // ============================================================================

    [TestMethod]
    public void 导入Web旧导出_读写方向按Web的编号换算()
    {
        (TemplateStore store, _) = NewStore();

        // Web 的写法：数据类型是名字，读写方向是数字（Web 编号）
        const string web = """
            { "Schema": "ck.device-template.v1", "Templates": [
              { "Id": "w1", "Name": "变频器", "Includes": [], "Slots": [
                { "Name": "启动",     "DataType": "Bool",  "Access": 0 },
                { "Name": "实际温度", "DataType": "Float", "Access": 1 },
                { "Name": "设定值",   "DataType": "Int32", "Access": 2 } ] } ] }
            """;

        int n = store.ImportJson(web, replace: true, out string error);

        Assert.AreEqual(1, n, error);
        Assert.AreEqual(VariableAccess.ReadWrite, Slot(store, "启动").Access);
        Assert.AreEqual(VariableAccess.ReadOnly, Slot(store, "实际温度").Access, "Web 的 1 是只读，不能读成本端的 1（只写）");
        Assert.AreEqual(VariableAccess.WriteOnly, Slot(store, "设定值").Access);
        Assert.AreEqual(VariableDataType.Float, Slot(store, "实际温度").DataType);
    }

    [TestMethod]
    public void 导入本端旧导出_数字仍按本端编号()
    {
        (TemplateStore store, _) = NewStore();

        // 本端早先的写法：两者都是数字
        const string old = """
            { "Schema": "ck.device-template.v1", "Templates": [
              { "Id": "p1", "Name": "启停", "Slots": [
                { "Name": "状态", "DataType": 1, "Access": 0 },
                { "Name": "启动", "DataType": 0, "Access": 2 } ] } ] }
            """;

        Assert.AreEqual(1, store.ImportJson(old, replace: true, out string error), error);
        Assert.AreEqual(VariableAccess.ReadOnly, Slot(store, "状态").Access);
        Assert.AreEqual(VariableAccess.ReadWrite, Slot(store, "启动").Access);
        Assert.AreEqual(VariableDataType.Int16, Slot(store, "状态").DataType);
    }

    [TestMethod]
    public void 导入写名字的文件_大小写不敏感()
    {
        (TemplateStore store, _) = NewStore();

        const string named = """
            [ { "id": "x", "name": "手写", "slots": [
                { "name": "温度", "dataType": "float", "access": "readOnly" } ] } ]
            """;

        // 裸数组没有格式标识，正常流程会拒绝；这里只验证预处理不误伤名字写法
        Assert.IsTrue(TemplateStore.PrepareImport(named, out string prepared, out string error), error);
        StringAssert.Contains(prepared, "readOnly");
    }

    [TestMethod]
    public void 本端没有的数据类型_整份拒绝并点名槽位()
    {
        (TemplateStore store, _) = NewStore();

        // 这里原先用的是 Hex——那时桌面版确实没有这一项。
        // 后来补齐了 Hex 与 StringFp，两端类型集合已经一致，
        // 所以改用一个两端都不存在的名字，锁的仍是「整份拒绝并点名槽位」这条行为。
        const string web = """
            { "Schema": "ck.device-template.v1", "Templates": [
              { "Id": "w1", "Name": "扫码枪", "Slots": [
                { "Name": "条码",   "DataType": "Decimal", "Access": 1 },
                { "Name": "就绪",   "DataType": "Bool",    "Access": 1 } ] } ] }
            """;

        Assert.AreEqual(0, store.ImportJson(web, replace: true, out string error));
        StringAssert.Contains(error, "Decimal");
        StringAssert.Contains(error, "条码");
        Assert.IsEmpty(store.GetAll(), "不能悄悄只导入其余槽位");
    }

    [TestMethod]
    public void 导出把数据类型与读写方向都写成名字()
    {
        (TemplateStore store, _) = NewStore();
        DeviceTemplate t = store.Add("温控");
        t.Slots.Add(new TemplateSlot { Name = "温度", DataType = VariableDataType.Float, Access = VariableAccess.ReadOnly });
        store.Save();

        string json = store.ExportJson();

        StringAssert.Contains(json, "\"Float\"");
        StringAssert.Contains(json, "\"ReadOnly\"");
        Assert.DoesNotContain("\"Access\": 0", json);
    }

    [TestMethod]
    public void 导出再导入_原样回来()
    {
        (TemplateStore a, _) = NewStore();
        DeviceTemplate t = a.Add("温控");
        t.Slots.Add(new TemplateSlot { Name = "温度", DataType = VariableDataType.Float, Access = VariableAccess.ReadOnly, Decimals = 1 });
        t.Slots.Add(new TemplateSlot { Name = "设定", DataType = VariableDataType.Int32, Access = VariableAccess.WriteOnly });
        a.Save();

        (TemplateStore b, _) = NewStore();
        Assert.AreEqual(1, b.ImportJson(a.ExportJson(), replace: true, out string error), error);

        Assert.AreEqual(VariableAccess.ReadOnly, Slot(b, "温度").Access);
        Assert.AreEqual(1, Slot(b, "温度").Decimals);
        Assert.AreEqual(VariableAccess.WriteOnly, Slot(b, "设定").Access);
    }

    [TestMethod]
    public void 槽位Clone覆盖每个字段()
    {
        // Web 端的 CloneSlot 就是加字段时漏了小数位——改了能保存、一刷新又变回 0。
        // 这里按反射逐个核对，以后再加字段忘了加进 Clone 会当场失败
        TemplateSlot slot = new TemplateSlot();
        var props = typeof(TemplateSlot).GetProperties().Where(p => p.CanRead && p.CanWrite).ToList();

        foreach (var p in props) {
            object value = p.PropertyType == typeof(string) ? "x-" + p.Name
                : p.PropertyType == typeof(int) ? 3
                : p.PropertyType.IsEnum ? Enum.GetValues(p.PropertyType).Cast<object>().Last()
                : throw new AssertFailedException("没覆盖到的属性类型：" + p.PropertyType + "，请补上");
            p.SetValue(slot, value);
        }

        TemplateSlot copy = slot.Clone();

        foreach (var p in props)
            Assert.AreEqual(p.GetValue(slot), p.GetValue(copy), "字段 " + p.Name + " 没有被 Clone");
    }

    // ============================================================================
    // 磁盘文件
    // ============================================================================

    [TestMethod]
    public void 手写成名字的模板文件_读得出来()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, """
            [ { "Id": "tpl-ss", "Name": "启停", "Includes": [], "Slots": [
                { "Name": "启动", "DataType": "Bool", "Access": "ReadWrite" } ] } ]
            """);

        TemplateStore store = new TemplateStore(null, file);

        Assert.HasCount(1, store.GetAll());
        Assert.AreEqual(VariableDataType.Bool, Slot(store, "启动").DataType);
    }

    [TestMethod]
    public void 本端旧的数字写法磁盘文件_照样读得出来()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, """
            [ { "Id": "t", "Name": "旧", "Slots": [ { "Name": "状态", "DataType": 1, "Access": 0 } ] } ]
            """);

        TemplateStore store = new TemplateStore(null, file);

        Assert.AreEqual(VariableAccess.ReadOnly, Slot(store, "状态").Access);
    }

    [TestMethod]
    public void 读不出来的模板文件先挪去存档_之后的保存不会盖掉它()
    {
        string file = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");
        const string broken = "[ { \"Id\": \"t\", \"Name\": \"写坏了\", ";
        File.WriteAllText(file, broken);

        TemplateStore store = new TemplateStore(null, file);
        Assert.IsEmpty(store.GetAll());

        // 人发现模板没了，第一反应是再建一个——这一下会落盘
        store.Add("新建的");

        string[] kept = Directory.GetFiles(TempDir, Path.GetFileName(file) + ".bad-*");
        Assert.HasCount(1, kept, "原文件应被挪去存档");
        Assert.AreEqual(broken, File.ReadAllText(kept[0]), "存档要原样保留写坏的内容");
    }
}
