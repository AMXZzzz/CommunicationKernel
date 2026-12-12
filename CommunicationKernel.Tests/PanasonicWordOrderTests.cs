// -----------------------------------------------------------------------------
// 文件: PanasonicWordOrderTests.cs
// 层级: 测试
// 作用: 钉住松下 FP 的 32 位值从线上的帧一路解到正确的数。
//
// 为什么值得单独锁:
//   现场 FPWIN Pro7 显示 DT3308 的 Jog 速度 = 88888（16#0001_5B38），
//   本工具读出来是 1530396673（0x5B38_0001）——两个字颠倒了。16 位值只有
//   一个字、无从颠倒，所以一切正常，出错的只有 DINT / REAL，而且读写一起错。
//
//   链路上有两处合起来才对：
//     1. 插件把每个字「低字节先出」理成大端（MewtocolFrame.SwapBytes），
//        但字与字之间按地址先后原样交出——FP 低字在低地址，于是是 CDAB。
//     2. 设备的字节序必须是 CDAB，由插件在元信息里声明、设备表单默认带上。
//
//   此前第 2 处默认成了 ABCD，依据是 ValueCodec 注释里一句「插件出来的都是
//   大端」——那句话只对了字内那一半。任何一处改回去，下面的用例就会红。
//
//   用例里的帧是<b>从现场数值反推出来的真帧</b>，不是随手拼的：
//   DT3308 = 0x5B38、DT3309 = 0x0001，MEWTOCOL 每字低字节先出，数据段是 385B0100。
// -----------------------------------------------------------------------------

using System.Text;

using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.Plugins.Protocol.Panasonic;
using CommunicationKernel.Plugins.Protocol.Panasonic.Internal;

namespace CommunicationKernel.Tests;

[TestClass]
public class PanasonicWordOrderTests
{
    /// <summary>
    /// 现场那一帧：读 DT3308–DT3309 的应答。
    /// </summary>
    /// <remarks>
    /// BCC 按 MEWTOCOL 的规矩算：从 '%' 起（含）到 BCC 之前逐字节异或。
    /// 当场算而不是写死两个字符——写死的话，这条用例验的就只是「我抄对了一个数」。
    /// </remarks>
    private static byte[] SiteFrame()
    {
        string body = "%01$RD385B0100";
        byte bcc = 0;
        foreach (char c in body) bcc ^= (byte)c;

        return Encoding.ASCII.GetBytes(body + bcc.ToString("X2") + "\r");
    }

    /// <summary>插件交出来的字节：字内大端，字序按地址——低字在前。</summary>
    [TestMethod]
    public void Plugin_HandsWordsOverInAddressOrder()
    {
        OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(SiteFrame(), wordCount: 2, expectedStation: 1);

        Assert.IsTrue(r.Success, r.ErrorMessage);
        CollectionAssert.AreEqual(
            new byte[] { 0x5B, 0x38, 0x00, 0x01 },
            r.Value,
            "DT3308 的 0x5B38 在前、DT3309 的 0x0001 在后——这是 CDAB，不是大端");
    }

    /// <summary>
    /// 按插件自己声明的字节序解码，得到 FPWIN 里看到的那个数。
    /// </summary>
    /// <remarks>
    /// 字节序取自插件元信息，不在这里写死 CDAB——验的正是
    /// 「插件声明的默认值」和「插件交出的字节」这两件事对得上。
    /// </remarks>
    [TestMethod]
    public void SiteFrame_DecodesTo88888_WithPluginDeclaredOrder()
    {
        byte[] data = MewtocolFrame.ParseReadDataResponse(SiteFrame(), wordCount: 2, expectedStation: 1).Value!;

        string declared = new MewtocolProtocolDriverFactory().Metadata.DefaultByteOrder;
        ByteOrder order = ValueCodec.ParseOrder(declared);

        Assert.AreEqual("88888", ValueCodec.Decode(data, "Int32", order));
    }

    /// <summary>
    /// 把现场看到的错数也钉住：ABCD 下正好就是 1530396673。
    /// </summary>
    /// <remarks>
    /// 这条证明诊断没错——两个字颠倒，而不是别的什么巧合。
    /// </remarks>
    [TestMethod]
    public void SiteFrame_WithAbcd_ReproducesTheWrongNumberSeenOnSite()
    {
        byte[] data = MewtocolFrame.ParseReadDataResponse(SiteFrame(), wordCount: 2, expectedStation: 1).Value!;

        Assert.AreEqual("1530396673", ValueCodec.Decode(data, "Int32", ByteOrder.ABCD));
    }

    /// <summary>
    /// 写的方向同样要对：88888 编码后低字在前，才会落进 DT3308。
    /// </summary>
    /// <remarks>
    /// 写错比读错更糟——读错只是显示不对，写错是把一个数量级完全不对的设定值
    /// 送进 PLC。ABCD 下写 88888，PLC 那边的 DINT 会变成 0x5B38_0001。
    /// </remarks>
    [TestMethod]
    public void Write_88888_PutsLowWordFirst()
    {
        Assert.IsTrue(ValueCodec.TryEncode("88888", "Int32", 4, out byte[] data, out string err, ByteOrder.CDAB), err);

        CollectionAssert.AreEqual(new byte[] { 0x5B, 0x38, 0x00, 0x01 }, data);
    }

    /// <summary>16 位值不受字序影响——这正是现场「16 位正常」的原因，也保证改默认值不会误伤它们。</summary>
    [TestMethod]
    public void SixteenBit_IsUnaffectedByWordOrder()
    {
        byte[] one = { 0x5B, 0x38 };

        Assert.AreEqual(
            ValueCodec.Decode(one, "Int16", ByteOrder.ABCD),
            ValueCodec.Decode(one, "Int16", ByteOrder.CDAB));
    }

    /// <summary>
    /// 其余协议的默认值不跟着变。
    /// </summary>
    /// <remarks>
    /// 这次只改松下。Modbus / S7 仍是 ABCD——把它们也带偏的话，
    /// 修一个现场问题会在另一批设备上造出同样的问题。
    /// </remarks>
    [TestMethod]
    public void OtherProtocols_KeepAbcd()
    {
        Assert.AreEqual("ABCD", new CommunicationKernel.Plugins.Protocol.Modbus.Tcp.ModbusTcpProtocolDriverFactory().Metadata.DefaultByteOrder);
        Assert.AreEqual("ABCD", new CommunicationKernel.Plugins.Protocol.Siemens.S7.SiemensS7_1200ProtocolDriverFactory().Metadata.DefaultByteOrder);
        Assert.AreEqual("ABCD", new CommunicationKernel.Plugins.Protocol.Siemens.S7.SiemensS7_200SmartProtocolDriverFactory().Metadata.DefaultByteOrder);
    }
}
