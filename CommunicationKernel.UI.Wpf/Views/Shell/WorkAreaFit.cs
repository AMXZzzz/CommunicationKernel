// -----------------------------------------------------------------------------
// 文件: Views/Shell/WorkAreaFit.cs
// 层级: UI 层 — WPF 外壳
// 作用: 让主窗口待在所在屏幕的工作区里：显示前收进工作区；最大化时正好铺满工作区。
//
// 为什么需要（两处都是「自绘标题栏被挤出屏幕」，拖动区和最小化 / 关闭按钮一起没了）:
//   1. 主窗口默认 1280×900（逻辑像素）。笔记本 1920×1080 开 125% 缩放，工作区只有约 1536×826；
//      150% 时约 1280×688。CenterScreen 只居中、不收缩——窗口比工作区高，顶边就落到屏幕外，
//      标题栏整条看不见，窗口也拖不回来。
//   2. WindowStyle=None + WindowChrome 的窗口最大化时，系统仍按「带可缩放边框」的窗口摆放：
//      四边各溢出一个边框宽度（150% 缩放下实测 10 像素），而且按整块屏幕而不是工作区算，
//      底边盖住任务栏。标题栏顶上那一截被切掉。
//
// 做法:
//   1. SourceInitialized 时（CenterScreen 已算好位置，窗口还没画出来，改了不会闪）
//      读窗口所在屏幕的工作区，窗口比它大就收小并重新居中。
//   2. 处理 WM_GETMINMAXINFO，把最大化的位置与尺寸填成工作区。只改这两项、不标记已处理：
//      最小尺寸（MinWidth / MinHeight）仍由 WPF 自己填。
//   坐标一律按窗口自己的「设备像素 → 逻辑像素」换算（CompositionTarget.TransformFromDevice），
//   不论进程是哪种 DPI 感知方式都对得上。
// -----------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CommunicationKernel.UI.Wpf.Views.Shell {

    /// <summary>主窗口与屏幕工作区的适配。</summary>
    internal static class WorkAreaFit {

        /// <summary>挂到窗口上：显示前收进工作区一次，最大化时铺满工作区。在窗口显示之前调用。</summary>
        public static void Attach(Window window) {
            window.SourceInitialized += (_, _) => {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                HwndSource? source = HwndSource.FromHwnd(hwnd);
                if (source is null)
                    return;
                FitOnShow(window, hwnd, source);
                source.AddHook(WndProc);
            };
        }

        /// <summary>
        /// 把窗口矩形收进工作区（逻辑像素）。纯计算。
        /// </summary>
        /// <remarks>
        /// 被收小的那一维重新居中：原位置是 CenterScreen 按原尺寸算的，收小后还用它就偏到一边去了。
        /// 没收小的那一维保持原位，只是夹进工作区。
        /// </remarks>
        internal static Rect Fit(Rect window, Rect workArea) {
            double width = Math.Min(window.Width, workArea.Width);
            double height = Math.Min(window.Height, workArea.Height);

            double left = width < window.Width ? workArea.Left + (workArea.Width - width) / 2 : window.Left;
            double top = height < window.Height ? workArea.Top + (workArea.Height - height) / 2 : window.Top;

            left = Math.Max(workArea.Left, Math.Min(left, workArea.Right - width));
            top = Math.Max(workArea.Top, Math.Min(top, workArea.Bottom - height));
            return new Rect(left, top, width, height);
        }

        /// <summary>显示前按所在屏幕的工作区收一次。</summary>
        private static void FitOnShow(Window window, IntPtr hwnd, HwndSource source) {
            if (source.CompositionTarget is null
                || !TryGetMonitorInfo(hwnd, out MONITORINFO monitor)
                || !GetWindowRect(hwnd, out RECT bounds))
                return;

            Matrix toDip = source.CompositionTarget.TransformFromDevice;
            Rect work = ToDip(monitor.rcWork, toDip);
            Rect current = ToDip(bounds, toDip);

            // 最小尺寸比工作区还大时，Width / Height 收不下去（WPF 以 Min 为准），一并放宽。
            // 小屏上内容会挤，但标题栏在，窗口能拖、能最大化、能关
            window.MinWidth = Math.Min(window.MinWidth, work.Width);
            window.MinHeight = Math.Min(window.MinHeight, work.Height);

            Rect fitted = Fit(current, work);
            if (fitted == current)
                return;
            window.Width = fitted.Width;
            window.Height = fitted.Height;
            window.Left = fitted.Left;
            window.Top = fitted.Top;
        }

        /// <summary>最大化时铺满所在屏幕的工作区，而不是整块屏幕再往外溢一圈。</summary>
        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
            const int WM_GETMINMAXINFO = 0x0024;
            if (msg != WM_GETMINMAXINFO || !TryGetMonitorInfo(hwnd, out MONITORINFO monitor))
                return IntPtr.Zero;

            // 位置相对所在屏幕的左上角；尺寸就是工作区大小（设备像素，不用换算）
            MINMAXINFO info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            info.ptMaxPosition.X = monitor.rcWork.Left - monitor.rcMonitor.Left;
            info.ptMaxPosition.Y = monitor.rcWork.Top - monitor.rcMonitor.Top;
            info.ptMaxSize.X = monitor.rcWork.Right - monitor.rcWork.Left;
            info.ptMaxSize.Y = monitor.rcWork.Bottom - monitor.rcWork.Top;
            Marshal.StructureToPtr(info, lParam, false);

            // 不标记已处理：最小 / 最大拖动尺寸还要交给 WPF 按 MinWidth / MinHeight 填
            return IntPtr.Zero;
        }

        private static Rect ToDip(RECT r, Matrix toDip) =>
            new(toDip.Transform(new Point(r.Left, r.Top)), toDip.Transform(new Point(r.Right, r.Bottom)));

        private static bool TryGetMonitorInfo(IntPtr hwnd, out MONITORINFO info) {
            const uint MONITOR_DEFAULTTONEAREST = 2;
            info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info);
        }

        // ---------------------------------------------------------------- Win32

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    }
}
