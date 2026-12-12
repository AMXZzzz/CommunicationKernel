// -----------------------------------------------------------------------------
// 文件: MewtocolAreaSweepTests.cs
// 作用: 把每个数据区的<b>每一个地址</b>都构一遍帧，逐帧拆回来核对。
// 为什么要穷举:
//   R500 那个缺陷的要害不是「某个地址错了」，而是「末位是数字的整类地址全错」，
//   而抽样用例恰好抽的都是末位为字母的。只有把区内每个点都走一遍，
//   这种「一整类地址一起错」才藏不住。
// 怎么核对:
//   本文件自带一个独立的拆帧器（Decode），按手册的字段排布把帧拆开，
//   <b>不复用插件里的任何解析代码</b>——复用了就只能证明两边一样错。
//   每一帧都核对：帧头、BCC、命令、区号字母、各字段宽度与取值、帧长不超 118。
// 覆盖范围:
//   触点位   X / Y / R / L      字号 0-999 × 位号 0-F        = 每区 16000 个点
//   触点点号 T / C              触点号 0-9999                = 每区 10000 个点
//   触点按字 WX / WY / WR / WL  字号 0-9999                  = 每区 10000 个字
//   字区     DT / LD / FL / SV / EV  字号 0-99999            = 每区 100000 个字
//   另单列现场机型的实际范围：R0-R512F、特殊 R9000-R910F、DT0-DT32765、特殊 DT90000-DT90511。
// 区号字母的出处:
//   DT→D、LD→L、FL→F、SV→S、EV→K。区名与帧内区号不是一回事，
//   「EV 的区号是 K」没有助记可言，只能照手册抄。
// -----------------------------------------------------------------------------

using System;
using System.Text;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Plugins.Protocol.Panasonic;
using CommunicationKernel.Plugins.Protocol.Panasonic.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CommunicationKernel.Tests;

[TestClass]
public class MewtocolAreaSweepTests
{
    // =========================================================================
    // 夹具：独立拆帧器
    // =========================================================================

    private static IProtocolDriver Driver() =>
        new MewtocolProtocolDriverFactory().CreateDriver(
            new ProtocolDriverContext { Station = "1" });

    /// <summary>
    /// 把一条请求帧按手册排布拆开，顺带核对帧头、BCC 与帧长。
    /// </summary>
    /// <returns>命令体（'#' 之后、BCC 之前的全部字符）。</returns>
    private static string Decode(OperationResult<byte[]> frame, string what)
    {
        if (!frame.Success) Assert.Fail($"{what} 没能构出帧：{frame.ErrorMessage}");

        string text = Encoding.ASCII.GetString(frame.Value);

        if (text.Length > MewtocolLimits.MaxPercentFrameChars)
            Assert.Fail($"{what} 的帧有 {text.Length} 个字符，超过 '%' 帧上限");
        if (text.Length < 8 || text[0] != '%' || text[3] != '#' || text[^1] != '\r')
            Assert.Fail($"{what} 的帧形态不对：{text}");

        // BCC 含帧头 '%'，范围到 BCC 之前
        string checkedPart = text[..^3];
        byte   x           = 0;
        foreach (char c in checkedPart) x ^= (byte)c;
        string expected = x.ToString("X2");
        if (!string.Equals(expected, text[^3..^1], StringComparison.Ordinal))
            Assert.Fail($"{what} 的 BCC 是 {text[^3..^1]}，按内容应为 {expected}：{text}");

        return text[4..^3];
    }

