// -----------------------------------------------------------------------------
// 文件: LinkHealth.cs
// 层级: Core.EngineRuntime
// 作用: 一次 I/O 失败之后，这条链路该被看作什么状态。
//
// 为什么要单独成一条规则：
//   「读写失败」和「设备掉线」是两件事，此前被混成了一件。任何一次不可重连的
//   失败都会把路由标成离线——包括 PLC <b>明明回了话</b>的那一种。
//
//   现场表现是：往一个不存在的地址写一次，整台设备在界面上变成离线，
//   轮询随之停掉，看上去像通讯断了。而真相是链路好得很，只是那一帧被拒了。
//   操作员会去查网线、查交换机，查一个根本没出问题的地方。
//
//   KernelErrorCode.ProtocolError 的注释本来就写着「属报文问题，不是传输中断」，
//   这个类是把那句话真正落到判定上。
// -----------------------------------------------------------------------------

using CommunicationKernel.Core.Abstractions.Errors;

namespace CommunicationKernel.Core.EngineRuntime;

/// <summary>一次失败之后对链路的判定。</summary>
public enum LinkVerdict {
    /// <summary>
    /// 链路是通的。
    /// </summary>
    /// <remarks>
    /// 对方回了话——收到帧、解析了、给了应答，只是不接受这条命令。
    /// 这本身就是链路健康的证明，比任何探活都硬。
    /// </remarks>
    Alive,

    /// <summary>
    /// 没碰到链路，状态维持原样。
    /// </summary>
    /// <remarks>
    /// 请求在发出去之前就被自己挡下了（参数非法、同路由有在途请求、调用方取消）。
    /// 链路此刻什么样，这次失败一个字也没说，不该据此改动它的状态。
    /// </remarks>
    Untouched,

    /// <summary>可能断了，值得先重连再试一次。</summary>
    Reconnect,

    /// <summary>确实不通。</summary>
    Down,
}

/// <summary>把错误码判成链路状态。无状态。</summary>
public static class LinkHealth {
    /// <summary>
    /// 这次失败说明链路怎么了。
    /// </summary>
    /// <param name="errorCode">本次 I/O 的错误码。</param>
    /// <remarks>
    /// 四档的分界是「这次失败到底证明了什么」：
    /// <list type="bullet">
    ///   <item><b>对方答了话</b>（ProtocolError）——链路通。哪怕答的是「不认识这个地址」。</item>
    ///   <item><b>没发出去</b>（InvalidArgument / RouteBusy / RouteConflict / RouteRegistering / Cancelled）——什么都没证明。</item>
    ///   <item><b>没等到话</b>（Timeout / TransportIoError / TransportUnavailable）——可能断了，可重连。读请求可重试，写请求报告结果未知。</item>
    ///   <item>其余——按不通处理。</item>
    /// </list>
    /// </remarks>
    public static LinkVerdict Judge (KernelErrorCode errorCode) => errorCode switch {
        // 帧到了对面又回来了。地址不存在、功能码不支持、BCC 对不上——
        // 都是报文层面的争执，链路本身完好
        KernelErrorCode.ProtocolError => LinkVerdict.Alive,

        // 这几种压根没走到已有的链路上。RouteConflict 只在注册时产生（端点被另一条路由占着），
        // 说的是配置撞车，与眼下这条链路通不通无关
        KernelErrorCode.InvalidArgument => LinkVerdict.Untouched,
        KernelErrorCode.RouteBusy => LinkVerdict.Untouched,
        KernelErrorCode.RouteConflict => LinkVerdict.Untouched,
        // 另一次注册正卡在建链上，这次请求连发都没发出去——证明不了链路通不通
        KernelErrorCode.RouteRegistering => LinkVerdict.Untouched,
        KernelErrorCode.Cancelled => LinkVerdict.Untouched,

        KernelErrorCode.Timeout => LinkVerdict.Reconnect,
        KernelErrorCode.TransportIoError => LinkVerdict.Reconnect,
        KernelErrorCode.TransportUnavailable => LinkVerdict.Reconnect,

        _ => LinkVerdict.Down,
    };

    /// <summary>要不要先重连再试一次。</summary>
    public static bool ShouldAttemptReconnect (KernelErrorCode errorCode) =>
        Judge(errorCode) == LinkVerdict.Reconnect;
}
