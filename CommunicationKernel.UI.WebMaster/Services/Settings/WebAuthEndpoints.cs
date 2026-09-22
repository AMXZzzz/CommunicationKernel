// -----------------------------------------------------------------------------
// 文件: Services/WebAuthEndpoints.cs
// 层级: UI 层 — WebMaster 访问控制
// 作用: 登录 / 登出端点，以及登录页的 HTML。
//
// 为什么用最小 API 而不是 Blazor 组件:
//   登录要写 Cookie，而 Cookie 只能在<b>普通 HTTP 响应</b>里下发。
//   Blazor Server 的交互组件跑在 SignalR 线路上，那时响应头早就发完了，
//   在组件里调 SignAsync 会抛"响应已开始"。
//   用最小 API + 一个纯 HTML 表单，绕开整个渲染模式问题，
//   也保证登录页在线路建立<b>之前</b>就能显示——否则未登录时连页面都出不来。
//
// 作用范围:
//   认证只加在 Blazor 端点上（见 Program.cs 的 RequireAuthorization）。
//   gRPC 的 :5000 <b>不受影响</b>——WPF 与本进程回环调用都不带 Cookie，
//   给它加认证会让上位机直接连不上引擎。
//   那个口的隔离靠不对外暴露，见部署文档。
// -----------------------------------------------------------------------------

using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>登录相关的端点与页面。</summary>
public static class WebAuthEndpoints
{
    /// <summary>登录页与登出的路径，Program.cs 与本类共用。</summary>
    public const string LoginPath = "/login";

    /// <summary>登出路径。</summary>
    public const string LogoutPath = "/logout";

    /// <summary>
    /// 口令错误时的固定延迟（毫秒）。
    /// </summary>
    /// <remarks>
    /// 不做完整的限流，只加一个固定延迟：把每秒可试次数从上千压到几次，
    /// 对在线爆破已经足够，也不会因为记状态而引入新的复杂度。
    /// 固定值而非递增——递增需要按来源记账，而来源在反代后面全是同一个 IP。
    /// </remarks>
    private const int FailureDelayMs = 800;

    /// <summary>注册 /login 与 /logout。</summary>
    /// <param name="app">应用。</param>
    public static void MapAuthEndpoints(this WebApplication app)
    {
        // 登录页本身必须允许匿名，否则会重定向到自己形成死循环
        app.MapGet(LoginPath, (HttpContext ctx, string? returnUrl, bool? failed) =>
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            return ctx.Response.WriteAsync(
                BuildLoginHtml(ctx.Request.PathBase, returnUrl, failed == true, WebAuthStore.State()));
        }).AllowAnonymous();

