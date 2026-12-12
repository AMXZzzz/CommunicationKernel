// -----------------------------------------------------------------------------
// 文件: ValueCodec.cs
// 层级: 客户端层 — 所有 UI 共用
// 作用: 变量字节 ↔ 显示文本。UI 不做协议解析，只按操作员选定的数据类型与字节序换算。
//
// 为什么放在 Hosting.Sdk 而不是各 UI 各写一份：
//   字节序换算是纯粹的数值逻辑，与界面框架无关，但错了就是「写下去的数不对」。
//   Web 端曾单独实现过一份，用 BitConverter 直接编解码（x86 即小端），
//   写 8 进 PLC 变成 2048；WPF 那份是手写大端、恰好正确。
//   两份实现同源不同命，正是本项目在 Modbus×3、两份 gRPC 客户端、
//   两份分帧循环上已经栽过的同一个跟头。收到这里统一，并由单元测试锁住。
// -----------------------------------------------------------------------------

using System.Globalization;
using System.Text;

namespace CommunicationKernel.Hosting.Sdk;

/// <summary>
/// 多字节数值在寄存器里的排列方式。
/// </summary>
/// <remarks>
/// <para>
/// 命名沿用工控圈的通行叫法：把一个 32 位值的四个字节记作 A B C D
/// （A 为最高位字节），枚举名就是它们在寄存器里的实际先后顺序。
/// </para>
/// <para>
/// 为什么要做成<b>按设备</b>可配：字节序既取决于协议，也取决于厂商实现。
/// Modbus 规范只规定了 16 位寄存器内部是大端，跨寄存器的 32 位值怎么摆
/// 完全没规定，于是同样是 Modbus，不同品牌的变频器/PLC 可能是 ABCD，
/// 也可能是 CDAB。写死任何一种都会在换品牌时读出乱码。
/// </para>
/// </remarks>
public enum ByteOrder
{
    /// <summary>大端（高字节在前、高字在前）。Modbus / S7 的标准排列，绝大多数设备用这个。</summary>
    ABCD = 0,

    /// <summary>字交换：字内大端，但低字在前。西门子部分模块、不少变频器用这个。</summary>
    CDAB = 1,

    /// <summary>字节交换：字序不变，字内小端。</summary>
    BADC = 2,

    /// <summary>小端（完全反序）。</summary>
    DCBA = 3,
}

/// <summary>
/// 按变量 DataType 与设备字节序做编解码。Hex 原样显示。
/// </summary>
/// <remarks>
/// <b>基准是大端。</b>三个协议插件交出的每个 16 位字，内部都已经是大端：
/// Modbus 寄存器本就是网络序，S7 原生大端，MEWTOCOL 插件内部
/// 已用 SwapBytes 把低字节先出的 ASCII 转成了大端。
///
/// 但<b>字与字之间</b>插件按地址先后原样交出，多字数值的字序由设备决定，
/// 这正是 <see cref="ByteOrder"/> 要表达的东西。因此默认值不是一个全局常量，
/// 而是由协议插件声明（ProtocolMetadata.DefaultByteOrder）：Modbus / S7 是 ABCD，
/// 松下 FP 把 32 位值的低字放在低地址，是 <see cref="ByteOrder.CDAB"/>。
///
/// 这里曾经写着「插件出来的都是大端，所以 ABCD 才是正确默认值」——只对了字内那一半。
/// 于是松下设备一律默认成 ABCD，现场 DT3308 的 88888（0x0001_5B38）被读成
/// 1530396673（0x5B38_0001），16 位值因为只有一个字而一切正常，很难往这里想。
///
/// 此前这里用 BitConverter 直接编解码（x86 上即小端），
/// 写 8 会在 PLC 里变成 2048（0x0008 ↔ 0x0800）。
/// 更隐蔽的是读路径同样按小端解，两个错误互相抵消——
/// 自己读自己看着完全正常，只有拿真设备比对才暴露。
/// </remarks>
public static class ValueCodec
{
    /// <summary>某数据类型默认占用的字节数，供「读取字节数」自动填充。</summary>
    /// <param name="dataType">
    /// Bool / Int16 / UInt16 / Int32 / UInt32 / Float / Int64 / UInt64 / Double / String / StringFp / Hex。
    /// </param>
    /// <remarks>
    /// String、StringFp 与 Hex 是变长的，这里只给一个够用的起始值，
    /// 实际长度由操作员按设备里那段区域的实际大小填。
    /// </remarks>
    public static int DefaultLength(string dataType) => dataType switch
    {
        "Bool" => 1,
        "Int16" or "UInt16" => 2,
        "Int32" or "UInt32" or "Float" => 4,
        "Int64" or "UInt64" or "Double" => 8,
        // StringFp 的「长度」填的是 FPWIN 声明里 STRING[n] 的 n，
        // 不是它在 PLC 里占的字节数——后者还要加 2 个字的长度头，见 ReadLength。
        // 给 32 是因为 STRING[32] 是现场最常见的条码位宽。
        "StringFp" => 32,
        "String" or "Hex" => 16,
        _ => 2,
    };

