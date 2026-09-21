#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/EmbeddedEngineHost.cs
// 层级: UI 层 — WPF 服务实现
// 作用: 在 WPF 进程内带起通讯引擎（Hosting.App 的引擎 + gRPC 端点），
//       让界面不必再单独启动 Hosting.App.exe。
//
// 与 WebMaster 的关系：
//   两者都内嵌宿主，而宿主互斥量（HostingComposition.InstanceMutexName）是
//   全机唯一的。这里的做法与 WebMaster 略有不同：
//     · WebMaster 抢不到互斥量时<b>拒绝启动</b>——它是服务端，让两个服务端
//       同时对同一批 PLC 下发是危险的；
//     · WPF 抢不到时<b>不起自己的引擎，直接连已经在跑的那个</b>。
//       它本来就是客户端，界面照样能用，没有理由因此打不开。
//
// 分层：
//   本类是 UI 层里唯一碰引擎类型的地方，而它碰的只有 HostingComposition
//   那三个组合入口。界面代码一律经 Hosting.Sdk 的 gRPC 客户端访问，
//   不因为同进程就直接调引擎——那会让「UI 层不持有协议知识」这条约束失效。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.App;
using CommunicationKernel.UI.Wpf.Core.Logging;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CommunicationKernel.UI.Wpf.Services {

    /// <summary>进程内的通讯引擎。</summary>
    public sealed class EmbeddedEngineHost : IAsyncDisposable {

        /// <summary>日志分类名。</summary>
        private const string Cat = "内嵌引擎";

        /// <summary>已启动的 Web 宿主；未自起引擎时为 null。</summary>
        private readonly WebApplication _app;

        /// <summary>持有的宿主互斥量；未自起引擎时为 null。</summary>
        private readonly Mutex _lock;

        /// <summary>应用日志。</summary>
        private readonly IAppLogger _log;

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <param name="app">已启动的 Web 宿主。</param>
        /// <param name="hostingLock">持有的宿主互斥量。</param>
        /// <param name="log">应用日志。</param>
        private EmbeddedEngineHost(WebApplication app, Mutex hostingLock, IAppLogger log) {
            _app = app;
            _lock = hostingLock;
            _log = log;
        }

        /// <summary>本进程有没有真的起了引擎。false 表示连的是别人起的那个。</summary>
        public bool IsHosting => _app != null;

        /// <summary>已加载的协议 Id；未自起引擎时为空表。</summary>
        public IReadOnlyList<string> Protocols { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// 按需在本进程起一份引擎。
        /// </summary>
        /// <param name="address">界面配置里的宿主地址。</param>
        /// <param name="log">应用日志。</param>
        /// <returns>
        /// 引擎句柄。<see cref="IsHosting"/> 为 false 表示没有自起——
        /// 要么地址指向别的机器，要么本机已经有宿主在跑。这<b>不是失败</b>，
        /// 界面照常连过去即可。
        /// </returns>
        /// <remarks>
        /// 三种情况不自起引擎，各有各的理由：
        /// <list type="bullet">
        /// <item>地址不是本机回环——操作员刻意指向了另一台机器的引擎，
        /// 这时再起一份本地的只会白占端口，而界面连的仍是远端那个；</item>
        /// <item>互斥量已被占用——本机已经有 WebMaster 或 Hosting.App 在跑，
        /// 两份引擎对同一批 PLC 下发是危险的；</item>
        /// <item>端口解析不出来——地址写坏了，这时起在哪个口上都是猜。</item>
        /// </list>
        /// <para>
        /// 启动失败<b>不抛</b>：引擎起不来时界面仍要能打开，让操作员看到日志、
        /// 改地址、或者去查是谁占了端口。抛出去会变成「双击图标什么都不发生」。
        /// </para>
        /// </remarks>
        public static async Task<EmbeddedEngineHost> StartAsync(string address, IAppLogger log) {
            if (!TryGetLoopbackPort(address, out int port)) {
                log?.Info(Cat, "宿主地址「" + address + "」不是本机回环，本进程不起引擎，直接连过去");
                return new EmbeddedEngineHost(null, null, log);
            }

            Mutex hostingLock = null;
            try {
                hostingLock = new Mutex(
                    initiallyOwned: true, HostingComposition.InstanceMutexName, out bool free);

                if (!free) {
                    // 本机已经有 WebMaster 或 Hosting.App 在跑。不抢，连过去就是
                    hostingLock.Dispose();
                    log?.Info(Cat, "本机已有通讯引擎在运行，本进程不再起一份，直接连 " + address);
                    return new EmbeddedEngineHost(null, null, log);
                }
            } catch (AbandonedMutexException) {
                // 上一份崩溃后互斥量被遗弃，本进程已经接手，继续启动
            } catch (Exception ex) {
                // 没有命名互斥量权限（受限账户、某些组策略）。不因此放弃：
                // 真有人占着端口的话，下面 StartAsync 会失败并被接住
                log?.Warn(Cat, "取宿主互斥量失败，仍尝试启动引擎: " + ex.Message);
                hostingLock = null;
            }

            try {
                WebApplication app = Build(port);
                await app.StartAsync().ConfigureAwait(false);

                EmbeddedEngineHost host = new EmbeddedEngineHost(app, hostingLock, log) {
                    Protocols = HostingComposition.Warmup(app),
                };

                log?.Info(Cat, "通讯引擎已在本进程启动，gRPC 监听 127.0.0.1:" + port
                    + "　已加载 " + host.Protocols.Count + " 个协议");

                return host;
            } catch (Exception ex) {
                // 最常见的是端口被占。把话说明白——「连接失败」那种提示
                // 会让人去查网线，而问题在本机
                log?.Error(Cat,
                    "通讯引擎启动失败（端口 " + port + " 可能已被占用）：" + ex.Message
                    + "。界面仍可打开，但读写会一直失败。", ex);

                try { hostingLock?.ReleaseMutex(); } catch { }
                hostingLock?.Dispose();

                return new EmbeddedEngineHost(null, null, log);
            }
        }

        /// <summary>搭出只跑 gRPC 的最小 Web 宿主。</summary>
        /// <param name="port">gRPC 端口。</param>
        /// <returns>尚未启动的宿主。</returns>
        /// <remarks>
        /// <b>只绑回环，不用 ListenAnyIP。</b>这个 gRPC 口能写 PLC 且没有认证——
        /// WebMaster 绑全网卡是因为它本来就是给别的机器用的服务端，
        /// 而本程序是操作员桌面端，引擎只服务于本进程。绑全网卡等于把一个
        /// 能改产线设定值的接口挂到车间网上，而界面上没有任何地方提示这件事。
        /// </remarks>
        private static WebApplication Build(int port) {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();

            // ASPNETCORE_URLS 会压掉下面的显式绑定
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);

            builder.WebHost.ConfigureKestrel(options =>
                options.ListenLocalhost(port, HostingComposition.ListenGrpc));

            HostingComposition.AddServices(builder.Services, builder.Configuration);

            WebApplication app = builder.Build();
            HostingComposition.MapEndpoints(app);

            return app;
        }

        /// <summary>
        /// 从配置地址里取出「本机回环 + 端口」。
        /// </summary>
        /// <param name="address">形如 <c>http://localhost:5000</c>。</param>
        /// <param name="port">解析出的端口。</param>
        /// <returns>是本机回环地址且端口可用则为真。</returns>
        /// <remarks>
        /// localhost / 127.0.0.1 / ::1 都算本机。判错的代价是不对称的：
        /// 把远端误判成本机，会起一份没人用的引擎并占住端口；
        /// 把本机误判成远端，则是界面连一个根本没人起的地址，一直读不到数据。
        /// </remarks>
        private static bool TryGetLoopbackPort(string address, out int port) {
            port = 0;

            if (string.IsNullOrWhiteSpace(address)) return false;
            if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri uri)) return false;

            bool loopback =
                uri.IsLoopback
                || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

            if (!loopback) return false;
            if (uri.Port is < 1 or > 65535) return false;

            port = uri.Port;
            return true;
        }

        /// <summary>停掉引擎并放开互斥量。</summary>
        /// <returns>停止任务。</returns>
        /// <remarks>
        /// 必须在进程退出前跑完：不停的话 Kestrel 还占着端口，
        /// 而现场「关掉再开一次」是排障的第一反应——第二次会起不来。
        /// </remarks>
        public async ValueTask DisposeAsync() {
            if (_disposed) return;
            _disposed = true;

            if (_app != null) {
                try {
                    await _app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    await _app.DisposeAsync().ConfigureAwait(false);
                } catch (Exception ex) {
                    // 退出途中的异常只记不抛：抛出去会让进程带着非零码结束，
                    // 而此刻界面已经关了，没人看得到
                    _log?.Warn(Cat, "停止通讯引擎时出错: " + ex.Message);
                }
            }

            if (_lock != null) {
                try { _lock.ReleaseMutex(); } catch { }
                _lock.Dispose();
            }
        }
    }
}