        app.MapPost(LoginPath, async (HttpContext ctx, WebAuthStore auth) =>
        {
            IFormCollection form = await ctx.Request.ReadFormAsync().ConfigureAwait(false);
            string password = form["password"].ToString();
            string returnUrl = form["returnUrl"].ToString();

            if (!auth.Verify(password))
            {
                // 延迟后再回登录页。不提示"口令错误"以外的任何细节
                await Task.Delay(FailureDelayMs).ConfigureAwait(false);
                return Results.Redirect(
                    ctx.Request.PathBase + LoginPath + "?failed=true" + ReturnUrlQuery(returnUrl));
            }

            ClaimsPrincipal user = new(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.Name, "operator") },
                CookieAuthenticationDefaults.AuthenticationScheme));

            await ctx.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                user,
                new AuthenticationProperties { IsPersistent = true }).ConfigureAwait(false);

            // 只接受本站内的相对路径，避免被构造成跳转到外部站点的钓鱼链接
            string target = IsSafeReturnUrl(returnUrl) ? returnUrl : "/";
            return Results.Redirect(ctx.Request.PathBase + target);
        }).AllowAnonymous().DisableAntiforgery();

        app.MapPost(LogoutPath, async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                     .ConfigureAwait(false);
            return Results.Redirect(ctx.Request.PathBase + LoginPath);
        }).DisableAntiforgery();
    }

    /// <summary>
    /// 判断回跳地址是否安全。
    /// </summary>
    /// <remarks>
    /// 只允许 <c>/xxx</c> 形式的站内相对路径。
    /// <c>//evil.com</c> 会被浏览器当成协议相对的<b>外部</b>地址，
    /// 因此必须连同它一起挡掉——这是开放重定向最常见的绕过写法。
    /// </remarks>
    private static bool IsSafeReturnUrl(string? url) =>
        !string.IsNullOrEmpty(url)
        && url.StartsWith('/')
        && !url.StartsWith("//", StringComparison.Ordinal);

    /// <summary>把回跳地址拼成查询串；不安全或为空时返回空串。</summary>
    private static string ReturnUrlQuery(string? returnUrl) =>
        IsSafeReturnUrl(returnUrl) ? "&returnUrl=" + Uri.EscapeDataString(returnUrl!) : string.Empty;

    /// <summary>
    /// 生成登录页 HTML。
    /// </summary>
    /// <remarks>
    /// 手写 HTML 而不是复用 Blazor 布局：登录页要在线路建立之前就能显示，
    /// 而且它是未认证用户唯一能看到的页面，越少依赖越不容易出问题。
    /// 样式复用 base/tablet/mobile 三份，观感与主界面一致。
    /// <para>
    /// 按 <paramref name="state"/> 出三种页面：
    /// <list type="bullet">
    /// <item><b>On</b>：口令框 + 登录。</item>
    /// <item><b>Locked</b>：只有锁定说明与恢复步骤，<b>不给口令框</b>——给了也进不去，
    /// 只会让人反复试、以为自己记错了口令。说明里只写相对路径：本页匿名可见，
    /// 不该把服务器目录结构告诉访客。</item>
    /// <item><b>Off</b>：门槛装着、口令却已不在（运行中删了文件或在设置页取消了登录，还没重启），
    /// 一个「进入」按钮即可。</item>
    /// </list>
    /// </para>
    /// </remarks>
    /// <param name="pathBase">反代下的路径前缀。</param>
    /// <param name="returnUrl">登录后回跳的地址。</param>
    /// <param name="failed">上一次提交口令不对。</param>
    /// <param name="state">口令门槛的当前状态。</param>
    internal static string BuildLoginHtml(string pathBase, string? returnUrl, bool failed, WebAuthState state)
    {
        string action = pathBase + LoginPath;
        string hidden = IsSafeReturnUrl(returnUrl)
            ? $"<input type=\"hidden\" name=\"returnUrl\" value=\"{HtmlEncode(returnUrl!)}\" />"
            : string.Empty;

        // 锁定时「口令不正确」是假话：不是口令错，是谁都进不来；未设口令时也不存在错口令
        failed = failed && state == WebAuthState.On;

        // 失败提示要能一眼看到。
        //
        // 原来只是一行 12.5px 的小字，在按桌面宽度渲染的手机上缩到几个像素高，
        // 用户的实际观感是「点了登录，页面闪一下，什么都没发生」，
        // 会以为是网络问题而反复重试同一个错口令。
        // 所以：字号加大、加粗、留白拉开，并且标注 role=alert 让读屏软件也播报。
        string error = failed
            ? "<div class=\"status-msg status-error\" role=\"alert\" " +
              "style=\"margin-bottom:14px;font-size:15px;font-weight:600;padding:12px 14px\">" +
              "口令不正确，请重新输入</div>"
            : string.Empty;

        // 标题也带上：手机上标签页标题有时比页面内容更早被注意到，
        // 而且刷新后标题变了本身就是"这次提交被处理过了"的信号。
        string title = state == WebAuthState.Locked ? "登录已锁定 — CommunicationKernel"
                     : failed ? "口令不正确 — CommunicationKernel"
                     : "登录 — CommunicationKernel";

        StringBuilder sb = new();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\" />");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1, viewport-fit=cover\" />");
        sb.Append("<title>").Append(title).Append("</title>");
        sb.Append($"<link rel=\"icon\" type=\"image/svg+xml\" href=\"{pathBase}/favicon.svg\" />");
        // 三份按平台拆开的样式，顺序与 App.razor 一致且不能变——
        // 媒体查询不增加优先级，颠倒后窄屏覆盖会被静默盖掉
        sb.Append($"<link rel=\"stylesheet\" href=\"{pathBase}/css/base.css\" />");
        sb.Append($"<link rel=\"stylesheet\" href=\"{pathBase}/css/tablet.css\" />");
        sb.Append($"<link rel=\"stylesheet\" href=\"{pathBase}/css/mobile.css\" />");

        // 与 App.razor 里那段同源：部分浏览器（华为/鸿蒙等）忽略 viewport，
        // 按 ~980px 桌面宽排版，整页缩到手机屏上，字全都小得看不清——
        // 登录页尤其要命，因为错误提示恰恰是这时候最需要看清的东西。
        // 本页是手写 HTML、不加载 app.js，所以必须自带一份。
        sb.Append("<script>(function(){var u=navigator.userAgent||\"\";");
        sb.Append("if(!/Android|iPhone|iPod|iPad|Mobile|Huawei|Harmony|HMSCore|MicroMessenger/i.test(u))return;");
        sb.Append("var s=Math.min(screen.width||9999,screen.height||9999);");
        sb.Append("var m=document.querySelector('meta[name=\"viewport\"]');if(!m)return;");
        sb.Append("m.setAttribute('content','width='+(s>0&&s<900?s:'device-width')");
        sb.Append("+', initial-scale=1, viewport-fit=cover');})();</script>");
        sb.Append("<style>");
        sb.Append("body{display:flex;align-items:center;justify-content:center;min-height:100dvh;margin:0;padding:16px}");
        sb.Append(".login-card{width:min(360px,100%)}");
        sb.Append(".login-card h1{font-size:16px;margin:0 0 4px}");
        sb.Append("</style></head><body>");
        sb.Append("<form class=\"settings-card login-card\" method=\"post\" action=\"").Append(action).Append("\">");
        sb.Append("<h1>CommunicationKernel</h1>");

        switch (state)
        {
            case WebAuthState.Locked:
                // 刷新链接带着回跳地址：删完文件回来点它，进门后仍回到原先要去的页面
                string again = action + (IsSafeReturnUrl(returnUrl)
                    ? "?returnUrl=" + Uri.EscapeDataString(returnUrl!)
                    : string.Empty);

                sb.Append("<div class=\"status-msg status-error\" role=\"alert\" ");
                sb.Append("style=\"margin:12px 0 14px;font-size:15px;font-weight:600;padding:12px 14px\">");
                sb.Append("口令文件损坏，登录已锁定</div>");
                sb.Append("<p class=\"setting-hint\" style=\"font-size:13px\">任何口令都进不来。恢复办法：</p>");
                sb.Append("<ol class=\"setting-hint\" style=\"margin:6px 0 0;padding-left:20px;font-size:13px;line-height:1.8\">");
                sb.Append("<li>在运行本程序的电脑上，删掉 exe 旁的 <span class=\"mono\" style=\"white-space:nowrap\">config/web-auth.json</span></li>");
                sb.Append("<li>回到这里点下面的按钮，免登录进入</li>");
                sb.Append("<li>到「系统设置 → 访问口令」重新设一个口令</li>");
                sb.Append("</ol>");
                sb.Append("<div class=\"form-actions\" style=\"margin-top:16px\">");
                sb.Append($"<a class=\"btn primary\" href=\"{HtmlEncode(again)}\" style=\"width:100%;display:flex;align-items:center;justify-content:center;box-sizing:border-box;text-decoration:none\">已删除，重新检查</a>");
                sb.Append("</div>");
                break;

            case WebAuthState.Off:
                sb.Append("<p class=\"setting-hint\" style=\"margin-bottom:12px\">");
                sb.Append("当前没有设口令，直接进入即可。进来后建议到「系统设置 → 访问口令」重新设一个。</p>");
                sb.Append(hidden);
                sb.Append("<div class=\"form-actions\" style=\"margin-top:16px\">");
                sb.Append("<button class=\"btn primary\" type=\"submit\" style=\"width:100%\">进入</button>");
                sb.Append("</div>");
                break;

            default:
                sb.Append("<p class=\"setting-hint\" style=\"margin-bottom:12px\">请输入访问口令</p>");
                sb.Append(error);
                sb.Append(hidden);
                sb.Append("<label>口令</label>");
                sb.Append("<input type=\"password\" name=\"password\" autofocus autocomplete=\"current-password\" />");
                sb.Append("<div class=\"form-actions\" style=\"margin-top:16px\">");
                sb.Append("<button class=\"btn primary\" type=\"submit\" style=\"width:100%\">登录</button>");
                sb.Append("</div>");
                sb.Append("<p class=\"setting-hint\" style=\"margin-top:16px\">");
                sb.Append("忘记口令：删掉 exe 旁 config/web-auth.json，再刷新本页即可免登录进入。");
                sb.Append("</p>");
                break;
        }

        sb.Append("</form></body></html>");

        return sb.ToString();
    }

    /// <summary>最小化的 HTML 转义，用于把回跳地址安全地放进 value 属性。</summary>
    private static string HtmlEncode(string s) =>
        s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
