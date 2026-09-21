#nullable enable

// -----------------------------------------------------------------------------
// 文件: Services/WpfAppSettings.cs
// 层级: UI 层 — WPF
// 作用: 解析、校验 Hosting.App 地址。exe 旁 config 已保存的优先，否则用自己的 appsettings.json。
//
// 为什么地址要在这里校验，而不是交给 gRPC 客户端去报错：
//   HostingClient 是 DI 单例，在主窗口构造时被解析；它的构造函数里
//   GrpcChannel.ForAddress 遇到写坏的地址（漏了 http://、只写了 IP）会直接抛。
//   抛在启动阶段 = 程序打不开 = 用来改地址的设置页也打不开——
//   操作员只能去翻 exe 旁的 json 手改，而他并不知道问题出在那里。
//   所以两头都拦：设置页保存前校验（写不进坏地址），
//   读取时再校验一遍（手改或旧版本写进去的坏地址被跳过，回落到下一层）。
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace CommunicationKernel.UI.Wpf.Services;

/// <summary>WPF 侧 Host 地址的读取顺序与校验，避免 App、内嵌引擎与设置页各写一套。</summary>
internal static class WpfAppSettings
{
    /// <summary>两层都没有时的最后回落，与 Web 出厂值一致。</summary>
    public const string FallbackAddress = "http://localhost:5000";

    /// <summary>本端操作员配置：exe 旁 config/settings.json。</summary>
    public static string SettingsFile => WpfPaths.SettingsFile;

    /// <summary>本项目 appsettings.json，跟 exe 放在一起。</summary>
    public static string AppSettingsFile => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    // ============================================================================
    // 读取
    // ============================================================================

    /// <summary>
    /// 优先级：exe 旁 config/settings.json → 本项目 appsettings.json → 本机 5000。
    /// </summary>
    /// <param name="config">本项目配置；可为 null。</param>
    /// <returns>规范化后的地址，一定能被 gRPC 客户端接受。</returns>
    /// <remarks>哪一层写的地址不合法，就当那一层没写，继续往下找。</remarks>
    public static string ReadAddress(IConfiguration? config)
    {
        if (TryNormalize(TryReadSavedHostAddress(), out string saved, out _))
            return saved;

        if (TryNormalize(config?["Hosting.App:Address"], out string fromConfig, out _))
            return fromConfig;

        return FallbackAddress;
    }

    /// <summary>读 settings.json 里 HostAddress 的原文；没有或坏文件返回 null。不做校验。</summary>
    /// <param name="path">文件路径；省略时为 exe 旁 config/settings.json。</param>
    /// <returns>文件里写的地址，原样（去首尾空白）。</returns>
    public static string? TryReadSavedHostAddress(string? path = null)
    {
        try
        {
            path ??= SettingsFile;
            if (!File.Exists(path))
                return null;

            using JsonDocument doc = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("HostAddress", out JsonElement el))
                return null;
            string? addr = el.GetString();
            return string.IsNullOrWhiteSpace(addr) ? null : addr.Trim();
        }
        catch
        {
            return null;
        }
    }

    // ============================================================================
    // 校验
    // ============================================================================

    /// <summary>
    /// 把操作员输入的地址规范成 <c>http://主机:端口</c>。
    /// </summary>
    /// <param name="input">输入，如 <c>192.168.1.10:5000</c> 或 <c>http://localhost:5000/</c>。</param>
    /// <param name="normalized">成功时的规范地址；失败时为空串。</param>
    /// <param name="error">失败时给人看的原因，写明该怎么改；成功时为空串。</param>
    /// <returns>地址可用则为真。</returns>
    /// <remarks>
    /// <list type="bullet">
    /// <item>没写协议头时补 <c>http://</c>——现场最常见的写法就是「IP:端口」，
    /// 拒掉它只会让人多试几遍，而补上不会产生歧义；</item>
    /// <item>端口必须写明——不写时 http 默认 80，而引擎默认 5000，
    /// 静默用 80 的结果是「连不上」，人会去查网线而不是查地址；</item>
    /// <item>不许带路径——gRPC 的路径是服务名，地址后面多一截
    /// <c>/api</c> 会让每个调用都 404，报错却只说「不可用」。</item>
    /// </list>
    /// </remarks>
    public static bool TryNormalize(string? input, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "地址不能为空，例如 http://localhost:5000";
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host))
        {
            error = "看不懂这个地址。写成 http://主机:端口，例如 http://192.168.1.10:5000";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "只支持 http:// 或 https://，当前写的是 " + uri.Scheme + "://";
            return false;
        }

        // IsDefaultPort 为真说明原文没写端口（或恰好写了 80/443，那也不是引擎的端口）
        if (uri.IsDefaultPort)
        {
            error = "要写明端口，例如 " + uri.Scheme + "://" + uri.Host + ":5000";
            return false;
        }

        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "地址只写到端口为止，不要带路径（去掉「" + uri.PathAndQuery + "」）";
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    /// <summary>
    /// 地址是否指向本机回环，是则取出端口。
    /// </summary>
    /// <param name="address">形如 <c>http://localhost:5000</c>。</param>
    /// <param name="port">解析出的端口。</param>
    /// <returns>是本机回环地址且端口可用则为真。</returns>
    /// <remarks>
    /// 这决定 WPF 要不要在本进程带起引擎（见 EmbeddedEngineHost），
    /// 设置页也用它提前告诉人「填这个地址，保存后会发生什么」。
    /// localhost / 127.0.0.1 / ::1 都算本机。判错的代价是不对称的：
    /// 把远端误判成本机，会起一份没人用的引擎并占住端口；
    /// 把本机误判成远端，则是界面连一个根本没人起的地址，一直读不到数据。
    /// </remarks>
    public static bool TryGetLoopbackPort(string? address, out int port)
    {
        port = 0;

        if (string.IsNullOrWhiteSpace(address)) return false;
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri? uri)) return false;

        bool loopback =
            uri.IsLoopback
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

        if (!loopback) return false;
        if (uri.Port is < 1 or > 65535) return false;

        port = uri.Port;
        return true;
    }
}
