// -----------------------------------------------------------------------------
// 文件: MewtocolAddressingTests.cs
// 作用: 锁定松下 MEWTOCOL 的地址记法与报文形态。
// 来历:
//   现场报「松下协议读 R500 失败，读 R21A 就可以」。
//   不是地址填错，是解析错：MEWTOCOL 的触点号固定 4 个字符
//   ——3 位十进制字号 + 1 位十六进制位号——所以 R500 是「字 50 的第 0 位」。
//   旧实现只把末位的 A-F 当位号，0-9 则连同前面一起当字号，再按 5 位十进制输出：
//     R500 → %01#RCSR00500   触点号 5 个字符，PLC 回 !41 格式错误
//     R21A → %01#RCSR021A    末位恰好是字母，走对了分支，所以只有它能读通
//   也就是说凡是末位为数字的 X / Y / R 位地址全都发坏帧，R500 只是先撞上的那一个。
// 口径来源:
//   报文形态与 tools/从站仿真器 里那台 MEWTOCOL 从站一致：
//   它的 RCS 命令体长度校验是 8（RCS + 区号 + 4 字符触点号），
//   RCC 是 12（RCC + 区号 + 起始 4 位 + 结束 4 位）。
//   下面的 R119 与 RCCR00110011 两例就是从站自测里的原样。
// -----------------------------------------------------------------------------

using System.Text;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Plugins.Protocol.Panasonic;
using CommunicationKernel.Plugins.Protocol.Panasonic.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CommunicationKernel.Tests;

[TestClass]
public class MewtocolAddressingTests
{
    // =========================================================================
    // 夹具
    // =========================================================================

    /// <summary>站号 1 的驱动，和现场那台一样。</summary>
    private static IProtocolDriver Driver() =>
        new MewtocolProtocolDriverFactory().CreateDriver(
            new ProtocolDriverContext { Station = "1" });

    /// <summary>
    /// 取帧里的命令体：去掉 "%01#" 帧头与结尾的 "BCC + CR"。
    /// </summary>
    /// <remarks>
    /// 断言命令体而不是整帧：这组用例锁的是「地址怎么变成报文」，
    /// BCC 的算法由 MewtocolBccTests 单独锁，两件事不混在一条断言里。
    /// </remarks>
    private static string Body(OperationResult<byte[]> frame)
    {
        Assert.IsTrue(frame.Success, frame.ErrorMessage);
        string text = Encoding.ASCII.GetString(frame.Value);
        Assert.StartsWith("%01#", text, "请求帧必须是 '%' + 站号 + '#'");
        Assert.EndsWith("\r", text, "请求帧必须以 CR 收尾");
        return text[4..^3];
    }

    /// <summary>算 MEWTOCOL 的 BCC（含帧头 '%'）。</summary>
    private static string Bcc(string checkedPart)
    {
        byte x = 0;
        foreach (char c in checkedPart) x ^= (byte)c;
        return x.ToString("X2");
    }

    /// <summary>拼一条 BCC 正确的响应帧。</summary>
    private static byte[] Response(string body) =>
        Encoding.ASCII.GetBytes(body + Bcc(body) + "\r");

    // =========================================================================
    // 单触点：末位是位号
    // =========================================================================

