#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/EngineStatus.cs
// 层级: UI 层 — WPF 服务
// 作用: 记下「这一次启动，通讯引擎是怎么来的」，给设置页显示。
//
// 为什么要单独一个类：
//   EmbeddedEngineHost 在 DI 容器建好<b>之后</b>才启动（它要用容器里的日志器，
//   又必须早于设备预载），所以它本身进不了容器。设置页的 ViewModel 却是
//   从容器里取的。这里放一个容器里的单例，App 启动完引擎后把结果填进来。
//
//   只存结果，不持有引擎本身：引擎的生命周期归 App 管，
//   让 ViewModel 拿到它的引用，就有人能在界面线程上 Dispose 它。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace CommunicationKernel.UI.Wpf.Services {

    /// <summary>本次启动时通讯引擎的来源。</summary>
    public enum EngineMode {

        /// <summary>还没走到启动引擎那一步。</summary>
        Pending,

        /// <summary>本进程自己带起了引擎。</summary>
        Embedded,

        /// <summary>地址指向别的机器，本进程只连接。</summary>
        Remote,

        /// <summary>本机已有 WebMaster 或 Hosting.App 在跑，本进程连它、不另起。</summary>
        Shared,

        /// <summary>该自起却没起来（多半是端口被别的程序占了）。</summary>
        Failed,
    }

    /// <summary>本次启动时通讯引擎的状况。DI 单例，由 App 在启动引擎后填写。</summary>
    public sealed class EngineStatus {

        /// <summary>引擎来源。</summary>
        public EngineMode Mode { get; private set; } = EngineMode.Pending;

        /// <summary>给人看的一句话，写明为什么是这种来源。</summary>
        public string Note { get; private set; } = "通讯引擎尚未启动";

        /// <summary>
        /// 本次启动实际在连的宿主地址（已规范化）。
        /// </summary>
        /// <remarks>
        /// 设置页保存新地址后要重启才生效；那之前界面仍连着这个。
        /// 不能每次现读 settings.json——读到的是「下次」的地址，不是「这次」的。
        /// </remarks>
        public string Address { get; private set; } = WpfAppSettings.FallbackAddress;

        /// <summary>本进程加载的协议 Id；非 <see cref="EngineMode.Embedded"/> 时为空表。</summary>
        public IReadOnlyList<string> Protocols { get; private set; } = Array.Empty<string>();

        /// <summary>写入启动结果。</summary>
        /// <param name="mode">引擎来源。</param>
        /// <param name="note">说明。</param>
        /// <param name="protocols">已加载的协议 Id。</param>
        /// <param name="address">本次实际在连的地址。</param>
        public void Set(EngineMode mode, string note, IReadOnlyList<string> protocols, string address) {
            Address = address ?? WpfAppSettings.FallbackAddress;
            Mode = mode;
            Note = note ?? string.Empty;
            Protocols = protocols ?? Array.Empty<string>();
        }
    }
}
