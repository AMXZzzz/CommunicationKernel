#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Tools/ButtonAssist.cs
// 层级: UI 层 — WPF 视图辅助
// 作用: 给按钮挂上「悬停 / 按下 / 禁用」时的颜色，让所有按钮变体共用一份模板。
//
// 为什么要这个：
//   WPF 的 ControlTemplate 触发器里没法「取一个参数」。此前每个按钮变体
//   （深色 / 主色 / 危险 / 断开）各自复制一整份模板，只为了改悬停那一个颜色——
//   四份模板里的圆角、内边距、禁用规则早已各不相同，改一处漏三处。
//   现在模板只有一份，颜色由各变体的样式通过这些附加属性给进去。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Media;

namespace CommunicationKernel.UI.Wpf.Views.Tools {

    /// <summary>按钮模板的颜色参数。</summary>
    public static class ButtonAssist {

        /// <summary>悬停时的底色。</summary>
        public static readonly DependencyProperty HoverBackgroundProperty =
            DependencyProperty.RegisterAttached(
                "HoverBackground", typeof(Brush), typeof(ButtonAssist), new PropertyMetadata(null));

        /// <summary>取悬停底色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>画刷。</returns>
        public static Brush GetHoverBackground(DependencyObject d) => (Brush)d.GetValue(HoverBackgroundProperty);

        /// <summary>设悬停底色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">画刷。</param>
        public static void SetHoverBackground(DependencyObject d, Brush v) => d.SetValue(HoverBackgroundProperty, v);

        /// <summary>悬停时的边框色。</summary>
        public static readonly DependencyProperty HoverBorderBrushProperty =
            DependencyProperty.RegisterAttached(
                "HoverBorderBrush", typeof(Brush), typeof(ButtonAssist), new PropertyMetadata(null));

        /// <summary>取悬停边框色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>画刷。</returns>
        public static Brush GetHoverBorderBrush(DependencyObject d) => (Brush)d.GetValue(HoverBorderBrushProperty);

        /// <summary>设悬停边框色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">画刷。</param>
        public static void SetHoverBorderBrush(DependencyObject d, Brush v) => d.SetValue(HoverBorderBrushProperty, v);

        /// <summary>悬停时的文字色。</summary>
        public static readonly DependencyProperty HoverForegroundProperty =
            DependencyProperty.RegisterAttached(
                "HoverForeground", typeof(Brush), typeof(ButtonAssist), new PropertyMetadata(null));

        /// <summary>取悬停文字色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>画刷。</returns>
        public static Brush GetHoverForeground(DependencyObject d) => (Brush)d.GetValue(HoverForegroundProperty);

        /// <summary>设悬停文字色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">画刷。</param>
        public static void SetHoverForeground(DependencyObject d, Brush v) => d.SetValue(HoverForegroundProperty, v);

        /// <summary>
        /// 禁用时是否「去色」而不是降透明度。
        /// </summary>
        /// <remarks>
        /// 对齐 Web 的 .page-mes .btn.ok:disabled：启动 / 停止 / 复位这类语义色按钮，
        /// 颜色本身就是「可以按」的信号。只降透明度的话，绿红黄打完四五折
        /// 在深底上仍然是彩色的，一个禁用的「启动」看着和能按的一模一样。
        /// 这类按钮按下去要写 PLC，能不能按必须一眼看得出。
        /// </remarks>
        public static readonly DependencyProperty DesaturateWhenDisabledProperty =
            DependencyProperty.RegisterAttached(
                "DesaturateWhenDisabled", typeof(bool), typeof(ButtonAssist), new PropertyMetadata(false));

        /// <summary>取是否禁用去色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>是否去色。</returns>
        public static bool GetDesaturateWhenDisabled(DependencyObject d) => (bool)d.GetValue(DesaturateWhenDisabledProperty);

        /// <summary>设是否禁用去色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">是否去色。</param>
        public static void SetDesaturateWhenDisabled(DependencyObject d, bool v) => d.SetValue(DesaturateWhenDisabledProperty, v);

        /// <summary>
        /// 「点亮」状态：启动 / 停止互斥时，保持中的那一个用实底。
        /// </summary>
        /// <remarks>
        /// 对齐 Web 的 .btn.ok.on / .btn.stop.on。这一对不是两个动作，而是一条线的
        /// 两个<b>状态</b>：两个一样的描边按钮看不出这条线正被往哪个方向拉。
        /// 互斥只做在外观上，绝不禁用另一个——停止任何时候都必须按得动。
        /// </remarks>
        public static readonly DependencyProperty IsLitProperty =
            DependencyProperty.RegisterAttached(
                "IsLit", typeof(bool), typeof(ButtonAssist), new PropertyMetadata(false));

        /// <summary>取是否点亮。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>是否点亮。</returns>
        public static bool GetIsLit(DependencyObject d) => (bool)d.GetValue(IsLitProperty);

        /// <summary>设是否点亮。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">是否点亮。</param>
        public static void SetIsLit(DependencyObject d, bool v) => d.SetValue(IsLitProperty, v);

        /// <summary>点亮时的底色。</summary>
        public static readonly DependencyProperty LitBackgroundProperty =
            DependencyProperty.RegisterAttached(
                "LitBackground", typeof(Brush), typeof(ButtonAssist), new PropertyMetadata(null));

        /// <summary>取点亮底色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>画刷。</returns>
        public static Brush GetLitBackground(DependencyObject d) => (Brush)d.GetValue(LitBackgroundProperty);

        /// <summary>设点亮底色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">画刷。</param>
        public static void SetLitBackground(DependencyObject d, Brush v) => d.SetValue(LitBackgroundProperty, v);

        /// <summary>点亮时的边框色。</summary>
        public static readonly DependencyProperty LitBorderBrushProperty =
            DependencyProperty.RegisterAttached(
                "LitBorderBrush", typeof(Brush), typeof(ButtonAssist), new PropertyMetadata(null));

        /// <summary>取点亮边框色。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>画刷。</returns>
        public static Brush GetLitBorderBrush(DependencyObject d) => (Brush)d.GetValue(LitBorderBrushProperty);

        /// <summary>设点亮边框色。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">画刷。</param>
        public static void SetLitBorderBrush(DependencyObject d, Brush v) => d.SetValue(LitBorderBrushProperty, v);

        /// <summary>圆角。</summary>
        public static readonly DependencyProperty CornerRadiusProperty =
            DependencyProperty.RegisterAttached(
                "CornerRadius", typeof(CornerRadius), typeof(ButtonAssist),
                new PropertyMetadata(new CornerRadius(6)));

        /// <summary>取圆角。</summary>
        /// <param name="d">按钮。</param>
        /// <returns>圆角。</returns>
        public static CornerRadius GetCornerRadius(DependencyObject d) => (CornerRadius)d.GetValue(CornerRadiusProperty);

        /// <summary>设圆角。</summary>
        /// <param name="d">按钮。</param>
        /// <param name="v">圆角。</param>
        public static void SetCornerRadius(DependencyObject d, CornerRadius v) => d.SetValue(CornerRadiusProperty, v);
    }
}
