#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Tools/ProtocolPalette.cs
// 层级: UI 层 — WPF 视图辅助
// 作用: 按协议 Id 给设备卡片的左侧色条分配一个稳定的颜色。
//
// 与 Web 端的关系：
//   逐字对齐 CommunicationKernel.UI.WebMaster/Services/UiHelpers.cs 的 ProtocolBarClass
//   与 base.css 的 .proto-bar.p0 … p5：同样的 FNV-1a 哈希、同样的 6 个槽位、
//   同样的色值。两端必须一起改——同一台设备在网页上是紫条、桌面端是绿条，
//   操作员会以为是两台设备。
//
// 为什么按协议而不是按状态着色：
//   状态已经由右上角的指示灯和「离线」胶囊表达了。色条再表达一遍状态，
//   就浪费了一个本可以一眼区分「这是松下的还是 Modbus 的」的位置。
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace CommunicationKernel.UI.Wpf.Views.Tools {

    /// <summary>协议 → 色条颜色。</summary>
    public static class ProtocolPalette {

        /// <summary>FNV-1a 32 位的偏移基准。</summary>
        private const uint FnvOffsetBasis = 2166136261;

        /// <summary>FNV-1a 32 位的质数乘子。</summary>
        private const uint FnvPrime = 16777619;

        /// <summary>
        /// 六个槽位，顺序与 base.css 的 .proto-bar.p0 … p5 一致。
        /// </summary>
        /// <remarks>六种色相在深色底上都有足够对比度，且彼此拉得开。</remarks>
        private static readonly Brush[] Slots = {
            Freeze(0x00, 0xA0, 0xE3),   // p0
            Freeze(0xF5, 0x9E, 0x0B),   // p1
            Freeze(0x3B, 0x82, 0xF6),   // p2
            Freeze(0x10, 0xB9, 0x81),   // p3
            Freeze(0xA8, 0x55, 0xF7),   // p4
            Freeze(0xEF, 0x44, 0x44),   // p5
        };

        /// <summary>取协议对应的色条画刷。</summary>
        /// <param name="protocolId">协议 Id；为空时给首个槽位。</param>
        /// <returns>已冻结的画刷，可跨线程共享。</returns>
        public static Brush For(string protocolId) {
            if (string.IsNullOrEmpty(protocolId)) return Slots[0];

            return Slots[StableHash(protocolId) % (uint)Slots.Length];
        }

        /// <summary>
        /// FNV-1a 32 位哈希，大小写不敏感。
        /// </summary>
        /// <param name="value">协议 Id。</param>
        /// <returns>哈希值。</returns>
        /// <remarks>
        /// <b>不能用 string.GetHashCode()。</b>.NET Core 起它是按进程随机化的，
        /// 同一个协议每次重启会换一个颜色——操作员靠颜色记设备，
        /// 这会让人以为配置被改过。
        /// </remarks>
        private static uint StableHash(string value) {
            uint hash = FnvOffsetBasis;

            foreach (char c in value) {
                // 与 Web 端一致：先转小写，取低八位
                hash ^= (byte)char.ToLowerInvariant(c);
                hash *= FnvPrime;
            }

            return hash;
        }

        /// <summary>造一个已冻结的纯色画刷。</summary>
        /// <param name="r">红。</param>
        /// <param name="g">绿。</param>
        /// <param name="b">蓝。</param>
        /// <returns>画刷。</returns>
        private static Brush Freeze(byte r, byte g, byte b) {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>XAML 用：把协议 Id 绑定成色条画刷。</summary>
    public sealed class ProtocolBrushConverter : IValueConverter {

        /// <inheritdoc/>
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => ProtocolPalette.For(value as string);

        /// <inheritdoc/>
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