    /// <summary>该类型是否是变长的（字节数由操作员指定，而非由类型决定）。</summary>
    public static bool IsVariableLength(string dataType) =>
        dataType is "String" or "Hex" or "StringFp";

    /// <summary>
    /// 松下 FP 的 <c>STRING[n]</c> 在 PLC 里占几个字（DT）。
    /// </summary>
    /// <remarks>
    /// 松下官方公式：<c>2 字（长度头） + ⌈n/2⌉ 字（字符）</c>。
    /// 头两个字分别是「为字符串保留的最大字节数」与「当前字节数」，
    /// 各自是一个完整的 16 位整数，不是按字节拆开的。
    /// 例如 <c>STRING[34]</c> 占 19 个 DT，<c>STRING[32]</c> 占 18 个。
    /// </remarks>
    /// <param name="maxBytes">声明里的 n，单位是<b>字节</b>——ASCII 一字符一字节，UTF-8 汉字 3 字节。</param>
    public static int FpStringWords(int maxBytes) => 2 + (Math.Max(0, maxBytes) + 1) / 2;

    /// <summary>松下 <c>STRING[n]</c> 占的字节数，即 <see cref="FpStringWords"/> 的两倍。</summary>
    /// <param name="maxBytes">声明里的 n。</param>
    public static int FpStringBytes(int maxBytes) => FpStringWords(maxBytes) * 2;

    /// <summary>
    /// 把变量上声明的长度换算成真正要向设备读取的字节数。
    /// </summary>
    /// <remarks>
    /// 除 <c>StringFp</c> 外一律原样透传——只有松下字符串的「长度」语义不同：
    /// 操作员填的是 FPWIN 里 <c>STRING[n]</c> 的 n，而线上要多读 2 个字的长度头。
    /// 让操作员自己去加这 4 个字节迟早要错（而且错了只表现为内容少两个字符，
    /// 不会报任何错），所以换算收在这里，各 UI 在发起读取前统一调用。
    /// </remarks>
    /// <param name="dataType">数据类型名。</param>
    /// <param name="declaredLength">变量上声明的长度。</param>
    public static int ReadLength(string dataType, int declaredLength) =>
        dataType == "StringFp"
            ? FpStringBytes(declaredLength > 0 ? declaredLength : DefaultLength("StringFp"))
            : declaredLength;

    /// <summary>把 UI 里存的字符串解析成枚举；无法识别时回落到大端。</summary>
    public static ByteOrder ParseOrder(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out ByteOrder order) ? order : ByteOrder.ABCD;

    /// <summary>把设备返回的字节解释成显示文本。</summary>
    /// <param name="data">协议驱动返回的原始字节（各插件均已归一为大端）。</param>
    /// <param name="dataType">数据类型名。</param>
    /// <param name="order">该设备的字节序，默认大端。</param>
    /// <returns>显示文本；无法按类型解释时回落为十六进制串。</returns>
    public static string Decode(byte[] data, string dataType, ByteOrder order = ByteOrder.ABCD)
    {
        if (data is null || data.Length == 0) return "(空)";
        try
        {
            // Bool 与 Hex 不参与字节序换算：前者只看首字节，后者要的就是原始排列
            if (dataType == "Bool") return data[0] != 0 ? "ON" : "OFF";

            if (dataType == "String") return DecodeString(data, order);

            // 松下 STRING 有自己的结构（2 个字的长度头 + 字内低字节是靠前那个字符），
            // 与设备字节序无关，所以不走 ToHostOrder
            if (dataType == "StringFp") return DecodeFpString(data);

            byte[] host = ToHostOrder(data, dataType, order);

            return dataType switch
            {
                "Int16" when host.Length >= 2 => BitConverter.ToInt16(host, 0).ToString(CultureInfo.InvariantCulture),
                "UInt16" when host.Length >= 2 => BitConverter.ToUInt16(host, 0).ToString(CultureInfo.InvariantCulture),
                "Int32" when host.Length >= 4 => BitConverter.ToInt32(host, 0).ToString(CultureInfo.InvariantCulture),
                "UInt32" when host.Length >= 4 => BitConverter.ToUInt32(host, 0).ToString(CultureInfo.InvariantCulture),
                "Float" when host.Length >= 4 => BitConverter.ToSingle(host, 0).ToString("G6", CultureInfo.InvariantCulture),
                "Int64" when host.Length >= 8 => BitConverter.ToInt64(host, 0).ToString(CultureInfo.InvariantCulture),
                "UInt64" when host.Length >= 8 => BitConverter.ToUInt64(host, 0).ToString(CultureInfo.InvariantCulture),
                "Double" when host.Length >= 8 => BitConverter.ToDouble(host, 0).ToString("G6", CultureInfo.InvariantCulture),
                _ => BitConverter.ToString(data).Replace('-', ' '),
            };
        }
        catch
        {
            return BitConverter.ToString(data).Replace('-', ' ');
        }
    }

