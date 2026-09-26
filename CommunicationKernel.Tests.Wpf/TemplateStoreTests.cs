#nullable disable

// -----------------------------------------------------------------------------
// 文件: TemplateStoreTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住模板展开与环检测。
//
// 为什么值得测:
//   展开结果是同步到变量表的<b>唯一依据</b>。它算错的两个方向都不报错：
//     · 少算一项 —— 同步完看起来成功了，只是那台设备少了一个功能，
//       要到现场按下去没反应才发现；
//     · 覆盖搞反 —— 人在被引用的模板里改了「启动」，回来发现没生效，
//       而两边看起来都配好了。
//
//   环引用更隐蔽：抛异常的话至少有人看得见，而静默截断的表现是
//   「这个模板莫名少了几个槽位」，没有任何线索指向引用关系。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class TemplateStoreTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("template-store");

    /// <summary>一套现建现用的模板库，用完删掉临时文件。</summary>
    private sealed class Rig : IDisposable
    {
        public string File { get; }
        public TemplateStore Store { get; }

        public Rig()
        {
            File = System.IO.Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");

            Store = new TemplateStore(null, File);
        }

        /// <summary>建一个带若干槽位的模板。</summary>
        /// <param name="name">模板名。</param>
        /// <param name="slots">槽位名。</param>
        /// <returns>建好的模板。</returns>
        public DeviceTemplate New(string name, params string[] slots)
        {
            DeviceTemplate t = Store.Add(name);

            foreach (string s in slots)
                t.Slots.Add(new TemplateSlot { Name = s });

            Store.Save();
            return t;
        }

        public void Dispose()
        {
            try { System.IO.File.Delete(File); } catch { }
        }
    }

    // =========================================================================
    // 展开
    // =========================================================================

    /// <summary>没有引用时，展开结果就是自有槽位。</summary>
    [TestMethod]
    public void WithoutIncludes_ResolveReturnsOwnSlots()
    {
        using Rig r = new();
        DeviceTemplate t = r.New("变频器", "启动", "停止", "转速");

        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(t.Id);

        Assert.HasCount(3, got);
        CollectionAssert.AreEqual(
            new[] { "启动", "停止", "转速" },
            got.Select(s => s.Name).ToArray());
    }

    /// <summary>引用的槽位排在自有之前，顺序即引用顺序。</summary>
    [TestMethod]
    public void IncludedSlotsComeFirst_InIncludeOrder()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用启停", "启动", "停止");
        DeviceTemplate vfd = r.New("变频器", "转速");

        vfd.Includes.Add(common.Id);
        r.Store.Save();

        CollectionAssert.AreEqual(
            new[] { "启动", "停止", "转速" },
            r.Store.ResolveSlots(vfd.Id).Select(s => s.Name).ToArray());
    }

    /// <summary>
    /// 同名槽位由自有定义覆盖引用来的。
    /// </summary>
    /// <remarks>
    /// 写在这里就是为了改它，与 CSS、配置叠加等所有组合体系一致：
    /// 更具体的覆盖更通用的。
    /// </remarks>
    [TestMethod]
    public void OwnSlotsOverrideIncludedOnesWithTheSameName()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用启停");
        common.Slots.Add(new TemplateSlot { Name = "启动", Note = "通用的" });

        DeviceTemplate vfd = r.New("变频器");
        vfd.Slots.Add(new TemplateSlot { Name = "启动", Note = "变频器专用" });
        vfd.Includes.Add(common.Id);
        r.Store.Save();

        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(vfd.Id);

        Assert.HasCount(1, got, "同名槽位没有合并");
        Assert.AreEqual("变频器专用", got[0].Note, "取的是引用来的定义，不是自有的");
    }

    /// <summary>
    /// 被覆盖的槽位留在原位，只换内容。
    /// </summary>
    /// <remarks>
    /// 不保位置的话，改一下类型这一项就会跳到列表末尾，
    /// 看起来像被删了又加回来。
    /// </remarks>
    [TestMethod]
    public void AnOverriddenSlotKeepsItsOriginalPosition()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用", "启动", "停止", "复位");

        DeviceTemplate vfd = r.New("变频器");
        vfd.Slots.Add(new TemplateSlot { Name = "停止", Note = "变频器专用" });
        vfd.Includes.Add(common.Id);
        r.Store.Save();

        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(vfd.Id);

        CollectionAssert.AreEqual(
            new[] { "启动", "停止", "复位" },
            got.Select(s => s.Name).ToArray(),
            "被覆盖的「停止」跳出了原来的位置");

        Assert.AreEqual("变频器专用", got[1].Note);
    }

    /// <summary>
    /// 被覆盖时来源也跟着换成自有。
    /// </summary>
    /// <remarks>
    /// 界面按来源决定「这一项能不能就地编辑」。来源不跟着换的话，
    /// 一项会被标成继承却其实可编辑——人跑去被引用的模板里改，改完不生效。
    /// </remarks>
    [TestMethod]
    public void AnOverriddenSlotIsReportedAsOwn()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用", "启动");

        DeviceTemplate vfd = r.New("变频器");
        vfd.Slots.Add(new TemplateSlot { Name = "启动" });
        vfd.Includes.Add(common.Id);
        r.Store.Save();

        ResolvedSlot got = r.Store.ResolveDetailed(vfd.Id).Single();

        Assert.IsTrue(got.IsOwn, "被自有定义覆盖之后还标成继承");
        Assert.IsEmpty(got.SourceTemplateId);
    }

    /// <summary>没被覆盖的项如实报出来源模板。</summary>
    [TestMethod]
    public void AnInheritedSlotNamesItsSource()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用启停", "启动");
        DeviceTemplate vfd = r.New("变频器", "转速");

        vfd.Includes.Add(common.Id);
        r.Store.Save();

        ResolvedSlot start = r.Store.ResolveDetailed(vfd.Id).First(x => x.Slot.Name == "启动");

        Assert.IsFalse(start.IsOwn);
        Assert.AreEqual("通用启停", start.SourceTemplateName);
    }

    /// <summary>引用是递归的：引用的模板自己引用的也算进来。</summary>
    [TestMethod]
    public void IncludesResolveRecursively()
    {
        using Rig r = new();
        DeviceTemplate a = r.New("最底层", "甲");
        DeviceTemplate b = r.New("中间层", "乙");
        DeviceTemplate c = r.New("最上层", "丙");

        b.Includes.Add(a.Id);
        c.Includes.Add(b.Id);
        r.Store.Save();

        CollectionAssert.AreEqual(
            new[] { "甲", "乙", "丙" },
            r.Store.ResolveSlots(c.Id).Select(s => s.Name).ToArray());
    }

    /// <summary>
    /// 菱形引用不算环：两个分支各自引用同一个模板是合法的。
    /// </summary>
    /// <remarks>
    /// 把菱形当成环截断的话，「通用启停」这种被普遍引用的模板一旦出现在
    /// 两条路径上，其中一条就会被丢掉——而那正是它该有的用法。
    /// </remarks>
    [TestMethod]
    public void ADiamondIsNotACycle()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用", "启动");
        DeviceTemplate left = r.New("左", "左特有");
        DeviceTemplate right = r.New("右", "右特有");
        DeviceTemplate top = r.New("顶", "顶特有");

        left.Includes.Add(common.Id);
        right.Includes.Add(common.Id);
        top.Includes.Add(left.Id);
        top.Includes.Add(right.Id);
        r.Store.Save();

        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(top.Id);

        Assert.HasCount(4, got, "菱形被当成环截断了");
        Assert.Contains("启动", got.Select(s => s.Name).ToList());
    }

    /// <summary>
    /// 环引用被截断，而不是抛异常或死循环。
    /// </summary>
    /// <remarks>
    /// 抛异常会让整个模板页打不开——配置写坏不该导致界面不可用。
    /// 正常情况下写不出环（WouldCreateCycle 在添加前就挡住了），
    /// 这里防的是手工编辑 JSON 或导入外部文件。
    /// </remarks>
    [TestMethod]
    public void ACycleIsTruncated_NotThrown()
    {
        using Rig r = new();
        DeviceTemplate a = r.New("甲", "甲槽");
        DeviceTemplate b = r.New("乙", "乙槽");

        // 手工造一个环，模拟被编坏的 JSON
        a.Includes.Add(b.Id);
        b.Includes.Add(a.Id);
        r.Store.Save();

        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(a.Id);

        Assert.HasCount(2, got);
        Assert.Contains("甲槽", got.Select(s => s.Name).ToList());
        Assert.Contains("乙槽", got.Select(s => s.Name).ToList());
    }

    /// <summary>引用一个不存在的模板时静默跳过，不抛异常。</summary>
    [TestMethod]
    public void AMissingIncludeIsSkipped()
    {
        using Rig r = new();
        DeviceTemplate t = r.New("变频器", "转速");

        t.Includes.Add("这个模板不存在");
        r.Store.Save();

        Assert.HasCount(1, r.Store.ResolveSlots(t.Id));
    }

    /// <summary>不存在的模板展开成空表，而不是抛。</summary>
    [TestMethod]
    public void ResolvingAnUnknownTemplateGivesAnEmptyList()
    {
        using Rig r = new();

        Assert.IsEmpty(r.Store.ResolveSlots("查无此模板"));
    }

    // =========================================================================
    // 环检测
    // =========================================================================

    /// <summary>自引用是最直接的环。</summary>
    [TestMethod]
    public void SelfReferenceIsACycle()
    {
        using Rig r = new();
        DeviceTemplate t = r.New("甲");

        Assert.IsTrue(r.Store.WouldCreateCycle(t.Id, t.Id));
    }

    /// <summary>候选者已经引用了本模板时，反向引用会成环。</summary>
    [TestMethod]
    public void ReverseReferenceIsDetected()
    {
        using Rig r = new();
        DeviceTemplate a = r.New("甲");
        DeviceTemplate b = r.New("乙");

        b.Includes.Add(a.Id);
        r.Store.Save();

        Assert.IsTrue(r.Store.WouldCreateCycle(a.Id, b.Id), "甲引用乙会成环，没检出");
        Assert.IsFalse(r.Store.WouldCreateCycle(b.Id, a.Id), "乙已经引用甲了，不该再报环");
    }

    /// <summary>隔着几层的环也要检出。</summary>
    [TestMethod]
    public void AnIndirectCycleIsDetected()
    {
        using Rig r = new();
        DeviceTemplate a = r.New("甲");
        DeviceTemplate b = r.New("乙");
        DeviceTemplate c = r.New("丙");

        b.Includes.Add(a.Id);
        c.Includes.Add(b.Id);
        r.Store.Save();

        // 甲引用丙 → 甲→丙→乙→甲
        Assert.IsTrue(r.Store.WouldCreateCycle(a.Id, c.Id));
    }

    /// <summary>不相干的两个模板之间可以随便引用。</summary>
    [TestMethod]
    public void UnrelatedTemplatesAreNotACycle()
    {
        using Rig r = new();
        DeviceTemplate a = r.New("甲");
        DeviceTemplate b = r.New("乙");

        Assert.IsFalse(r.Store.WouldCreateCycle(a.Id, b.Id));
    }

    // =========================================================================
    // 删除
    // =========================================================================

    /// <summary>
    /// 删模板时把别人对它的引用一并摘掉。
    /// </summary>
    /// <remarks>
    /// 不摘的话会留下一个指向空处的引用，展开时静默跳过——
    /// 那个模板会比昨天少几个槽位，而界面上什么也不说。
    /// </remarks>
    [TestMethod]
    public void RemovingATemplate_AlsoDropsReferencesToIt()
    {
        using Rig r = new();
        DeviceTemplate common = r.New("通用", "启动");
        DeviceTemplate vfd = r.New("变频器", "转速");

        vfd.Includes.Add(common.Id);
        r.Store.Save();

        r.Store.Remove(common.Id);

        DeviceTemplate again = r.Store.Get(vfd.Id);
        Assert.IsEmpty(again.Includes, "引用还指着已删除的模板");
        Assert.HasCount(1, r.Store.ResolveSlots(vfd.Id));
    }

    // =========================================================================
    // 导入导出
    // =========================================================================

    /// <summary>导出再导入应当得到同样的内容。</summary>
    [TestMethod]
    public void ExportThenImport_RoundTrips()
    {
        using Rig src = new();
        DeviceTemplate common = src.New("通用", "启动", "停止");
        DeviceTemplate vfd = src.New("变频器", "转速");
        vfd.Includes.Add(common.Id);
        src.Store.Save();

        string json = src.Store.ExportJson();

        using Rig dst = new();
        int n = dst.Store.ImportJson(json, replace: true, out string error);

        Assert.IsNull(error);
        Assert.AreEqual(2, n);

        CollectionAssert.AreEqual(
            new[] { "启动", "停止", "转速" },
            dst.Store.ResolveSlots(vfd.Id).Select(s => s.Name).ToArray(),
            "导入之后引用关系没跟过来");
    }

    /// <summary>
    /// 追加导入时 Id 冲突换新 Id，而不是覆盖本地那个。
    /// </summary>
    /// <remarks>
    /// 覆盖的话，两个厂区各自维护的模板库一合并，一方的改动会静默消失。
    /// </remarks>
    [TestMethod]
    public void AppendImport_RenamesConflictingIdsInsteadOfOverwriting()
    {
        using Rig r = new();
        DeviceTemplate mine = r.New("本地的", "本地槽");

        // 造一份 Id 相同、内容不同的外来文件
        string json = r.Store.ExportJson().Replace("本地槽", "外来槽");

        int n = r.Store.ImportJson(json, replace: false, out string error);

        Assert.IsNull(error);
        Assert.AreEqual(1, n);
        Assert.HasCount(2, r.Store.GetAll(), "外来模板把本地那个盖掉了");

        Assert.AreEqual("本地槽", r.Store.Get(mine.Id).Slots[0].Name, "本地模板被改了");
    }

    /// <summary>
    /// 换 Id 时引用要跟着改写。
    /// </summary>
    /// <remarks>
    /// 不改写的话，导入进来的模板的引用会指到本地同 Id 的那个身上——
    /// 展开出来是本地模板的内容，而人以为导进来的是完整一套。
    /// </remarks>
    [TestMethod]
    public void RenamedIdsAreRewrittenInsideTheImportedBatch()
    {
        using Rig r = new();
        r.New("本地通用", "本地启动");

        // 另一份库：通用 + 引用它的变频器
        using Rig other = new();
        DeviceTemplate oc = other.New("外来通用", "外来启动");
        DeviceTemplate ov = other.New("外来变频器", "外来转速");
        ov.Includes.Add(oc.Id);
        other.Store.Save();

        // 把外来通用的 Id 强行改成与本地那个冲突
        string localId = r.Store.GetAll()[0].Id;
        string json = other.Store.ExportJson().Replace(oc.Id, localId);

        int n = r.Store.ImportJson(json, replace: false, out string error);

        Assert.IsNull(error);
        Assert.AreEqual(2, n);

        DeviceTemplate imported = r.Store.GetAll().First(t => t.Name == "外来变频器");
        IReadOnlyList<TemplateSlot> got = r.Store.ResolveSlots(imported.Id);

        Assert.Contains("外来启动", got.Select(s => s.Name).ToList(),
            "引用被牵到了本地同 Id 的模板上");
        Assert.DoesNotContain("本地启动", got.Select(s => s.Name).ToList());
    }

    /// <summary>格式标识不对时拒绝导入，并说清原因。</summary>
    [TestMethod]
    public void ImportingAForeignFileIsRefusedWithAReason()
    {
        using Rig r = new();

        int n = r.Store.ImportJson("{\"schema\":\"别的东西\",\"templates\":[]}", false, out string error);

        Assert.AreEqual(0, n);
        Assert.IsNotNull(error);
        StringAssert.Contains(error, "ck.device-template.v1");
    }

    /// <summary>坏 JSON 不抛异常，把原因交回给调用方。</summary>
    /// <remarks>
    /// 导入的多半是别人发来的文件，格式不对是常事，不该表现为程序崩溃。
    /// </remarks>
    [TestMethod]
    public void MalformedJsonIsReported_NotThrown()
    {
        using Rig r = new();

        int n = r.Store.ImportJson("{ 这不是 json", false, out string error);

        Assert.AreEqual(0, n);
        Assert.IsNotNull(error);
    }

    // =========================================================================
    // 落盘
    // =========================================================================

    /// <summary>存了盘的模板，换一个实例仍读得回来。</summary>
    [TestMethod]
    public void TemplatesSurviveAReload()
    {
        using Rig r = new();
        DeviceTemplate t = r.New("变频器", "启动", "转速");

        TemplateStore again = new TemplateStore(null, r.File);

        Assert.HasCount(1, again.GetAll());
        Assert.HasCount(2, again.ResolveSlots(t.Id));
    }

    /// <summary>缺 Id 的条目补一个，不丢掉。</summary>
    /// <remarks>
    /// 一个模板是一条条功能敲出来的，因为少个 Id 就整个扔了，
    /// 人会以为配置丢了，而日志里只有一行。
    /// </remarks>
    [TestMethod]
    public void AnEntryWithoutAnId_IsRepairedNotDropped()
    {
        using Rig r = new();
        r.New("变频器", "启动");

        string json = System.IO.File.ReadAllText(r.File);
        string broken = System.Text.RegularExpressions.Regex.Replace(
            json, "\"Id\"\\s*:\\s*\"[^\"]*\"", "\"Id\": \"\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        System.IO.File.WriteAllText(r.File, broken);

        TemplateStore again = new TemplateStore(null, r.File);

        Assert.HasCount(1, again.GetAll(), "缺 Id 的模板被整个丢掉了");
        Assert.IsGreaterThan(0, again.GetAll()[0].Id.Length, "没有补上 Id");
    }
}
