// -----------------------------------------------------------------------------
// 文件: FpStringCodecTests.cs
// 层级: 测试
// 作用: 锁住松下 FP 的 STRING 型编解码——长度头、占用字数、字内字符顺序。
//
// 背景:
//   通用的 String 类型读松下是错的，而且错得不显眼：
//     1. 字符两两颠倒。插件已把每个字统一成大端（数值类型必须这样），
//        于是 "AB" 读出来是 "BA"。这个颠倒靠设备字节序扳不回来——
//        松下设备必须配 CDAB（32 位数值要它），而 String 的解码只认 BADC/DCBA。
//     2. 不认长度头。松下 STRING[n] 前面有 2 个字：最大字节数、当前字节数。
//        通用 String 会把这 4 个字节当正文，读出两个乱码字符，
//        而且不知道真实长度在哪截断，后面跟着一串残留。
//
//   两条都不会报错，只是值不对——所以必须由用例钉死，
//   尤其是「字符对要换回来」的方向，自己编自己解是对称的，错了也看不出来，
//   因此这里有一条用真实 MEWTOCOL 应答帧走完整条链路的用例。
// -----------------------------------------------------------------------------

using System;
using System.Text;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.Plugins.Protocol.Panasonic.Internal;

namespace CommunicationKernel.Tests;

[TestClass]
public class FpStringCodecTests
{
    // =========================================================================
    // 占用字数：松下官方公式 2 字（头） + ⌈n/2⌉ 字
    // =========================================================================

    /// <summary>STRING[n] 占几个 DT。34 → 19 是官方帮助里的算例。</summary>
    [TestMethod]
    [DataRow(34, 19, DisplayName = "STRING[34] = 2 + 17 = 19 个 DT")]
    [DataRow(32, 18, DisplayName = "STRING[32] = 2 + 16 = 18 个 DT（库里最常用）")]
    [DataRow(20, 12, DisplayName = "STRING[20] = 2 + 10 = 12 个 DT")]
    [DataRow(1, 3, DisplayName = "奇数向上取整：STRING[1] 也要占满一个字")]
    [DataRow(0, 2, DisplayName = "空串仍有长度头")]
    public void FpStringWords_MatchesPanasonicFormula(int maxBytes, int words)
    {
        Assert.AreEqual(words, ValueCodec.FpStringWords(maxBytes));
        Assert.AreEqual(words * 2, ValueCodec.FpStringBytes(maxBytes));
    }

    /// <summary>
    /// 声明长度 → 线上字节数：只有 StringFp 要多读长度头。
    /// </summary>
    /// <remarks>
    /// 漏掉这 4 个字节不会报错，只会把末尾两个字符吃掉——
    /// 正是那种「读成功了但内容不全」最难查的症状。
    /// </remarks>
    [TestMethod]
    public void ReadLength_OnlyFpStringAddsTheHeader()
    {
        Assert.AreEqual(38, ValueCodec.ReadLength("StringFp", 34), "STRING[34] 要读 19 个字");
        Assert.AreEqual(34, ValueCodec.ReadLength("String", 34), "通用文本原样透传");
        Assert.AreEqual(16, ValueCodec.ReadLength("Hex", 16), "Hex 原样透传");
        Assert.AreEqual(2, ValueCodec.ReadLength("Int16", 2), "定长类型原样透传");
    }

    /// <summary>没填长度时用默认的 STRING[32]，而不是当成 0 个字节。</summary>
    [TestMethod]
    public void ReadLength_MissingLength_FallsBackToDefault()
    {
        Assert.AreEqual(ValueCodec.FpStringBytes(32), ValueCodec.ReadLength("StringFp", 0));
    }

    /// <summary>变长类型是三种，少一种就会出现「长度框不让填」。</summary>
    [TestMethod]
    public void VariableLength_CoversAllThreeTextTypes()
    {
        Assert.IsTrue(ValueCodec.IsVariableLength("String"));
        Assert.IsTrue(ValueCodec.IsVariableLength("StringFp"));
        Assert.IsTrue(ValueCodec.IsVariableLength("Hex"));
        Assert.IsFalse(ValueCodec.IsVariableLength("Int16"));
    }

    // =========================================================================
    // 解码
    // =========================================================================

