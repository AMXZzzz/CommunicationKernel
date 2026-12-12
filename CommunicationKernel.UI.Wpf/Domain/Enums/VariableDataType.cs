#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Enums/VariableDataType.cs
// 层级: UI 层 — WPF 领域枚举
// 作用: 描述变量数据类型，供配置页、ValueParser 与写值序列化使用。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

namespace CommunicationKernel.UI.Wpf.Domain.Enums;

/// <summary>
/// 变量数据类型（协议无关）。
/// 插件通过 Capabilities 声明支持子集；UI 层仅展示与读写，不做协议转换。
/// </summary>
public enum VariableDataType {
    /// <summary>布尔，通常占 1 字节。</summary>
    Bool   = 0,

    /// <summary>有符号 16 位整数，默认读取长度 2 字节。</summary>
    Int16  = 1,

    /// <summary>无符号 16 位整数。</summary>
    UInt16 = 2,

    /// <summary>有符号 32 位整数。</summary>
    Int32  = 3,

    /// <summary>无符号 32 位整数。</summary>
    UInt32 = 4,

    /// <summary>有符号 64 位整数。</summary>
    Int64  = 5,

    /// <summary>无符号 64 位整数。</summary>
    UInt64 = 6,

    /// <summary>单精度浮点（IEEE 754）。</summary>
    Float  = 7,

    /// <summary>双精度浮点（IEEE 754）。</summary>
    Double = 8,

    /// <summary>UTF-8 字符串，长度由变量 Length 决定。</summary>
    String = 9,

    /// <summary>原样字节，十六进制显示。长度由变量 Length 决定。</summary>
    /// <remarks>
    /// 以前没有这一项，<see cref="String"/> 在 <c>ValueParser.ToCodecType</c> 里
    /// 被映射成了 <c>Hex</c>——于是桌面版选「String」读回来是一串十六进制，
    /// 而 Web 版同名类型给的是文本，同一条变量两端显示完全不同。
    /// 补上 Hex 之后 String 才还原成真正的文本。
    /// </remarks>
    Hex = 10,

    /// <summary>
    /// 松下 FP 的 <c>STRING</c> 型：2 个字的长度头 + 字符区。
    /// </summary>
    /// <remarks>
    /// 只对松下 FP 有意义。变量 Length 填的是 FPWIN 声明里 <c>STRING[n]</c> 的 n，
    /// 不含长度头——真正读几个字节由 <c>ValueCodec.ReadLength</c> 换算。
    /// </remarks>
    StringFp = 11
}

/// <summary>新变量和模板可配置的通用类型。旧配置仍使用原枚举值读写。</summary>
public static class VariableDataTypes {
    public static IReadOnlyList<VariableDataType> Configurable { get; } = Array.AsReadOnly(
        Enum.GetValues<VariableDataType>().Where(t => t != VariableDataType.StringFp).ToArray());
}
