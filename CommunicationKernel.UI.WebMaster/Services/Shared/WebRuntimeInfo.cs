// -----------------------------------------------------------------------------
// 文件: Services/WebRuntimeInfo.cs
// 层级: UI 层 — Blazor Server
// 作用: 记录本进程「实际」在用的端口，供界面显示。
//
// 为什么需要它:
//   设置页要显示"当前实际监听的是哪个端口"，有三个候选来源，只有一个是对的：
//     · 配置文件——改过端口但还没重启时，配置是新值、实际跑的是旧值，
//       拿它当"当前"会与现实矛盾；
//     · 浏览器地址栏（Nav.BaseUri）——本机直连时碰巧正确，
//       但经反向代理访问时拿到的是<b>代理</b>的端口（https 就是 443），
//       于是页面显示"当前实际监听 443"、局域网地址也拼成 192.168.x.x:443，
//       全是不存在的地址；更糟的是端口输入框被预填成 443，
//       操作员顺手点保存，下次启动就会去绑 443。
//     · 启动时真正解析出来的值——只有它任何情况下都对。
//   本类就是把第三个值带到界面上。
//
//   引擎在哪也是启动时才定下来的（见 Main.cs）：本机没有引擎在跑，本进程自己带起；
//   已经有了（桌面版先开了，或独立 Hosting.App 在跑），后开的连先开的，共用它。
//   界面上「引擎在本进程」「5000 被本进程占用」这类说法要跟着这个事实走。
// -----------------------------------------------------------------------------

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>本进程启动时实际采用的端口与引擎来源。启动后不再变化。</summary>
/// <param name="ListenPort">Web 界面监听的端口。</param>
/// <param name="GrpcPort">
/// gRPC 端口。自带引擎时由本进程监听（绑全网卡，供 WPF 上位机连接）；
/// 共用时是先开的那个程序的引擎端口，本进程只连不听。
/// </param>
/// <param name="EngineShared">true = 本机已有引擎在跑，本进程没有起自己的，共用它。</param>
public sealed record WebRuntimeInfo(int ListenPort, int GrpcPort, bool EngineShared)
{
    /// <summary>引擎的回环地址，本进程的 HostingClient 连这里。</summary>
    public string GrpcAddress => "http://127.0.0.1:" + GrpcPort;
}