    /// <summary>
    /// 按当前字节数截断，并把字内的两个字符换回来。
    /// </summary>
    /// <remarks>
    /// 入参是插件交出来的样子：每个字已经是大端。
    /// 字符区 42 41 = 'B''A'，还原后才是 "AB"。
    /// </remarks>
    [TestMethod]
    public void Decode_UsesCurrentLength_AndUnswapsCharPairs()
    {
        // STRING[8]，当前 5 字节，内容 ABCDE
        byte[] data =
        {
            0x00, 0x08,             // 最大 8 字节
            0x00, 0x05,             // 当前 5 字节
            0x42, 0x41,             // B A  → AB
            0x44, 0x43,             // D C  → CD
            0x00, 0x45,             // 0 E  → E + 填充
        };

        Assert.AreEqual("ABCDE", ValueCodec.Decode(data, "StringFp"));
    }

    /// <summary>当前字节数为 0 时是空串，不是把保留区整段当内容。</summary>
    [TestMethod]
    public void Decode_EmptyString_IsEmpty()
    {
        byte[] data = { 0x00, 0x08, 0x00, 0x00, 0x58, 0x58, 0x58, 0x58 };
        Assert.AreEqual(string.Empty, ValueCodec.Decode(data, "StringFp"));
    }

    /// <summary>
    /// 长度头不合理时摆原始字节，不按它截一段出来。
    /// </summary>
    /// <remarks>
    /// 地址指错一个字，解出来的「当前字节数」就是个任意数。
    /// 按它截出一段乱码会让人以为读到了东西，
    /// 把地址错当成编码错去查——所以宁可把原始字节摆出来。
    /// </remarks>
    [TestMethod]
    [DataRow(new byte[] { 0x00, 0x08, 0x00, 0x20, 0x41, 0x42 },
        DisplayName = "当前数大于保留数")]
    [DataRow(new byte[] { 0xFF, 0xFF, 0x00, 0x02, 0x41, 0x42 },
        DisplayName = "保留数超 32767")]
    public void Decode_ImplausibleHeader_FallsBackToHex(byte[] data)
    {
        string text = ValueCodec.Decode(data, "StringFp");
        Assert.AreEqual(BitConverter.ToString(data).Replace('-', ' '), text,
            "长度头不可信时应当摆原始字节");
    }

    /// <summary>读回来不足 4 字节时说清楚，不越界。</summary>
    [TestMethod]
    public void Decode_ShorterThanHeader_SaysSo()
    {
        string text = ValueCodec.Decode(new byte[] { 0x00, 0x08 }, "StringFp");
        StringAssert.Contains(text, "长度头");
    }

    /// <summary>
    /// 当前字节数大于实际读回的字节数时按实际截断，不越界。
    /// </summary>
    /// <remarks>
    /// 变量上的长度填小了就会这样：头里写着 20 字节，只读回来 3 个字的字符区。
    /// </remarks>
    [TestMethod]
    public void Decode_DeclaredShorterThanActual_ClampsToWhatWasRead()
    {
        byte[] data = { 0x00, 0x20, 0x00, 0x14, 0x42, 0x41, 0x44, 0x43 };
        Assert.AreEqual("ABCD", ValueCodec.Decode(data, "StringFp"));
    }

    // =========================================================================
    // 编码
    // =========================================================================

    /// <summary>写出去的字节：长度头 + 换过序的字符区，整段按声明长度补零。</summary>
    [TestMethod]
    public void Encode_WritesHeaderAndSwappedChars_PaddedToDeclaredSize()
    {
        Assert.IsTrue(
            ValueCodec.TryEncode("ABCDE", "StringFp", 8, out byte[] data, out string err), err);

        CollectionAssert.AreEqual(
            new byte[]
            {
                0x00, 0x08,     // 最大 8
                0x00, 0x05,     // 当前 5
                0x42, 0x41,     // B A
                0x44, 0x43,     // D C
                0x00, 0x45,     // 0 E
                0x00, 0x00,     // 余下补零，清掉上一条更长内容的残留
            },
            data);
    }

    /// <summary>编码再解码必须回到原文。</summary>
    [TestMethod]
    [DataRow("", DisplayName = "空串")]
    [DataRow("A", DisplayName = "单字符（奇数）")]
    [DataRow("SN20261106-0001", DisplayName = "条码")]
    [DataRow("中", DisplayName = "UTF-8 汉字占 3 字节（奇数）")]
    public void Encode_ThenDecode_RoundTrips(string text)
    {
        Assert.IsTrue(
            ValueCodec.TryEncode(text, "StringFp", 32, out byte[] data, out string err), err);
        Assert.AreEqual(text, ValueCodec.Decode(data, "StringFp"));
    }

