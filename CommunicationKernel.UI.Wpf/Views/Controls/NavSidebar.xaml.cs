#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Controls/NavSidebar.xaml.cs
// 层级: UI 层 — WPF 通用控件
// 作用: 左侧导航栏；选中 RadioButton 后把 Tag 中的 Page 类型交给宿主导航。
// -----------------------------------------------------------------------------

using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CommunicationKernel.UI.Wpf.Views.Controls {
    /// <summary>左侧导航栏。只发出导航请求，不持有页面实例。</summary>
    public partial class NavSidebar : UserControl {
        /// <summary>选中导航项时，参数为页面 Type（来自 RadioButton.Tag）</summary>
        public event Action<Type> NavigateRequested;

        /// <summary>构造：解析 XAML，构建视觉树。</summary>
        public NavSidebar () {
            // 解析 XAML，构建视觉树
            InitializeComponent();
        }

        // ============================================================================
        // 导航选中
        // ============================================================================

        /// <summary>导航项被选中：取 Tag 里的页面类型并请求导航。</summary>
        /// <param name="sender">事件源，应为 RadioButton，Tag 为目标页面的 Type。</param>
        /// <param name="e">事件参数。</param>
        private void Nav_Checked (object sender, RoutedEventArgs e) {
            RadioButton rb = sender as RadioButton;
            // 非 RadioButton 来源直接忽略
            if (rb == null)
                return;

            Type pageType = rb.Tag as Type;
            // Tag 必须是可导航的 Page 子类
            if (pageType == null || !typeof(Page).IsAssignableFrom(pageType))
                return;

            if (NavigateRequested != null)
                NavigateRequested(pageType);
        }

        // ============================================================================
        // 由外部切换
        // ============================================================================

        /// <summary>
        /// 某个页面在侧栏上叫什么。
        /// </summary>
        /// <param name="pageType">页面 Type。</param>
        /// <returns>导航项文字；没有对应项时为 null。</returns>
        /// <remarks>
        /// 标题栏显示当前页名时取这里，而不是另写一张对照表——
        /// 两处各写一份的话，改了菜单名标题栏还是旧的。
        /// </remarks>
        public string LabelOf (Type pageType) {
            if (pageType == null) return null;

            foreach (RadioButton rb in navItems.Children.OfType<RadioButton>()) {
                if (ReferenceEquals(rb.Tag, pageType))
                    return rb.Content as string;
            }

            return null;
        }

        /// <summary>
        /// 选中对应某个页面类型的导航项。
        /// </summary>
        /// <param name="pageType">目标页面 Type。</param>
        /// <returns>找到并选中返回 true；没有对应导航项返回 false。</returns>
        /// <remarks>
        /// 页面内部的跳转链接（例如监控页空状态里那个「去产线配置」）必须走这里，
        /// 不能自己调 Frame.Navigate：那样侧栏的高亮会停在原来那一项上，
        /// 界面显示的是 A 页，而侧栏说当前在 B 页。
        /// <para>
        /// 选中会触发 <see cref="Nav_Checked"/>，导航沿着与手点完全相同的路径走，
        /// 不另开一条。
        /// </para>
        /// </remarks>
        public bool Select (Type pageType) {
            if (pageType == null) return false;

            foreach (RadioButton rb in navItems.Children.OfType<RadioButton>()) {
                if (!ReferenceEquals(rb.Tag, pageType)) continue;

                // 已经选中时不重复触发：RadioButton 的 Checked 只在
                // false→true 时发，这里顺带说明为什么不必手动去重
                rb.IsChecked = true;
                return true;
            }

            return false;
        }
    }
}
