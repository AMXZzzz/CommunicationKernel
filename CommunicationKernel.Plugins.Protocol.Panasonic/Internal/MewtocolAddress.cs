// -----------------------------------------------------------------------------
// 文件: MewtocolAddress.cs
// 层级: Plugins / Panasonic / Internal
// 作用: 松下 MEWTOCOL 地址字符串解析。
// 地址记法（与 FPWIN 里看到的写法一致，不另发明写法）:
//   触点（位）——「字号 + 末位位号」，整体就是协议里的 4 字符触点号
//     X5   / X10  / X000F    外部输入触点（现场接线驱动，只读）
//     Y3   / Y21A            外部输出触点
//     R500 / R21A            内部继电器
//     L0   / L1F             链接继电器
//     T100 / C20             定时器 / 计数器触点（触点号 4 位十进制、无位号，只读）
//   触点区按字（16 点一个字）
//     WX1 / WY3 / WR50 / WL0 X / Y / R / L 区的第 n 个字
//     W50                    旧写法，等同 WR50
//   数据区（字）
//     DT100 / D100           数据寄存器（含特殊 DT：DT90000～）
//     LD100                  链接寄存器
//     FL100                  文件寄存器
//     SV100 / EV100          定时器/计数器的设定值 / 经过值
// 不在此列:
//   JP / MC / MCE / LOOP / LBL / SSTP / NSTP / NSTL / CSTP / CALL / SUB / INT
//   这些是程序里的指令与标号，不是数据区，MEWTOCOL 读不到它们。
//   IX / IY / ID 索引寄存器暂不支持：手册里的区号没核实到，不猜。
// 说明:
//   协议地址解析属于协议语义，必须限定在插件 DLL 内部。
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;

namespace CommunicationKernel.Plugins.Protocol.Panasonic.Internal;

/// <summary>松下 MEWTOCOL 数据区分类。</summary>
internal enum MewtocolArea
{
    /// <summary>外部输入触点。</summary>
    X,

    /// <summary>外部输出触点。</summary>
    Y,

    /// <summary>内部继电器。</summary>
    R,

    /// <summary>链接继电器。</summary>
    L,

    /// <summary>定时器触点。</summary>
    T,

    /// <summary>计数器触点。</summary>
    C,

    /// <summary>数据寄存器 DT（帧内区号 D），含特殊 DT。</summary>
    DT,

    /// <summary>链接寄存器 LD（帧内区号 L）。</summary>
    LD,

    /// <summary>文件寄存器 FL（帧内区号 F）。</summary>
    FL,

    /// <summary>定时器/计数器设定值 SV（帧内区号 S）。</summary>
    SV,

    /// <summary>定时器/计数器经过值 EV（帧内区号 K）。</summary>
    EV,
}

/// <summary>
/// 访问单位。决定发哪条命令，<b>只由地址决定</b>，与请求长度无关。
/// </summary>
internal enum MewtocolAccess
{
    /// <summary>单触点：RCS / WCS。</summary>
    Bit,

    /// <summary>触点区按字：RCC / WCC。</summary>
    ContactWord,

    /// <summary>数据区按字：RD / WD。</summary>
    DataWord,
}

/// <summary>松下地址解析结果。</summary>
/// <param name="Station">站号 1-99（十进制）。</param>
/// <param name="Area">数据区。</param>
/// <param name="Access">访问单位，决定命令。</param>
/// <param name="Index">
/// 字号。<see cref="MewtocolAccess.Bit"/> 下是触点所在的字号；
/// T / C 两个区没有字/位之分，这里存的是触点号本身。
/// </param>
/// <param name="BitIndex">位号 0-15；按字访问与 T / C 触点为 -1。</param>
internal readonly record struct MewtocolAddressInfo(
    byte           Station,
    MewtocolArea   Area,
    MewtocolAccess Access,
    int            Index,
    int            BitIndex)
{
    /// <summary>是否为单触点访问（走 RCS / WCS）。</summary>
    internal bool IsBit => Access == MewtocolAccess.Bit;
}