    /// <summary>
    /// 文本装不下时报错，不静默截断。
    /// </summary>
    /// <remarks>
    /// 截断了还报成功，操作员会以为整条都写进去了——
    /// 条码少几位，追溯时才发现，那时现场早已过去几百块板。
    /// </remarks>
    [TestMethod]
    public void Encode_TooLong_FailsInsteadOfTruncating()
    {
        Assert.IsFalse(
            ValueCodec.TryEncode("ABCDEFGHI", "StringFp", 8, out _, out string err));
        StringAssert.Contains(err, "STRING[8]");
    }

    /// <summary>汉字按 UTF-8 的字节数算，并且在报错时说明白。</summary>
    [TestMethod]
    public void Encode_ChineseCountsAsThreeBytes()
    {
        Assert.IsFalse(
            ValueCodec.TryEncode("一二三", "StringFp", 8, out _, out string err));
        StringAssert.Contains(err, "9 字节");
        StringAssert.Contains(err, "汉字");
    }

    /// <summary>
    /// WPF 的写入管线只调 TryEncodeValue，文本类型也必须走得通。
    /// </summary>
    /// <remarks>
    /// 这里原本没有文本分支，于是桌面版下拉里选得到 String，
    /// 一写就报「不支持的数据类型」。
    /// </remarks>
    [TestMethod]
    public void TryEncodeValue_AcceptsTextTypes()
    {
        Assert.IsTrue(
            ValueCodec.TryEncodeValue("AB", "StringFp", 4, out byte[] fp, out string e1), e1);
        Assert.AreEqual("AB", ValueCodec.Decode(fp, "StringFp"));

        Assert.IsTrue(
            ValueCodec.TryEncodeValue("AB", "String", 2, out byte[] plain, out string e2), e2);
        CollectionAssert.AreEqual(new byte[] { 0x41, 0x42 }, plain);

        Assert.IsTrue(
            ValueCodec.TryEncodeValue("41 42", "Hex", 0, out byte[] hex, out string e3), e3);
        CollectionAssert.AreEqual(new byte[] { 0x41, 0x42 }, hex);
    }

    // =========================================================================
    // 整条链路：真实 MEWTOCOL 应答帧 → 文本
    // =========================================================================

    /// <summary>
    /// 从设备真正会发回来的那串 ASCII，一路解到文本。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这条才证明字符对的交换方向是对的。上面那些用例自己编自己解，
    /// 方向反了也照样通过——对称的错误互相抵消，正是本项目在字节序上
    /// 栽过的同一个跟头。
    /// </para>
    /// <para>
    /// 帧里每个字是「低字节先出」的 4 个十六进制字符：
    /// DT100=0008 发 "0800"，DT102 装 'A''B' 即 0x4241 发 "4142"。
    /// </para>
    /// </remarks>
    [TestMethod]
    public void RealMewtocolResponse_DecodesToText()
    {
        // DT100..DT104：最大 8 / 当前 5 / "AB" / "CD" / "E"
        string body = "%01$RD" + "0800" + "0500" + "4142" + "4344" + "4500";
        byte[] frame = Encoding.ASCII.GetBytes(body + Bcc(body) + "\r");

        OperationResult<byte[]> parsed =
            MewtocolFrame.ParseReadDataResponse(frame, wordCount: 5, expectedStation: 1);
        Assert.IsTrue(parsed.Success, parsed.ErrorMessage);

        Assert.AreEqual("ABCDE", ValueCodec.Decode(parsed.Value, "StringFp"),
            "插件已把每个字转成大端，字符对必须在 codec 里换回来");

        // 同一段字节按通用 String 解：长度头的高字节是 00，
        // 会被当成字符串结束符，于是整条读成空串——现场看到的就是「读成功，但没内容」
        Assert.AreEqual(string.Empty, ValueCodec.Decode(parsed.Value, "String"),
            "通用 String 会被长度头里的 00 直接截断");

        // 跳过长度头再按通用 String 解，才看得到那个两两颠倒
        Assert.AreEqual("BADC", ValueCodec.Decode(parsed.Value[4..], "String"),
            "通用 String 读松下字符是两两颠倒的——这正是要单独加 StringFp 的原因");
    }

    /// <summary>XOR 校验，与插件内部算法一致。</summary>
    private static string Bcc(string checkedPart)
    {
        byte x = 0;
        foreach (char c in checkedPart) x ^= (byte)c;
        return x.ToString("X2");
    }
}