    /// <summary>触点号固定 4 个字符，末位是十六进制位号。R500 = 字 50 位 0。</summary>
    [TestMethod]
    [DataRow("R500",  "RCSR0500", DisplayName = "R500 = 字 50 位 0（现场报的那一个）")]
    [DataRow("R21A",  "RCSR021A", DisplayName = "R21A = 字 21 位 A（现场唯一能读通的）")]
    [DataRow("R0",    "RCSR0000", DisplayName = "R0 = 字 0 位 0")]
    [DataRow("R100",  "RCSR0100", DisplayName = "R100 = 字 10 位 0")]
    [DataRow("R119",  "RCSR0119", DisplayName = "R119 = 字 11 位 9（与从站自测同例）")]
    [DataRow("R999F", "RCSR999F", DisplayName = "R999F = 本区最大触点号")]
    [DataRow("X5",    "RCSX0005", DisplayName = "X5 = 字 0 位 5")]
    [DataRow("X10",   "RCSX0010", DisplayName = "X10 = 字 1 位 0")]
    [DataRow("Y3",    "RCSY0003", DisplayName = "Y3 = 字 0 位 3")]
    [DataRow("L1F",   "RCSL001F", DisplayName = "L1F = 字 1 位 F")]
    [DataRow("T100",  "RCST0100", DisplayName = "T100 = 定时器 100 号触点（4 位十进制）")]
    [DataRow("C20",   "RCSC0020", DisplayName = "C20 = 计数器 20 号触点")]
    [DataRow("r500",  "RCSR0500", DisplayName = "小写一样认")]
    [DataRow(" R500 ", "RCSR0500", DisplayName = "首尾空白一样认")]
    [DataRow("R00100", "RCSR0100", DisplayName = "多余前导 0：旧文档里的 R00100 写法")]
    [DataRow("R0010A", "RCSR010A", DisplayName = "多余前导 0：R0010A 与 R10A 同一个点")]
    [DataRow("X00005", "RCSX0005", DisplayName = "多余前导 0：旧文档里的 X00005 写法")]
    public void BitContact_LastDigitIsBitNumber(string address, string expected)
    {
        Assert.AreEqual(expected, Body(Driver().BuildReadFrame(address, 1)));
    }

    /// <summary>RCS 的命令体恒为 8 个字符，少一位多一位从站都回格式错误。</summary>
    /// <remarks>
    /// 这是旧缺陷的要害：旧实现输出 5 位十进制触点号，命令体是 9 个字符，
    /// 永远过不了从站那条 <c>cmd.Length != 8</c>。
    /// 用长度单独立一条，是为了将来改 FormatContact 时先在这里绊住。
    /// </remarks>
    [TestMethod]
    public void BitContact_CommandBodyIsAlwaysEightChars()
    {
        IProtocolDriver d = Driver();
        foreach (string a in new[]
                 { "R500", "R21A", "R0", "R999F", "X5", "X10", "Y3", "L1F", "T100", "C20" })
        {
            Assert.AreEqual(8, Body(d.BuildReadFrame(a, 1)).Length,
                $"{a} 的 RCS 命令体必须是 8 个字符（RCS + 区号 + 4 字符触点号）");
        }
    }

    /// <summary>现场那两个地址的关系：只差一个位号，都必须是合法报文。</summary>
    [TestMethod]
    public void R500AndR21A_BothProduceLegalContactNumbers()
    {
        IProtocolDriver d = Driver();

        Assert.AreEqual("RCSR0500", Body(d.BuildReadFrame("R500", 1)),
            "R500 读不了的根因就在这里：旧实现发的是 5 位的 RCSR00500");
        Assert.AreEqual("RCSR021A", Body(d.BuildReadFrame("R21A", 1)),
            "R21A 原先能读通纯属末位恰好是字母，修好之后要保持不变");
    }

    /// <summary>位地址不论请求多少字节都走 RCS——数据区只由地址决定。</summary>
    [TestMethod]
    public void BitContact_IgnoresRequestedLength()
    {
        IProtocolDriver d = Driver();
        foreach (int len in new[] { 1, 2, 4, 8 })
        {
            Assert.AreEqual("RCSR0500", Body(d.BuildReadFrame("R500", len)),
                "位地址读几个字节都是一个点，不能因为长度变成按字读");
        }
    }

    // =========================================================================
    // 触点区按字：RCC / WCC
    // =========================================================================

    /// <summary>按字访问触点区用 RCC：区号 + 起始 4 位 + 结束 4 位。</summary>
    /// <remarks>
    /// 旧实现把 WR 当成数据区，发的是 <c>RDW0005000050</c>——
    /// RD 的区号只有 D（DT），没有 W，这条帧任何 PLC 都不认。
    /// 按字读继电器的正确命令是 RCC，区号仍是 R。
    /// </remarks>
    [TestMethod]
    [DataRow("WR50", 2, "RCCR00500050", DisplayName = "WR50 一个字 = R500～R50F")]
    [DataRow("WR50", 4, "RCCR00500051", DisplayName = "WR50 两个字")]
    [DataRow("WX1",  2, "RCCX00010001", DisplayName = "WX1 = X10～X1F")]
    [DataRow("WY3",  2, "RCCY00030003", DisplayName = "WY3")]
    [DataRow("WL0",  2, "RCCL00000000", DisplayName = "WL0")]
    [DataRow("W50",  2, "RCCR00500050", DisplayName = "W50 旧写法等同 WR50")]
    public void ContactWordRead_UsesRcc(string address, int length, string expected)
    {
        Assert.AreEqual(expected, Body(Driver().BuildReadFrame(address, length)));
    }

