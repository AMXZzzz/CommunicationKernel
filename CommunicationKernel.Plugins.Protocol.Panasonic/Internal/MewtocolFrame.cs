// -----------------------------------------------------------------------------
// 文件: MewtocolFrame.cs
// 层级: Plugins / Panasonic / Internal
// 作用: 松下 MEWTOCOL-COM 帧构建与响应解析工具。
// 协议帧格式（ASCII，串口与 TCP 完全一致）:
//   请求：% + SS + # + CommandBody + BCC + CR
//   响应：% + SS + $ + ResponseBody + BCC + CR  （成功）
//         % + SS + ! + ErrorCode    + BCC + CR  （错误）
//   SS  = 站号（两位十进制 ASCII，01-99；站号 23 写作 "23"，不是十六进制的 "17"）
//   BCC = 从帧头 '%' 起、到 BCC 之前为止全部字符的 XOR（2 位十六进制）
// 命令:
//   RCS/WCS  单触点读写      区号 + 4 字符触点号（3 位十进制字号 + 1 位十六进制位号）
//   RCC/WCC  触点区按字读写  区号 + 起始字号(4) + 结束字号(4)
//   RD /WD   数据区按字读写  区号 + 起始字号(5) + 结束字号(5)
// 数据字节序:
//   MEWTOCOL 每个字低字节在前（小端），十六进制文本里也是低字节先出现。
//   解析时需 SwapBytes 转换为大端（.NET 标准）。
// 说明:
//   协议帧细节仅在本文件内可见，外层禁止感知任何协议语义。
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;

namespace CommunicationKernel.Plugins.Protocol.Panasonic.Internal;

/// <summary>
/// MEWTOCOL 的单帧容量上限，全部由「'%' 帧最长 118 个字符」这一条推出来。
/// </summary>
/// <remarks>
/// MEWTOCOL 的 <c>%</c> 帧（含帧头 <c>%</c> 与结尾 CR）最长 118 个字符，
/// 超出的传输要改用 <c>&lt;</c> 扩展帧或多帧应答——两者本插件都不处理。
/// 所以上限不是随手取的余量，而是算出来的：
/// <list type="bullet">
///   <item>读应答 <c>%SS$RD</c> + 4n + BCC + CR = 9 + 4n ≤ 118 → n ≤ 27</item>
///   <item>写请求 <c>%SS#WDD</c> + 5 + 5 + 4n + BCC + CR = 20 + 4n ≤ 118 → n ≤ 24</item>
///   <item>写请求 <c>%SS#WCC</c> + 区号 + 4 + 4 + 4n + BCC + CR = 19 + 4n ≤ 118 → n ≤ 24</item>
/// </list>
/// <para>
/// 这里曾经写的是 128 个字——那是按「传输层单帧 1024 字节」反推的余量，
/// 跟协议本身的 118 字符无关。后果是读 28 个字以上就构出一条 PLC 答不全的请求，
/// 现场看到的是莫名其妙的超时或半截数据，错误信息完全指不到真实原因。
/// </para>
/// </remarks>
internal static class MewtocolLimits
{
    /// <summary>'%' 帧的最大长度（含帧头 '%' 与结尾 CR）。</summary>
    internal const int MaxPercentFrameChars = 118;

    /// <summary>单次读取的最大字数（RD / RCC 共用，受应答帧长度限制）。</summary>
    internal const int MaxReadWords = 27;

    /// <summary>单次写入的最大字数（WD / WCC 共用，受请求帧长度限制）。</summary>
    internal const int MaxWriteWords = 24;
}

/// <summary>
/// MEWTOCOL 帧工具，构建 ASCII 请求并解析 ASCII 响应。
/// </summary>
internal static class MewtocolFrame
{
    /// <summary>成功响应里数据区读的标记。</summary>
    private const string DataMarker = "$RD";

    /// <summary>成功响应里触点读的标记（单点与按字共用）。</summary>
    private const string ContactMarker = "$RC";

    /// <summary>BCC 占的字符数，永远是帧尾 CR 之前的最后两位。</summary>
    private const int BccChars = 2;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // -------------------------------------------------------------------------
    // 帧构建：读
    // -------------------------------------------------------------------------

    /// <summary>构建读单触点（RCS）请求帧。</summary>
    /// <param name="addr">已解析的地址（Access = Bit）。</param>
    internal static OperationResult<byte[]> BuildReadContact(MewtocolAddressInfo addr)
    {
        OperationResult<string> contact = FormatContact(addr);
        return contact.Success
            ? Frame(addr.Station, "RCS" + contact.Value)
            : OperationResult<byte[]>.Fail(contact.ErrorMessage, contact.ErrorCode);
    }

