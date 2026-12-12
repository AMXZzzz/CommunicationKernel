#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Template/TemplatePage.xaml.cs
// 层级: UI 层 — 寄存器模板页 code-behind
// 作用: 接受 TemplatePageViewModel 注入，设置 DataContext；
//       把编辑动作转成一次 Touch()，并承担导入导出的文件对话框与两处确认。
// 调用链:
//   App.xaml.cs → DI → TemplatePage(TemplatePageViewModel)
//     → DataContext = vm
//       → XAML 双向绑定直接写回 DeviceTemplate / TemplateSlot
//         → Edit_Committed / Edit_Changed → vm.Touch() → 展开结果与摘要重算
//
// 文件对话框放在这里而不是 ViewModel：
//   OpenFileDialog 会弹窗阻塞，放进 ViewModel 那个类就没法在测试里跑。
//   读写文件本身交给 ViewModel 暴露的导入导出方法，这里只负责挑路径。
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.ViewModels;
using CommunicationKernel.UI.Wpf.Views.Controls;
using CommunicationKernel.UI.Wpf.Views.Tools;

using Microsoft.Win32;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Template {

    /// <summary>
    /// 寄存器模板页 code-behind。
    /// </summary>
    /// <remarks>
    /// 这里<b>不放业务规则</b>：引用会不会成环、展开时谁覆盖谁、同步要删哪些行，
    /// 全在 ViewModel 与 TemplateStore 里。本文件只做四件事——设 DataContext、
    /// 把编辑动作回传、挑文件路径、删除前问一句。
    /// </remarks>
    public partial class TemplatePage : Page {

        // ---------------------------------------------------------------------
        // 私有字段
        // ---------------------------------------------------------------------

        /// <summary>页面 ViewModel。</summary>
        private readonly TemplatePageViewModel _vm;

        // ---------------------------------------------------------------------
        // 构造函数
        // ---------------------------------------------------------------------

        /// <param name="viewModel">由 DI 注入的模板页 ViewModel。</param>
        public TemplatePage (TemplatePageViewModel viewModel) {
            // 保存 ViewModel 引用
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

            // 初始化 XAML 视觉树
            InitializeComponent();

            // 挂上 DataContext，驱动全部绑定
            DataContext = _vm;

            // 左栏选中项要跟 ViewModel 对齐。
            //
            // 不用 SelectedItem 双向绑定：列表项是 TemplateItem（轻量投影），
            // 而 ViewModel 持有的是 DeviceTemplate 本体，两者不是同一个对象，
            // 绑不到一起。这里手工转换一次。
            Loaded += (_, __) => SyncSelection();
        }

        // ---------------------------------------------------------------------
        // 选中同步
        // ---------------------------------------------------------------------

        /// <summary>把 ViewModel 当前选中的模板反映到左栏高亮上。</summary>
        private void SyncSelection () {
            if (_vm.Selected == null) {
                templateList.SelectedItem = null;
                return;
            }

            foreach (object o in templateList.Items) {
                if (o is TemplateItem t
                    && string.Equals(t.Id, _vm.Selected.Id, StringComparison.OrdinalIgnoreCase)) {

                    templateList.SelectedItem = o;
                    return;
                }
            }
        }

        /// <summary>左栏换了选中项。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void TemplateList_SelectionChanged (object sender, SelectionChangedEventArgs e) {
            // 只处理列表自己的选中变化；子控件里的下拉也会冒泡到这里
            if (!ReferenceEquals(e.OriginalSource, templateList)) return;

            if (templateList.SelectedItem is TemplateItem t)
                _vm.SelectById(t.Id);
        }

        // ---------------------------------------------------------------------
        // 编辑回传
        // ---------------------------------------------------------------------

        /// <summary>
        /// 某个输入框失焦：把这次编辑记成一次修改。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 挂 LostFocus 而不是 TextChanged：这些框用 UpdateSourceTrigger=LostFocus，
        /// TextChanged 时刻值还没写回模型，这时重算展开结果读到的是旧值。
        /// </remarks>
        private void Edit_Committed (object sender, RoutedEventArgs e) {
            _vm.Touch();
        }

        /// <summary>
        /// 某个下拉换了选项。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 必须挡掉冒泡：本页左栏是个 ListBox，也是 Selector——
        /// 不挡的话，功能槽里换一下类型会一路冒到左栏的处理器上。
        /// </remarks>
        private void Edit_Changed (object sender, SelectionChangedEventArgs e) {
            e.Handled = true;

            // 一行刚建出来时，下拉框按绑定选中初值也会触发一次——那不是人改的。
            // 不挡的话一打开页面就显示「有未保存的修改」，见 SelectorEdits
            if (!SelectorEdits.IsUserChange(sender)) return;

            _vm.Touch();
        }

        private void SlotType_Changed (object sender, SelectionChangedEventArgs e) {
            e.Handled = true;
            // 旧类型不在列表中；只有用户主动选择通用类型才替换原配置。
            if (sender is ComboBox { DataContext: TemplateSlot slot, SelectedItem: VariableDataType type }
                && SelectorEdits.IsUserChange(sender)) {
                slot.DataType = type;
                _vm.Touch();
            }
        }

        // ---------------------------------------------------------------------
        // 导入导出
        // ---------------------------------------------------------------------

        /// <summary>导出整个模板库到 JSON 文件。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Export_Click (object sender, RoutedEventArgs e) {
            SaveFileDialog dlg = new SaveFileDialog {
                Title = "导出寄存器模板",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = "templates-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json",
            };

            if (dlg.ShowDialog() != true) return;

            try {
                File.WriteAllText(dlg.FileName, _vm.ExportJson());
                _vm.Note("已导出到 " + dlg.FileName);
            } catch (Exception ex) {
                // 写文件失败的原因人是能处理的（盘满、只读、路径没权限），
                // 要原样说出来，而不是一句「导出失败」
                AppDialog.Error(Window.GetWindow(this), "导出", "导出失败。", ex.Message);
            }
        }

        /// <summary>从 JSON 文件导入模板。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void Import_Click (object sender, RoutedEventArgs e) {
            OpenFileDialog dlg = new OpenFileDialog {
                Title = "导入寄存器模板",
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            };

            if (dlg.ShowDialog() != true) return;

            string json;
            try {
                json = File.ReadAllText(dlg.FileName);
            } catch (Exception ex) {
                AppDialog.Error(Window.GetWindow(this), "导入", "读取文件失败。", ex.Message);
                return;
            }

            // 追加还是替换必须问清楚。默认替换会让人一次误操作丢掉整个模板库，
            // 而默认追加最多是多出几个模板，删掉就行
            // 两个动作直接写在按钮上：系统弹框只能给「是 / 否」，
            // 人得先读完正文才知道「是」是追加还是替换
            AppDialogChoice mode = AppDialog.Choose(Window.GetWindow(this), "导入模板",
                "把文件里的模板追加到现有模板库，还是替换掉整个模板库？",
                "追加", "替换",
                "追加：保留现有模板，Id 冲突的自动换新 Id。\n替换：先清空现有模板库再导入。");

            if (mode == AppDialogChoice.Cancel) return;

            bool replace = mode == AppDialogChoice.No;

            if (replace
                && !AppDialog.Confirm(Window.GetWindow(this), "替换导入",
                        "替换会清空现有的全部模板，且无法撤销。确定吗？",
                        okText: "清空并导入", danger: true))
                return;

            int n = _vm.ImportJson(json, replace, out string error);

            if (error != null) {
                AppDialog.Error(Window.GetWindow(this), "导入", "导入失败。", error);
                return;
            }

            _vm.Note("已导入 " + n + " 个模板");
        }

        // ---------------------------------------------------------------------
        // 确认弹窗
        // ---------------------------------------------------------------------

        /// <summary>删除模板前问一句。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 别的模板对它的引用会一并摘掉，那些模板会因此少几个功能——
        /// 这件事必须在删之前说，删完再说已经晚了。
        /// </remarks>
        private void RemoveTemplate_Click (object sender, RoutedEventArgs e) {
            DeviceTemplate t = _vm.Selected;
            if (t == null) return;

            string name = t.Name.Length > 0 ? t.Name : t.Id;
            int users = _vm.CountTemplatesReferencing(t.Id);

            string extra = users > 0
                ? "\n\n有 " + users + " 个模板引用了它，那些引用会一并移除——"
                    + "它们展开后会比现在少几个功能。"
                : "";

            if (!AppDialog.Confirm(Window.GetWindow(this), "删除模板",
                    "删除模板「" + name + "」？" + extra,
                    "已经同步到设备上的变量不受影响，仍留在变量表里。",
                    okText: "删除模板", danger: true))
                return;

            _vm.RemoveTemplateCommand.Execute(null);
            SyncSelection();
        }

        /// <summary>同步到变量表前说清会动什么。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        /// <remarks>
        /// 同步会删除「模板里已去掉的功能」对应的变量。那些变量上可能已经填好
        /// 地址了，删掉就得重填——所以要先把数目摆出来。
        /// </remarks>
        private void Sync_Click (object sender, RoutedEventArgs e) {
            if (!_vm.SyncCommand.CanExecute(null)) return;

            int removing = _vm.CountVariablesToRemove();

            if (removing > 0) {
                if (!AppDialog.Confirm(Window.GetWindow(this), "同步到变量表",
                        "同步会删除该设备上 " + removing + " 条变量——它们由模板生成，"
                            + "而模板里已经没有对应的功能了。",
                        "这些变量上已填的地址会一并消失。",
                        okText: "继续同步", danger: true))
                    return;
            }

            _vm.SyncCommand.Execute(null);
        }
    }
}
