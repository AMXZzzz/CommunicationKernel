#nullable disable

// -----------------------------------------------------------------------------
// 文件: Views/Pages/Device/AddDeviceMarker.cs
// 层级: UI 层 — WPF Views
// 作用: 设备列表末尾的“添加”占位对象；DevicePage 的 DataTemplate 据此画出虚线「添加设备」卡。
// -----------------------------------------------------------------------------

namespace CommunicationKernel.UI.Wpf.Views.Pages.Device {
    /// <summary>
    /// 设备列表末尾的“添加”占位对象（非真实设备）。
    /// 采用单例模式提供唯一实例，供 UI 绑定的集合在末尾添加一个“占位卡片”，
    /// DevicePage.xaml 里的 DataTemplate 按该类型画出虚线「添加设备」卡，而非普通设备卡片。
    /// </summary>
    public sealed class AddDeviceMarker {
        /// <summary>全局唯一占位实例。</summary>
        public static readonly AddDeviceMarker Instance = new AddDeviceMarker();

        /// <summary>私有构造：本类型是纯标记，只允许存在 <see cref="Instance"/> 一个实例。</summary>
        private AddDeviceMarker () {
        }
    }
}
