// -----------------------------------------------------------------------------
// 文件: RouteKey.cs
// 层级: Core.EngineRouter / Models
// 作用: 路由唯一键——协议 + 介质 + 地址 + 端口 + 站号，标识一台物理设备。
// -----------------------------------------------------------------------------

using CommunicationKernel.Core.Transport.Abstractions;

namespace CommunicationKernel.Core.EngineRouter.Models;

// 同一物理设备只允许一条路由；键冲突时注册被拒绝，避免两套 I/O 争用同一 socket/串口
//
// 相等性由 record struct 自动生成，逐字段比较这 5 个成员，与下面 ToString() 的
// 文本形式无关。换言之：本类型从不依赖任何分隔符来保证唯一性，
// 也从不以字符串形式充当字典键——查找一律用 RouteKey 值本身。
//
// 这是<b>身份</b>，不是连接参数。Address / Port 的取值按介质不同：
//   TCP    —— 主机地址与端口；
//   Serial —— Address 是串口名（大写规范化，"com3" 与 "COM3" 是同一个口），Port 恒为 0。
// 串口曾把 Address / Port 原样放进来，而串口设备这两项是空串和 0——串口名不在键里，
// COM3 与 COM4 上的同号从站被判成同一台。要连接参数请看路由的 TransportEndpoint。
public readonly record struct RouteKey(
    string ProtocolId,
    TransportKind TransportKind,
    string Address,
    int Port,
    string? Station) {

    // 仅供日志与诊断阅读，不参与相等性比较，也不作为任何集合的键。
    // 用 '|' 分隔纯粹是为了让日志一眼能断出字段边界。
    public override string ToString() =>
        $"{ProtocolId}|{TransportKind}|{Address}:{Port}|{Station}";
}
