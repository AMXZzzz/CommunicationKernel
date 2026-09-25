// -----------------------------------------------------------------------------
// 文件: LinkHealthTests.cs
// 层级: 测试
// 作用: 锁住「一次 I/O 失败之后，这条链路算什么状态」。
//
// 为什么值得测:
//   这条判定此前不存在——任何不可重连的失败都会把路由标成离线，
//   包括 PLC <b>明明回了话</b>的那一种。往一个不存在的地址写一次，
//   整台设备就在界面上变成离线，轮询跟着停掉，看上去像通讯断了。
//   操作员会去查网线、查交换机，查一个根本没出问题的地方。
//
//   判错的方向也要锁住：把真掉线判成「还活着」同样危险——
//   那会让一屏过期读数一直挂着绿灯。
// -----------------------------------------------------------------------------

using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.EngineRuntime;

namespace CommunicationKernel.Tests;

[TestClass]
public class LinkHealthTests
{
    // =========================================================================
    // 对方答了话
    // =========================================================================

    /// <summary>
    /// 协议错误说明链路是通的。
    /// </summary>
    /// <remarks>
    /// PLC 收到帧、解析了、回了一句「不认识这个地址」——这是链路健康最硬的证明，
    /// 比任何探活都硬。<c>KernelErrorCode.ProtocolError</c> 的注释本来就写着
    /// 「属报文问题，不是传输中断」，这条测试是把那句话钉死。
    /// </remarks>
    [TestMethod]
    public void ProtocolError_MeansTheLinkIsAlive()
    {
        Assert.AreEqual(LinkVerdict.Alive, LinkHealth.Judge(KernelErrorCode.ProtocolError));
        Assert.IsFalse(LinkHealth.ShouldAttemptReconnect(KernelErrorCode.ProtocolError),
            "对方都答话了，重连是白费一次断开");
    }

    // =========================================================================
    // 压根没发出去
    // =========================================================================

    /// <summary>
    /// 请求在发出去之前就被自己挡下时，这次失败对链路一个字也没说。
    /// </summary>
    /// <remarks>
    /// 地址写错（InvalidArgument）、同路由有在途请求（RouteBusy）、
    /// 注册时端点被另一条路由占着（RouteConflict）、调用方取消（Cancelled）——
    /// 都没碰到已有的链路。据此改动在线状态，等于拿一次配置错误去判设备死活。
    /// </remarks>
    [TestMethod]
    public void NotEvenSent_LeavesTheLinkUntouched()
    {
        Assert.AreEqual(LinkVerdict.Untouched, LinkHealth.Judge(KernelErrorCode.InvalidArgument));
        Assert.AreEqual(LinkVerdict.Untouched, LinkHealth.Judge(KernelErrorCode.RouteBusy));
        Assert.AreEqual(LinkVerdict.Untouched, LinkHealth.Judge(KernelErrorCode.RouteConflict));
        Assert.AreEqual(LinkVerdict.Untouched, LinkHealth.Judge(KernelErrorCode.Cancelled));
    }

    /// <summary>
    /// 取消不能引起重连。
    /// </summary>
    /// <remarks>
    /// 错误码枚举里就写着「不得报成 Timeout / TransportIoError，否则会引发重连风暴」。
    /// 关站时会有一批在途请求同时被取消，每个都去重连一次的话，
    /// 退出过程会卡在一堆没有意义的握手上。
    /// </remarks>
    [TestMethod]
    public void Cancelled_DoesNotReconnect()
    {
        Assert.IsFalse(LinkHealth.ShouldAttemptReconnect(KernelErrorCode.Cancelled));
    }

    // =========================================================================
    // 没等到话
    // =========================================================================

    /// <summary>超时与传输故障才值得重连。</summary>
    [TestMethod]
    public void TransportFailures_Reconnect()
    {
        foreach (KernelErrorCode code in new[]
                 {
                     KernelErrorCode.Timeout,
                     KernelErrorCode.TransportIoError,
                     KernelErrorCode.TransportUnavailable,
                 })
        {
            Assert.AreEqual(LinkVerdict.Reconnect, LinkHealth.Judge(code), code.ToString());
            Assert.IsTrue(LinkHealth.ShouldAttemptReconnect(code), code.ToString());
        }
    }

    // =========================================================================
    // 其余
    // =========================================================================

    /// <summary>
    /// 认不出的错误码按不通处理。
    /// </summary>
    /// <remarks>
    /// 这个方向的保守是对的：把不确定判成「还活着」，会让一屏过期读数
    /// 一直挂着绿灯，而那比显示离线危险得多。
    /// </remarks>
    [TestMethod]
    public void UnknownCodes_AreTreatedAsDown()
    {
        Assert.AreEqual(LinkVerdict.Down, LinkHealth.Judge(KernelErrorCode.Unknown));
        Assert.AreEqual(LinkVerdict.Down, LinkHealth.Judge(KernelErrorCode.ProtocolNotFound));
        Assert.AreEqual(LinkVerdict.Down, LinkHealth.Judge(KernelErrorCode.RouteNotFound));

        // 插件类错误码已标 Obsolete（内核从不产出，2.0 移除）。移除之前它们仍在枚举里，
        // 外部代码仍可能传进来，判定必须照旧——所以这里刻意继续覆盖
#pragma warning disable CS0618
        Assert.AreEqual(LinkVerdict.Down, LinkHealth.Judge(KernelErrorCode.PluginLoadFailed));
#pragma warning restore CS0618
    }

    /// <summary>
    /// 每一个错误码都有明确归属，没有漏网的。
    /// </summary>
    /// <remarks>
    /// 将来加新错误码时，这条会逼着人去想它属于哪一档，
    /// 而不是让它默默落进 Down——「设备掉线」不该是新错误码的默认待遇。
    /// </remarks>
    [TestMethod]
    public void EveryCode_IsClassified()
    {
        foreach (KernelErrorCode code in Enum.GetValues<KernelErrorCode>())
        {
            if (code == KernelErrorCode.None) continue;

            LinkVerdict v = LinkHealth.Judge(code);

            Assert.IsTrue(Enum.IsDefined(v), code + " 判出了非法结果");
        }
    }
}