/// <summary>数据区的固有属性，收在一处，避免散落在各个 switch 里各写一遍。</summary>
internal static class MewtocolAreaTraits
{
    /// <summary>是否为触点区（可做单点访问，也可按字访问）。</summary>
    internal static bool IsContact(this MewtocolArea area)
        => area is MewtocolArea.X or MewtocolArea.Y or MewtocolArea.R
                or MewtocolArea.L or MewtocolArea.T or MewtocolArea.C;

    /// <summary>
    /// 触点是否按「触点号」而非「字号 + 位号」编址。
    /// T / C 的触点就是定时器/计数器的编号，4 位十进制，没有位号。
    /// </summary>
    internal static bool IsPointNumbered(this MewtocolArea area)
        => area is MewtocolArea.T or MewtocolArea.C;

    /// <summary>是否可写。</summary>
    /// <remarks>
    /// X 由现场接线驱动，T / C 由定时器/计数器指令驱动——写它们在 PLC 侧没有意义，
    /// 真机一律回错误码。本地直接拒绝，错误信息能说清是「这个区不能写」，
    /// 比让操作员拿着一个 !60 去猜要有用得多。
    /// </remarks>
    internal static bool IsWritable(this MewtocolArea area)
        => area is not (MewtocolArea.X or MewtocolArea.T or MewtocolArea.C);

    /// <summary>区的中文名，只用于错误信息。</summary>
    internal static string DisplayName(this MewtocolArea area) => area switch
    {
        MewtocolArea.X  => "X 外部输入触点",
        MewtocolArea.Y  => "Y 外部输出触点",
        MewtocolArea.R  => "R 内部继电器",
        MewtocolArea.L  => "L 链接继电器",
        MewtocolArea.T  => "T 定时器触点",
        MewtocolArea.C  => "C 计数器触点",
        MewtocolArea.DT => "DT 数据寄存器",
        MewtocolArea.LD => "LD 链接寄存器",
        MewtocolArea.FL => "FL 文件寄存器",
        MewtocolArea.SV => "SV 定时器/计数器设定值",
        MewtocolArea.EV => "EV 定时器/计数器经过值",
        _               => area.ToString(),
    };
}

/// <summary>
/// MEWTOCOL 地址解析器，将字符串地址转换为结构化地址信息。
/// </summary>
internal static class MewtocolAddress
{
    /// <summary>MEWTOCOL 站号的协议缺省值（未配置站号时使用）。</summary>
    internal const byte FallbackStation = 1;

    /// <summary>触点号里字号部分的上限（3 位十进制）。</summary>
    internal const int MaxContactWordIndex = 999;

    /// <summary>T / C 触点号上限，也是触点区按字访问的字号上限（4 位十进制）。</summary>
    internal const int MaxPointIndex = 9999;

    /// <summary>数据区字号上限（5 位十进制）。</summary>
    internal const int MaxDataWordIndex = 99999;

    /// <summary>
    /// 将设备级站号原文解析为默认站号。
    /// 空值或非法值一律回落到 <see cref="FallbackStation"/>，
    /// 保证「用户没填站号」不会导致整条路由不可用。
    /// </summary>
    /// <param name="station">RegisterRoute.station 原文，可为 null / 空。</param>
    /// <returns>1-99 范围内的站号。</returns>
    internal static byte ResolveDefaultStation(string? station)
    {
        // 空站号回落到协议缺省值 1，避免整条路由因未填站号而不可用
        if (string.IsNullOrWhiteSpace(station))
            return FallbackStation;

        // MEWTOCOL 站号有效范围 1-99
        return byte.TryParse(station.Trim(), out byte parsed) && parsed is >= 1 and <= 99
            ? parsed
            : FallbackStation;
    }

