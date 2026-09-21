#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Settings/SettingsPage.xaml.cs
// 层级: UI 层 — 系统设置页 code-behind
// 作用: 只做 ViewModel 做不了的两件事——跳到别的页、在资源管理器里打开目录。
//       状态、校验、测试、保存全在 SettingsViewModel 里，经 XAML 绑定驱动。
// 调用链:
//   App.xaml.cs → DI → SettingsPage(SettingsViewModel)
//     → DataContext = _vm
//     → GoDevices_Click → MainWindow.GoTo(DevicePage)
//     → OpenDir_Click   → explorer.exe 目录
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.UI.Wpf.Views.Pages.Settings {

    /// <summary>系统设置页 code-behind。</summary>
    public partial class SettingsPage : Page {

        /// <summary>设置页 ViewModel（单例，页面每次导航新建）。</summary>
        private readonly SettingsViewModel _vm;

        /// <param name="viewModel">由 DI 注入的设置 ViewModel。</param>
        public SettingsPage (SettingsViewModel viewModel) {
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            InitializeComponent();
            DataContext = _vm;
        }

        /// <summary>「查看路由 →」：跳到设备管理页。</summary>
        /// <param name="sender">事件源。</param>
        /// <param name="e">事件参数。</param>
        private void GoDevices_Click (object sender, RoutedEventArgs e) {
            // 走主窗口的 GoTo：它同时点亮左侧导航、改标题栏页名，
            // 直接 NavigationService.Navigate 的话导航栏还停在「系统设置」上
            if (Window.GetWindow(this) is MainWindow mw)
                mw.GoTo(typeof(Device.DevicePage));
        }

        /// <summary>「打开」：在资源管理器里打开按钮 Tag 上的目录。</summary>
        /// <param name="sender">按钮；Tag 为目录路径。</param>
        /// <param name="e">事件参数。</param>
        private void OpenDir_Click (object sender, RoutedEventArgs e) {
            if ((sender as FrameworkElement)?.Tag is not string dir) return;

            if (!Directory.Exists(dir)) {
                // plugins 目录在开发机上没构建过插件时确实可能不存在——
                // 直接说「没有」，而不是让 explorer 打开一个默认的「文档」目录糊弄过去
                MessageBox.Show("目录不存在：\n\n" + dir, "打开目录",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try {
                // 参数加引号：路径里常有空格（Program Files）和中文
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            } catch (Exception ex) {
                MessageBox.Show("打不开目录：\n\n" + ex.Message, "打开目录",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
