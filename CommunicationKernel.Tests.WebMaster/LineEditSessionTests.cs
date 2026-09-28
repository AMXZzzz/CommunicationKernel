// -----------------------------------------------------------------------------
// 文件: LineEditSessionTests.cs
// 层级: 测试 — WebMaster
// 作用: 钉住产线配置的「草稿编辑 + 写时复制」。
//
// 背景:
//   产线页曾直接改存储里的对象，而 MES 监控与下发读的是同一批对象：
//     · 改到一半、还没点保存的点位，MES 页按「启动」时就已经在用了；
//     · 产线页增删工站的同时，别的页面在另一个线程遍历同一个列表，会抛「集合已修改」；
//     · 两个浏览器各开一份，后保存的那个用开页时的旧副本把前一个的改动整条盖掉。
//
// 配置文件钉死在 bin/config，与其他用到配置库的测试类共用，所以整类不并行。
// -----------------------------------------------------------------------------

using CommunicationKernel.UI.WebMaster.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
[DoNotParallelize]
public class LineEditSessionTests
{
    /// <summary>产线配置文件。</summary>
    private static string LinesFile => Path.Combine(AppContext.BaseDirectory, "config", "web-lines.json");

    [TestInitialize]
    public void Before() => Clean();

    [TestCleanup]
    public void After() => Clean();

    private static void Clean()
    {
        if (File.Exists(LinesFile)) File.Delete(LinesFile);
    }

    private static WebLineStore NewStore() => new(NullLogger<WebLineStore>.Instance);

    [TestMethod]
    public void 草稿上的改动_保存之前_MES读到的配置不变()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLineEditSession edit = store.BeginEdit();

        edit.Get(id)!.Stations.Add(new WebStation { RouteId = "dev-a" });

        Assert.IsEmpty(store.Get(id)!.Stations, "没点保存的工站不能出现在 MES 读的那份里");
        Assert.IsTrue(edit.IsDirty);

        edit.Save();

        Assert.HasCount(1, store.Get(id)!.Stations);
        Assert.IsFalse(edit.IsDirty);
    }

    [TestMethod]
    public void 已发布的对象不会被改_读者手里那份一直完整()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLine heldByReader = store.Get(id)!;

        WebLineEditSession edit = store.BeginEdit();
        edit.Get(id)!.Stations.Add(new WebStation { RouteId = "dev-a" });
        edit.Save();
        store.UpsertSolo(id, "dev-b", new[] { "v1" });

        Assert.IsEmpty(heldByReader.Stations, "正在遍历它的线程不能看到列表在脚下变化");
        Assert.IsEmpty(heldByReader.Solo);
        Assert.AreNotSame(heldByReader, store.Get(id));
    }

    [TestMethod]
    public void 只提交改过的_别人刚保存的那条不被旧副本盖掉()
    {
        WebLineStore store = NewStore();
        string a = store.Add("一号线").Id;
        string b = store.Add("二号线").Id;

        WebLineEditSession mine = store.BeginEdit();
        WebLineEditSession theirs = store.BeginEdit();

        theirs.Get(b)!.Name = "二号线（改）";
        theirs.Save();

        mine.Get(a)!.Name = "一号线（改）";
        LineCommitResult r = mine.Save();

        Assert.IsFalse(r.HasProblems);
        Assert.AreEqual("二号线（改）", store.Get(b)!.Name, "我没碰过二号线，不能把它改回去");
        Assert.AreEqual("一号线（改）", store.Get(a)!.Name);
    }

    [TestMethod]
    public void 同一条线两边都改了_后保存的报冲突_不覆盖()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;

        WebLineEditSession mine = store.BeginEdit();
        WebLineEditSession theirs = store.BeginEdit();

        theirs.Get(id)!.Name = "他们改的";
        theirs.Save();

        mine.Get(id)!.Name = "我改的";
        LineCommitResult r = mine.Save();

        CollectionAssert.Contains(r.Conflicted.ToArray(), id);
        Assert.AreEqual("他们改的", store.Get(id)!.Name, "静默覆盖的话，另一处刚保存的改动就这么没了");
    }

    [TestMethod]
    public void MES页改了离散设备_产线页再保存同一条_报冲突()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLineEditSession edit = store.BeginEdit();

        store.UpsertSolo(id, "dev-x", new[] { "v1", "", "v2" });
        edit.Get(id)!.Name = "改个名";
        LineCommitResult r = edit.Save();

        CollectionAssert.Contains(r.Conflicted.ToArray(), id);
        WebSoloDevice solo = store.Get(id)!.Solo.Single();
        CollectionAssert.AreEqual(new[] { "v1", "v2" }, solo.FieldVariableIds, "空格位不存");
    }

    [TestMethod]
    public void 编辑期间被别处删掉的线_保存时报Gone_不复活()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLineEditSession edit = store.BeginEdit();

        store.Remove(id);
        edit.Get(id)!.Name = "改个名";
        LineCommitResult r = edit.Save();

        CollectionAssert.Contains(r.Gone.ToArray(), id);
        Assert.IsNull(store.Get(id));
    }

    [TestMethod]
    public void 保存过一次再点保存_没有要提交的_也不误报冲突()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLineEditSession edit = store.BeginEdit();
        edit.Get(id)!.Name = "改个名";
        edit.Save();

        LineCommitResult again = edit.Save();

        Assert.IsEmpty(again.Saved);
        Assert.IsFalse(again.HasProblems);
    }

    [TestMethod]
    public void 复制的是草稿眼前的样子_规则换新Id()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        WebLineEditSession edit = store.BeginEdit();
        WebLine draft = edit.Get(id)!;
        draft.Alarms.Add(new WebAlarmRule());
        draft.Stations.Add(new WebStation { RouteId = "dev-a" });

        WebLine copy = edit.DuplicateLine(id)!;

        Assert.HasCount(1, store.Get(copy.Id)!.Stations, "复制的是眼前这份，而不是上次保存的");
        Assert.AreNotEqual(draft.Alarms[0].Id, copy.Alarms[0].Id, "共用规则 Id 的话，按 Id 删除会命中错的那条");
        Assert.AreEqual("一号线 副本", copy.Name);
    }

    [TestMethod]
    public void 移出离散设备_只动这条线()
    {
        WebLineStore store = NewStore();
        string id = store.Add("一号线").Id;
        store.UpsertSolo(id, "dev-x", new[] { "v1" });

        Assert.IsTrue(store.RemoveSolo(id, "DEV-X"));
        Assert.IsEmpty(store.Get(id)!.Solo);
        Assert.IsFalse(store.RemoveSolo("no-such-line", "dev-x"));
    }
}
