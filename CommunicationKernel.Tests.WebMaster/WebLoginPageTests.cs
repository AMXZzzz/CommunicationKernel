// -----------------------------------------------------------------------------
// 文件: WebLoginPageTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住登录页在三种口令状态下给人看的东西。
//
// 为什么值得测:
//   登录页是匿名访客唯一能看到的页面，也是口令文件坏了时现场唯一的线索。
//   锁定时若还给口令框、失败后说「口令不正确」，人会以为自己记错了口令反复试，
//   永远想不到是文件坏了；而写出完整路径又等于把服务器目录结构告诉了访客。
//
// 状态由参数传入，不读文件，所以可以与其他用例并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class WebLoginPageTests
{
    /// <summary>口令输入框的标记。</summary>
    private const string PasswordBox = "name=\"password\"";

    [TestMethod]
    public void 锁定时_说明原因与恢复办法_不给口令框()
    {
        string html = WebAuthEndpoints.BuildLoginHtml("", "/devices", failed: true, WebAuthState.Locked);

        StringAssert.Contains(html, "登录已锁定");
        StringAssert.Contains(html, "config/web-auth.json");
        Assert.DoesNotContain(PasswordBox, html, "给了口令框也进不去，只会让人反复试");
        Assert.DoesNotContain("口令不正确", html, "不是口令错，是谁都进不来");

        // 删完文件回来点「重新检查」，进门后仍回到原先要去的页面
        StringAssert.Contains(html, "href=\"/login?returnUrl=%2Fdevices\"");
    }

    [TestMethod]
    public void 锁定时_不写服务器上的完整路径()
    {
        string html = WebAuthEndpoints.BuildLoginHtml("", null, failed: false, WebAuthState.Locked);

        Assert.DoesNotContain(AppContext.BaseDirectory.TrimEnd('\\', '/'), html, "登录页匿名可见，只写相对路径");
    }

    [TestMethod]
    public void 锁定时_回跳地址不安全就不带()
    {
        string html = WebAuthEndpoints.BuildLoginHtml("", "//evil.example", failed: false, WebAuthState.Locked);

        Assert.DoesNotContain("evil.example", html);
    }

    [TestMethod]
    public void 正常时_有口令框_失败才说口令不正确()
    {
        string ok = WebAuthEndpoints.BuildLoginHtml("", null, failed: false, WebAuthState.On);
        string bad = WebAuthEndpoints.BuildLoginHtml("", null, failed: true, WebAuthState.On);

        StringAssert.Contains(ok, PasswordBox);
        Assert.DoesNotContain("口令不正确", ok);
        StringAssert.Contains(bad, "口令不正确");
    }

    [TestMethod]
    public void 口令已清掉_直接进入_不要口令框()
    {
        string html = WebAuthEndpoints.BuildLoginHtml("/ck", null, failed: true, WebAuthState.Off);

        StringAssert.Contains(html, ">进入</button>");
        StringAssert.Contains(html, "action=\"/ck/login\"");
        Assert.DoesNotContain(PasswordBox, html);
        Assert.DoesNotContain("口令不正确", html);
    }
}