    /// <summary>解析地址字符串。</summary>
    /// <param name="address">地址字符串。</param>
    /// <param name="defaultStation">
    /// 站号，来自设备级站号配置。
    /// 操作员只需填写 DT100，站号在设备表单中统一配置。
    /// </param>
    internal static OperationResult<MewtocolAddressInfo> Parse(
        string address, byte defaultStation = FallbackStation)
    {
        // 空地址无法映射到任何触点/寄存器
        if (string.IsNullOrWhiteSpace(address))
            return Fail("地址为空");

        // 去掉首尾空白后按区号前缀分流
        return DoParse(address.Trim(), defaultStation);
    }

    // ============================================================================
    // 内部解析
    // ============================================================================

    private static OperationResult<MewtocolAddressInfo> DoParse(string raw, byte defaultStation)
    {
        // 站号一律取设备级配置，地址无权覆盖
        byte station = defaultStation;

        // ── 拒绝已废弃的站号前缀 "NN:" ──
        // 站号是 RouteKey 的组成部分，一条路由标识的就是「某台设备的某个站」。
        // 允许地址覆盖会让同一条路由悄悄读写两个物理站，
        // 而路由表、状态灯与串口帧间静默全都只认一个——在共享 RS-485 上直接制造帧冲突。
        // 明确拒绝而非静默忽略：静默改变读写目标比报错危险得多。
        int colonIdx = raw.IndexOf(':');
        if (colonIdx > 0 && colonIdx <= 2 && byte.TryParse(raw[..colonIdx], out _))
        {
            return Fail(
                $"地址 {raw} 不接受站号前缀。站号是设备属性，请在设备配置的「站号」里填写；" +
                "多站链路请为每个站各建一条路由。");
        }

        // 区号匹配不区分大小写
        string a = raw.ToUpperInvariant();

        // 前缀必须「长的先试」：DT 要排在 D 前面、LD 要排在 L 前面、WR 要排在 W 前面。
        // 否则 DT100 会被 D 分支吃掉当成 T100，LD100 会被 L 分支吃掉当成链接继电器。
        if (a.StartsWith("DT", StringComparison.Ordinal))
            return ParseDataWord(station, MewtocolArea.DT, a[2..]);

        // ── "LD" 这两个字母本身是歧义的 ──
        // 既是链接寄存器的区名，又正好是 FPWIN 里链接继电器「字 0 的 D 位」的写法
        // （L 区的 L0…L9、LA…LF 就是字 0 的 16 个位）。
        // 两种读法指向完全不同的东西，所以不猜——静默改变读写目标比报错危险得多。
        // 带了编号就没有歧义：LD0 只能是链接寄存器（L 区读法会得到非十进制的字号 00D），
        // L0D 只能是链接继电器。
        if (a.Length == 2 && a[1] == 'D' && a[0] == 'L')
        {
            return Fail(
                "地址 LD 有歧义：既像链接寄存器 LD 少写了字号，" +
                "又像链接继电器 L 区字 0 的 D 位。" +
                "要读链接继电器请写 L0D，要读链接寄存器请写 LD0。");
        }

        if (a.StartsWith("LD", StringComparison.Ordinal))
            return ParseDataWord(station, MewtocolArea.LD, a[2..]);
        if (a.StartsWith("FL", StringComparison.Ordinal))
            return ParseDataWord(station, MewtocolArea.FL, a[2..]);
        if (a.StartsWith("SV", StringComparison.Ordinal))
            return ParseDataWord(station, MewtocolArea.SV, a[2..]);
        if (a.StartsWith("EV", StringComparison.Ordinal))
            return ParseDataWord(station, MewtocolArea.EV, a[2..]);

        // 触点区按字：WX / WY / WR / WL
        if (a.StartsWith("WX", StringComparison.Ordinal))
            return ParseContactWord(station, MewtocolArea.X, a[2..]);
        if (a.StartsWith("WY", StringComparison.Ordinal))
            return ParseContactWord(station, MewtocolArea.Y, a[2..]);
        if (a.StartsWith("WR", StringComparison.Ordinal))
            return ParseContactWord(station, MewtocolArea.R, a[2..]);
        if (a.StartsWith("WL", StringComparison.Ordinal))
            return ParseContactWord(station, MewtocolArea.L, a[2..]);

        // 单字母 W：旧写法，等同 WR
        if (a.StartsWith('W'))
            return ParseContactWord(station, MewtocolArea.R, a[1..]);

        // 触点区单点
        if (a.StartsWith('X')) return ParseContactBit(station, MewtocolArea.X, a[1..]);
        if (a.StartsWith('Y')) return ParseContactBit(station, MewtocolArea.Y, a[1..]);
        if (a.StartsWith('R')) return ParseContactBit(station, MewtocolArea.R, a[1..]);
        if (a.StartsWith('L')) return ParseContactBit(station, MewtocolArea.L, a[1..]);

        // 定时器 / 计数器触点：触点号 4 位十进制，没有位号
        if (a.StartsWith('T')) return ParsePoint(station, MewtocolArea.T, a[1..]);
        if (a.StartsWith('C')) return ParsePoint(station, MewtocolArea.C, a[1..]);

        // 单字母 D：旧写法，等同 DT
        if (a.StartsWith('D')) return ParseDataWord(station, MewtocolArea.DT, a[1..]);

        return Fail(
            $"认不出地址 {raw} 的区号。可用写法：触点 X5 / Y3 / R500 / L0 / T100 / C20，" +
            "触点区按字 WX1 / WY3 / WR50 / WL0，字区 DT100 / LD100 / FL100 / SV100 / EV100。" +
            "（JP、MC、LOOP、LBL、CALL 这些是程序指令与标号，不是数据区，读不到。）");
    }