    /// <summary>按字写触点区用 WCC，数据低字节先出。</summary>
    [TestMethod]
    public void ContactWordWrite_UsesWcc_LowByteFirst()
    {
        // payload 是大端 0x3412；MEWTOCOL 线上低字节先出 → 文本 "1234"
        Assert.AreEqual("WCCR005000501234",
            Body(Driver().BuildWriteFrame("WR50", new byte[] { 0x34, 0x12 })));

        Assert.AreEqual("WCCR0050005112348001",
            Body(Driver().BuildWriteFrame("WR50", new byte[] { 0x34, 0x12, 0x01, 0x80 })));
    }

    /// <summary>RCC 响应与 RD 一样：每字 4 位十六进制、低字节先出。</summary>
    [TestMethod]
    public void ContactWordResponse_IsLowByteFirst()
    {
        OperationResult<byte[]> r =
            MewtocolFrame.ParseReadContactWordsResponse(Response("%01$RC3412"), wordCount: 1, expectedStation: 1);

        Assert.IsTrue(r.Success, r.ErrorMessage);
        CollectionAssert.AreEqual(new byte[] { 0x12, 0x34 }, r.Value,
            "线上 3412 低字节先出，交出去要是大端 0x1234");
    }

    // =========================================================================
    // 数据区：RD / WD
    // =========================================================================

    /// <summary>数据区的区号是 D，范围是 5 位起始 + 5 位结束，区号只出现一次。</summary>
    [TestMethod]
    [DataRow("DT100", 2, "RDD0010000100", DisplayName = "DT100 一个字")]
    [DataRow("DT100", 4, "RDD0010000101", DisplayName = "DT100 两个字")]
    [DataRow("D100",  4, "RDD0010000101", DisplayName = "D100 旧写法等同 DT100")]
    [DataRow("DT0",   2, "RDD0000000000", DisplayName = "DT0")]
    public void DataWordRead_UsesRd(string address, int length, string expected)
    {
        Assert.AreEqual(expected, Body(Driver().BuildReadFrame(address, length)));
    }

    /// <summary>写数据区用 WD，数据低字节先出。</summary>
    [TestMethod]
    public void DataWordWrite_UsesWd_LowByteFirst()
    {
        Assert.AreEqual("WDD00100001003412",
            Body(Driver().BuildWriteFrame("DT100", new byte[] { 0x12, 0x34 })));
    }

    // =========================================================================
    // 只读区
    // =========================================================================

    /// <summary>X 由现场接线驱动，T / C 触点由定时器/计数器指令驱动，写它们没有意义。</summary>
    /// <remarks>
    /// 本地拒绝而不是发出去让 PLC 回一个 <c>!60</c>：
    /// 错误信息能说清是「这个区不能写」，操作员不用拿着错误码去猜。
    /// </remarks>
    [TestMethod]
    [DataRow("X5",   DisplayName = "X 外部输入触点")]
    [DataRow("T100", DisplayName = "T 定时器触点")]
    [DataRow("C20",  DisplayName = "C 计数器触点")]
    public void ReadOnlyAreas_RejectWrite(string address)
    {
        OperationResult<byte[]> r = Driver().BuildWriteFrame(address, new byte[] { 1 });

        Assert.IsFalse(r.Success, $"{address} 是只读区，不该构出写帧");
        StringAssert.Contains(r.ErrorMessage, "只读", "错误信息要点明这是只读区");
    }

