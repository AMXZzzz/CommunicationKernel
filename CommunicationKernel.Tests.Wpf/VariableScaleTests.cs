#nullable disable

// -----------------------------------------------------------------------------
// 文件: VariableScaleTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住桌面版的小数位规则（VariableScale）与写入时的换算（LocalVariableStore.EncodeForWrite）。
//
// 为什么值得测:
//   此前桌面版只把小数位随模板存下来，显示和写入都不用它：同一个点位 Web 显示 50.4、
//   桌面版显示 504；在桌面版上照着显示值写回去，写进 PLC 的就差十倍，且不报任何错。
//   规则与 Web 端 VariableScale 逐条一致（那边由 Tests.WebMaster/VariableScaleTests 锁定）。
// -----------------------------------------------------------------------------

using System;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class VariableScaleTests
{
    // ============================================================================
    // 显示
    // ============================================================================

    [TestMethod]
    public void 整数点位_按小数位缩小并补位()
    {
        Assert.AreEqual("50.4", VariableScale.Display("504", VariableDataType.Int16, 1));
        Assert.AreEqual("5.04", VariableScale.Display("504", VariableDataType.UInt16, 2));
        Assert.AreEqual("-1.5", VariableScale.Display("-15", VariableDataType.Int32, 1));
        Assert.AreEqual("0.0", VariableScale.Display("0", VariableDataType.Int16, 1), "补位：0 显示成 0.0，看得出这一格按一位小数处理");
    }

    [TestMethod]
    public void 浮点点位_只定显示位数_不换算()
    {
        Assert.AreEqual("35.0", VariableScale.Display("34.97", VariableDataType.Float, 1));
        Assert.AreEqual("34.97", VariableScale.Display("34.97", VariableDataType.Double, 2));
    }

    [TestMethod]
    public void 没配小数位或类型不支持_原样显示()
    {
        Assert.AreEqual("504", VariableScale.Display("504", VariableDataType.Int16, 0));
        Assert.AreEqual("true", VariableScale.Display("true", VariableDataType.Bool, 2));
        Assert.AreEqual("AB", VariableScale.Display("AB", VariableDataType.String, 1));
    }

    [TestMethod]
    public void 解不出数的原样显示_不换成0()
    {
        Assert.AreEqual("0x01F8", VariableScale.Display("0x01F8", VariableDataType.Int16, 1),
            "类型填错时解码回落成十六进制串，把原文摆出来比换成一个 0 更有助于判断");
        Assert.AreEqual("?", VariableScale.Display("?", VariableDataType.Int16, 1));
    }

    [TestMethod]
    public void 小数位超出上限按上限处理()
    {
        Assert.AreEqual("0.0504", VariableScale.Display("504", VariableDataType.Int16, 9));
    }

    // ============================================================================
    // 写入
    // ============================================================================

    [TestMethod]
    public void 写入_工程量换算回设备整数_多填的位四舍五入()
    {
        Assert.IsTrue(VariableScale.TryToRaw("50.4", VariableDataType.Int16, 1, out string raw, out _));
        Assert.AreEqual("504", raw);

        Assert.IsTrue(VariableScale.TryToRaw("50.45", VariableDataType.Int16, 1, out raw, out _));
        Assert.AreEqual("505", raw, "小数位就是这个点位的分辨率，多出来的一位四舍五入");

        Assert.IsTrue(VariableScale.TryToRaw(" -1.25 ", VariableDataType.Int32, 2, out raw, out _));
        Assert.AreEqual("-125", raw);
    }

    [TestMethod]
    public void 写入_浮点与没配小数位的原样下发()
    {
        Assert.IsTrue(VariableScale.TryToRaw("50.44", VariableDataType.Float, 1, out string raw, out _));
        Assert.AreEqual("50.44", raw, "浮点写入时截到 50.4 等于凭空丢掉设备存得下的精度");

        Assert.IsTrue(VariableScale.TryToRaw("504", VariableDataType.Int16, 0, out raw, out _));
        Assert.AreEqual("504", raw);
    }

    [TestMethod]
    public void 写入_配了小数位的整数点位填的不是数_说清原因()
    {
        Assert.IsFalse(VariableScale.TryToRaw("abc", VariableDataType.Int16, 1, out _, out string error));
        StringAssert.Contains(error, "1 位小数");
        Assert.IsFalse(VariableScale.TryToRaw("  ", VariableDataType.Int16, 1, out _, out error));
        StringAssert.Contains(error, "请输入");
    }

    [TestMethod]
    public void 写入编码_按小数位换算后再按字节序编码()
    {
        VariableItem v = new VariableItem { DataType = VariableDataType.Int16, Decimals = 1 };

        CollectionAssert.AreEqual(new byte[] { 0x01, 0xF8 },
            LocalVariableStore.EncodeForWrite(v, "50.4", ByteOrder.ABCD),
            "此前照着显示值 50.4 写不进去；照着原始值 504 写进去，改用小数位之后又会变成 5040");

        VariableItem plain = new VariableItem { DataType = VariableDataType.Int16 };
        CollectionAssert.AreEqual(new byte[] { 0x01, 0xF8 },
            LocalVariableStore.EncodeForWrite(plain, (short)504, ByteOrder.ABCD), "没配小数位的照旧");
    }

    [TestMethod]
    public void 写入编码_换算后越界_提示里带上换算过程()
    {
        VariableItem v = new VariableItem { DataType = VariableDataType.Int16, Decimals = 2 };

        InvalidOperationException ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => LocalVariableStore.EncodeForWrite(v, "500", ByteOrder.ABCD));

        StringAssert.Contains(ex.Message, "换算为 50000",
            "不说的话，人看到的是一个自己从没填过的数越界了");
    }

    // ============================================================================
    // 界面文字
    // ============================================================================

    [TestMethod]
    public void 说明文字_整数说换算_浮点只说位数()
    {
        StringAssert.Contains(VariableScale.Hint(VariableDataType.Int16, 1), "×10");
        StringAssert.Contains(VariableScale.Hint(VariableDataType.Float, 1), "不换算");
        Assert.AreEqual(string.Empty, VariableScale.Hint(VariableDataType.Int16, 0));

        StringAssert.Contains(VariableScale.OptionLabel(VariableDataType.Int16, 2), "×100");
        StringAssert.Contains(VariableScale.OptionLabel(VariableDataType.Double, 2), "只定显示位数");

        StringAssert.Contains(VariableScale.Explain(VariableDataType.Int16, 1), "读回 504 显示为 50.4");
        StringAssert.Contains(VariableScale.Explain(VariableDataType.Float, 1), "34.97 显示为 35.0");
    }
}