    /// <summary>只在不相等时才拼错误信息——穷举用例里逐条格式化会慢得没必要。</summary>
    private static void Same(string expected, string actual, string what)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            Assert.Fail($"{what}：期望命令体 {expected}，实际 {actual}");
    }

    /// <summary>把触点号写成用户常用的短写法：去掉前导 0，全 0 时留一个。</summary>
    private static string Short(char area, string canonical)
    {
        string trimmed = canonical.TrimStart('0');
        return area + (trimmed.Length == 0 ? "0" : trimmed);
    }

    /// <summary>
    /// 短写法是否撞上了区名。
    /// </summary>
    /// <remarks>
    /// 全协议里只有一个：链接继电器字 0 的 D 位，短写法正好是 <c>LD</c>，
    /// 而 LD 又是链接寄存器的区名。这一个由
    /// <see cref="AmbiguousLd_IsRejectedInsteadOfGuessed"/> 单独管，穷举这边跳过它。
    /// </remarks>
    private static bool CollidesWithAreaName(string shortForm) =>
        string.Equals(shortForm, "LD", StringComparison.Ordinal);

    // =========================================================================
    // 触点位：X / Y / R / L
    // =========================================================================

    /// <summary>
    /// X / Y / R / L 的每一个点（字号 0-999 × 位号 0-F）都要构出 <c>RCS</c> + 区号 + 4 字符触点号。
    /// </summary>
    /// <remarks>
    /// 同时验「短写法与补齐写法等价」：<c>R500</c> 与 <c>R0500</c> 必须是同一条帧。
    /// 旧实现正是在短写法上翻的车——<c>R500</c> 被当成字 500。
    /// </remarks>
    [TestMethod]
    public void ContactBit_EveryPointInProtocolRange()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        foreach (char area in new[] { 'X', 'Y', 'R', 'L' })
        {
            for (int word = 0; word <= MewtocolAddress.MaxContactWordIndex; word++)
            {
                for (int bit = 0; bit <= 15; bit++)
                {
                    string point     = word.ToString("D3") + bit.ToString("X1");
                    string canonical = area + point;
                    string expected  = "RCS" + area + point;

                    Same(expected, Decode(d.BuildReadFrame(canonical, 1), canonical), canonical);

                    count++;

                    // 短写法必须落到同一个点
                    string shortForm = Short(area, point);
                    if (CollidesWithAreaName(shortForm)) continue;

                    Same(expected, Decode(d.BuildReadFrame(shortForm, 1), shortForm),
                        $"{shortForm}（应与 {canonical} 等价）");
                    count++;
                }
            }
        }

        Console.WriteLine($"触点位 X/Y/R/L：{count} 条帧逐条核对通过（每区 16000 个点，长短两种写法）");
    }

    // =========================================================================
    // 触点点号：T / C
    // =========================================================================

    /// <summary>T / C 的触点号是 4 位十进制，没有位号。</summary>
    [TestMethod]
    public void TimerCounterContact_EveryPointInProtocolRange()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        foreach (char area in new[] { 'T', 'C' })
        {
            for (int point = 0; point <= MewtocolAddress.MaxPointIndex; point++)
            {
                string addr     = area + point.ToString();
                string expected = "RCS" + area + point.ToString("D4");

                Same(expected, Decode(d.BuildReadFrame(addr, 1), addr), addr);
                count++;
            }
        }

        Console.WriteLine($"定时器/计数器触点 T/C：{count} 条帧逐条核对通过（每区 10000 个触点）");
    }

    // =========================================================================
    // 触点区按字：WX / WY / WR / WL
    // =========================================================================

    /// <summary>按字访问触点区走 <c>RCC</c>：区号 + 起始 4 位 + 结束 4 位。</summary>
    [TestMethod]
    public void ContactWord_EveryWordInProtocolRange()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        foreach (char area in new[] { 'X', 'Y', 'R', 'L' })
        {
            for (int word = 0; word <= MewtocolAddress.MaxPointIndex; word++)
            {
                string addr     = "W" + area + word;
                string expected = "RCC" + area + word.ToString("D4") + word.ToString("D4");

                Same(expected, Decode(d.BuildReadFrame(addr, 2), addr), addr);
                count++;
            }
        }

        Console.WriteLine($"触点区按字 WX/WY/WR/WL：{count} 条帧逐条核对通过（每区 10000 个字）");
    }

    // =========================================================================
    // 字区：DT / LD / FL / SV / EV
    // =========================================================================

    /// <summary>
    /// 字区走 <c>RD</c>：区号一次 + 起始 5 位 + 结束 5 位。
    /// </summary>
    /// <remarks>
    /// 区号字母不等于区名：DT→D、LD→L、FL→F、SV→S、EV→K。
    /// 这张表只能照手册抄，抄错了就是一整个区读不到。
    /// </remarks>
    [TestMethod]
    public void DataWord_EveryWordInProtocolRange()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        foreach ((string area, char code) in new[]
                 { ("DT", 'D'), ("LD", 'L'), ("FL", 'F'), ("SV", 'S'), ("EV", 'K') })
        {
            for (int word = 0; word <= MewtocolAddress.MaxDataWordIndex; word++)
            {
                string addr     = area + word;
                string expected = "RD" + code + word.ToString("D5") + word.ToString("D5");

                Same(expected, Decode(d.BuildReadFrame(addr, 2), addr), addr);
                count++;
            }
        }

        Console.WriteLine($"字区 DT/LD/FL/SV/EV：{count} 条帧逐条核对通过（每区 100000 个字）");
    }

    // =========================================================================
    // 现场机型的实际范围
    // =========================================================================

    /// <summary>
    /// 现场那台 PLC 的实际地址范围，单独列出来逐个走一遍。
    /// </summary>
    /// <remarks>
    /// 协议层面的上限（触点字号 999、字区 99999）比任何一款机型都宽，
    /// 所以插件不按机型卡范围——越界由 PLC 自己回 <c>!66</c> 地址错误。
    /// 这条用例只确认机型范围内的每个地址都落在正确的帧上。
    /// </remarks>
    [TestMethod]
    public void MachineRanges_R0ToR512F_SpecialR_DT0ToDT32765_SpecialDt()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        // R0 - R512F：内部继电器
        for (int word = 0; word <= 512; word++)
        {
            for (int bit = 0; bit <= 15; bit++)
            {
                string point = word.ToString("D3") + bit.ToString("X1");
                string addr  = Short('R', point);
                Same("RCSR" + point, Decode(d.BuildReadFrame(addr, 1), addr), addr);
                count++;
            }
        }

        // R9000 - R910F：特殊内部继电器。字号 900-910，仍在 3 位十进制之内
        for (int word = 900; word <= 910; word++)
        {
            for (int bit = 0; bit <= 15; bit++)
            {
                string point = word.ToString("D3") + bit.ToString("X1");
                string addr  = "R" + point;
                Same("RCSR" + point, Decode(d.BuildReadFrame(addr, 1), addr), addr);
                count++;
            }
        }

        // DT0 - DT32765：数据寄存器
        for (int word = 0; word <= 32765; word++)
        {
            string addr = "DT" + word;
            Same("RDD" + word.ToString("D5") + word.ToString("D5"),
                Decode(d.BuildReadFrame(addr, 2), addr), addr);
            count++;
        }

        // DT90000 - DT90511：特殊数据寄存器，和普通 DT 同一个区号
        for (int word = 90000; word <= 90511; word++)
        {
            string addr = "DT" + word;
            Same("RDD" + word.ToString("D5") + word.ToString("D5"),
                Decode(d.BuildReadFrame(addr, 2), addr), addr);
            count++;
        }

        Console.WriteLine(
            $"机型范围：{count} 条帧逐条核对通过" +
            "（R0-R512F、特殊 R9000-R910F、DT0-DT32765、特殊 DT90000-DT90511）");
    }

    // =========================================================================
    // 写帧
    // =========================================================================

    /// <summary>每个可写区的写帧也要逐个核对，别只验读。</summary>
    [TestMethod]
    public void WriteFrames_EveryAreaInProtocolRange()
    {
        IProtocolDriver d = Driver();
        int count = 0;

        // 单触点写：Y / R / L（X、T、C 只读）
        foreach (char area in new[] { 'Y', 'R', 'L' })
        {
            for (int word = 0; word <= MewtocolAddress.MaxContactWordIndex; word++)
            {
                for (int bit = 0; bit <= 15; bit++)
                {
                    string point = word.ToString("D3") + bit.ToString("X1");
                    string addr  = Short(area, point);
                    if (CollidesWithAreaName(addr)) addr = area + point;

                    Same("WCS" + area + point + "1",
                        Decode(d.BuildWriteFrame(addr, new byte[] { 1 }), addr), addr);
                    count++;
                }
            }
        }

        // 触点区按字写：WY / WR / WL
        foreach (char area in new[] { 'Y', 'R', 'L' })
        {
            for (int word = 0; word <= MewtocolAddress.MaxPointIndex; word++)
            {
                string addr = "W" + area + word;
                Same("WCC" + area + word.ToString("D4") + word.ToString("D4") + "1234",
                    Decode(d.BuildWriteFrame(addr, new byte[] { 0x34, 0x12 }), addr), addr);
                count++;
            }
        }

        // 字区写：DT / LD / FL / SV / EV
        foreach ((string area, char code) in new[]
                 { ("DT", 'D'), ("LD", 'L'), ("FL", 'F'), ("SV", 'S'), ("EV", 'K') })
        {
            for (int word = 0; word <= MewtocolAddress.MaxDataWordIndex; word++)
            {
                string addr = area + word;
                Same("WD" + code + word.ToString("D5") + word.ToString("D5") + "1234",
                    Decode(d.BuildWriteFrame(addr, new byte[] { 0x34, 0x12 }), addr), addr);
                count++;
            }
        }

        Console.WriteLine($"写帧：{count} 条逐条核对通过（WCS / WCC / WD）");
    }

    // =========================================================================
    // 边界
    // =========================================================================

    /// <summary>每个区的最后一个地址能构帧，再往前一个就必须拒绝。</summary>
    [TestMethod]
    public void AreaBoundaries_LastAddressWorks_OnePastIsRejected()
    {
        IProtocolDriver d = Driver();

        // 触点位：字号 3 位十进制，到 999F 为止
        foreach (char area in new[] { 'X', 'Y', 'R', 'L' })
        {
            Assert.IsTrue(d.BuildReadFrame($"{area}999F", 1).Success, $"{area}999F 应当可用");
            Assert.IsFalse(d.BuildReadFrame($"{area}10000", 1).Success, $"{area}10000 应当被拒");
        }

        // T / C：触点号 4 位十进制
        foreach (char area in new[] { 'T', 'C' })
        {
            Assert.IsTrue(d.BuildReadFrame($"{area}9999", 1).Success);
            Assert.IsFalse(d.BuildReadFrame($"{area}10000", 1).Success);
        }

        // 触点区按字：字号 4 位十进制
        foreach (char area in new[] { 'X', 'Y', 'R', 'L' })
        {
            Assert.IsTrue(d.BuildReadFrame($"W{area}9999", 2).Success);
            Assert.IsFalse(d.BuildReadFrame($"W{area}10000", 2).Success);
            // 读两个字会跨出区尾
            Assert.IsFalse(d.BuildReadFrame($"W{area}9999", 4).Success);
        }

        // 字区：字号 5 位十进制
        foreach (string area in new[] { "DT", "LD", "FL", "SV", "EV" })
        {
            Assert.IsTrue(d.BuildReadFrame($"{area}99999", 2).Success);
            Assert.IsFalse(d.BuildReadFrame($"{area}100000", 2).Success);
            Assert.IsFalse(d.BuildReadFrame($"{area}99999", 4).Success);
        }
    }

    /// <summary>区号字母逐个钉死：抄错一个字母就是一整个区读不到。</summary>
    [TestMethod]
    public void DataAreaCodeLetters_MatchTheManual()
    {
        IProtocolDriver d = Driver();

        Same("RDD0010000100", Decode(d.BuildReadFrame("DT100", 2), "DT100"), "DT 的区号是 D");
        Same("RDL0010000100", Decode(d.BuildReadFrame("LD100", 2), "LD100"), "LD 的区号是 L");
        Same("RDF0010000100", Decode(d.BuildReadFrame("FL100", 2), "FL100"), "FL 的区号是 F");
        Same("RDS0010000100", Decode(d.BuildReadFrame("SV100", 2), "SV100"), "SV 的区号是 S");
        Same("RDK0010000100", Decode(d.BuildReadFrame("EV100", 2), "EV100"), "EV 的区号是 K");
    }

    /// <summary>
    /// LD 要排在 L 前面匹配，否则 LD100 会被当成链接继电器。
    /// </summary>
    [TestMethod]
    public void LdPrefix_IsNotParsedAsLinkRelay()
    {
        IProtocolDriver d = Driver();

        Same("RDL0010000100", Decode(d.BuildReadFrame("LD100", 2), "LD100"), "LD100 是链接寄存器");
        Same("RCSL0100",      Decode(d.BuildReadFrame("L100", 1), "L100"),   "L100 是链接继电器");
        Same("RCSL000D",      Decode(d.BuildReadFrame("L0D", 1), "L0D"),     "L0D 是链接继电器位 D");
        Same("RDL0000000000", Decode(d.BuildReadFrame("LD0", 2), "LD0"),     "LD0 是链接寄存器 0");
    }

    /// <summary>
    /// <c>LD</c> 这两个字母本身有歧义，必须报错让人写清楚，不能替他猜一个。
    /// </summary>
    /// <remarks>
    /// 这一条是穷举扫出来的：L 区字 0 的 16 个位在 FPWIN 里就写作 L0…L9、LA…LF，
    /// 其中 <c>LD</c> 正好撞上链接寄存器的区名。
    /// 两种读法指向完全不同的东西——猜错了读回来的是另一个区的值，还标着成功。
    /// 带编号的写法都不歧义：<c>LD0</c> 只能是链接寄存器，<c>L0D</c> 只能是链接继电器。
    /// </remarks>
    [TestMethod]
    public void AmbiguousLd_IsRejectedInsteadOfGuessed()
    {
        OperationResult<byte[]> r = Driver().BuildReadFrame("LD", 1);

        Assert.IsFalse(r.Success, "LD 有歧义，必须报错而不是替用户猜一个区");
        StringAssert.Contains(r.ErrorMessage, "L0D", "错误信息要给出两种明确写法");
        StringAssert.Contains(r.ErrorMessage, "LD0", "错误信息要给出两种明确写法");
    }

    /// <summary>
    /// 程序指令与标号不是数据区，必须明确拒绝，不能猜成某个寄存器。
    /// </summary>
    /// <remarks>
    /// FPWIN 的区号下拉里和数据区列在一起的 JP / MC / LOOP / LBL / CALL 这些，
    /// 是梯形图里的指令与标号，MEWTOCOL 读不到它们。
    /// 静默猜成别的区比报错危险得多——<c>CALL5</c> 要是被当成 C 区触点，
    /// 读回来的是个毫不相干的计数器。
    /// </remarks>
    [TestMethod]
    public void ProgramInstructionLabels_AreRejected()
    {
        IProtocolDriver d = Driver();

        foreach (string label in new[]
                 { "JP5", "MC0", "MCE0", "LOOP1", "LBL2", "SSTP1", "NSTP1",
                   "NSTL1", "CSTP1", "CALL5", "SUB1", "INT0" })
        {
            OperationResult<byte[]> r = d.BuildReadFrame(label, 1);
            Assert.IsFalse(r.Success,
                $"{label} 是程序指令/标号，不是数据区，必须拒绝而不是猜成某个寄存器");
        }
    }
}
