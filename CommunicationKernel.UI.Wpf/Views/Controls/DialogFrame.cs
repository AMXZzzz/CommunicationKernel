#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/DialogFrame.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 所有弹窗共用的外框：标题栏（性质色条 + 标题 + 副标题 + 右上角 ×）、正文、底栏。
//       外观在 Resources/Styles/Dialog.xaml，这里只声明属性与 × 的事件。
//
// 为什么要有它:
//   此前每个弹窗各抄一份外框——通用提示框、下发确认、删除设备、离散设备四个窗口，
//   外加一个页面内的消息弹层，长得还不一样：有的标题栏有底色和 ×、有的没有；
//   有的有图标、有的没有。改一处样式要改五个地方，漏一个就又不一样了。
//   现在外框只有这一份，各弹窗只写自己的正文与按钮。
//
// 用法（窗口套上 SF.Style.DialogWindow）:
//   <controls:DialogFrame Title="删除设备" Accent="{StaticResource SF.Brush.Status.Error}"
//                         CloseRequested="Frame_CloseRequested">
//       …正文…
//       <controls:DialogFrame.Footer>…按钮…</controls:DialogFrame.Footer>
//   </controls:DialogFrame>
//   正文与底栏里的 x:Name 照常属于所在窗口，code-behind 直接用。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CommunicationKernel.UI.Wpf.Views.Controls {

    /// <summary>弹窗外框：标题栏 + 正文 + 底栏。</summary>
    [TemplatePart(Name = PartClose, Type = typeof(ButtonBase))]
    public class DialogFrame : ContentControl {

        /// <summary>模板里 × 按钮的名字。</summary>
        private const string PartClose = "PART_Close";

        /// <summary>标题。</summary>
        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            nameof(Title), typeof(string), typeof(DialogFrame), new PropertyMetadata("提示"));

        /// <summary>标题右侧的一行灰字（例如所属产线）；为空不显示。</summary>
        public static readonly DependencyProperty SubTitleProperty = DependencyProperty.Register(
            nameof(SubTitle), typeof(string), typeof(DialogFrame), new PropertyMetadata(string.Empty));

        /// <summary>标题左侧色条的颜色，表示这个框的性质（提示 / 成功 / 警告 / 危险）。</summary>
        public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
            nameof(Accent), typeof(Brush), typeof(DialogFrame), new PropertyMetadata(null));

        /// <summary>底栏内容（通常是一排按钮）。</summary>
        public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(
            nameof(Footer), typeof(object), typeof(DialogFrame), new PropertyMetadata(null));

        /// <summary>点了右上角 ×。</summary>
        public static readonly RoutedEvent CloseRequestedEvent = EventManager.RegisterRoutedEvent(
            nameof(CloseRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(DialogFrame));

        /// <summary>标题。</summary>
        public string Title {
            get => (string)GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        /// <summary>标题右侧的一行灰字。</summary>
        public string SubTitle {
            get => (string)GetValue(SubTitleProperty);
            set => SetValue(SubTitleProperty, value);
        }

        /// <summary>标题左侧色条的颜色。</summary>
        public Brush Accent {
            get => (Brush)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }

        /// <summary>底栏内容。</summary>
        public object Footer {
            get => GetValue(FooterProperty);
            set => SetValue(FooterProperty, value);
        }

        /// <summary>
        /// 点了右上角 ×。
        /// </summary>
        /// <remarks>
        /// 外框不替窗口做决定：× 在每个弹窗里都等同于「取消」，由窗口自己设 DialogResult。
        /// </remarks>
        public event RoutedEventHandler CloseRequested {
            add => AddHandler(CloseRequestedEvent, value);
            remove => RemoveHandler(CloseRequestedEvent, value);
        }

        /// <summary>当前模板里的 × 按钮。</summary>
        private ButtonBase _close;

        /// <inheritdoc/>
        public override void OnApplyTemplate () {
            if (_close != null) _close.Click -= OnCloseClick;

            base.OnApplyTemplate();

            _close = GetTemplateChild(PartClose) as ButtonBase;
            if (_close != null) _close.Click += OnCloseClick;
        }

        /// <summary>× 被点：发出 <see cref="CloseRequested"/>。</summary>
        private void OnCloseClick (object sender, RoutedEventArgs e) =>
            RaiseEvent(new RoutedEventArgs(CloseRequestedEvent, this));
    }
}