    /// <summary>解析 X / Y / R / L 的单触点地址。</summary>
    /// <remarks>
    /// <b>触点号的末位永远是位号，不是字号的一部分。</b>
    /// MEWTOCOL 的触点号固定 4 个字符：3 位十进制字号 + 1 位十六进制位号（0-F）。
    /// 所以地址原文去掉区号之后<b>就是触点号本身</b>，左补 0 到 4 位即可：
    /// <c>R500</c> → <c>0500</c> 是字 50 的第 0 位，<c>R21A</c> → <c>021A</c> 是字 21 的第 10 位。
    /// <para>
    /// 这里曾经只把末位的 A-F 当位号，0-9 则连同前面一起当字号，再按 5 位十进制输出。
    /// 后果是<b>凡是末位为数字的 X / Y / R 位地址全都发坏帧</b>：
    /// R500 发出的触点号是 00500，5 个字符，PLC 回 !41 格式错误；
    /// 而 R21A 因为末位恰好是字母、走对了分支，反倒是唯一能读通的那种地址。
    /// 现场看到的是「R21A 能读、R500 读不了」，像是地址填错，其实是解析错。
    /// </para>
    /// </remarks>
    private static OperationResult<MewtocolAddressInfo> ParseContactBit(
        byte station, MewtocolArea area, string body)
    {
        if (body.Length == 0)
            return Fail($"{area.DisplayName()} 缺少触点号，例如 {area}0、{area}500、{area}21A。");

        // 触点号只能由 0-9 与 A-F 组成。先整体拦一遍，错误信息才说得清是哪个字符不对；
        // 等补 0 之后再报，给出的会是 "0+5 不是十进制数" 这种对不上原文的片段。
        foreach (char c in body)
        {
            if (!Uri.IsHexDigit(c))
                return Fail(
                    $"触点号 {area}{body} 里的 {c} 不是合法字符。" +
                    "触点号只能由 0-9 与 A-F 组成（3 位十进制字号 + 1 位十六进制位号）。");
        }

        // 多余的前导 0 一律容掉：曾经的文档把 X00005 / R0010A 这类 5-6 位写法当成合法，
        // 现在它们仍该落到同一个点上，不该因为位数校验变严而突然失效。
        string digits = body.TrimStart('0');
        if (digits.Length == 0) digits = "0";

        if (digits.Length > 4)
            return Fail(
                $"触点号 {area}{body} 太长。MEWTOCOL 的触点号固定 4 个字符" +
                $"（3 位十进制字号 + 1 位十六进制位号），最大 {area}{MaxContactWordIndex}F。");

        // 去掉前导 0 之后的部分就是触点号本身，左补 0 到 4 位
        string point    = digits.PadLeft(4, '0');
        string wordText = point[..3];
        char   bitChar  = point[3];

        if (!IsAllDecimal(wordText))
            return Fail(
                $"触点号 {area}{body} 的字号部分 {wordText} 不是十进制数。" +
                "触点号是「3 位十进制字号 + 1 位十六进制位号」，只有末位可以是 A-F。");

        int word = int.Parse(wordText, NumberStyles.None, CultureInfo.InvariantCulture);
        return Ok(station, area, MewtocolAccess.Bit, word, Uri.FromHex(bitChar));
    }

