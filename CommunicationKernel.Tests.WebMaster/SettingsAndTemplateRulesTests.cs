// -----------------------------------------------------------------------------
// 文件: SettingsAndTemplateRulesTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住从设置页、模板页收进存储层的校验与编辑规则：
//   · 端口、口令、内网穿透、可信代理——页面与保存共用同一条检查，说法不会两样；
//   · 模板引用的成环检查与添加在同一把锁里；
//   · 槽位换类型时小数位的处理与变量表一致。
// 模板用例会写 bin/config/web-templates.json，整类不并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.App;
using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class SettingsAndTemplateRulesTests
{
    /// <summary>模板配置文件。</summary>
    private static string TemplatesFile => Path.Combine(AppContext.BaseDirectory, "config", "web-templates.json");

    [TestInitialize]
    public void Before() => Clean();

    [TestCleanup]
    public void After() => Clean();

    private static void Clean()
    {
        if (File.Exists(TemplatesFile)) File.Delete(TemplatesFile);
    }

    // ========================================================================
    // 设置
    // ========================================================================

    [TestMethod]
    public void Web端口_不能占本进程gRPC端口_也不能越界()
    {
        StringAssert.Contains(WebSettingsStore.CheckListenPort(HostingComposition.DefaultGrpcPort), "gRPC");
        StringAssert.Contains(WebSettingsStore.CheckListenPort(80), "1024");
        Assert.AreEqual(string.Empty, WebSettingsStore.CheckListenPort(64000));
        Assert.IsFalse(WebSettingsStore.IsAllowedPort(HostingComposition.DefaultGrpcPort));
    }

    [TestMethod]
    public void 口令_太短不收()
    {
        StringAssert.Contains(WebAuthStore.CheckPassword("abc"), WebAuthStore.MinPasswordLength.ToString());
        StringAssert.Contains(WebAuthStore.CheckPassword(null), "至少");
        Assert.AreEqual(string.Empty, WebAuthStore.CheckPassword("abcd"));
    }

    [TestMethod]
    public void 穿透_不启用时可以只存一半_启用时必须填全()
    {
        Assert.AreEqual(string.Empty, new WebTunnelSettings(false, "1.2.3.4", 7000, "", 16400).Problem,
            "先把服务器地址存下来、暂不启用，是合理的用法");

        StringAssert.Contains(new WebTunnelSettings(true, "", 7000, "t", 16400).Problem, "服务器地址");
        StringAssert.Contains(new WebTunnelSettings(true, "1.2.3.4", 7000, " ", 16400).Problem, "token");
        StringAssert.Contains(new WebTunnelSettings(true, "1.2.3.4", 0, "t", 16400).Problem, "端口");
        Assert.AreEqual(string.Empty, new WebTunnelSettings(true, "1.2.3.4", 7000, "t", 16400).Problem);
    }

    [TestMethod]
    public void 可信代理_逗号换行都认_报出第一个不合法的()
    {
        IReadOnlyList<string> ok = WebProxySettings.ParseTrustedProxies(" 10.0.0.1 \r\n\r\n10.0.0.2, ::1 ", out string bad);
        CollectionAssert.AreEqual(new[] { "10.0.0.1", "10.0.0.2", "::1" }, ok.ToArray());
        Assert.AreEqual(string.Empty, bad);

        WebProxySettings.ParseTrustedProxies("10.0.0.1\nnot-an-ip\n10.0.0.300", out bad);
        Assert.AreEqual("not-an-ip", bad, "写进去一个解析不了的 IP，启动时只会被静默忽略");
    }

    // ========================================================================
    // 模板
    // ========================================================================

    [TestMethod]
    public void 模板引用_会成环的拒绝_自引用也算()
    {
        WebTemplateStore store = new(new AppLogStore());
        WebDeviceTemplate a = new() { Name = "A" };
        WebDeviceTemplate b = new() { Name = "B" };
        store.Add(a);
        store.Add(b);

        Assert.AreEqual(TemplateIncludeOutcome.Added, store.AddInclude(a.Id, b.Id));
        Assert.AreEqual(TemplateIncludeOutcome.AlreadyIncluded, store.AddInclude(a.Id, b.Id));
        Assert.AreEqual(TemplateIncludeOutcome.WouldCycle, store.AddInclude(b.Id, a.Id));
        Assert.AreEqual(TemplateIncludeOutcome.WouldCycle, store.AddInclude(a.Id, a.Id));
        Assert.AreEqual(TemplateIncludeOutcome.NotFound, store.AddInclude(a.Id, "no-such"));

        Assert.IsEmpty(store.Get(b.Id)!.Includes, "被拒绝的引用不能留在库里");
    }

    [TestMethod]
    public void 模板引用_移除后展开不再含被引用的槽位()
    {
        WebTemplateStore store = new(new AppLogStore());
        WebDeviceTemplate common = new() { Name = "启停", Slots = { new WebDeviceTemplateSlot { Name = "启动" } } };
        WebDeviceTemplate main = new() { Name = "变频器" };
        store.Add(common);
        store.Add(main);
        store.AddInclude(main.Id, common.Id);

        store.RemoveInclude(main.Id, common.Id);

        Assert.IsEmpty(store.ResolveSlots(main.Id));
    }

    [TestMethod]
    public void 槽位换成不支持小数位的类型_小数位清零_设小数位有上限()
    {
        WebDeviceTemplateSlot s = new() { DataType = "Int16", Decimals = 2 };

        s.ChangeType("Bool");
        Assert.AreEqual(0, s.Decimals, "那一格从表上消失了，值却还在生效");

        s.ChangeType("UInt16");
        s.SetDecimals(99);
        Assert.AreEqual(VariableScale.MaxDecimals, s.Decimals);
    }
}