    /// <summary>可写区照旧能写，别把闸关得太宽。</summary>
    [TestMethod]
    public void WritableAreas_StillWrite()
    {
        IProtocolDriver d = Driver();
        Assert.AreEqual("WCSR05001", Body(d.BuildWriteFrame("R500", new byte[] { 1 })));
        Assert.AreEqual("WCSY00030", Body(d.BuildWriteFrame("Y3",   new byte[] { 0 })));
        Assert.AreEqual("WCSL001F1", Body(d.BuildWriteFrame("L1F",  new byte[] { 1 })));
    }

    // =========================================================================
    // 站号
    // =========================================================================

    /// <summary>站号按两位十进制写进帧头，1-99 逐个核对。</summary>
    /// <remarks>
    /// 这里曾经按十六进制写：站号 23 发出的是 <c>%17#</c>。
    /// 站号 1 时两种写法恰好一样，所以单站现场永远看不出来；
    /// <b>站号 ≥ 10 的多站 RS-485 上，整条路由会读写到另一个物理站</b>——
    /// 而且那个站多半真的存在、真的会应答，于是全程 Success = true，
    /// 读回来的是别人的寄存器。这种错一旦发生没有任何报错能提示，所以不抽样，99 个全走。
    /// </remarks>
    [TestMethod]
    public void Station_IsTwoDecimalDigits_ForEveryValidStation()
    {
        for (int station = 1; station <= 99; station++)
        {
            IProtocolDriver d = new MewtocolProtocolDriverFactory()
                .CreateDriver(new ProtocolDriverContext { Station = station.ToString() });

            OperationResult<byte[]> frame = d.BuildReadFrame("DT100", 2);
            Assert.IsTrue(frame.Success, frame.ErrorMessage);

            string text = Encoding.ASCII.GetString(frame.Value);
            Assert.AreEqual($"%{station:D2}#", text[..4], $"站号 {station} 的帧头不对");

            // BCC 的计算范围含帧头，站号变了 BCC 必须跟着变
            Assert.AreEqual(Bcc(text[..^3]), text[^3..^1],
                $"站号 {station} 的 BCC 没把帧头一起算进去");
        }
    }

    /// <summary>
    /// 别的站的应答必须拒收。
    /// </summary>
    /// <remarks>
    /// <b>MEWTOCOL 没有事务 ID</b>，响应与请求之间没有任何配对凭据。
    /// 共享 RS-485 上一旦错位，另一台 PLC 的应答会被整条当成本站的数据收下——
    /// 帧是完整的，BCC 也是对的，校验和拦不住，界面上还标着成功。
    /// 帧头里的站号是这条链路上唯一能用来配对的东西。
    /// </remarks>
    [TestMethod]
    public void ResponseFromAnotherStation_IsRejected()
    {
        // 问的是 01 站，回来的是 02 站的应答：帧完整、BCC 正确
        OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(
            Response("%02$RD3412"), wordCount: 1, expectedStation: 1);

        Assert.IsFalse(r.Success, "别站的应答不能当成本站的寄存器值收下");
        Assert.AreEqual(KernelErrorCode.ProtocolError, r.ErrorCode,
            "对方答了话，链路是通的，只是答话的不是我们问的那台——与 Modbus 侧核 Unit ID 同档");
        StringAssert.Contains(r.ErrorMessage, "站号不匹配");
        StringAssert.Contains(r.ErrorMessage, "02", "错误信息要写出对方的站号");
    }

    /// <summary>别站的<b>错误</b>应答也要报成串站，不能说成「本站返回了错误」。</summary>
    [TestMethod]
    public void ErrorResponseFromAnotherStation_IsNotBlamedOnOurDevice()
    {
        OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(
            Response("%02!60"), wordCount: 1, expectedStation: 1);

        Assert.IsFalse(r.Success);
        StringAssert.Contains(r.ErrorMessage, "站号不匹配");
        Assert.DoesNotContain("设备返回错误", r.ErrorMessage,
            "别人家的 !60 不该被报成本站的参数错误——查错方向会整个跑偏");
    }

