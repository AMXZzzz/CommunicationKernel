#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Logging/AppLogLoggerProvider.cs
// 层级: UI 层 — WPF 日志
// 作用: 把 Microsoft.Extensions.Logging 的警告与错误转发到「通讯日志」页。
//
// 为什么需要它:
//   SDK（HostingClient）和引擎里的诊断信息都写在 ILogger 上，而本程序的
//   ILogger 只接了 Console 和 Debug——WinExe 没有控制台，现场也不会挂调试器，
//   于是那些信息等于不存在。
//   典型后果：查询串口的 RPC 失败时，SDK 把异常降级成空列表并记一条 Warning，
//   界面只看到「没有串口」，而真正的原因（连不上、被代理挡了、宿主是旧版本）
//   只写在那条谁也看不到的日志里。
//
// 只转发 Warning 及以上:
//   Information 级别里有大量 gRPC / Kestrel 的逐请求日志，几秒就能把
//   两千条的环形缓冲冲干净，真正要看的东西反而被挤掉。
// -----------------------------------------------------------------------------

using System;
using Microsoft.Extensions.Logging;

using CommunicationKernel.UI.Wpf.Core.Logging;

namespace CommunicationKernel.UI.Wpf.Services.Logging {

    /// <summary>把 ILogger 的警告与错误转发到应用日志。</summary>
    public sealed class AppLogLoggerProvider : ILoggerProvider {

        /// <summary>应用日志（通讯日志页的数据源）。</summary>
        private readonly IAppLogger _app;

        /// <param name="app">应用日志。</param>
        public AppLogLoggerProvider (IAppLogger app)
            => _app = app ?? throw new ArgumentNullException(nameof(app));

        /// <inheritdoc/>
        public ILogger CreateLogger (string categoryName) => new Forwarder(_app, categoryName);

        /// <inheritdoc/>
        public void Dispose () { }

        /// <summary>单个类别的转发器。</summary>
        private sealed class Forwarder : ILogger {

            /// <summary>应用日志。</summary>
            private readonly IAppLogger _app;

            /// <summary>日志分类，取类名最后一段（HostingClient 而不是整串命名空间）。</summary>
            private readonly string _cat;

            /// <param name="app">应用日志。</param>
            /// <param name="category">原始类别名。</param>
            public Forwarder (IAppLogger app, string category) {
                _app = app;
                int dot = category?.LastIndexOf('.') ?? -1;
                _cat = dot >= 0 && dot + 1 < category.Length ? category.Substring(dot + 1) : (category ?? "Log");
            }

            /// <inheritdoc/>
            public IDisposable BeginScope<TState> (TState state) => null;

            /// <inheritdoc/>
            public bool IsEnabled (LogLevel logLevel) => logLevel >= LogLevel.Warning;

            /// <inheritdoc/>
            public void Log<TState> (LogLevel logLevel, EventId eventId, TState state,
                                     Exception exception, Func<TState, Exception, string> formatter) {
                if (!IsEnabled(logLevel) || formatter == null) return;

                string text = formatter(state, exception);
                if (string.IsNullOrEmpty(text)) return;

                if (logLevel >= LogLevel.Error) _app.Error(_cat, text, exception);
                else                            _app.Warn(_cat, text);
            }
        }
    }
}
