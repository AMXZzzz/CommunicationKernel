#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Shell/WpfTrayIcon.cs
// 层级: UI 层 — WPF 外壳
// 作用: 右下角托盘图标。关窗口不等于退出——通讯引擎、变量轮询、MES 保持都还在跑。
//
// 为什么在 Views/ 而不在 Services/:
//   它接管主窗口的 Closing、显示 / 隐藏窗口，本身就是界面的一部分，要引用 System.Windows。
//   规范第 4 条以「Services/ 下不得出现 using System.Windows」判定服务是否认识视图，
//   放在 Services/ 下会让这条判据失效。
//
// 为什么桌面版也需要托盘（与 Web 版 TrayHost 同一个理由）:
//   这个程序在现场是长期挂着的：变量在轮询、产线在保持启停指令、报警在攒。
//   操作员看完一眼随手点右上角的 ×，按 Windows 的惯例那是「退出」，
//   于是后台全停了，而现场没人知道——下一次有人看 MES 页，发现数据停在半小时前。
//   所以 × 收进托盘，真正的退出放在托盘菜单里，需要明确选一次。
//
// 为什么用 WinForms 的 NotifyIcon:
//   WPF 自身没有托盘 API，官方做法就是用它。自包含产物里本来就带着 WinForms 程序集
//   （Windows 桌面运行时是整包复制的，删不掉），这里用它不增加任何体积。
//   它要求 STA 线程 + 消息泵，而 WPF 的 UI 线程正好两者都有，直接在 UI 线程上建即可。
// -----------------------------------------------------------------------------

using System;
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Forms;

using CommunicationKernel.UI.Wpf.Services.Logging;

namespace CommunicationKernel.UI.Wpf.Views.Shell {

    /// <summary>托盘图标：显示主界面、退出程序。</summary>
    [SupportedOSPlatform("windows")]
    public sealed class WpfTrayIcon : IDisposable {

        /// <summary>日志分类。</summary>
        private const string Cat = "Shell";

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>托盘图标本体。</summary>
        private NotifyIcon _icon;

        /// <summary>图标句柄。NotifyIcon 不负责释放，得自己留着放掉。</summary>
        private Icon _iconHandle;

        /// <summary>被托管的主窗口。</summary>
        private Window _window;

        /// <summary>是不是正在真的退出（走托盘「退出」或 Application.Shutdown）。</summary>
        private bool _exiting;

        /// <summary>本次运行是否已经提示过「收进托盘了」。</summary>
        private bool _hintShown;

        /// <param name="log">应用日志，可为 null。</param>
        public WpfTrayIcon (IAppLogger log = null) => _log = log;

        /// <summary>
        /// 把主窗口挂上托盘。
        /// </summary>
        /// <param name="window">主窗口。</param>
        /// <remarks>
        /// 必须在 UI 线程调用。托盘建不起来时只记一条日志就算了——
        /// 没有托盘顶多是关窗口即退出，不该因此让整个程序起不来。
        /// </remarks>
        public void Attach (Window window) {
            if (window == null || _icon != null) return;

            _window = window;

            try {
                _iconHandle = LoadIcon();

                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("显示主界面", null, (_, __) => ShowWindow());
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出程序", null, (_, __) => ExitApp());

                _icon = new NotifyIcon {
                    Icon = _iconHandle,
                    Visible = true,
                    Text = "CommunicationKernel 桌面版",
                    ContextMenuStrip = menu,
                };

                // 双击是打开主界面最顺手的方式，与 Windows 上其它常驻程序一致
                _icon.DoubleClick += (_, __) => ShowWindow();

                _window.Closing += OnWindowClosing;
            } catch (Exception ex) {
                _log?.Warn(Cat, "托盘图标创建失败，关窗口将直接退出：" + ex.Message);
                Dispose();
            }
        }

        /// <summary>真正退出程序（托盘菜单「退出」）。</summary>
        public void ExitApp () {
            _exiting = true;
            Dispose();
            System.Windows.Application.Current?.Shutdown();
        }

        /// <summary>把主窗口显示出来并置前。</summary>
        private void ShowWindow () {
            if (_window == null) return;
            BringToFront(_window);
        }

        /// <summary>
        /// 把窗口显示出来并置前：收在托盘里的显示出来，最小化的还原。
        /// </summary>
        /// <remarks>托盘双击与「再双击 exe 唤起已在运行的那份」（SingleInstance）共用这一段。</remarks>
        public static void BringToFront (Window window) {
            window.Show();

            // 最小化状态下 Show() 不会还原，得显式设回常规
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            window.Activate();
            window.Topmost = true;   // 抢一次前台，随即恢复——否则可能只是在任务栏闪一下
            window.Topmost = false;
        }

        /// <summary>
        /// 关窗口：收进托盘，不退出。
        /// </summary>
        /// <param name="sender">主窗口。</param>
        /// <param name="e">可取消的关闭事件。</param>
        private void OnWindowClosing (object sender, System.ComponentModel.CancelEventArgs e) {
            // 托盘菜单选了「退出」时不能再拦，否则程序关不掉
            if (_exiting || _icon == null) return;

            e.Cancel = true;
            _window.Hide();

            // 只提示一次：每次关窗都弹气泡会变成噪音
            if (!_hintShown) {
                _hintShown = true;
                try {
                    _icon.ShowBalloonTip(4000, "仍在后台运行",
                        "通讯引擎与变量轮询没有停。双击托盘图标可重新打开界面；"
                        + "要完全退出，请在托盘图标上点右键 → 退出程序。",
                        ToolTipIcon.Info);
                } catch {
                    // 气泡提示被系统策略关掉时会抛，不影响主流程
                }

                _log?.Info(Cat, "主界面已收进托盘，后台继续运行");
            }
        }

        /// <summary>
        /// 取程序自己的图标。
        /// </summary>
        /// <returns>图标；取不到时回落到系统默认应用图标。</returns>
        /// <remarks>
        /// 从 exe 里抽，而不是再嵌一份 ico 资源：这样托盘图标与任务栏、
        /// 「程序和功能」里看到的永远是同一个，换图标时也只需改一处。
        /// </remarks>
        private static Icon LoadIcon () {
            string exe = Environment.ProcessPath;

            if (!string.IsNullOrEmpty(exe)) {
                Icon fromExe = Icon.ExtractAssociatedIcon(exe);
                if (fromExe != null) return fromExe;
            }

            return SystemIcons.Application;
        }

        /// <summary>移除托盘图标并释放资源。可重复调用。</summary>
        public void Dispose () {
            if (_window != null) {
                _window.Closing -= OnWindowClosing;
                _window = null;
            }

            if (_icon != null) {
                _icon.Visible = false;
                _icon.ContextMenuStrip?.Dispose();
                _icon.Dispose();
                _icon = null;
            }

            if (_iconHandle != null) {
                _iconHandle.Dispose();
                _iconHandle = null;
            }
        }
    }
}