    /// <summary>1-99 每个站都要认得出串站的应答，不是只有 1 站有这道闸。</summary>
    [TestMethod]
    public void StationMismatch_IsCaughtForEveryStation()
    {
        for (int station = 1; station <= 99; station++)
        {
            byte me    = (byte)station;
            byte other = (byte)(station == 99 ? 1 : station + 1);

            Assert.IsTrue(
                MewtocolFrame.ParseReadDataResponse(
                    Response($"%{station:D2}$RD3412"), 1, me).Success,
                $"{station} 站自己的应答应当收下");

            Assert.IsFalse(
                MewtocolFrame.ParseReadDataResponse(
                    Response($"%{other:D2}$RD3412"), 1, me).Success,
                $"{station} 站不该收下 {other} 站的应答");
        }
    }

    /// <summary>写响应同样核站号。</summary>
    /// <remarks>
    /// 写错站比读错站更糟：读错只是看到别人的值，写错是把值真的落到了另一台 PLC 上，
    /// 而且是落完之后才可能发现。
    /// </remarks>
    [TestMethod]
    public void WriteResponse_StationIsChecked()
    {
        Assert.IsTrue(
            MewtocolFrame.ParseWriteResponse(Response("%17$WD"), expectedStation: 17).Success);
        Assert.IsFalse(
            MewtocolFrame.ParseWriteResponse(Response("%17$WD"), expectedStation: 1).Success,
            "问的是 01 站，17 站的写应答不能当成本站写成功");
    }

    /// <summary>EE 是规范里的全局站号，不是串站，放行。</summary>
    [TestMethod]
    public void GlobalStationEe_IsAccepted()
    {
        Assert.IsTrue(
            MewtocolFrame.ParseReadDataResponse(
                Response("%EE$RD3412"), wordCount: 1, expectedStation: 23).Success,
            "EE 是全局站号，不能当成串站拒掉");
    }

    /// <summary>站号缺失或越界时回落到 1，帧头是 %01#，不能让整条路由不可用。</summary>
    [TestMethod]
    public void Station_OutOfRangeOrMissing_FallsBackToOne()
    {
        foreach (string raw in new[] { "", "   ", "0", "100", "abc" })
        {
            IProtocolDriver d = new MewtocolProtocolDriverFactory()
                .CreateDriver(new ProtocolDriverContext { Station = raw });

            OperationResult<byte[]> frame = d.BuildReadFrame("DT100", 2);
            Assert.IsTrue(frame.Success, frame.ErrorMessage);
            Assert.StartsWith("%01#", Encoding.ASCII.GetString(frame.Value),
                $"站号原文 '{raw}' 应回落到 1");
        }

        // 整个 Context 都没传时同样回落到 1
        OperationResult<byte[]> noContext =
            new MewtocolProtocolDriverFactory().CreateDriver(null).BuildReadFrame("DT100", 2);
        Assert.IsTrue(noContext.Success, noContext.ErrorMessage);
        Assert.StartsWith("%01#", Encoding.ASCII.GetString(noContext.Value));
    }

    // =========================================================================
    // 非法写法
    // =========================================================================

    /// <summary>认不出的写法必须报错，不能猜一个地址出来。</summary>
    [TestMethod]
    [DataRow("R10000",   "太长",     DisplayName = "触点号超过 4 个字符")]
    [DataRow("R1A3",     "十进制",   DisplayName = "字号部分含字母")]
    [DataRow("R+50",     "合法字符", DisplayName = "带正号")]
    [DataRow("R",        "缺少",     DisplayName = "只有区号")]
    [DataRow("DT",       "字号",     DisplayName = "DT 没跟字号")]
    [DataRow("DT100000", "字号",     DisplayName = "DT 字号超过 5 位")]
    [DataRow("Q5",       "区号",     DisplayName = "没有这个区")]
    [DataRow("",         "为空",     DisplayName = "空地址")]
    public void MalformedAddress_FailsWithReason(string address, string hint)
    {
        OperationResult<byte[]> r = Driver().BuildReadFrame(address, 1);

        Assert.IsFalse(r.Success, $"{address} 不是合法地址，必须拒绝");
        StringAssert.Contains(r.ErrorMessage, hint,
            $"{address} 的错误信息要指出问题所在，实际是：{r.ErrorMessage}");
    }

