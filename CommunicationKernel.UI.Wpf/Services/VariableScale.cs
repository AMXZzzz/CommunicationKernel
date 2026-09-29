#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/VariableScale.cs
// 层级: UI 层 — WPF 服务
// 作用: 统一「这个值显示几位小数」，并在整数点位上顺带完成 ×10^n 的换算。
//
// 与 Web 端的关系:
//   对应 CommunicationKernel.UI.WebMaster/Services/Variables/VariableScale.cs，规则逐条一致。
//   两端各一份实现（两个上位机不共用代码），改这里的任何一条时，那边通常也要改。
//
// 为什么需要:
//   PLC 的寄存器多半只有整数。要表达「50.4 Hz」这类带小数的量，
//   现场惯例是把小数点<b>约定</b>掉——寄存器里存 504，双方都知道是一位小数。
//   这个约定只存在于图纸和人的脑子里，设备本身不带任何标记。
//
//   此前桌面版只把小数位随模板存下来，显示和写入都不用它：
//   同一个点位 Web 版显示 50.4、桌面版显示 504；在桌面版上照着显示值写回去，
//   写进 PLC 的就差了十倍。现在读回与写入都经这里，两端看到的是同一个数。
//
// 对操作员来说只有一个概念：<b>这一格显示几位小数</b>。底下分两种情形：
//   整数类型（Int16 / UInt16 / ...）——除了显示，还要真的 ÷ 10^n 与 × 10^n；
//   浮点类型（Float / Double）——值本身已经带小数，只是定几位显示，写入不换算。
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>变量小数位的换算与格式化。</summary>
    public static class VariableScale
    {
        /// <summary>允许的最大小数位，见 <see cref="VariableItem.MaxDecimals"/>。</summary>
        public const int MaxDecimals = VariableItem.MaxDecimals;

        /// <summary>该数据类型能不能配小数位：数值类型（含浮点）能，Bool / String 不能。</summary>
        /// <param name="dataType">数据类型。</param>
        public static bool Supports(VariableDataType dataType) => VariableItem.SupportsDecimals(dataType);

        /// <summary>
        /// 该数据类型是否需要 ×10^n 的换算。
        /// </summary>
        /// <param name="dataType">数据类型。</param>
        /// <remarks>
        /// 只有整数类型。浮点值本身就带小数，再乘 10^n 得到的是另一个数——
        /// 对它们，小数位只影响显示，读写的数值原样透传。
        /// </remarks>
        public static bool Scales(VariableDataType dataType) => dataType is
            VariableDataType.Int16 or VariableDataType.UInt16 or
            VariableDataType.Int32 or VariableDataType.UInt32 or
            VariableDataType.Int64 or VariableDataType.UInt64;

        /// <summary>这条变量当前是否真的在按小数位处理。</summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">配置的小数位。</param>
        public static bool IsActive(VariableDataType dataType, int decimals) =>
            decimals > 0 && Supports(dataType);

        /// <summary>写入时是否要把输入换算回设备里的整数：整数类型且配了小数位。</summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">配置的小数位。</param>
        public static bool ConvertsOnWrite(VariableDataType dataType, int decimals) =>
            IsActive(dataType, decimals) && Scales(dataType);

        /// <summary>把小数位换算成倍率，例如 2 → 100。</summary>
        /// <param name="decimals">小数位，超出范围会被钳住。</param>
        public static decimal Factor(int decimals) =>
            (decimal)Math.Pow(10, Math.Clamp(decimals, 0, MaxDecimals));

        /// <summary>
        /// 把解码结果整理成显示文本。
        /// </summary>
        /// <param name="raw">已解码但未处理小数位的文本。</param>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">小数位。</param>
        /// <returns>处理后的显示文本；不生效或无法解析时原样返回。</returns>
        /// <remarks>
        /// 整数按 10^n 缩小再补位，浮点只按位数格式化。
        /// <para>
        /// 解析失败时<b>原样返回</b>而不是报错：那多半是类型填错导致解码回落成十六进制串，
        /// 把原文摆出来比换成一个 "0" 更有助于判断。
        /// </para>
        /// <para>
        /// 用 <see cref="decimal"/> 而不是 double：504 / 10 在 double 下是 50.399999999999999，
        /// 格式化时看不出来，但参与后续比较（MES 报警阈值）就会出错。
        /// </para>
        /// </remarks>
        public static string Display(string raw, VariableDataType dataType, int decimals)
        {
            if (!IsActive(dataType, decimals)) return raw;
            if (string.IsNullOrWhiteSpace(raw)) return raw;

            int d = Math.Clamp(decimals, 0, MaxDecimals);

            // 浮点：值本身已经是工程量，只定显示位数
            if (!Scales(dataType))
            {
                return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal f)
                    ? f.ToString("F" + d, CultureInfo.InvariantCulture)
                    : raw;
            }

            if (!decimal.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal v))
                return raw;

            return (v / Factor(d)).ToString("F" + d, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 把界面输入的工程量换算回要写入设备的文本。
        /// </summary>
        /// <param name="text">输入的文本，例如 <c>50.4</c>。</param>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">小数位。</param>
        /// <param name="raw">换算结果，例如 <c>504</c>；浮点与不生效时原样返回。</param>
        /// <param name="error">失败原因；成功时为空串。</param>
        /// <returns>是否换算成功。</returns>
        /// <remarks>
        /// 浮点<b>不换算</b>：小数位对它们只是显示位数，写入时把 50.44 截成 50.4
        /// 等于凭空丢掉设备本来存得下的精度。
        /// <para>
        /// 整数上位数超出配置时四舍五入，不报错：小数位就是这个点位的分辨率，
        /// 设备本来就存不下更细的值。写完之后表格里读回的值会显示实际生效的数。
        /// </para>
        /// </remarks>
        public static bool TryToRaw(
            string text, VariableDataType dataType, int decimals, out string raw, out string error)
        {
            raw = text;
            error = string.Empty;

            if (!ConvertsOnWrite(dataType, decimals)) return true;

            if (string.IsNullOrWhiteSpace(text))
            {
                error = "请输入数值";
                return false;
            }

            if (!decimal.TryParse(
                    text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal v))
            {
                error = "「" + text.Trim() + "」不是数值。该点位按 " + decimals + " 位小数换算，请填例如 50.4 这样的值。";
                return false;
            }

            int d = Math.Clamp(decimals, 0, MaxDecimals);
            decimal scaled = Math.Round(v * Factor(d), 0, MidpointRounding.AwayFromZero);

            raw = scaled.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>变量表里那一格的说明（悬停提示）。</summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">小数位。</param>
        /// <returns>说明文本；不生效时为空串。</returns>
        /// <remarks>
        /// 整数与浮点的说法必须不同：前者是「设备里存的数不是你看到的数」，
        /// 后者只是「保留几位」。用同一句话会让人以为浮点点位也被乘过。
        /// </remarks>
        public static string Hint(VariableDataType dataType, int decimals)
        {
            if (!IsActive(dataType, decimals)) return string.Empty;

            int d = Math.Clamp(decimals, 0, MaxDecimals);

            return Scales(dataType)
                ? d + " 位小数 · 设备里存 ×" + Factor(d).ToString("0", CultureInfo.InvariantCulture)
                : d + " 位小数 · 仅显示位数，不换算";
        }

        /// <summary>编辑面板「小数位」下拉的每一项。</summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="d">小数位。</param>
        /// <returns>选项文字。</returns>
        /// <remarks>给浮点也写「设备里存 ×10」，会让人以为选了之后写下去的数会变成十倍。</remarks>
        public static string OptionLabel(VariableDataType dataType, int d)
        {
            if (d == 0) return Scales(dataType) ? "0 — 不换算，按整数显示" : "0 — 不限位数";

            return Scales(dataType)
                ? d + " 位 — 设备里存 ×" + Factor(d).ToString("0", CultureInfo.InvariantCulture)
                : d + " 位 — 只定显示位数";
        }

        /// <summary>
        /// 编辑面板上举的例子：读回什么、显示成什么、输入什么、写下去什么。
        /// </summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="decimals">小数位。</param>
        /// <returns>一句说明；不生效时为空串。</returns>
        /// <remarks>
        /// 举具体的数比讲「除以 10 的 n 次方」有用：现场看一眼就能对照手里的图纸。
        /// 浮点举一个需要舍位的数（34.97）——拿 50.4 举例的话，一位和两位显示出来一样，看不出这个设置做了什么。
        /// </remarks>
        public static string Explain(VariableDataType dataType, int decimals)
        {
            if (!IsActive(dataType, decimals)) return string.Empty;

            int d = Math.Clamp(decimals, 0, MaxDecimals);
            if (Scales(dataType))
            {
                string raw = (504 * (long)(Factor(d) / 10)).ToString(CultureInfo.InvariantCulture);
                string shown = Display(raw, dataType, d);
                return "设备里存整数，界面按工程量显示与输入：读回 " + raw + " 显示为 " + shown
                     + "；输入 " + shown + " 写下去的是 " + raw + "。多填的位数按四舍五入处理。";
            }

            string sample = "34.97";
            return "只影响显示位数，不做换算：读回 " + sample + " 显示为 " + Display(sample, dataType, d)
                 + "；写入时原样下发，不会被截到这个位数。";
        }
    }
}
