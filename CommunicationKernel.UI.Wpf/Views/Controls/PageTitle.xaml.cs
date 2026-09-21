#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/PageTitle.xaml.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 页标题控件的 Text 依赖属性。
// -----------------------------------------------------------------------------

using System.Windows;
using System.Windows.Controls;

namespace CommunicationKernel.UI.Wpf.Views.Controls {

    /// <summary>页标题：强调色竖条 + 标题字。</summary>
    public partial class PageTitle : UserControl {

        /// <summary>标题文字。</summary>
        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register(
                nameof(Text), typeof(string), typeof(PageTitle), new PropertyMetadata(""));

        /// <summary>标题文字。</summary>
        public string Text {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        /// <summary>构造：解析 XAML。</summary>
        public PageTitle () {
            InitializeComponent();
        }
    }
}