    /// <summary>站号前缀已废弃，必须明确拒绝。</summary>
    [TestMethod]
    public void StationPrefix_StillRejected()
    {
        OperationResult<byte[]> r = Driver().BuildReadFrame("07:DT100", 2);

        Assert.IsFalse(r.Success);
        StringAssert.Contains(r.ErrorMessage, "站号");
    }

    // =========================================================================
    // 单帧容量
    // =========================================================================

    /// <summary>读上限 27 个字、写上限 24 个字，都是从「'%' 帧最长 118 字符」算出来的。</summary>
    /// <remarks>
    /// 这里曾经写的是 128 个字，和协议本身的 118 字符无关：
    /// 读 28 个字会构出一条 PLC 答不全的请求，现场看到的是莫名其妙的超时。
    /// </remarks>
    [TestMethod]
    public void WordCount_CappedByPercentFrameCapacity()
    {
        IProtocolDriver d = Driver();

        Assert.IsTrue(d.BuildReadFrame("DT100", MewtocolLimits.MaxReadWords * 2).Success,
            $"{MewtocolLimits.MaxReadWords} 个字应当允许");
        Assert.IsFalse(d.BuildReadFrame("DT100", (MewtocolLimits.MaxReadWords + 1) * 2).Success,
            $"超过 {MewtocolLimits.MaxReadWords} 个字的读必须当场拒绝，而不是发出去等超时");

        Assert.IsTrue(d.BuildWriteFrame("DT100", new byte[MewtocolLimits.MaxWriteWords * 2]).Success,
            $"{MewtocolLimits.MaxWriteWords} 个字应当允许");
        Assert.IsFalse(
            d.BuildWriteFrame("DT100", new byte[(MewtocolLimits.MaxWriteWords + 1) * 2]).Success,
            $"超过 {MewtocolLimits.MaxWriteWords} 个字的写必须当场拒绝");

        // 按字访问触点区用的是同一套上限
        Assert.IsTrue(d.BuildReadFrame("WR50", MewtocolLimits.MaxReadWords * 2).Success);
        Assert.IsFalse(d.BuildReadFrame("WR50", (MewtocolLimits.MaxReadWords + 1) * 2).Success);
    }

    /// <summary>构出来的帧一律塞得进一个 '%' 帧。</summary>
    [TestMethod]
    public void BuiltFrames_FitInPercentFrame()
    {
        IProtocolDriver d = Driver();

        foreach (int words in new[] { 1, 2, 13, MewtocolLimits.MaxReadWords })
        {
            AssertFits(d.BuildReadFrame("DT100", words * 2));
            AssertFits(d.BuildReadFrame("WR50",  words * 2));
        }
        foreach (int words in new[] { 1, 2, 13, MewtocolLimits.MaxWriteWords })
        {
            AssertFits(d.BuildWriteFrame("DT100", new byte[words * 2]));
            AssertFits(d.BuildWriteFrame("WR50",  new byte[words * 2]));
        }

        static void AssertFits(OperationResult<byte[]> frame)
        {
            Assert.IsTrue(frame.Success, frame.ErrorMessage);
            Assert.IsLessThanOrEqualTo(
                MewtocolLimits.MaxPercentFrameChars, frame.Value.Length,
                $"帧长 {frame.Value.Length} 超过 '%' 帧上限 {MewtocolLimits.MaxPercentFrameChars}");
        }
    }

    /// <summary>读到区尾之外必须报错，而不是发一条结束地址溢出的帧。</summary>
    [TestMethod]
    public void RangeEnd_MustStayInsideArea()
    {
        IProtocolDriver d = Driver();

        Assert.IsTrue(d.BuildReadFrame("WR9999", 2).Success, "刚好读到区尾最后一个字是允许的");
        Assert.IsFalse(d.BuildReadFrame("WR9999", 4).Success, "再往后一个字就出区了，必须拒绝");
        Assert.IsFalse(d.BuildReadFrame("DT99999", 4).Success);
    }

    // =========================================================================
    // 响应解析
    // =========================================================================

