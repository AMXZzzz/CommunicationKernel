// -----------------------------------------------------------------------------
// 文件: Views/Shell/SingleInstance.cs
// 层级: UI 层 — WPF 外壳
// 作用: 桌面版每个登录会话只跑一份。再双击 exe 不再起第二份，而是把已在运行那份的主界面唤出来。
//
// 为什么必须单实例:
//   关窗口只是收进托盘，操作员以为关掉了，再双击一次——此前就多出一份：托盘里并排几个一样的图标；
//   更要紧的是几份各自跑着变量轮询、MES 保持与自动连接，同一条启动指令被几份轮流重发，
//   同一份 config\ 被几份交替覆盖写。
//
// 与另外两个程序的关系（各用各的互斥量名，互不相拦）:
//   桌面版     Local\CommunicationKernel.UI.Wpf         本文件
//   Web 版     Local\CommunicationKernel.UI.WebMaster   TrayHost.MutexName
//   独立引擎   Local\CommunicationKernel.Hosting.App    HostingComposition.InstanceMutexName（也是引擎互斥量）
//   引擎互斥量管「本机只有一份引擎」，本文件管「只有一份桌面版界面」，是两件事：
//   桌面版抢不到引擎互斥量时照样打开、连已在跑的引擎（见 EmbeddedEngineHost）。
//
// 为什么是 Local\ 而不是 Global\: 与 Web 版同一个理由——远程桌面的另一个用户应当能开自己的一份。
//
// 唤起的做法与 Web 版一致（两端各写一份，见 Web 的 Main.cs NotifyRunningInstance / TrayHost）:
//   后来者置位一个命名事件后退出，已在运行的那份等在这个事件上。
//   事件在抢到互斥量后立刻建好，而主窗口显示之后才开始等——中间这段到的信号留在事件上（AutoReset），
//   一开始等就会收到，不会丢。
// -----------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace CommunicationKernel.UI.Wpf.Views.Shell {

    /// <summary>桌面版单实例：互斥量 + 「请把主界面打开」的命名事件。程序退出前一直持有。</summary>
    internal sealed class SingleInstance : IDisposable {

        /// <summary>单实例互斥量名。</summary>
        internal const string MutexName = @"Local\CommunicationKernel.UI.Wpf";

        /// <summary>「请把主界面打开」的跨进程信号名。</summary>
        internal const string ShowEventName = @"Local\CommunicationKernel.UI.Wpf.Show";

        /// <summary>持有的互斥量；没权限建时为 null（不拦，照常启动）。</summary>
        private readonly Mutex? _mutex;

        /// <summary>唤起信号；建不起来时为 null，后来者会退回到弹框提示。</summary>
        private readonly EventWaitHandle? _showEvent;

        /// <summary>在唤起信号上的等待登记。</summary>
        private RegisteredWaitHandle? _wait;

        private SingleInstance(Mutex? mutex, EventWaitHandle? showEvent) {
            _mutex = mutex;
            _showEvent = showEvent;
        }

        /// <summary>
        /// 抢单实例。
        /// </summary>
        /// <returns>本进程是第一份时返回持有者；已有一份在跑时返回 null。</returns>
        /// <remarks>
        /// 互斥量已存在不等于有人在跑：别的进程可能只是开着它的句柄（比如正在退出的后来者）。
        /// 所以已存在时再试着拿一次——拿得到（或拿到的是上一份崩溃后遗弃的）就是本进程的。
        /// 没权限建命名互斥量时不拦：宁可多一份，也不能让程序打不开。
        /// </remarks>
        public static SingleInstance? TryAcquire() {
            Mutex? mutex = null;
            try {
                mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
                bool owned = createdNew;
                if (!owned) {
                    try {
                        owned = mutex.WaitOne(0);
                    } catch (AbandonedMutexException) {
                        owned = true;   // 上一份崩溃后遗弃的，本进程接手
                    }
                }
                if (!owned) {
                    mutex.Dispose();
                    return null;
                }
            } catch (Exception) when (mutex is null) {
                // 没权限建命名互斥量：不拦
            }

            EventWaitHandle? showEvent = null;
            try {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            } catch (Exception) {
                // 建不起来：后来者唤不起本进程，会退回到弹框，说一句「已经在运行」
            }
            return new SingleInstance(mutex, showEvent);
        }

        /// <summary>
        /// 已有一份在跑：让它把主界面唤出来。本进程随后退出。
        /// </summary>
        public static void NotifyRunningInstance() {
            // 本进程是用户刚双击起来的，手里有抢前台的权利；让给已在运行的那份，
            // 否则它的窗口多半只在任务栏上闪一下，不会真的到最前面
            _ = AllowSetForegroundWindow(ASFW_ANY);

            try {
                using EventWaitHandle show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
                return;
            } catch (Exception) {
                // 事件没建起来或没权限：退回到弹框
            }

            // 这里刻意用系统 MessageBox：本进程马上就退出，不值得为一句话去建自绘弹窗
            MessageBox.Show(
                "CommunicationKernel 桌面版已经在运行。\n请看右下角托盘图标：双击打开主界面，右键可退出。",
                "CommunicationKernel 桌面版", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>开始等唤起信号。回调在线程池线程上执行，切回 UI 线程是调用方的事。</summary>
        public void ListenForShow(Action onShow) {
            if (_showEvent is null || _wait is not null)
                return;
            _wait = ThreadPool.RegisterWaitForSingleObject(
                _showEvent, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);
        }

        /// <summary>不再响应唤起信号。退出一开始就调：窗口正在关，再去显示它只会抛异常。</summary>
        public void StopListening() {
            _wait?.Unregister(null);
            _wait = null;
        }

        /// <summary>
        /// 放掉互斥量与事件。放在退出流程的最后：停引擎要几秒，这期间再双击，
        /// 不该让新的一份起来去连一个正在拆的引擎、和正在关的这份抢端口。
        /// </summary>
        /// <remarks>
        /// 退出流程走到这里时多半已不在 UI 线程上，释放不了所有权（互斥量只能由持有它的线程释放），
        /// 所以只关句柄：进程一退，系统就把它放了；下一份拿到的是「遗弃」的互斥量，TryAcquire 已按接手处理。
        /// </remarks>
        public void Dispose() {
            StopListening();
            _showEvent?.Dispose();
            _mutex?.Dispose();
        }

        private const int ASFW_ANY = -1;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