    /// <summary>解析 T / C 触点：触点号 1-4 位十进制，没有位号。</summary>
    private static OperationResult<MewtocolAddressInfo> ParsePoint(
        byte station, MewtocolArea area, string body)
    {
        if (!TryParseIndex(body, MaxPointIndex, out int point))
            return Fail(
                $"{area.DisplayName()} 的触点号是 1-4 位十进制数（最大 {MaxPointIndex}），" +
                $"实际 {area}{body}。");

        return Ok(station, area, MewtocolAccess.Bit, point, -1);
    }

    /// <summary>解析触点区按字访问（WX / WY / WR / WL）：字号 1-4 位十进制。</summary>
    private static OperationResult<MewtocolAddressInfo> ParseContactWord(
        byte station, MewtocolArea area, string body)
    {
        if (!TryParseIndex(body, MaxPointIndex, out int word))
            return Fail(
                $"{area.DisplayName()} 按字访问的字号是 1-4 位十进制数（最大 {MaxPointIndex}），" +
                $"实际 W{area}{body}。一个字 16 点：W{area}1 对应 {area}10 ～ {area}1F。");

        return Ok(station, area, MewtocolAccess.ContactWord, word, -1);
    }

    /// <summary>解析数据区（DT）：字号 1-5 位十进制。</summary>
    private static OperationResult<MewtocolAddressInfo> ParseDataWord(
        byte station, MewtocolArea area, string body)
    {
        if (!TryParseIndex(body, MaxDataWordIndex, out int word))
            return Fail(
                $"{area.DisplayName()} 的字号是 1-5 位十进制数（最大 {MaxDataWordIndex}），" +
                $"实际 {area}{body}。");

        return Ok(station, area, MewtocolAccess.DataWord, word, -1);
    }

    /// <summary>把纯十进制的编号段转成整数。</summary>
    /// <remarks>
    /// 用 <see cref="NumberStyles.None"/>：地址里不接受正负号、空白与千位分隔符，
    /// 否则 R+50 这种写法会被当成 R50，悄悄读到另一个点上。
    /// 用 InvariantCulture：地址是协议文本，不受运行机器的区域设置影响。
    /// </remarks>
    private static bool TryParseIndex(string body, int max, out int value)
    {
        value = -1;
        if (!IsAllDecimal(body)) return false;
        if (!int.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
            value < 0 || value > max)
        {
            value = -1;
            return false;
        }
        return true;
    }

    /// <summary>字符串是否全为十进制数字（空串返回 false）。</summary>
    private static bool IsAllDecimal(string s)
    {
        if (s.Length == 0) return false;
        foreach (char c in s)
        {
            if (c is < '0' or > '9') return false;
        }
        return true;
    }

    /// <summary>构造地址解析成功结果的简写。</summary>
    private static OperationResult<MewtocolAddressInfo> Ok(
        byte station, MewtocolArea area, MewtocolAccess access, int index, int bitIndex)
        => OperationResult<MewtocolAddressInfo>.Ok(
            new MewtocolAddressInfo(station, area, access, index, bitIndex));

    /// <summary>构造地址解析失败结果的简写。</summary>
    private static OperationResult<MewtocolAddressInfo> Fail(string message)
        => OperationResult<MewtocolAddressInfo>.Fail(message, KernelErrorCode.InvalidArgument);
}