    /// <summary>规范允许用 <c>!!</c> 占位表示本帧不校验，不能把它当成设备错误。</summary>
    /// <remarks>
    /// 旧实现判错误用的是 <c>resp.IndexOf('!')</c>——只要帧里哪儿出现 '!' 就报设备错误。
    /// 于是一条读成功的 <c>%01$RD1234!!</c> 会被报成「MEWTOCOL error !」。
    /// 现在按位置判：第 4 个字符才是类型标志。
    /// </remarks>
    [TestMethod]
    public void ChecksumPlaceholderBang_IsNotADeviceError()
    {
        foreach (string placeholder in new[] { "**", "!!" })
        {
            byte[] frame = Encoding.ASCII.GetBytes("%01$RD1234" + placeholder + "\r");
            OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(frame, wordCount: 1, expectedStation: 1);

            Assert.IsTrue(r.Success, $"{placeholder} 是免校验占位，不该报错：{r.ErrorMessage}");
            CollectionAssert.AreEqual(new byte[] { 0x34, 0x12 }, r.Value);
        }
    }

    /// <summary>数据段少一个字必须报错，不许把 BCC 的两位凑成数据。</summary>
    /// <remarks>
    /// 旧实现是「把标记之后所有十六进制字符收起来再截断」。
    /// BCC 本身也是两位十六进制，一直在被收进来，只是恰好被截掉；
    /// 设备少答一个字时，截断就会把校验和当成寄存器值交出去，还标着成功。
    /// </remarks>
    [TestMethod]
    public void ShortDataSegment_IsRejected_NotPaddedWithBcc()
    {
        // 请求两个字，设备只答了一个字
        OperationResult<byte[]> r =
            MewtocolFrame.ParseReadDataResponse(Response("%01$RD3412"), wordCount: 2, expectedStation: 1);

        Assert.IsFalse(r.Success, "数据少了一个字就不能当成功——交出去的会是 BCC");
        StringAssert.Contains(r.ErrorMessage, "数据段");
    }

    /// <summary>设备返回的错误码原样报出来，2 位与 4 位都要能认。</summary>
    [TestMethod]
    [DataRow("%01!41",   "41",   DisplayName = "MEWTOCOL-COM 的 2 位错误码")]
    [DataRow("%01!60",   "60",   DisplayName = "参数错误")]
    [DataRow("%01!0121", "0121", DisplayName = "FP7 一系的 4 位错误码")]
    public void DeviceErrorCode_IsReportedVerbatim(string body, string expectedCode)
    {
        OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(Response(body), wordCount: 1, expectedStation: 1);

        Assert.IsFalse(r.Success);
        StringAssert.Contains(r.ErrorMessage, expectedCode,
            $"要把设备返回的错误码 {expectedCode} 原样报上来，实际：{r.ErrorMessage}");
    }

    /// <summary>多帧应答本插件不处理，要说清而不是拿半截数据当结果。</summary>
    [TestMethod]
    public void MultiFrameResponse_IsReportedAsUnsupported()
    {
        // 多帧应答的中间帧以 '&' 收尾
        byte[] frame = Encoding.ASCII.GetBytes("%01$RD3412&\r");
        OperationResult<byte[]> r = MewtocolFrame.ParseReadDataResponse(frame, wordCount: 1, expectedStation: 1);

        Assert.IsFalse(r.Success);
        StringAssert.Contains(r.ErrorMessage, "多帧");
    }

    /// <summary>单点读的响应值只能是 0 或 1。</summary>
    [TestMethod]
    public void ContactResponse_OnlyAcceptsZeroOrOne()
    {
        CollectionAssert.AreEqual(
            new byte[] { 1 },
            MewtocolFrame.ParseReadContactResponse(Response("%01$RC1"), expectedStation: 1).Value);
        CollectionAssert.AreEqual(
            new byte[] { 0 },
            MewtocolFrame.ParseReadContactResponse(Response("%01$RC0"), expectedStation: 1).Value);

        Assert.IsFalse(MewtocolFrame.ParseReadContactResponse(Response("%01$RC7"), expectedStation: 1).Success,
            "0 / 1 之外的值说明帧没对上，不能当成 false 交出去");
    }
}