    /// <summary>构建触点区按字读（RCC）请求帧。</summary>
    /// <param name="addr">已解析的地址（Access = ContactWord）。</param>
    /// <param name="wordCount">要读取的字数（1 字 = 16 点 = 2 字节）。</param>
    internal static OperationResult<byte[]> BuildReadContactWords(
        MewtocolAddressInfo addr, int wordCount)
    {
        OperationResult<string> range = FormatContactRange(addr, wordCount, MewtocolLimits.MaxReadWords);
        return range.Success
            ? Frame(addr.Station, "RCC" + range.Value)
            : OperationResult<byte[]>.Fail(range.ErrorMessage, range.ErrorCode);
    }

    /// <summary>构建读数据区（RD）请求帧。</summary>
    /// <param name="addr">已解析的地址（Access = DataWord）。</param>
    /// <param name="wordCount">要读取的字数（1 字 = 2 字节）。</param>
    internal static OperationResult<byte[]> BuildReadData(MewtocolAddressInfo addr, int wordCount)
    {
        OperationResult<string> range = FormatDataRange(addr, wordCount, MewtocolLimits.MaxReadWords);
        return range.Success
            ? Frame(addr.Station, "RD" + range.Value)
            : OperationResult<byte[]>.Fail(range.ErrorMessage, range.ErrorCode);
    }

    // -------------------------------------------------------------------------
    // 帧构建：写
    // -------------------------------------------------------------------------

    /// <summary>构建写单触点（WCS）请求帧。</summary>
    internal static OperationResult<byte[]> BuildWriteContact(MewtocolAddressInfo addr, bool value)
    {
        OperationResult writable = CheckWritable(addr.Area);
        if (!writable.Success)
            return OperationResult<byte[]>.Fail(writable.ErrorMessage, writable.ErrorCode);

        OperationResult<string> contact = FormatContact(addr);
        return contact.Success
            ? Frame(addr.Station, "WCS" + contact.Value + (value ? "1" : "0"))
            : OperationResult<byte[]>.Fail(contact.ErrorMessage, contact.ErrorCode);
    }

    /// <summary>构建触点区按字写（WCC）请求帧。</summary>
    /// <param name="addr">已解析的地址（Access = ContactWord）。</param>
    /// <param name="words">要写入的字数组（大端，网络字节序）。</param>
    internal static OperationResult<byte[]> BuildWriteContactWords(
        MewtocolAddressInfo addr, ushort[] words)
    {
        OperationResult writable = CheckWritable(addr.Area);
        if (!writable.Success)
            return OperationResult<byte[]>.Fail(writable.ErrorMessage, writable.ErrorCode);

        OperationResult<string> range =
            FormatContactRange(addr, words.Length, MewtocolLimits.MaxWriteWords);
        if (!range.Success)
            return OperationResult<byte[]>.Fail(range.ErrorMessage, range.ErrorCode);

        return Frame(addr.Station, "WCC" + range.Value + HexWords(words));
    }

    /// <summary>构建写数据区（WD）请求帧。</summary>
    /// <param name="addr">已解析的地址（Access = DataWord）。</param>
    /// <param name="words">要写入的字数组（大端，网络字节序）。</param>
    internal static OperationResult<byte[]> BuildWriteData(MewtocolAddressInfo addr, ushort[] words)
    {
        OperationResult writable = CheckWritable(addr.Area);
        if (!writable.Success)
            return OperationResult<byte[]>.Fail(writable.ErrorMessage, writable.ErrorCode);

        OperationResult<string> range =
            FormatDataRange(addr, words.Length, MewtocolLimits.MaxWriteWords);
        if (!range.Success)
            return OperationResult<byte[]>.Fail(range.ErrorMessage, range.ErrorCode);

        return Frame(addr.Station, "WD" + range.Value + HexWords(words));
    }

    // -------------------------------------------------------------------------
    // 响应解析
    // -------------------------------------------------------------------------

