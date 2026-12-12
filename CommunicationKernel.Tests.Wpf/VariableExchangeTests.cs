#nullable disable

// -----------------------------------------------------------------------------
// 文件: VariableExchangeTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住变量表 JSON 导入 / 导出的规则（VariableExchange）。
//
// 为什么值得测:
//   这些规则此前在两个弹层的 code-behind 里，没有一条测试，出过的问题都是静默的：
//   · 导出手拼字符串，备注里有个 Tab 就写出非法 JSON，自己都导不回来；
//   · 导入用正则切对象、只认字符串值：值里有花括号就切错，写成数字的地址整行被跳过；
//   · 导出不带长度、小数位、轮询设置，导出再导入这些全回到默认值；
//   · 勾了「清空已有变量」时，预检仍拿将被清掉的旧行去重——
//     把导出的文件改几处再清空导入，原有的行全被当成重复跳过，接着被清空删掉。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class VariableExchangeTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("var-exchange");

    /// <summary>一份空的变量表，落在临时文件上。</summary>
    private static LocalVariableStore NewStore() =>
        // HostingClient 只在 WriteAsync 里用；gRPC 通道是惰性的，构造不会去连
        new LocalVariableStore(
            new CommunicationKernel.Hosting.Sdk.HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore(),
            Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json"));

    /// <summary>造一条变量。</summary>
    private static VariableItem Var(string device, string name, string address,
        VariableDataType type = VariableDataType.Int16) => new VariableItem {
        DeviceId = device, Name = name, Address = address, DataType = type,
    };

    /// <summary>按文件分配设备时用的设备清单。</summary>
    private static readonly string[] Devices = { "plc1", "plc2" };

    /// <summary>按文件分配、不清空、变量表为空时预检。</summary>
    private static VariableImportPlan PlanByFile(string json) =>
        VariableExchange.Plan(json, null, false, Array.Empty<VariableItem>(), Devices);

    // ============================================================================
    // 导出
    // ============================================================================

    [TestMethod]
    public void 导出_说明里有Tab引号换行反斜杠_仍是合法JSON且原样读回()
    {
        const string nasty = "第一行\t制表\r\n\"引号\" \\反斜杠\\ {花括号} \u0001";
        VariableItem v = Var("plc1", "温度", "40001");
        v.Description = nasty;

        string json = VariableExchange.ToJson(new[] { v }, VariableExportFields.All);

        // 必须是合法 JSON——此前 Tab 与控制字符原样写出，JsonDocument 直接报错
        using (JsonDocument doc = JsonDocument.Parse(json)) {
            Assert.AreEqual(nasty, doc.RootElement[0].GetProperty("description").GetString());
        }

        VariableImportPlan plan = PlanByFile(json);
        Assert.HasCount(1, plan.Items);
        Assert.AreEqual(nasty, plan.Items[0].Description);
        StringAssert.Contains(json, "温度", "中文应原样写出，打开文件能直接看懂");
    }

    [TestMethod]
    public void 导出再导入_长度小数位轮询周期模板标记都不丢()
    {
        VariableItem s = Var("plc1", "条码", "D100", VariableDataType.String);
        s.Length = 20;
        VariableItem f = Var("plc1", "实际温度", "40010", VariableDataType.Float);
        f.Length = 4;
        f.Decimals = 2;
        f.IsPollingEnabled = true;
        f.ScanRateMs = 500;
        f.Access = VariableAccess.ReadOnly;
        f.Unit = "℃";
        f.Category = "测量";
        f.TemplateId = "tpl-oven";

        string json = VariableExchange.ToJson(new[] { s, f }, VariableExportFields.All);
        VariableImportPlan plan = PlanByFile(json);

        Assert.HasCount(2, plan.Items);
        VariableItem s2 = plan.Items.Single(v => v.Name == "条码");
        VariableItem f2 = plan.Items.Single(v => v.Name == "实际温度");

        Assert.AreEqual(20, s2.Length, "字符串的长度是现场按那段区域填的，丢了就读不全");
        Assert.AreEqual(VariableDataType.Float, f2.DataType);
        Assert.AreEqual(2, f2.Decimals, "小数位丢了，235 和 2.35 在报警比较里差两个数量级");
        Assert.IsTrue(f2.IsPollingEnabled, "开着的轮询导回来就关了，界面上值不再刷新");
        Assert.AreEqual(500, f2.ScanRateMs);
        Assert.AreEqual(VariableAccess.ReadOnly, f2.Access);
        Assert.AreEqual("℃", f2.Unit);
        Assert.AreEqual("测量", f2.Category);
        Assert.AreEqual("tpl-oven", f2.TemplateId, "清空后重新导入，模板标记丢了这行就成了模板管不到的孤儿");
        Assert.IsFalse(s2.FromTemplate, "手工变量不凭空多出模板标记");
    }

    [TestMethod]
    public void 交换文件保留原设备变量Id_复制和冲突导入分配新Id()
    {
        var old = Var("plc1", "已有", "D1");
        var json = VariableExchange.ToJson(new[] { old }, VariableExportFields.All);
        var restore = VariableExchange.Plan(json, "plc1", true, new[] { old }, Devices);
        Assert.AreEqual(old.Id, restore.Items.Single().Id);
        var toOtherDevice = VariableExchange.Plan(json, "plc2", false, Array.Empty<VariableItem>(), Devices);
        Assert.AreNotEqual(old.Id, toOtherDevice.Items.Single().Id);

        var incoming = Var("plc1", "新地址", "D2");
        incoming.Id = old.Id;
        var collision = VariableExchange.Plan(VariableExchange.ToJson(new[] { incoming }, VariableExportFields.All),
            null, false, new[] { old }, Devices);
        Assert.AreNotEqual(old.Id, collision.Items.Single().Id);
    }

    [TestMethod]
    public void 导出_不勾的字段不写_设备Id总是写()
    {
        string json = VariableExchange.ToJson(
            new[] { Var("plc1", "a", "1") }, VariableExportFields.Name | VariableExportFields.Address);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement o = doc.RootElement[0];
        Assert.AreEqual("plc1", o.GetProperty("deviceId").GetString());
        Assert.IsFalse(o.TryGetProperty("dataType", out _));
        Assert.IsFalse(o.TryGetProperty("polling", out _));
    }

    [TestMethod]
    public void 导出_当前设备范围只取这台_设备Id大小写不敏感()
    {
        VariableItem[] all = { Var("PLC1", "a", "1"), Var("plc2", "b", "2") };

        Assert.HasCount(1, VariableExchange.Select(all, "plc1"));
        Assert.HasCount(2, VariableExchange.Select(all, null));
    }

    // ============================================================================
    // 导入：解析
    // ============================================================================

    [TestMethod]
    public void 导入_键名大小写不敏感_数字写成数字也认()
    {
        const string json = """
            [ { "DeviceId": "plc1", "NAME": "频率", "Address": 40001,
                "dataType": "float", "Decimals": "1", "Polling": 1, "ScanRateMs": 300 } ]
            """;

        VariableImportPlan plan = PlanByFile(json);

        Assert.HasCount(1, plan.Items, "此前只认字符串值，写成数字的地址读成空、整行被跳过");
        VariableItem v = plan.Items[0];
        Assert.AreEqual("40001", v.Address);
        Assert.AreEqual(VariableDataType.Float, v.DataType);
        Assert.AreEqual(1, v.Decimals);
        Assert.IsTrue(v.IsPollingEnabled);
        Assert.AreEqual(300, v.ScanRateMs);
    }

    [TestMethod]
    public void 导入_值里有花括号与转义_不会切错()
    {
        const string json = """
            [ { "deviceId": "plc1", "name": "报警{A}", "address": "40001", "description": "温度 {x} \"q\"" },
              { "deviceId": "plc1", "name": "B", "address": "40002" } ]
            """;

        VariableImportPlan plan = PlanByFile(json);

        Assert.HasCount(2, plan.Items, "此前正则按 {…} 切对象，值里一出现花括号就切错");
        Assert.AreEqual("报警{A}", plan.Items[0].Name);
        Assert.AreEqual("温度 {x} \"q\"", plan.Items[0].Description, "\\u 转义此前不解码");
    }

    [TestMethod]
    public void Web自由协议_即使带地址也单列跳过原因_单独导入不会清表()
    {
        const string raw = """{"RouteId":"plc1","Name":"扫码","Address":"D0","DataType":"Raw","RawOptions":{"ReceiveEnd":"0D"}}""";
        var mixed = PlanByFile("[" + raw + """,{"RouteId":"plc1","Name":"输入","Address":"1","Access":1}]""");
        Assert.AreEqual(1, mixed.Raw);
        Assert.AreEqual(0, mixed.Invalid);
        Assert.HasCount(1, mixed.Items);
        var only = VariableExchange.Plan("[" + raw + "]", "plc1", true,
            new[] { Var("plc1", "已有", "D1") }, Devices);
        Assert.IsFalse(only.CanImport);
        Assert.AreEqual(1, only.Skipped);
        Assert.AreEqual(0, only.ClearCount);
    }

    [TestMethod]
    public void Web导出的原始变量_两种分配方式都保留方向备注和设备()
    {
        const string json = """
            [{"RouteId":"PLC1","Name":"输入","Address":"1","Note":"测量","Access":1},
             {"RouteId":"plc2","Name":"命令","Address":"2","Access":2}]
            """;
        foreach (var target in new string[] { null, "plc1" })
        {
            var plan = VariableExchange.Plan(json, target, false, Array.Empty<VariableItem>(), Devices);
            Assert.HasCount(2, plan.Items);
            Assert.AreEqual("plc1", plan.Items[0].DeviceId);
            Assert.AreEqual(target ?? "plc2", plan.Items[1].DeviceId);
            Assert.AreEqual("测量", plan.Items[0].Description);
            Assert.AreEqual(VariableAccess.ReadOnly, plan.Items[0].Access);
            Assert.AreEqual(VariableAccess.WriteOnly, plan.Items[1].Access);
        }
    }

    [TestMethod]
    public void 导入_老文件没有新字段_按默认值()
    {
        const string json = """
            [ { "deviceId": "plc1", "name": "A", "address": "1", "dataType": "Float", "access": "W" } ]
            """;

        VariableItem v = PlanByFile(json).Items.Single();

        Assert.AreEqual(4, v.Length, "Float 的读取长度按类型定");
        Assert.AreEqual(0, v.Decimals);
        Assert.IsFalse(v.IsPollingEnabled);
        Assert.AreEqual(200, v.ScanRateMs);
        Assert.AreEqual(VariableAccess.WriteOnly, v.Access);
        Assert.AreEqual(VariableExchange.DefaultCategory, v.Category);
    }

    [TestMethod]
    public void 导入_类型只认名字_写成数字或认不出的回落Int16()
    {
        Assert.AreEqual(VariableDataType.Double, VariableExchange.ParseDataType(" double "));
        Assert.AreEqual(VariableDataType.Int16, VariableExchange.ParseDataType("3"),
            "Enum.TryParse(\"3\") 会得到 Int32——两端枚举编号不同，按数字认必然认错");
        Assert.AreEqual(VariableDataType.Int16, VariableExchange.ParseDataType("99"));
        Assert.AreEqual(VariableDataType.Int16, VariableExchange.ParseDataType("Real"));
    }

    [TestMethod]
    public void 导入_小数位钳住_不支持小数的类型清零_周期有下限()
    {
        const string json = """
            [ { "deviceId": "plc1", "name": "A", "address": "1", "dataType": "Int16", "decimals": 9, "scanRateMs": 1 },
              { "deviceId": "plc1", "name": "B", "address": "2", "dataType": "Bool",  "decimals": 2 } ]
            """;

        VariableImportPlan plan = PlanByFile(json);

        Assert.AreEqual(VariableItem.MaxDecimals, plan.Items[0].Decimals);
        Assert.AreEqual(VariableExchange.MinScanRateMs, plan.Items[0].ScanRateMs,
            "手改成 1 毫秒的周期会把串口占满，别的变量都排不上队");
        Assert.AreEqual(0, plan.Items[1].Decimals);
    }

    [TestMethod]
    public void 导入_不是JSON或不是数组_说清原因()
    {
        StringAssert.Contains(PlanByFile("[ { \"name\": ").Problem, "不是有效的 JSON");
        StringAssert.Contains(PlanByFile("{ \"name\": \"a\" }").Problem, "数组");
        StringAssert.Contains(PlanByFile("   ").Problem, "空");
        Assert.IsFalse(PlanByFile("{}").CanImport);
    }

    [TestMethod]
    public void 导入_手改文件常见的尾逗号与注释_照样认()
    {
        const string json = """
            [
              // 第一台
              { "deviceId": "plc1", "name": "A", "address": "1", },
            ]
            """;

        Assert.HasCount(1, PlanByFile(json).Items);
    }

    // ============================================================================
    // 导入：校验、去重、清空
    // ============================================================================

    [TestMethod]
    public void 导入_跳过的分开计数_缺字段_设备不存在_地址重复()
    {
        const string json = """
            [ { "deviceId": "plc1", "name": "A", "address": "1" },
              { "deviceId": "plc1", "name": "",  "address": "2" },
              "不是对象",
              { "deviceId": "nope", "name": "C", "address": "3" },
              { "deviceId": "plc1", "name": "D", "address": "1" },
              { "deviceId": "plc1", "name": "E", "address": "9" } ]
            """;
        VariableItem[] existing = { Var("plc1", "旧", "9") };

        VariableImportPlan plan = VariableExchange.Plan(json, null, false, existing, Devices);

        Assert.HasCount(1, plan.Items);
        Assert.AreEqual(2, plan.Invalid);
        Assert.AreEqual(1, plan.UnknownDevice);
        Assert.AreEqual(2, plan.Duplicates, "与本批的 A 重复一条，与已有的「旧」重复一条");
    }

    [TestMethod]
    public void 导入_按文件分配时设备Id大小写不同_归到设备自己的写法()
    {
        const string json = """[ { "deviceId": "PLC2", "name": "A", "address": "1" } ]""";

        Assert.AreEqual("plc2", PlanByFile(json).Items.Single().DeviceId);
    }

    [TestMethod]
    public void 导入到当前设备_文件里的设备Id不看()
    {
        const string json = """[ { "deviceId": "别的", "name": "A", "address": "1" } ]""";

        VariableImportPlan plan = VariableExchange.Plan(json, "plc1", false, Array.Empty<VariableItem>(), Devices);

        Assert.AreEqual("plc1", plan.Items.Single().DeviceId);
    }

    [TestMethod]
    public void 勾清空时_同一份文件改几处重新导入_原有的行不会被当成重复跳过()
    {
        LocalVariableStore store = NewStore();
        store.Add(Var("plc1", "A", "1"));
        store.Add(Var("plc1", "B", "2"));
        store.Add(Var("plc2", "别的设备", "1"));

        // 导出 plc1，外面加一行，再勾清空导回来
        string json = VariableExchange.ToJson(VariableExchange.Select(store.Variables, "plc1"), VariableExportFields.All);
        List<Dictionary<string, object>> rows = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(json);
        rows.Add(new Dictionary<string, object> { ["deviceId"] = "plc1", ["name"] = "C", ["address"] = "3" });
        json = JsonSerializer.Serialize(rows);

        VariableImportPlan keep = VariableExchange.Plan(json, "plc1", false, store.Variables, Devices);
        Assert.HasCount(1, keep.Items, "不清空：已有的两行是重复");
        Assert.AreEqual(0, keep.ClearCount);

        VariableImportPlan clear = VariableExchange.Plan(json, "plc1", true, store.Variables, Devices);
        Assert.HasCount(3, clear.Items, "清空：将被删掉的旧行不参与去重");
        Assert.AreEqual(2, clear.ClearCount);

        Assert.AreEqual(3, VariableExchange.Apply(store, clear));
        CollectionAssert.AreEquivalent(new[] { "A", "B", "C" },
            store.Variables.Where(v => v.DeviceId == "plc1").Select(v => v.Name).ToArray(),
            "此前这里只剩 C：A、B 被判重复跳过，接着被清空删掉");
        Assert.AreEqual(1, store.Variables.Count(v => v.DeviceId == "plc2"), "别的设备一条不动");
    }

    [TestMethod]
    public void 按文件分配并勾清空_只清文件里出现的设备()
    {
        VariableItem[] existing = { Var("plc1", "A", "1"), Var("plc2", "B", "1") };
        const string json = """[ { "deviceId": "plc1", "name": "A", "address": "1" } ]""";

        VariableImportPlan plan = VariableExchange.Plan(json, null, true, existing, Devices);

        CollectionAssert.AreEqual(new[] { "plc1" }, plan.ClearDevices.ToArray());
        Assert.AreEqual(1, plan.ClearCount);
        Assert.HasCount(1, plan.Items);
    }

    [TestMethod]
    public void 勾清空但一条都导不进来_不清空()
    {
        VariableItem[] existing = { Var("plc1", "A", "1") };
        const string json = """[ { "deviceId": "plc1", "name": "", "address": "1" } ]""";

        VariableImportPlan plan = VariableExchange.Plan(json, "plc1", true, existing, Devices);

        Assert.IsFalse(plan.CanImport);
        Assert.AreEqual(0, plan.ClearCount, "清空是为了换成文件里的内容，没内容可换就不该动");
        Assert.IsEmpty(plan.ClearDevices);
    }
}
