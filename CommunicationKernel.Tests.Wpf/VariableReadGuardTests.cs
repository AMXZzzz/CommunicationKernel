#nullable disable

// -----------------------------------------------------------------------------
// 文件: VariableReadGuardTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住「只写点位不可读」这条规则。
//
//   只写点位是脉冲指令：PLC 收到就动作并自行清零，回读恒为 0。
//   给它开轮询会得到一列恒零的假数据，而界面上与真实读值毫无区别——
//   没有任何迹象提示那一列是假的，这是它比普通读失败更危险的地方。
//
//   Web 端一直在界面和轮询两处都挡住了；WPF 端此前两处都没挡，
//   枚举注释上写着「只写：不参与轮询读取」却没有任何代码执行它。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class VariableReadGuardTests
{
    /// <summary>本测试类专用的临时目录；由 TestAssemblyHooks 统一清理。</summary>
    private static readonly string TempDir = TestAssemblyHooks.NewTempDir("var-read-guard");

    /// <summary>造一个变量。</summary>
    private static VariableItem Var(VariableAccess access) => new VariableItem
    {
        Id = "v1",
        DeviceId = "route-1",
        Name = "脉冲启动",
        Address = "DT100",
        DataType = VariableDataType.Int16,
        Length = 2,
        Access = access,
    };

    // ========================================================================
    // 权限语义
    // ========================================================================

    [TestMethod]
    public void WriteOnly_CanRead_IsFalse()
    {
        Assert.IsFalse(Var(VariableAccess.WriteOnly).CanRead,
            "只写点位回读恒为 0，必须判为不可读");
    }

    [TestMethod]
    public void ReadOnly_And_ReadWrite_CanRead_IsTrue()
    {
        Assert.IsTrue(Var(VariableAccess.ReadOnly).CanRead);
        Assert.IsTrue(Var(VariableAccess.ReadWrite).CanRead);
    }

    [TestMethod]
    public void ReadOnly_CanWrite_IsFalse()
    {
        Assert.IsFalse(Var(VariableAccess.ReadOnly).CanWrite,
            "往测量值里写数可能被设备当成非法参数而报警停机");
    }

    [TestMethod]
    public void WriteOnly_And_ReadWrite_CanWrite_IsTrue()
    {
        Assert.IsTrue(Var(VariableAccess.WriteOnly).CanWrite);
        Assert.IsTrue(Var(VariableAccess.ReadWrite).CanWrite);
    }

    /// <summary>改权限要通知 CanRead / CanWrite，否则界面上的按钮不会跟着启用或置灰。</summary>
    [TestMethod]
    public void ChangingAccess_Notifies_CanRead()
    {
        VariableItem v = Var(VariableAccess.ReadWrite);
        bool notified = false;
        v.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(VariableItem.CanRead)) notified = true;
        };

        v.Access = VariableAccess.WriteOnly;

        Assert.IsTrue(notified, "Access 变化后必须通知 CanRead，否则「读」按钮不会置灰");
    }

    // ========================================================================
    // 单次读取的拦截
    // ========================================================================

    /// <summary>
    /// 对只写点位点「读」：必须就地回一条错误，不能真的发出 gRPC 请求。
    /// </summary>
    /// <remarks>
    /// gRPC 客户端指向一个不会有人监听的端口。拦截没生效时这里会去连它，
    /// 回来的是一条连接失败的错误文本，与期望的「只写点位读不出有效值」不同——
    /// 断言的正是这条文本，因此它同时覆盖了「有没有拦住」和「拦住后说了什么」。
    /// </remarks>
    [TestMethod]
    public async Task ReadOnce_OnWriteOnly_IsRejectedLocally()
    {
        var store = new LocalVariableStore(
            new HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore(),
            System.IO.Path.Combine(TempDir, "vars-writeonly.json"));

        store.Add(Var(VariableAccess.WriteOnly));

        var poller = new VariablePollingService(
            store,
            new HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore());

        VariableReadUpdate got = null;
        poller.ValueUpdated += u => got = u;

        await poller.ReadOnceAsync("v1", CancellationToken.None);

        Assert.IsNotNull(got, "应当发布一条结果，而不是悄悄什么都不做");
        Assert.AreEqual("v1", got.VariableId);
        Assert.IsNull(got.Value, "拦截时不应给出任何读值");
        StringAssert.Contains(got.Error, "只写",
            "错误文本要说清为什么读不了，而不是报一条连接失败");
    }

    /// <summary>变量不存在时静默返回，不发布任何结果。</summary>
    [TestMethod]
    public async Task ReadOnce_OnMissingVariable_PublishesNothing()
    {
        var store = new LocalVariableStore(
            new HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore(),
            System.IO.Path.Combine(TempDir, "vars-missing.json"));

        var poller = new VariablePollingService(
            store,
            new HostingClient("http://127.0.0.1:1"),
            new DeviceConfigStore());

        bool published = false;
        poller.ValueUpdated += _ => published = true;

        await poller.ReadOnceAsync("not-exist", CancellationToken.None);

        Assert.IsFalse(published, "变量已被删除时不应再往界面回填任何东西");
    }
}
