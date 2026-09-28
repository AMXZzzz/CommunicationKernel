// -----------------------------------------------------------------------------
// 文件: LineModelRulesTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住产线编排的几条编辑规则。它们此前写在产线页的事件处理里，页面外没人看着：
//   · 换线主控清掉指向旧设备的选择，但不动常量与单位；
//   · 删参数连带清掉各工站的绑定；
//   · 换报警变量后比较方式跟着纠正；
//   · 工站插入 / 移动的边界。
// 纯内存对象，不碰磁盘，可以并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class LineModelRulesTests
{
    [TestMethod]
    public void 换线主控_清掉指向旧设备的选择_保留常量与单位()
    {
        WebLine line = new() { ControllerRouteId = "plc-1" };
        line.State.VariableId = "v-state";
        line.Alarms.Add(new WebAlarmRule { VariableId = "v-alarm" });
        line.Output.VariableId = "v-out";
        line.Target.Constant = "2000";

        Assert.IsTrue(line.ChangeController("plc-2"));

        Assert.AreEqual("plc-2", line.ControllerRouteId);
        Assert.AreEqual(string.Empty, line.State.VariableId, "留着的话界面显示「已选择」，实际读不到");
        Assert.IsEmpty(line.Alarms);
        Assert.AreEqual(string.Empty, line.Output.VariableId);
        Assert.AreEqual("2000", line.Target.Constant, "换控制器不该把操作员填的目标产量改回 1500");
        Assert.AreEqual("pcs", line.Output.Unit);
    }

    [TestMethod]
    public void 换成同一台线主控_大小写不同_什么都不动()
    {
        WebLine line = new() { ControllerRouteId = "plc-1" };
        line.Alarms.Add(new WebAlarmRule());

        Assert.IsFalse(line.ChangeController("PLC-1"));
        Assert.HasCount(1, line.Alarms, "操作员什么都没改，规则不能被清");
    }

    [TestMethod]
    public void 删参数_连带清掉各工站的绑定()
    {
        WebLine line = new();
        WebParam p = new() { Name = "节拍设定" };
        line.Params.Add(p);
        WebStation st = new() { RouteId = "dev-a" };
        st.BindParam(p.Id, "v-1");
        line.Stations.Add(st);

        line.RemoveParam(p.Id);

        Assert.IsEmpty(line.Params);
        Assert.AreEqual(string.Empty, st.ParamVariableId(p.Id));
        Assert.IsEmpty(st.Params, "指向不存在参数的绑定会一路跟着配置存下去");
    }

    [TestMethod]
    public void 报警规则换成线圈变量_比较方式纠正为通断()
    {
        WebAlarmRule r = new() { Op = AlarmOp.BitSet, Operand = "3" };

        r.UseVariable("v-coil", "Bool");

        Assert.AreEqual("v-coil", r.VariableId);
        Assert.AreEqual(AlarmOp.IsOn, r.Op, "给线圈留着「第 3 位 = 1」，条件无从谈起");
    }

    [TestMethod]
    public void 报警规则换成同类变量_比较方式不动()
    {
        WebAlarmRule r = new() { Op = AlarmOp.BitClear };

        r.UseVariable("v-word", "UInt16");

        Assert.AreEqual(AlarmOp.BitClear, r.Op);
    }

    [TestMethod]
    public void 插入工站_越界时钳到两端()
    {
        WebLine line = new();
        line.InsertStation("a", 0);

        Assert.AreEqual(1, line.InsertStation("b", 99));
        Assert.AreEqual(0, line.InsertStation("c", -5));
        CollectionAssert.AreEqual(new[] { "c", "a", "b" }, line.Stations.Select(s => s.RouteId).ToArray());
    }

    [TestMethod]
    public void 移动工站_越界或原地不动_返回false()
    {
        WebLine line = new();
        line.InsertStation("a", 0);
        line.InsertStation("b", 1);
        line.InsertStation("c", 2);

        Assert.IsFalse(line.MoveStation(5, 0));
        Assert.IsFalse(line.MoveStation(1, 1));
        Assert.IsTrue(line.MoveStation(0, 2));
        CollectionAssert.AreEqual(new[] { "b", "c", "a" }, line.Stations.Select(s => s.RouteId).ToArray());
    }

    [TestMethod]
    public void 设备是否已在本线_工站与离散设备都算_不分大小写()
    {
        WebLine line = new();
        line.InsertStation("dev-a", 0);
        line.Solo.Add(new WebSoloDevice { RouteId = "dev-b" });

        Assert.IsTrue(line.UsesDevice("DEV-A"));
        Assert.IsTrue(line.UsesDevice("dev-b"));
        Assert.IsFalse(line.UsesDevice("dev-c"));
    }
}