    /// <summary>
    /// 解析读单触点（RCS）响应，返回布尔字节（0x00 或 0x01）。
    /// </summary>
    /// <param name="responseBytes">响应字节。</param>
    /// <param name="expectedStation">本路由请求的站号，用于核对应答来自同一个站。</param>
    internal static OperationResult<byte[]> ParseReadContactResponse(
        byte[] responseBytes, byte expectedStation)
    {
        string resp = Decode(responseBytes);

        OperationResult pre = Precheck(resp, expectedStation);
        if (!pre.Success) return OperationResult<byte[]>.Fail(pre.ErrorMessage, pre.ErrorCode);

        // 响应体：%SS$RC + '0' / '1' + BCC + CR
        string body = TrimFrame(resp);
        int    idx  = body.IndexOf(ContactMarker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return OperationResult<byte[]>.Fail(
                $"触点读响应里找不到 {ContactMarker}：{resp}", KernelErrorCode.ProtocolError);

        // 标记之后应当只有一个值字符，再就是 BCC
        int p = idx + ContactMarker.Length;
        if (body.Length - p - BccChars != 1)
            return OperationResult<byte[]>.Fail(
                $"触点读响应在 {ContactMarker} 与 BCC 之间应当只有 1 个字符，" +
                $"实际 {body.Length - p - BccChars} 个：{resp}", KernelErrorCode.ProtocolError);

        char v = body[p];
        if (v is not ('0' or '1'))
            return OperationResult<byte[]>.Fail(
                $"触点读响应的值应为 0 或 1，实际 {v}：{resp}", KernelErrorCode.ProtocolError);

        return OperationResult<byte[]>.Ok(new[] { v == '1' ? (byte)1 : (byte)0 });
    }

    /// <summary>
    /// 解析触点区按字读（RCC）响应，返回大端字节数组（每 2 字节 1 个字）。
    /// </summary>
    /// <param name="responseBytes">响应字节。</param>
    /// <param name="wordCount">期望字数。</param>
    /// <param name="expectedStation">本路由请求的站号，用于核对应答来自同一个站。</param>
    internal static OperationResult<byte[]> ParseReadContactWordsResponse(
        byte[] responseBytes, int wordCount, byte expectedStation)
        => ParseReadWordsResponse(responseBytes, wordCount, ContactMarker, expectedStation);

    /// <summary>
    /// 解析读数据区（RD）响应，返回大端字节数组（每 2 字节 1 个寄存器，高字节在前）。
    /// </summary>
    /// <param name="responseBytes">响应字节。</param>
    /// <param name="wordCount">期望字数。</param>
    /// <param name="expectedStation">本路由请求的站号，用于核对应答来自同一个站。</param>
    internal static OperationResult<byte[]> ParseReadDataResponse(
        byte[] responseBytes, int wordCount, byte expectedStation)
        => ParseReadWordsResponse(responseBytes, wordCount, DataMarker, expectedStation);

    /// <summary>
    /// 解析写响应（WCS / WCC / WD）：验 BCC → 核站号 → 看错误标志。
    /// </summary>
    /// <param name="responseBytes">响应字节。</param>
    /// <param name="expectedStation">本路由请求的站号，用于核对应答来自同一个站。</param>
    internal static OperationResult ParseWriteResponse(byte[] responseBytes, byte expectedStation)
        => Precheck(Decode(responseBytes), expectedStation);

    /// <summary>
    /// 按字读响应的公共解析：标记之后取 <paramref name="wordCount"/> × 4 个十六进制字符。
    /// </summary>
    /// <remarks>
    /// 数据段的长度<b>必须刚好等于</b>请求的字数，不多不少。
    /// <para>
    /// 这里曾经的写法是「从标记之后把所有十六进制字符都收起来，再截到需要的长度」。
    /// BCC 本身也是两位十六进制，于是它一直在被收进来，只是恰好被截掉；
    /// 一旦设备少答了一个字，截断就会把 BCC 的两位<b>补成数据</b>——
    /// 读到的是校验和，还标着成功。少答一个字必须报错，不能凑。
    /// </para>
    /// </remarks>
    private static OperationResult<byte[]> ParseReadWordsResponse(
        byte[] responseBytes, int wordCount, string marker, byte expectedStation)
    {
        string resp = Decode(responseBytes);

        OperationResult pre = Precheck(resp, expectedStation);
        if (!pre.Success) return OperationResult<byte[]>.Fail(pre.ErrorMessage, pre.ErrorCode);

        string body = TrimFrame(resp);
        int    idx  = body.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return OperationResult<byte[]>.Fail(
                $"按字读响应里找不到 {marker}：{resp}", KernelErrorCode.ProtocolError);

        int need  = wordCount * 4;
        int start = idx + marker.Length;
        int avail = body.Length - start - BccChars;   // 末两位是 BCC，不是数据
        if (avail != need)
            return OperationResult<byte[]>.Fail(
                $"按字读响应的数据段是 {avail} 个字符，按请求的 {wordCount} 个字应为 {need} 个：{resp}",
                KernelErrorCode.ProtocolError);

        string hex = body.Substring(start, need);

        // 每字 4 个十六进制字符，MEWTOCOL 低字节先出 → SwapBytes 转大端
        byte[] result = new byte[wordCount * 2];
        for (int i = 0; i < wordCount; i++)
        {
            if (!ushort.TryParse(hex.AsSpan(i * 4, 4), NumberStyles.HexNumber, Inv, out ushort raw))
                return OperationResult<byte[]>.Fail(
                    $"按字读响应的数据段含非十六进制字符：{resp}", KernelErrorCode.ProtocolError);

            ushort big = SwapBytes(raw);   // 转为大端
            result[i * 2]     = (byte)(big >> 8);
            result[i * 2 + 1] = (byte)(big & 0xFF);
        }
        return OperationResult<byte[]>.Ok(result);
    }

    /// <summary>
    /// 响应的统一前置检查：验 BCC → 核站号 → 判错误标志。
    /// </summary>
    /// <remarks>
    /// <b>三步的顺序都不能动。</b>
    /// <list type="number">
    ///   <item>
    ///     先验 BCC：帧若已被干扰损坏，里面自称的站号和错误码同样不可信——
    ///     把损坏帧里的 <c>!42</c> 当成设备的真实答复，会把线路问题报成设备问题。
    ///   </item>
    ///   <item>
    ///     再核站号：串错站的应答<b>本身是一条完好的帧</b>，BCC 当然对得上，
    ///     只有比对站号才认得出来。放在错误码判断之前，是因为别人家的
    ///     <c>!60</c> 不该被报成「本站返回了参数错误」。
    ///   </item>
    ///   <item>最后才看 '$' / '!'。</item>
    /// </list>
    /// </remarks>
    private static OperationResult Precheck(string resp, byte expectedStation)
    {
        OperationResult bcc = VerifyBcc(resp);
        if (!bcc.Success) return bcc;

        OperationResult station = VerifyStation(resp, expectedStation);
        if (!station.Success) return station;

        return CheckError(resp);
    }

    /// <summary>
    /// 核对应答帧头里的站号与本路由请求的站号是否一致。
    /// </summary>
    /// <remarks>
    /// <b>MEWTOCOL 没有事务 ID</b>，响应与请求之间没有任何配对凭据——
    /// 共享 RS-485 上一旦错位，另一台 PLC 的应答会被整条当成本站的数据收下：
    /// 帧完整、BCC 也对，校验和拦不住，界面上还标着成功。
    /// 帧头里的站号是这条链路上唯一能用来配对的东西，必须核。
    /// <para>
    /// 与 Modbus 侧 <c>ModbusTcpFraming</c> 核对响应 Unit ID 是同一件事，
    /// 错误码也取同一个 <see cref="KernelErrorCode.ProtocolError"/>：
    /// 对方答了话，链路是通的，只是答话的不是我们要问的那台。
    /// </para>
    /// </remarks>
    private static OperationResult VerifyStation(string resp, byte expectedStation)
    {
        string body = TrimFrame(resp);

        // 形态不足以取出站号：交给 CheckError 去给更准确的报错
        if (body.Length < 3 || (body[0] != '%' && body[0] != '<')) return OperationResult.Ok;

        string got  = body[1..3];
        string want = expectedStation.ToString("D2", Inv);

        if (string.Equals(got, want, StringComparison.Ordinal)) return OperationResult.Ok;

        // EE 是规范里的「全局站号」。本插件从不往外发 EE，所以收到它说明
        // 对方选择用全局地址应答，不是串站——放行，但不拿它当配对凭据。
        if (string.Equals(got, "EE", StringComparison.OrdinalIgnoreCase)) return OperationResult.Ok;

        return OperationResult.Fail(
            $"站号不匹配：请求的是 {want} 站，应答帧头写的是 {got}。" +
            "MEWTOCOL 没有事务 ID，共享 RS-485 上这通常是另一台 PLC 的应答串了进来；" +
            "不拦住它就会把别人的寄存器当成本站的值读回来。",
            KernelErrorCode.ProtocolError);
    }

    // -------------------------------------------------------------------------
    // 内部辅助：帧
    // -------------------------------------------------------------------------

    /// <summary>构建完整 MEWTOCOL 帧：% + SS + # + CommandBody + BCC + CR。</summary>
    /// <remarks>
    /// <b>BCC 的计算范围含帧头 '%'。</b>规范原文是「从帧头 % 起、到 BCC 之前为止
    /// 全部 ASCII 字符的水平奇偶校验（XOR）」——'%' 是被算进去的。
    /// <para>
    /// 这里曾经漏掉 '%'，只对 <c>SS + # + 命令体</c> 求 XOR。
    /// 后果是每一帧的校验和都恰好差一个 0x25，PLC 一律以
    /// <c>%01!40</c>（error 40: BCC error）拒收，任何读写都做不成。
    /// 而且这个错误在自测里发现不了——我们自己发、自己算，两边同样漏掉 '%'，
    /// 只有接上真 PLC 才暴露。
    /// </para>
    /// <para>
    /// <b>站号按两位十进制写入，不是十六进制。</b>站号 23 发出的是 <c>%23#</c>，不是 <c>%17#</c>。
    /// 这里曾经写的是 <c>ToString("X2")</c>，注释里还把取值范围记成「2 位十六进制 01-63」——
    /// 「01-63」这个说法其实来自欧姆龙另一套协议的文档，不是 MEWTOCOL 的。
    /// 站号 1 时两种写法恰好一样，所以单站现场永远看不出来；
    /// <b>站号 ≥ 10 的多站 RS-485 上，整条路由会读写到另一个物理站</b>——
    /// 而且对方多半真的存在、真的会应答，于是全程 Success = true，读回来的是别人的寄存器。
    /// </para>
    /// </remarks>
    private static OperationResult<byte[]> Frame(byte station, string commandBody)
    {
        // 先拼出待校验的完整前缀（含 '%'），再对它整体求 BCC
        string checkedPart = "%" + station.ToString("D2", Inv) + "#" + commandBody;
        string full        = checkedPart + CalcBcc(checkedPart) + "\r";

        // 最后一道闸：构出来的帧必须塞得进一个 '%' 帧。
        // 各命令自己的字数上限已经先拦过一遍，这里兜住「算漏了某个命令」的情况——
        // 发一条超长帧出去，现场看到的只会是超时。
        if (full.Length > MewtocolLimits.MaxPercentFrameChars)
            return OperationResult<byte[]>.Fail(
                $"构出的 MEWTOCOL 帧有 {full.Length} 个字符，超过 '%' 帧上限 " +
                $"{MewtocolLimits.MaxPercentFrameChars}，请缩小单次读写的范围。",
                KernelErrorCode.InvalidArgument);

        return OperationResult<byte[]>.Ok(Encoding.ASCII.GetBytes(full));
    }

    /// <summary>
    /// 计算 BCC：对传入字符串的全部字符求 XOR，输出两位大写十六进制。
    /// </summary>
    /// <param name="checkedPart">
    /// 待校验部分，<b>必须含帧头 '%'</b>，且不含 BCC 与结尾 CR。
    /// </param>
    internal static string CalcBcc(string checkedPart)
    {
        byte x = 0;
        foreach (char c in checkedPart) x ^= (byte)c;
        return x.ToString("X2", Inv);
    }

    /// <summary>把字数组转成 MEWTOCOL 的十六进制文本（每字 4 位，低字节先出）。</summary>
    private static string HexWords(ushort[] words)
    {
        var sb = new StringBuilder(words.Length * 4);
        foreach (ushort w in words)
            sb.Append(SwapBytes(w).ToString("X4", Inv));
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // 内部辅助：地址格式化
    // -------------------------------------------------------------------------

    /// <summary>
    /// 格式化单触点编号（RCS / WCS 使用）：区号 + 4 个字符。
    /// </summary>
    /// <remarks>
    /// X / Y / R / L 是「3 位十进制字号 + 1 位十六进制位号」，
    /// T / C 是 4 位十进制触点号。<b>一律 4 个字符</b>，多一位少一位都会被回 <c>!41</c>。
    /// <para>
    /// 这里曾经有一条按 5 位十进制输出的分支（<c>R + Index.ToString("D5")</c>），
    /// 它<b>根本产生不了合法的 RCS 触点号</b>——凡是走到那条分支的地址都发坏帧。
    /// </para>
    /// </remarks>
    private static OperationResult<string> FormatContact(MewtocolAddressInfo addr)
    {
        OperationResult<char> letter = ContactLetter(addr.Area);
        if (!letter.Success)
            return OperationResult<string>.Fail(letter.ErrorMessage, letter.ErrorCode);

        // T / C：触点号就是定时器/计数器编号，4 位十进制，没有位号
        if (addr.Area.IsPointNumbered())
            return OperationResult<string>.Ok(letter.Value + addr.Index.ToString("D4", Inv));

        return OperationResult<string>.Ok(
            letter.Value +
            addr.Index.ToString("D3", Inv) +
            addr.BitIndex.ToString("X1", Inv));
    }

    /// <summary>
    /// 格式化触点区的字范围（RCC / WCC 使用）：区号一次 + 起始 4 位 + 结束 4 位。
    /// </summary>
    private static OperationResult<string> FormatContactRange(
        MewtocolAddressInfo addr, int wordCount, int maxWords)
    {
        OperationResult<char> letter = ContactLetter(addr.Area);
        if (!letter.Success)
            return OperationResult<string>.Fail(letter.ErrorMessage, letter.ErrorCode);

        OperationResult range = CheckRange(
            addr, wordCount, maxWords, MewtocolAddress.MaxPointIndex, "W" + addr.Area);
        if (!range.Success)
            return OperationResult<string>.Fail(range.ErrorMessage, range.ErrorCode);

        int end = addr.Index + wordCount - 1;
        return OperationResult<string>.Ok(
            $"{letter.Value}{addr.Index.ToString("D4", Inv)}{end.ToString("D4", Inv)}");
    }

    /// <summary>
    /// 格式化数据区的字范围（RD / WD 使用）：区号一次 + 起始 5 位 + 结束 5 位。
    /// </summary>
    /// <remarks>
    /// 官方帧是 <c>RDD0040000401</c>（DT400–DT401），不是 <c>RDD00400D00401</c>。
    /// 区号插两次会让结束地址含字母，从站回 <c>!41</c> 格式错误。
    /// </remarks>
    private static OperationResult<string> FormatDataRange(
        MewtocolAddressInfo addr, int wordCount, int maxWords)
    {
        OperationResult<char> code = DataAreaCode(addr.Area);
        if (!code.Success)
            return OperationResult<string>.Fail(code.ErrorMessage, code.ErrorCode);

        OperationResult range = CheckRange(
            addr, wordCount, maxWords, MewtocolAddress.MaxDataWordIndex, addr.Area.ToString());
        if (!range.Success)
            return OperationResult<string>.Fail(range.ErrorMessage, range.ErrorCode);

        int end = addr.Index + wordCount - 1;
        return OperationResult<string>.Ok(
            $"{code.Value}{addr.Index.ToString("D5", Inv)}{end.ToString("D5", Inv)}");
    }

    /// <summary>
    /// 取字区在帧里的区号字母。
    /// </summary>
    /// <remarks>
    /// 区号字母和区名不是一回事，这是最容易想当然的一处：
    /// LD 的区号是 <c>L</c>、FL 是 <c>F</c>、SV 是 <c>S</c>、EV 是 <c>K</c>，DT 是 <c>D</c>。
    /// 「EV 的区号是 K」没有任何助记可言，只能照手册抄。
    /// </remarks>
    private static OperationResult<char> DataAreaCode(MewtocolArea area) => area switch
    {
        MewtocolArea.DT => OperationResult<char>.Ok('D'),
        MewtocolArea.LD => OperationResult<char>.Ok('L'),
        MewtocolArea.FL => OperationResult<char>.Ok('F'),
        MewtocolArea.SV => OperationResult<char>.Ok('S'),
        MewtocolArea.EV => OperationResult<char>.Ok('K'),
        _               => OperationResult<char>.Fail(
            $"{area.DisplayName()} 不是字区，不能用 RD / WD 访问。",
            KernelErrorCode.InvalidArgument),
    };

    /// <summary>字数与结束字号的共同校验。</summary>
    private static OperationResult CheckRange(
        MewtocolAddressInfo addr, int wordCount, int maxWords, int maxIndex, string label)
    {
        if (wordCount < 1)
            return OperationResult.Fail(
                $"字数必须大于 0，实际 {wordCount}", KernelErrorCode.InvalidArgument);

        if (wordCount > maxWords)
            return OperationResult.Fail(
                $"单次最多 {maxWords} 个字（{maxWords * 2} 字节），本次 {wordCount} 个。" +
                $"MEWTOCOL 的 '%' 帧最长 {MewtocolLimits.MaxPercentFrameChars} 个字符，" +
                "再多就装不下了，请拆成多条变量。",
                KernelErrorCode.InvalidArgument);

        int end = addr.Index + wordCount - 1;
        if (end > maxIndex)
            return OperationResult.Fail(
                $"{label}{addr.Index} 起算 {wordCount} 个字会读到 {label}{end}，" +
                $"超出本区上限 {label}{maxIndex}。",
                KernelErrorCode.InvalidArgument);

        return OperationResult.Ok;
    }

    /// <summary>取触点区在帧里的区号字母。</summary>
    private static OperationResult<char> ContactLetter(MewtocolArea area) => area switch
    {
        MewtocolArea.X => OperationResult<char>.Ok('X'),
        MewtocolArea.Y => OperationResult<char>.Ok('Y'),
        MewtocolArea.R => OperationResult<char>.Ok('R'),
        MewtocolArea.L => OperationResult<char>.Ok('L'),
        MewtocolArea.T => OperationResult<char>.Ok('T'),
        MewtocolArea.C => OperationResult<char>.Ok('C'),
        _              => OperationResult<char>.Fail(
            $"{area.DisplayName()} 不是触点区，不能用 RCS / RCC 访问。",
            KernelErrorCode.InvalidArgument),
    };

    /// <summary>可写性校验，写命令构帧前统一走这里。</summary>
    private static OperationResult CheckWritable(MewtocolArea area)
        => area.IsWritable()
            ? OperationResult.Ok
            : OperationResult.Fail(
                $"{area.DisplayName()}是只读区，不能写。" +
                (area == MewtocolArea.X
                    ? "X 的状态由现场接线决定。"
                    : "T / C 触点的状态由定时器/计数器指令决定。"),
                KernelErrorCode.InvalidArgument);

    // -------------------------------------------------------------------------
    // 内部辅助：校验与错误
    // -------------------------------------------------------------------------

    /// <summary>
    /// 校验响应帧的 BCC。
    /// </summary>
    /// <remarks>
    /// <b>不校验的后果是静默读到错值。</b>此前解析响应时把 BCC 当尾部垃圾直接丢掉
    /// （代码里写的是"忽略 BCC 和 CR"），于是 RS-485 线上被噪声打翻一位的响应，
    /// 会被当作有效数据接受、标成成功送到界面上。而现场恰恰是长线缆、
    /// 变频器旁边这类环境——校验和存在的全部意义就是拦住这种帧。
    /// <para>
    /// 校验范围与 <see cref="CalcBcc"/> 一致：从帧头 <c>%</c> 起、到 BCC 之前，含 <c>%</c>。
    /// </para>
    /// </remarks>
    /// <param name="resp">已解码的响应文本，可能带结尾 CR。</param>
    /// <returns>校验通过、或帧形态不足以校验时返回成功；确实不匹配时返回协议错误。</returns>
    private static OperationResult VerifyBcc(string resp)
    {
        if (string.IsNullOrEmpty(resp)) return OperationResult.Ok;

        // 去掉结尾的 CR / LF / 空白，BCC 是它们之前的最后两个字符
        string body = TrimFrame(resp);

        // % + SS + 至少一个内容字符 + BCC(2) 才谈得上校验
        if (body.Length < 6 || body[0] != '%') return OperationResult.Ok;

        string bcc = body[^2..];

        // 规范允许用 ** / !! 表示本帧不做校验
        if (bcc is "**" or "!!") return OperationResult.Ok;

        // 末两位不是十六进制：属于"认不出格式"，交给后续内容解析给更准确的报错，
        // 而不是在这里含糊地报一句校验失败
        if (!IsHexPair(bcc)) return OperationResult.Ok;

        string expected = CalcBcc(body[..^2]);
        if (string.Equals(expected, bcc, StringComparison.OrdinalIgnoreCase))
            return OperationResult.Ok;

        // 提示语<b>不预设介质</b>。此前只写「多为串口干扰或接线问题，可降低波特率
        // 或缩短线缆」——而这条协议同样跑在 TCP 上，那里有自己的校验和，
        // 线路把一位翻掉几乎不可能。照着这句去查网线，方向就完全错了。
        //
        // TCP 上出现 BCC 不符，绝大多数是<b>对方把校验算错了</b>。
        // 最常见的一种写法错误直接点名：BCC 要从帧头 '%' 起算，漏掉它
        // 会让每一帧都差一个固定值。
        return OperationResult.Fail(
            $"MEWTOCOL BCC 校验失败：帧内 {bcc}，按内容应为 {expected}。" +
            "串口链路上多为干扰或接线问题，可降低波特率、缩短线缆后重试；" +
            "TCP 链路上线路出错的可能极低，应查对方是不是把 BCC 算错了" +
            "（最常见是漏了帧头 '%' 没参与异或）。",
            KernelErrorCode.ProtocolError);
    }

    /// <summary>判断字符串是否为两位十六进制数字。</summary>
    /// <param name="s">待判断的字符串。</param>
    /// <returns>长度为 2 且两位都是 0-9/A-F/a-f 时为 true。</returns>
    private static bool IsHexPair(string s) =>
        s.Length == 2 && Uri.IsHexDigit(s[0]) && Uri.IsHexDigit(s[1]);

    /// <summary>
    /// 判断响应是成功帧还是错误帧。
    /// </summary>
    /// <remarks>
    /// <b>按位置判，不搜 '!'。</b>帧形态是固定的：<c>% + SS + ($|!) + …</c>，
    /// 所以第 4 个字符就是类型标志。
    /// <para>
    /// 这里曾经写的是 <c>resp.IndexOf('!')</c>——只要帧里任何位置出现 '!' 就报设备错误。
    /// 而规范允许用 <c>!!</c> 占位表示「本帧不校验」，于是一条正常的
    /// <c>%01$RD1234!!</c> 会被判成「MEWTOCOL error !:未知错误码」。
    /// 读成功了，却报了个错。
    /// </para>
    /// </remarks>
    private static OperationResult CheckError(string resp)
    {
        if (string.IsNullOrEmpty(resp))
            return OperationResult.Fail("MEWTOCOL 响应为空", KernelErrorCode.ProtocolError);

        string body = TrimFrame(resp);

        // 多帧应答的中间帧以 '&' 收尾。本插件只收单帧——
        // 读写范围已经按 '%' 帧上限拦过，真走到这里说明对方的分帧口径与我们不同。
        if (body.Length > 0 && body[^1] == '&')
            return OperationResult.Fail(
                "设备用多帧应答（帧尾是 '&'），本插件只处理单帧。" +
                $"请把单次读写缩到 {MewtocolLimits.MaxReadWords} 个字以内。",
                KernelErrorCode.ProtocolError);

        // % + SS + 类型标志，至少 4 个字符
        if (body.Length < 4)
            return OperationResult.Fail(
                $"MEWTOCOL 响应太短，不成帧：{resp}", KernelErrorCode.ProtocolError);

        char type = body[3];
        if (type == '$') return OperationResult.Ok;

        if (type != '!')
            return OperationResult.Fail(
                $"MEWTOCOL 响应的第 4 个字符应为 '$'（成功）或 '!'（错误），实际 {type}：{resp}",
                KernelErrorCode.ProtocolError);

        // 错误帧：% + SS + ! + 错误码 + BCC。
        // 错误码取 '!' 之后、BCC 之前的全部字符，不写死位数：
        // MEWTOCOL-COM 的 '%' 帧是 2 位（!41），FP7 一系的 4 位（!0121）也能原样报出来。
        string code = body.Length > 6 ? body[4..^2] : body[4..];
        return OperationResult.Fail(
            $"MEWTOCOL 设备返回错误 {code}：{MapErrorCode(code)}", KernelErrorCode.ProtocolError);
    }

    /// <summary>去掉帧尾的 CR / LF / 空白 / NUL。</summary>
    private static string TrimFrame(string resp) => resp.TrimEnd('\r', '\n', ' ', '\0');

    /// <summary>低字节/高字节互换（MEWTOCOL 字节序转换）。</summary>
    private static ushort SwapBytes(ushort value)
        => (ushort)((value >> 8) | (value << 8));

    /// <summary>将响应字节解码为 ASCII 字符串。</summary>
    private static string Decode(byte[] bytes)
        => bytes is null or { Length: 0 }
            ? string.Empty
            : Encoding.ASCII.GetString(bytes).Trim('\0');

    /// <summary>
    /// 映射 MEWTOCOL-COM 错误码（手册 !NN）。
    /// </summary>
    /// <remarks>
    /// 只收录 <c>%</c> 帧的 2 位错误码。认不出的码原样报出来，不猜——
    /// FP7 一系用的是 4 位码（<c>!0121</c>），猜错比如实报出来更误导人。
    /// </remarks>
    private static string MapErrorCode(string code) => code.Trim().ToUpperInvariant() switch
    {
        "26" => "站号设置错误（Unit number setting error）",
        "40" => "BCC 校验错误（BCC error）——对方算出的校验和与帧里的不符",
        "41" => "格式错误（Format error）——命令体的格式不对，最常见是触点号/字号位数不对",
        "42" => "设备不支持这条命令（Command not supported）",
        "43" => "多帧处理错误（Multiframe process error）",
        "60" => "参数错误（Parameter error）",
        "61" => "数据错误（Data error）——区号、编号、长度或范围有问题",
        "62" => "登录数超限（Registration overflow）",
        "63" => "PLC 运行模式不允许（PLC mode error）",
        "64" => "外部存储器错误（External memory error）",
        "65" => "被保护（Protection error）",
        "66" => "地址错误（Address error）——这个编号在本机上不存在",
        _    => "未收录的错误码，请对照 PLC 手册",
    };
}
