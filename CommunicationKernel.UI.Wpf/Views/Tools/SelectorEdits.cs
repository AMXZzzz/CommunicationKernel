#nullable enable

// -----------------------------------------------------------------------------
// 文件: Views/Tools/SelectorEdits.cs
// 层级: UI 层 — WPF 视图工具
// 作用: 分辨一次下拉框的 SelectionChanged 是人换的，还是绑定初始化 / 程序设置的。
//
// 为什么需要：
//   编辑页里每行都有几个下拉框，行建出来时它们按绑定选中初值，这一下也会触发
//   SelectionChanged。页面把它当成一次编辑，结果是一打开页面就显示
//   「有未保存的修改」；产线页更糟——线主控下拉的初值会触发一次「换线主控」，
//   把整页的变量下拉重建一遍。
//
//   不能用「之前没有选中项」（RemovedItems 为空）来判断：一个原本没选的下拉，
//   人第一次选上值时也是从无到有，那样会把人的改动也挡掉——改了却不标脏，
//   离开页面时不会提醒保存。
// -----------------------------------------------------------------------------

using System.Windows.Controls;

namespace CommunicationKernel.UI.Wpf.Views.Tools;

/// <summary>下拉框编辑的辅助判断。</summary>
internal static class SelectorEdits
{
    /// <summary>
    /// 这次选中变化是不是人操作的。
    /// </summary>
    /// <param name="sender">SelectionChanged 的事件源。</param>
    /// <returns>人换的为真；绑定初始化或程序设置的为假。</returns>
    /// <remarks>
    /// 人换选项时，下拉要么正展开着（鼠标点选，选中先于收起发生），
    /// 要么持有键盘焦点（聚焦后用方向键换）。绑定初始化、行重建时两者都不成立。
    /// </remarks>
    public static bool IsUserChange(object sender) =>
        sender is ComboBox cb && (cb.IsDropDownOpen || cb.IsKeyboardFocusWithin);
}
