// -----------------------------------------------------------------------------
// 文件: ConfigQuarantineTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住「配置文件读坏后不被覆盖」与「口令文件坏了要锁定、并且说出来」。
//
// 为什么值得测:
//   设备 / 产线 / 变量 / 模板四个库读失败时都以空配置继续，而空配置的下一次保存
//   会把原文件整个盖掉——现场手改 json 多敲一个逗号，整份设备表就没了。
//   口令文件坏了若退回「不需要登录」，设过口令的现场会在没人察觉时变成不设防；
//   现在是锁定，而恢复办法（删文件）必须真的管用，否则就把人关在门外了。
//
// 这些存储的路径钉死在 exe 旁的 config 目录，测试进程里就是本测试的 bin 目录，
// 碰不到任何真实配置。几个用例共用同一组文件，所以整类不并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class ConfigQuarantineTests
{
    /// <summary>测试进程里的 config 目录。</summary>
    private static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "config");

    /// <summary>config 目录下的某个文件。</summary>
    private static string Cfg(string name) => Path.Combine(ConfigDir, name);

    /// <summary>该文件名下的存档。</summary>
    private static string[] Kept(string name) =>
        Directory.Exists(ConfigDir) ? Directory.GetFiles(ConfigDir, name + ".bad-*") : Array.Empty<string>();

    /// <summary>用例开始前清干净。</summary>
    [TestInitialize]
    public void Before() => Clean();

    /// <summary>用例结束后清干净，不给后面的用例和下次运行留东西。</summary>
    [TestCleanup]
    public void After() => Clean();

    /// <summary>删掉 config 下本类用到的全部文件（含存档）。</summary>
    private static void Clean()
    {
        if (!Directory.Exists(ConfigDir)) return;

        foreach (string f in Directory.GetFiles(ConfigDir, "web-*"))
            File.Delete(f);
    }

    [TestMethod]
    public void 设备表读坏_原文件挪去存档_之后的保存不会盖掉它()
    {
        Directory.CreateDirectory(ConfigDir);
        const string broken = "[ { \"RouteId\": \"dev1\", ";
        File.WriteAllText(Cfg("web-devices.json"), broken);

        AppLogStore log = new();
        WebDeviceStore store = new(log);

        Assert.IsEmpty(store.GetAll());
        string[] kept = Kept("web-devices.json");
        Assert.HasCount(1, kept, "原文件应被挪去存档");
        Assert.AreEqual(broken, File.ReadAllText(kept[0]));

        // 日志里要写明存档位置，人才知道去哪儿找回来
        Assert.IsTrue(log.Snapshot().Any(e => e.Message.Contains(kept[0])));
    }

    [TestMethod]
    public void 产线重新载入时磁盘读坏_保留内存里的产线_并如实返回失败()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-lines.json"), "[ { \"Id\": \"L1\", \"Name\": \"一号线\" } ]");

        WebLineStore store = new(NullLogger<WebLineStore>.Instance);
        Assert.HasCount(1, store.GetAll());

        // 现场手改写坏了，再点「重新载入」
        File.WriteAllText(Cfg("web-lines.json"), "[ { \"Id\": \"L1\", ");

        bool ok = store.Reload();

        Assert.IsFalse(ok);
        Assert.HasCount(1, store.GetAll(), "此前这里会把内存清空，下次保存再把磁盘也盖掉");
        Assert.HasCount(1, Kept("web-lines.json"));
    }

    [TestMethod]
    public void 空的模板包是正常文件_不报错也不挪走()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-templates.json"), "{ \"Schema\": \"ck.device-template.v1\", \"Templates\": [] }");

        AppLogStore log = new();
        WebTemplateStore store = new(log);

        Assert.IsEmpty(store.GetAll());
        Assert.IsEmpty(Kept("web-templates.json"), "删光模板后保存出来的就是这样，不能当成坏文件");
        Assert.IsFalse(log.Snapshot().Any(e => e.Message.Contains("解析不了")));
    }

    [TestMethod]
    public void 模板库读坏_原文件挪去存档()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-templates.json"), "{ \"Templates\": [ { \"Id\": ");

        _ = new WebTemplateStore(new AppLogStore());

        Assert.HasCount(1, Kept("web-templates.json"));
    }

    [TestMethod]
    public void 口令文件坏了_登录锁定_任何口令都进不来_重新设口令后恢复()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-auth.json"), "{ \"Salt\": ");
        WebAuthStore auth = new(new AppLogStore());

        Assert.AreEqual(WebAuthState.Locked, WebAuthStore.State());
        Assert.IsTrue(auth.IsEnabled, "锁定也是拦着的：启动时据此装上登录中间件");
        Assert.IsFalse(auth.Verify("1234"));
        Assert.IsFalse(auth.Verify(""), "坏文件不能退回不设防");

        string? problem = WebAuthStore.LoadProblem();
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, "登录已锁定");

        auth.SetPassword("1234");

        Assert.AreEqual(WebAuthState.On, WebAuthStore.State());
        Assert.IsNull(WebAuthStore.LoadProblem());
        Assert.IsTrue(auth.Verify("1234"));
        Assert.IsFalse(auth.Verify("4321"));
    }

    [TestMethod]
    public void 凭据字段为空也算坏_锁定()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-auth.json"), "{ \"Salt\": \"\", \"Hash\": \"\" }");

        Assert.AreEqual(WebAuthState.Locked, WebAuthStore.State());
        Assert.IsFalse(new WebAuthStore(new AppLogStore()).Verify("x"));
    }

    [TestMethod]
    public void 锁定时删掉口令文件_不重启也能免登录进入()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Cfg("web-auth.json"), "garbage");
        WebAuthStore auth = new(new AppLogStore());
        Assert.IsFalse(auth.Verify(""));

        File.Delete(Cfg("web-auth.json"));

        Assert.AreEqual(WebAuthState.Off, WebAuthStore.State());
        Assert.IsTrue(auth.Verify(""), "删文件是登录页写给人看的恢复办法，删完必须真能进");
    }

    [TestMethod]
    public void 没设口令_不算问题()
    {
        Assert.AreEqual(WebAuthState.Off, WebAuthStore.State());
        Assert.IsNull(WebAuthStore.LoadProblem());
    }
}