    /// <summary>把界面输入的文本编成写入设备的字节。</summary>
    /// <param name="text">操作员输入的文本。</param>
    /// <param name="dataType">数据类型名。</param>
    /// <param name="length">声明的字节长度；大于 0 时按此截断或补零。</param>
    /// <param name="data">编码结果。</param>
    /// <param name="error">失败原因。</param>
    /// <param name="order">该设备的字节序，默认大端。</param>
    public static bool TryEncode(
        string text, string dataType, int length, out byte[] data, out string error,
        ByteOrder order = ByteOrder.ABCD)
    {
        data = Array.Empty<byte>();
        error = string.Empty;
        string input = (text ?? string.Empty).Trim();

        // 文本类允许写空：把松下 STRING 的「当前字节数」写成 0 就是清空条码，
        // 这是产线上真实的一步（收完一块板把板码清掉），没有别的写法能表达。
        // 数值与 Hex 仍然不许空——那多半是手滑没填，写下去是另一回事。
        if (input.Length == 0 && dataType is not ("String" or "StringFp"))
        {
            error = "写入值不能为空";
            return false;
        }

        try
        {
            // Hex 是「原样字节」；String 是真正的文本，两者不再混为一谈。
            // 早先 String 只是 Hex 的别名，选它和选 Hex 结果完全一样。
            if (dataType == "Hex")
                return TryParseHex(input, out data, out error);

            if (dataType == "String")
                return TryEncodeString(input, length, order, out data, out error);

            if (dataType == "StringFp")
                return TryEncodeFpString(input, length, out data, out error);

            if (dataType == "Bool")
            {
                bool on = input is "1" or "true" or "TRUE" or "on" or "ON" or "yes";
                data = new byte[] { on ? (byte)1 : (byte)0 };
                return true;
            }

            // 文本 → 强类型值，随后统一交给 TryEncodeValue 做字节序换算。
            // 两条入口（文本 / 强类型值）必须共用同一段换算，
            // 否则又会退化成两份实现各自漂移。
            object? boxed = dataType switch
            {
                "Int16" => short.Parse(input, CultureInfo.InvariantCulture),
                "UInt16" => ushort.Parse(input, CultureInfo.InvariantCulture),
                "Int32" => int.Parse(input, CultureInfo.InvariantCulture),
                "UInt32" => uint.Parse(input, CultureInfo.InvariantCulture),
                "Float" => float.Parse(input, CultureInfo.InvariantCulture),
                "Int64" => long.Parse(input, CultureInfo.InvariantCulture),
                "UInt64" => ulong.Parse(input, CultureInfo.InvariantCulture),
                "Double" => double.Parse(input, CultureInfo.InvariantCulture),
                _ => null,
            };

            if (boxed is null)
                return TryParseHex(input, out data, out error);

            return TryEncodeValue(boxed, dataType, length, out data, out error, order);
        }
        catch (Exception ex)
        {
            error = "无法按 " + dataType + " 解析: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把已经是强类型的值编成设备字节序。
    /// </summary>
    /// <remarks>
    /// 供 WPF 那条「界面文本 → object → 字节」的管线复用：
    /// 它在 ViewModel 层就把文本解析成了强类型值，
    /// 到写入时只差字节序换算这一步，不该再退回字符串重新解析一遍
    /// （Float/Double 往返字符串会丢精度）。
    /// </remarks>
    /// <param name="value">已解析的强类型值。</param>
    /// <param name="dataType">数据类型名。</param>
    /// <param name="length">声明的字节长度；大于 0 时按此截断或补零。</param>
    /// <param name="data">编码结果。</param>
    /// <param name="error">失败原因。</param>
    /// <param name="order">该设备的字节序，默认大端。</param>
    public static bool TryEncodeValue(
        object value, string dataType, int length, out byte[] data, out string error,
        ByteOrder order = ByteOrder.ABCD)
    {
        data = Array.Empty<byte>();
        error = string.Empty;

        try
        {
            if (dataType == "Bool")
            {
                data = new byte[] { Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? (byte)1 : (byte)0 };
                return true;
            }

            // 三种文本类型的「值」本来就是字符串，没有强类型 → 字节的捷径，
            // 转交 TryEncode 走同一条路。
            // WPF 的写入管线只调 TryEncodeValue，这里漏掉就表现为
            // 「下拉里选得到 String，一写就报不支持的数据类型」。
            if (dataType is "String" or "StringFp" or "Hex")
                return TryEncode(
                    Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                    dataType, length, out data, out error, order);

            // BitConverter 产出的是本机序（x86 即小端）
            byte[] host = dataType switch
            {
                "Int16" => BitConverter.GetBytes(Convert.ToInt16(value, CultureInfo.InvariantCulture)),
                "UInt16" => BitConverter.GetBytes(Convert.ToUInt16(value, CultureInfo.InvariantCulture)),
                "Int32" => BitConverter.GetBytes(Convert.ToInt32(value, CultureInfo.InvariantCulture)),
                "UInt32" => BitConverter.GetBytes(Convert.ToUInt32(value, CultureInfo.InvariantCulture)),
                "Float" => BitConverter.GetBytes(Convert.ToSingle(value, CultureInfo.InvariantCulture)),
                "Int64" => BitConverter.GetBytes(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
                "UInt64" => BitConverter.GetBytes(Convert.ToUInt64(value, CultureInfo.InvariantCulture)),
                "Double" => BitConverter.GetBytes(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
                _ => Array.Empty<byte>(),
            };

            if (host.Length == 0)
            {
                error = "不支持的数据类型: " + dataType;
                return false;
            }

            // 本机序 → 设备序。ToHostOrder 是自反的（换一次过去、换两次回来），
            // 所以编码方向复用同一个变换即可。
            data = ToHostOrder(host, dataType, order);

            if (length > 0 && data.Length != length)
            {
                // 按声明长度截断或补零，避免协议层因 length 与负载不一致拒写
                byte[] sized = new byte[length];
                Buffer.BlockCopy(data, 0, sized, 0, Math.Min(data.Length, length));
                data = sized;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "无法按 " + dataType + " 编码: " + ex.Message;
            return false;
        }
    }

    // ========================================================================
    // 字符串
    // ========================================================================

    /// <summary>
    /// 把寄存器里的字节解释成文本。
    /// </summary>
    /// <remarks>
    /// <para>
    /// PLC 里的字符串通常是定长区域，实际内容短于区域时以 NUL 或空格补齐，
    /// 因此尾部填充必须裁掉——否则界面上会跟着一串不可见字符，
    /// 复制粘贴到别处会出莫名其妙的问题。
    /// </para>
    /// <para>
    /// 字节序对字符串的意义与数值不同：Modbus 一个寄存器装两个字符，
    /// 高字节是前一个字符（ABCD）。有些设备反过来，表现为
    /// 「读出来每两个字都是颠倒的」（<c>HELLO</c> 变 <c>EHLL O</c>）。
    /// 所以这里只做「字内两两交换」，不做整段反转——整段反转会把
    /// 字符串首尾也颠倒，那不是任何真实设备的行为。
    /// </para>
    /// </remarks>
    private static string DecodeString(byte[] data, ByteOrder order)
    {
        byte[] work = data;

        // BADC 与 DCBA 都意味着字内字节颠倒；字序（CDAB）对字符串无意义，
        // 因为字符串本就是按地址顺序连续读出的
        if (order is ByteOrder.BADC or ByteOrder.DCBA)
        {
            work = new byte[data.Length];
            Buffer.BlockCopy(data, 0, work, 0, data.Length);
            for (int i = 0; i + 1 < work.Length; i += 2)
                (work[i], work[i + 1]) = (work[i + 1], work[i]);
        }

        // 遇到首个 NUL 即认为字符串结束：定长区域里 NUL 之后是残留数据，
        // 不是内容的一部分
        int end = Array.IndexOf(work, (byte)0);
        if (end < 0) end = work.Length;

        // ASCII 之外的字节按 UTF-8 解，兼容部分设备存中文的做法；
        // 非法序列由解码器替换为 U+FFFD，不抛异常
        return Encoding.UTF8.GetString(work, 0, end).TrimEnd(' ', '\0');
    }

    /// <summary>把文本编成写入寄存器的字节，按声明长度补 NUL。</summary>
    private static bool TryEncodeString(
        string text, int length, ByteOrder order, out byte[] data, out string error)
    {
        error = string.Empty;
        byte[] raw = Encoding.UTF8.GetBytes(text);

        // 未声明长度时按实际内容长度，但必须补到偶数——
        // 寄存器是 16 位的，写奇数个字节协议层无法表达
        int size = length > 0 ? length : (raw.Length + 1) & ~1;

        if (raw.Length > size)
        {
            // 静默截断会让操作员以为写进去了完整字符串，必须报错
            data = Array.Empty<byte>();
            error = $"文本占 {raw.Length} 字节，超出声明长度 {size}";
            return false;
        }

        data = new byte[size];
        Buffer.BlockCopy(raw, 0, data, 0, raw.Length);
        // 余下保持 0：定长区域的惯例是 NUL 填充

        if (order is ByteOrder.BADC or ByteOrder.DCBA)
        {
            for (int i = 0; i + 1 < data.Length; i += 2)
                (data[i], data[i + 1]) = (data[i + 1], data[i]);
        }

        return true;
    }

    // ========================================================================
    // 松下 FP 字符串
    // ========================================================================

    /// <summary>松下 STRING 的长度头固定两个字。</summary>
    private const int FpHeaderBytes = 4;

    /// <summary>松下 STRING 字符区的字节数上限，超过即判为非法（官方口径）。</summary>
    private const int FpMaxBytes = 32767;

    /// <summary>
    /// 把松下 FP 的 <c>STRING</c> 区解释成文本。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 结构（松下官方）：第 0 字 = 为字符串保留的最大字节数，第 1 字 = 当前字节数，
    /// 从第 2 字起每字装两个字符，<b>低字节是靠前那个字符</b>。
    /// </para>
    /// <para>
    /// 为什么这里要做字内两两交换：MEWTOCOL 插件已经把每个字统一成大端
    /// （数值类型必须这样），于是到了这一层，字符对正好是颠倒的，
    /// <c>AB</c> 读出来是 <c>BA</c>。这个颠倒<b>没法靠设备字节序扳回来</b>——
    /// 松下设备的字节序必须配成 CDAB（32 位数值要它），
    /// 而 CDAB 对字符串没有任何含义，通用 String 类型只认 BADC/DCBA。
    /// 一台设备不可能同时是两种字节序，所以这里不看 order，一律交换。
    /// </para>
    /// <para>
    /// 长度头明显不合理时不猜内容，直接摆原始字节：地址但凡指错一个字，
    /// 解出来的「当前字节数」就是个任意数，按它截出一段乱码，
    /// 反而让人以为读到了东西、把地址错当成编码错去查。
    /// </para>
    /// </remarks>
    private static string DecodeFpString(byte[] data)
    {
        if (data.Length < FpHeaderBytes)
            return "(不足 4 字节：松下 STRING 的前两个字是长度头)";

        int max = (data[0] << 8) | data[1];
        int current = (data[2] << 8) | data[3];

        // 官方的非法判据：任一计数为负或超 32767，或当前数大于保留数
        if (max > FpMaxBytes || current > FpMaxBytes || current > max)
            return BitConverter.ToString(data).Replace('-', ' ');

        int available = data.Length - FpHeaderBytes;
        int take = Math.Min(current, available);
        if (take <= 0) return string.Empty;

        byte[] chars = new byte[available];
        Buffer.BlockCopy(data, FpHeaderBytes, chars, 0, available);
        SwapPairs(chars);

        // 非法 UTF-8 序列由解码器替换成 U+FFFD，不抛异常
        return Encoding.UTF8.GetString(chars, 0, take);
    }

    /// <summary>
    /// 把文本编成松下 <c>STRING</c> 区的字节，含长度头。
    /// </summary>
    /// <remarks>
    /// 整段按声明的 <c>STRING[n]</c> 写回去，而不是只写用到的那几个字：
    /// 余下补 0 才能把上一条更长的内容清干净。否则「当前字节数」变短了、
    /// 后面却还留着旧字符，PLC 侧用 MID / RIGHT 之类按位置取子串时会取到残留。
    /// </remarks>
    private static bool TryEncodeFpString(
        string text, int length, out byte[] data, out string error)
    {
        error = string.Empty;
        data = Array.Empty<byte>();

        byte[] raw = Encoding.UTF8.GetBytes(text);
        int max = length > 0 ? length : raw.Length;

        if (max > FpMaxBytes)
        {
            error = $"STRING[{max}] 超出松下上限 {FpMaxBytes} 字节";
            return false;
        }

        if (raw.Length > max)
        {
            // 静默截断会让操作员以为整条都写进去了
            error = $"文本占 {raw.Length} 字节，装不进 STRING[{max}]"
                  + (raw.Length > text.Length ? "（UTF-8 下一个汉字占 3 字节）" : string.Empty);
            return false;
        }

        data = new byte[FpHeaderBytes + ((max + 1) / 2) * 2];
        data[0] = (byte)(max >> 8);
        data[1] = (byte)max;
        data[2] = (byte)(raw.Length >> 8);
        data[3] = (byte)raw.Length;
        Buffer.BlockCopy(raw, 0, data, FpHeaderBytes, raw.Length);

        // 只交换字符区：长度头是两个 16 位整数，按数值的规矩原样交给插件
        SwapPairs(data.AsSpan(FpHeaderBytes));
        return true;
    }

    /// <summary>字内两两交换字节；长度为奇数时末字节原样留下。</summary>
    private static void SwapPairs(Span<byte> buffer)
    {
        for (int i = 0; i + 1 < buffer.Length; i += 2)
            (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
    }

    /// <summary>
    /// 在「设备排列」与「本机排列」之间换算。
    /// </summary>
    /// <remarks>
    /// 变换是自反的：同一个 order 施加两次会回到原样，
    /// 因此读（设备→本机）与写（本机→设备）共用这一个方法。
    /// </remarks>
    private static byte[] ToHostOrder(byte[] data, string dataType, ByteOrder order)
    {
        int width = DefaultLength(dataType);
        if (width < 2 || data.Length < width) return data;

        byte[] work = new byte[data.Length];
        Buffer.BlockCopy(data, 0, work, 0, data.Length);

        // 第一步：按 order 把设备排列整理成大端
        switch (order)
        {
            case ByteOrder.ABCD:
                break;                                  // 已是大端
            case ByteOrder.BADC:
                SwapAdjacentBytes(work, width);         // 字内交换
                break;
            case ByteOrder.CDAB:
                SwapAdjacentWords(work, width);         // 字间交换
                break;
            case ByteOrder.DCBA:
                Array.Reverse(work, 0, width);          // 完全反序
                break;
        }

        // 第二步：大端 → 本机序。BitConverter 按本机序解读，
        // 在小端机器上必须再翻一次；大端机器（部分 ARM 配置）则原样。
        if (BitConverter.IsLittleEndian)
            Array.Reverse(work, 0, width);

        return work;
    }

    /// <summary>两两交换字节（AB CD → BA DC）。</summary>
    private static void SwapAdjacentBytes(byte[] buffer, int width)
    {
        for (int i = 0; i + 1 < width; i += 2)
            (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
    }

    /// <summary>两两交换 16 位字（AB CD → CD AB）。宽度不足两字时无操作。</summary>
    private static void SwapAdjacentWords(byte[] buffer, int width)
    {
        for (int i = 0; i + 3 < width; i += 4)
        {
            (buffer[i], buffer[i + 2]) = (buffer[i + 2], buffer[i]);
            (buffer[i + 1], buffer[i + 3]) = (buffer[i + 3], buffer[i + 1]);
        }
    }

    private static bool TryParseHex(string input, out byte[] data, out string error)
    {
        error = string.Empty;
        string clean = input.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (clean.Length == 0 || clean.Length % 2 != 0)
        {
            data = Array.Empty<byte>();
            error = "十六进制长度必须为偶数，例如 00 FF";
            return false;
        }
        try
        {
            data = new byte[clean.Length / 2];
            for (int i = 0; i < data.Length; i++)
                data[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
            return true;
        }
        catch
        {
            data = Array.Empty<byte>();
            error = "不是合法十六进制";
            return false;
        }
    }
}
