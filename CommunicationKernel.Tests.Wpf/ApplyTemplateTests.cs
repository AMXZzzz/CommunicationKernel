#nullable disable

// -----------------------------------------------------------------------------
// 文件: ApplyTemplateTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住「把模板同步到某台设备」时的增删改规则。
//
// 为什么值得测:
//   这是本系统里少数会<b>删掉用户数据</b>的操作。地址是现场一条条填出来的，
//   删错一条就得有人拿着图纸重新查一遍，而同步之后没有任何撤销。
//
//   三条边界各对应一种真实损失：
//     · 地址不覆盖 —— 覆盖了就是把现场填的全抹平；
//     · 只删打了模板标记的 —— 手工加的变量完全可能与某个槽位重名，
//       误删会把人自己填的地址悄悄弄丢，且没有任何提示；
//     · 没有差异就不计数 —— 无条件计数会让「模板没改过」也报出一堆更新，
//       用户无法判断这次同步到底动没动东西。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class ApplyTemplateTests
{
    /// <summary>
    /// 本测试类专用的临时目录。
    /// </summary>
    /// <remarks>
    /// 由 <see cref="TestAssemblyHooks"/> 在程序集跑完之后统一清理——
    /// 变量表的落盘是即发即忘的，最后一批写入落在类清理之后，见那里的说明。
    /// </remarks>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("apply-template");

    /// <summary>一份现建现用的变量表。</summary>
    private sealed class Rig : IDisposable
    {
        /// <summary>本用例专用的变量文件，绝不碰开发机上的真实配置。</summary>
        private readonly string _file;

        public LocalVariableStore Store { get; }

        /// <summary>默认目标设备。</summary>
        public const string Dev = "dev1";

        /// <summary>默认模板 Id。</summary>
        public const string Tpl = "tpl1";

        public Rig()
        {
            _file = System.IO.Path.Combine(TempDir, Guid.NewGuid().ToString("N") + ".json");

            // HostingClient 只在 WriteAsync 里用，ApplyTemplate 碰不到它；
            // gRPC 通道是惰性的，构造本身不会去连
            Store = new LocalVariableStore(
                new CommunicationKernel.Hosting.Sdk.HostingClient("http://127.0.0.1:1"),
                new DeviceConfigStore(),
                _file);
        }

        /// <summary>塞一条变量进去。</summary>
        /// <param name="name">变量名。</param>
        /// <param name="address">地址。</param>
        /// <param name="templateId">模板标记；留空表示手工建的。</param>
        /// <param name="routeId">所属设备。</param>
        /// <returns>塞进去的那条。</returns>
        public VariableItem Seed(
            string name, string address = "DT100", string templateId = "", string routeId = Dev)
        {
            VariableItem v = new VariableItem {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                DeviceId = routeId,
                Address = address,
                DataType = VariableDataType.Int16,
                TemplateId = templateId,
            };

            Store.Add(v);
            return v;
        }

        /// <summary>造一份槽位清单。</summary>
        /// <param name="names">槽位名。</param>
        /// <returns>清单。</returns>
        public static IReadOnlyList<TemplateSlot> Slots(params string[] names) =>
            names.Select(n => new TemplateSlot { Name = n }).ToList();

        /// <summary>取某台设备上的变量。</summary>
        /// <param name="routeId">设备。</param>
        /// <returns>变量列表。</returns>
        public List<VariableItem> On(string routeId = Dev) =>
            Store.Variables.Where(v =>
                string.Equals(v.DeviceId, routeId, StringComparison.OrdinalIgnoreCase)).ToList();

        public void Dispose()
        {
            // 文件由 ClassCleanup 统一清理，见 TempDir 的说明
        }
    }

    // =========================================================================
    // 新增
    // =========================================================================

    /// <summary>缺的槽位补成新变量，地址留空。</summary>
    /// <remarks>
    /// 地址必须留空：模板不知道这台设备的实际接线，编一个地址进去
    /// 比留空危险得多——留空看得出没配，编的地址看起来已经配好了。
    /// </remarks>
    [TestMethod]
    public void MissingSlots_AreCreatedWithAnEmptyAddress()
    {
        using Rig r = new();

        int n = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动", "停止"));

        Assert.AreEqual(2, n);
        Assert.HasCount(2, r.On());

        foreach (VariableItem v in r.On()) {
            Assert.IsEmpty(v.Address, "新建的变量被填了一个编出来的地址");
            Assert.AreEqual(Rig.Tpl, v.TemplateId);
            Assert.IsTrue(v.FromTemplate);
        }
    }

    /// <summary>新变量带上模板里的读写方向与小数位。</summary>
    [TestMethod]
    public void NewVariables_CarryAccessAndDecimalsFromTheSlot()
    {
        using Rig r = new();

        List<TemplateSlot> slots = new List<TemplateSlot> {
            new TemplateSlot {
                Name = "实际温度",
                DataType = VariableDataType.Int16,
                Access = VariableAccess.ReadOnly,
                Decimals = 1,
                Note = "235 表示 23.5℃",
            },
        };

        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, slots);

        VariableItem v = r.On().Single();
        Assert.AreEqual(VariableAccess.ReadOnly, v.Access);
        Assert.AreEqual(1, v.Decimals);
        Assert.AreEqual("235 表示 23.5℃", v.Description);
    }

    // =========================================================================
    // 更新
    // =========================================================================

    /// <summary>
    /// 已有变量的地址<b>一律不覆盖</b>。
    /// </summary>
    /// <remarks>
    /// 覆盖了就是把现场一条条填出来的地址全抹平，而同步没有撤销。
    /// </remarks>
    [TestMethod]
    public void SyncingNeverTouchesAnExistingAddress()
    {
        using Rig r = new();
        r.Seed("启动", address: "DT500", templateId: Rig.Tpl);

        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动"));

        Assert.AreEqual("DT500", r.On().Single().Address, "现场填的地址被同步抹掉了");
    }

    /// <summary>已有变量按名称对齐后更新类型与备注。</summary>
    [TestMethod]
    public void ExistingVariables_AreUpdatedByName()
    {
        using Rig r = new();
        r.Seed("转速", address: "DT200", templateId: Rig.Tpl);

        List<TemplateSlot> slots = new List<TemplateSlot> {
            new TemplateSlot { Name = "转速", DataType = VariableDataType.Float, Note = "单位 rpm" },
        };

        int n = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, slots);

        Assert.AreEqual(1, n);

        VariableItem v = r.On().Single();
        Assert.AreEqual(VariableDataType.Float, v.DataType);
        Assert.AreEqual("单位 rpm", v.Description);
        Assert.AreEqual("DT200", v.Address, "更新时把地址也动了");
    }

    /// <summary>
    /// 没有差异时不计数。
    /// </summary>
    /// <remarks>
    /// 无条件计数会让「模板没改过」也报出一堆更新，用户无法判断这次同步
    /// 到底动没动东西，也就永远看不到「已经一致」这个结论。
    /// </remarks>
    [TestMethod]
    public void SyncingTwice_ReportsNoChangesTheSecondTime()
    {
        using Rig r = new();

        int first = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动", "停止"));
        int second = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动", "停止"));

        Assert.AreEqual(2, first);
        Assert.AreEqual(0, second, "第二次同步报出了并不存在的改动");
    }

    /// <summary>手工建的变量被同步接管，打上模板标记。</summary>
    /// <remarks>
    /// 接管是对的：这条变量从此归模板管，下次模板改了它也跟着改。
    /// 地址仍然保留——那是它原本就有的价值。
    /// </remarks>
    [TestMethod]
    public void AHandMadeVariableWithAMatchingName_IsAdopted()
    {
        using Rig r = new();
        r.Seed("启动", address: "DT900");

        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动"));

        VariableItem v = r.On().Single();
        Assert.AreEqual(Rig.Tpl, v.TemplateId, "同名的手工变量没有被接管");
        Assert.AreEqual("DT900", v.Address);
    }

    // =========================================================================
    // 删除
    // =========================================================================

    /// <summary>模板里去掉的功能，对应的变量一并删除。</summary>
    /// <remarks>
    /// 不删的话变量表里会攒下一堆再也没人维护的孤儿——它们还在被轮询，
    /// 读出来的值也还在界面上显示。
    /// </remarks>
    [TestMethod]
    public void SlotsRemovedFromTheTemplate_AreDeleted()
    {
        using Rig r = new();
        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动", "停止", "复位"));
        Assert.HasCount(3, r.On());

        int n = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动", "停止"));

        Assert.AreEqual(1, n);
        Assert.HasCount(2, r.On());
        Assert.DoesNotContain("复位", r.On().Select(v => v.Name).ToList());
    }

    /// <summary>
    /// 手工加的变量<b>不会</b>被同步删掉，哪怕模板里没有同名槽位。
    /// </summary>
    /// <remarks>
    /// 按名称猜的话，操作员手工加的变量会被当成孤儿删掉，
    /// 而那条变量上的地址是他自己查图纸填的，删完没有任何提示。
    /// </remarks>
    [TestMethod]
    public void HandMadeVariables_SurviveASync()
    {
        using Rig r = new();
        r.Seed("我自己加的", address: "DT777");
        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动"));

        List<VariableItem> left = r.On();

        Assert.HasCount(2, left);
        Assert.Contains("我自己加的", left.Select(v => v.Name).ToList(), "手工变量被同步删掉了");
        Assert.AreEqual("DT777", left.Single(v => v.Name == "我自己加的").Address);
    }

    /// <summary>
    /// 别的模板生成的变量也算孤儿，会被删掉。
    /// </summary>
    /// <remarks>
    /// 一台设备同一时刻只该归一个模板管。换模板之后旧模板留下的行必须清掉，
    /// 否则那台设备上会同时存在两套功能清单，而界面上看不出哪些属于哪一套。
    /// </remarks>
    [TestMethod]
    public void VariablesFromAnotherTemplate_AreAlsoRemoved()
    {
        using Rig r = new();
        r.Seed("旧模板的功能", templateId: "tpl-old");

        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("启动"));

        Assert.DoesNotContain("旧模板的功能", r.On().Select(v => v.Name).ToList());
    }

    // =========================================================================
    // 隔离
    // =========================================================================

    /// <summary>同步只动目标设备，别台设备上的同名变量不受影响。</summary>
    [TestMethod]
    public void OtherDevicesAreUntouched()
    {
        using Rig r = new();
        r.Seed("启动", address: "DT111", templateId: "tpl-old", routeId: "dev2");

        r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, Rig.Slots("停止"));

        List<VariableItem> other = r.On("dev2");
        Assert.HasCount(1, other, "同步动到了别台设备");
        Assert.AreEqual("DT111", other[0].Address);
        Assert.AreEqual("tpl-old", other[0].TemplateId);
    }

    /// <summary>
    /// 设备 Id 的大小写不影响匹配。
    /// </summary>
    /// <remarks>
    /// 区分大小写的话会出现这样的场景：配置里存的是 B、界面上选中的是 b，
    /// 于是同步报出 0 条、点了也不会有任何变化，而界面上那几行明明还在——
    /// 既没有报错，也看不出原因。
    /// </remarks>
    [TestMethod]
    public void RouteIdMatchingIgnoresCase()
    {
        using Rig r = new();
        r.Seed("启动", address: "DT300", templateId: Rig.Tpl, routeId: "DEV1");

        int n = r.Store.ApplyTemplate("dev1", Rig.Tpl, Rig.Slots("启动"));

        Assert.AreEqual(0, n, "大小写不同被当成了两台设备，于是又建了一条");
        Assert.HasCount(1, r.On("DEV1"));
    }

    // =========================================================================
    // 边界
    // =========================================================================

    /// <summary>空名槽位跳过，不建出一条没有名字的变量。</summary>
    [TestMethod]
    public void SlotsWithoutANameAreSkipped()
    {
        using Rig r = new();

        List<TemplateSlot> slots = new List<TemplateSlot> {
            new TemplateSlot { Name = "启动" },
            new TemplateSlot { Name = "   " },
            new TemplateSlot { Name = "" },
        };

        int n = r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, slots);

        Assert.AreEqual(1, n);
        Assert.HasCount(1, r.On());
    }

    /// <summary>设备或模板为空时什么都不做，而不是抛。</summary>
    [TestMethod]
    public void AnEmptyTargetDoesNothing()
    {
        using Rig r = new();

        Assert.AreEqual(0, r.Store.ApplyTemplate("", Rig.Tpl, Rig.Slots("启动")));
        Assert.AreEqual(0, r.Store.ApplyTemplate(Rig.Dev, "", Rig.Slots("启动")));
        Assert.IsEmpty(r.On());
    }

    /// <summary>槽位清单为 null 时明确抛，而不是静默当成空表。</summary>
    /// <remarks>
    /// 静默当成空表的后果是把那台设备上模板生成的变量<b>全删了</b>——
    /// 而调用方本意多半是传一份清单进来，只是某处算错成了 null。
    /// </remarks>
    [TestMethod]
    public void ANullSlotListThrows()
    {
        using Rig r = new();

        Assert.ThrowsExactly<ArgumentNullException>(
            () => r.Store.ApplyTemplate(Rig.Dev, Rig.Tpl, null));
    }
}
