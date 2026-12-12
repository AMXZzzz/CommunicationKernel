// -----------------------------------------------------------------------------
// 文件: MewtocolPlugin.cs
// 层级: Plugins / Panasonic.Mewtocol
// 作用: 松下 MEWTOCOL-COM 协议插件（Manifest + Factory + Driver）。
// 协议说明:
//   MEWTOCOL-COM 本身是松下 PLC 的 ASCII 文本协议，原生跑在 RS-232/RS-485 串口上；
//   经 FP 系列以太网单元（ET-LAN）时，同样的帧被原样封装进 TCP（默认端口 9094）。
//   两种介质下的帧格式完全一致：'%' + 两位站号 + '#' + 命令 + BCC + CR。
//   因此只有一个 ProtocolId「panasonic-mewtocol」，TCP 与串口共用；
//   走哪种介质由路由的 TransportKind 决定，驱动本身不感知。
//   支持操作:
//     RCS / WCS  单触点读写      X / Y / R / L 的位，T / C 的触点
//     RCC / WCC  触点区按字读写  WX / WY / WR / WL（16 点一个字）
//     RD  / WD   数据区按字读写  DT
// 设计约定:
//   1) 站号只来自设备级配置（RegisterRoute.station）；
//      地址中的站号前缀 "01:DT100" 被明确拒绝（见 MewtocolAddress.DoParse），多站链路请每站各建一条路由。
//   2) 发哪条命令<b>只由地址决定</b>（见 MewtocolAccess），与请求长度无关。
//      位地址 → RCS/WCS；触点区按字 → RCC/WCC；数据区 → RD/WD，字数 = ceil(length/2)。
//   3) 写路径的 payload 按大端两字节拆词；只读区（X、T、C）在构帧前就被拒绝。
//   4) 本驱动只构建/解析 ASCII 帧，不含任何网络或串口代码；
//      建立连接与帧读取（CR 结尾 + 静默判帧）全部由 Transport 层负责。
//      正因如此，同一驱动可无改动地同时服务 TCP 与串口两种路由。
//   5) 数据字节序：MEWTOCOL 低字节先出，读写均需 SwapBytes 转换。
//   6) 单次读写的字数上限由 '%' 帧的 118 字符算出（见 MewtocolLimits），不是随手取的余量。
//   7) 响应必须来自同一个站：MEWTOCOL 没有事务 ID，帧头里的站号是这条链路上
//      唯一能把应答和请求配起来的凭据，收到别站的应答一律拒收（见 MewtocolFrame.VerifyStation）。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Plugin.Context.Abstractions;
using CommunicationKernel.Plugins.Protocol.Panasonic.Internal;

namespace CommunicationKernel.Plugins.Protocol.Panasonic;

// =============================================================================
// Manifest
// =============================================================================

/// <summary>
/// 松下 MEWTOCOL TCP 插件 Manifest。
/// </summary>
public sealed class MewtocolTcpPluginManifest : IPluginManifest
{
    /// <inheritdoc />
    public PluginDescriptor Descriptor { get; } = new()
    {
        PluginId    = "panasonic-mewtocol",
        DisplayName = "Panasonic MEWTOCOL-COM Plugin",
        Kind        = PluginKind.Protocol,
        ApiVersion  = 1,
        Version     = "1.0.0",
        EntryType   = typeof(MewtocolTcpPluginManifest).FullName
    };
}

// =============================================================================
// Factory
// =============================================================================

/// <summary>
/// 松下 MEWTOCOL-COM 协议驱动工厂。
/// </summary>
/// <remarks>
/// 单一协议同时支持串口与以太网两种介质：MEWTOCOL-COM 的帧格式
/// （'%' + 两位站号 + '#' + 命令 + BCC + CR）与所走介质完全无关。
/// 原生跑在 RS-232/RS-485 上；经 FP 系列 ET-LAN 单元或通用 TCP 转串口
/// 透传装置时，同样的帧被原样封进 TCP（默认端口 9094）。
/// 因此不应拆成两个 ProtocolId——那只会让同一协议出现两份元信息。
/// </remarks>
public sealed class MewtocolProtocolDriverFactory : IProtocolDriverFactory
{
    /// <inheritdoc />
    public ProtocolMetadata Metadata { get; } = new()
    {
        ProtocolId          = "panasonic-mewtocol",
        DisplayName         = "Panasonic MEWTOCOL-COM",
        SupportedTransports = new[] { TransportKind.Serial, TransportKind.Tcp },
        RequiresStation     = true,
        StationHint         = "站号 1-99",

        // FP 系列把 32 位值（DINT / REAL）的低字放在低地址：DT3308 低字、DT3309 高字。
        // 本插件只把每个字的字节顺序从「低字节先出」理成大端（见 MewtocolFrame.SwapBytes），
        // 字与字之间按地址先后原样交出——于是 88888 = 0x0001_5B38 交出来是
        // 5B 38 00 01，也就是 CDAB。
        //
        // 此前这里没声明，设备表单一律默认 ABCD，现场读出的是 0x5B38_0001 = 1530396673。
        // 16 位值只有一个字，字序无从颠倒，所以只有 32 位出错，而且读写一起错——
        // 写 46 进去，PLC 那边的 DINT 会是 0x002E_0000。
        //
        // 不在插件里直接把字序颠倒过来，是因为读请求只带地址和字节数、不带类型：
        // 一次 4 字节的读可能是一个 DINT，也可能是 4 个字符的字符串，颠倒会把后者读乱。
        DefaultByteOrder    = "CDAB",

        PluginApiVersion    = 1
    };

    /// <inheritdoc />
    public IProtocolDriver CreateDriver(ProtocolDriverContext? context = null) =>
        // 站号从设备级配置解析，空则回落 1；帧格式与传输介质无关
        new MewtocolProtocolDriver(Metadata, MewtocolAddress.ResolveDefaultStation(context?.Station));
}

// =============================================================================
// Driver
// =============================================================================

/// <summary>
/// 松下 MEWTOCOL 协议驱动实现，与传输介质无关。
/// TCP 与串口共用本实现。
/// </summary>
internal sealed class MewtocolProtocolDriver : IProtocolDriver
{
    // -------------------------------------------------------------------------
    // 构造
    // -------------------------------------------------------------------------

    /// <summary>本路由的站号，来自设备级站号配置。</summary>
    private readonly byte _defaultStation;

    internal MewtocolProtocolDriver(ProtocolMetadata metadata, byte defaultStation)
    {
        Metadata        = metadata;
        _defaultStation = defaultStation;
    }

    // -------------------------------------------------------------------------
    // IProtocolDriver
    // -------------------------------------------------------------------------

    /// <inheritdoc />
    public ProtocolMetadata Metadata { get; }

    /// <inheritdoc />
    public OperationResult<byte[]> BuildReadFrame(string address, int length) {
        // 只组帧不发送，供诊断/预览使用
        OperationResult<MewtocolReadPlan> plan = PlanRead(address, length);
        return plan.Success
            ? OperationResult<byte[]>.Ok(plan.Value.Frame)
            : OperationResult<byte[]>.Fail(plan.ErrorMessage, plan.ErrorCode);
    }

    /// <summary>一次读请求的计划：帧 + 响应解析所需的判定结果。</summary>
    private readonly record struct MewtocolReadPlan(
        byte[] Frame, MewtocolAccess Access, int WordCount);

    /// <summary>
    /// 规划一次读取：解析地址、决定命令类型、构建帧。
    /// </summary>
    /// <remarks>
    /// <b>数据区只由地址决定，与读取长度无关。</b>
    /// 历史实现写作 <c>addr.IsBit || length == 1</c>——读一个字节的 DT 寄存器
    /// 会被转成 RCS 单点读，返回的是完全不同数据区的位值，且全程 Success = true。
    /// 这与 Modbus 侧曾经的 <c>|| length == 1</c> 是同一个缺陷模式。
    /// <para>
    /// 判定结果随帧一并返回，避免解析响应时重新解析地址再判一次——
    /// 两处独立判定必须永远保持同步，是同类缺陷的温床。
    /// </para>
    /// <para>
    /// 字数上限与结束字号的校验都在构帧函数里（<see cref="MewtocolFrame"/>），
    /// 和帧的几何形状放在一起：谁知道自己占多少字符，谁负责拦。
    /// </para>
    /// </remarks>
    private OperationResult<MewtocolReadPlan> PlanRead(string address, int length) {
        if (length <= 0)
            return OperationResult<MewtocolReadPlan>.Fail(
                $"读取长度必须大于 0，实际 {length}", KernelErrorCode.InvalidArgument);

        OperationResult<MewtocolAddressInfo> parsed = MewtocolAddress.Parse(address, _defaultStation);
        if (!parsed.Success)
            return OperationResult<MewtocolReadPlan>.Fail(parsed.ErrorMessage, parsed.ErrorCode);

        MewtocolAddressInfo addr = parsed.Value;

        // 单触点：一次只有一个点，length 不参与换算
        if (addr.Access == MewtocolAccess.Bit)
            return Plan(MewtocolFrame.BuildReadContact(addr), MewtocolAccess.Bit, wordCount: 0);

        // length 单位为字节，向上取整到整字
        int wordCount = (length + 1) / 2;

        OperationResult<byte[]> frame = addr.Access == MewtocolAccess.ContactWord
            ? MewtocolFrame.BuildReadContactWords(addr, wordCount)
            : MewtocolFrame.BuildReadData(addr, wordCount);

        return Plan(frame, addr.Access, wordCount);
    }

    /// <summary>把构帧结果包成读计划，失败原样透出。</summary>
    private static OperationResult<MewtocolReadPlan> Plan(
        OperationResult<byte[]> frame, MewtocolAccess access, int wordCount)
        => frame.Success
            ? OperationResult<MewtocolReadPlan>.Ok(
                new MewtocolReadPlan(frame.Value, access, wordCount))
            : OperationResult<MewtocolReadPlan>.Fail(frame.ErrorMessage, frame.ErrorCode);

    /// <inheritdoc />
    public OperationResult<byte[]> BuildWriteFrame(string address, byte[] payload) {
        if (payload is null || payload.Length == 0)
            return OperationResult<byte[]>.Fail("写入内容为空", KernelErrorCode.InvalidArgument);

        OperationResult<MewtocolAddressInfo> parsed = MewtocolAddress.Parse(address, _defaultStation);
        if (!parsed.Success)
            return OperationResult<byte[]>.Fail(parsed.ErrorMessage, parsed.ErrorCode);

        // 按访问单位选择 WCS / WCC / WD
        return BuildWriteFrameInternal(parsed.Value, payload);
    }

    /// <inheritdoc />
    public async Task<OperationResult<byte[]>> ReadAsync(
        ITransportClient client, string address, int length, CancellationToken cancellationToken) {

        OperationResult<MewtocolReadPlan> plan = PlanRead(address, length);
        if (!plan.Success)
            return OperationResult<byte[]>.Fail(plan.ErrorMessage, plan.ErrorCode);

        MewtocolReadPlan p = plan.Value;

        // 以 CR 为帧边界收齐响应（ASCII 协议，无需静默判帧）
        OperationResult<byte[]> response =
            await client.SendAndReceiveAsync(p.Frame, TryGetFrameLength, cancellationToken)
                .ConfigureAwait(false);
        if (!response.Success) return response;

        // 复用构建时的判定，不再重新解析地址——两处独立判定必然漂移。
        // 站号一并传进去核对：MEWTOCOL 没有事务 ID，帧头里的站号是这条链路上
        // 唯一能把应答和请求配起来的东西（见 MewtocolFrame.VerifyStation）。
        return p.Access switch
        {
            MewtocolAccess.Bit
                => MewtocolFrame.ParseReadContactResponse(response.Value, _defaultStation),
            MewtocolAccess.ContactWord
                => MewtocolFrame.ParseReadContactWordsResponse(
                    response.Value, p.WordCount, _defaultStation),
            _
                => MewtocolFrame.ParseReadDataResponse(
                    response.Value, p.WordCount, _defaultStation),
        };
    }

    /// <inheritdoc />
    public async Task<OperationResult> WriteAsync(
        ITransportClient client, string address, byte[] payload, CancellationToken cancellationToken) {

        OperationResult<byte[]> buildResult = BuildWriteFrame(address, payload);
        if (!buildResult.Success)
            return OperationResult.Fail(buildResult.ErrorMessage, buildResult.ErrorCode);

        OperationResult<byte[]> response =
            await client.SendAndReceiveAsync(buildResult.Value, TryGetFrameLength, cancellationToken)
                .ConfigureAwait(false);
        if (!response.Success)
            return OperationResult.Fail(response.ErrorMessage, response.ErrorCode);

        // 写响应同样要核站号：写错站比读错站更糟——读错只是看到别人的值，
        // 写错是把值真的落到了另一台 PLC 上，而且已经落完了才发现
        return MewtocolFrame.ParseWriteResponse(response.Value, _defaultStation);
    }

    /// <inheritdoc />
    public Task<OperationResult> ProbeAsync(
        ITransportClient client, CancellationToken cancellationToken)
        // DT0 一个字：无副作用短读，与内部 BuildPing 同源。
        => ProtocolProbe.ReadAsync(this, client, "DT0", 2, cancellationToken);

    /// <summary>
    /// 帧完整性判定：MEWTOCOL 响应以 CR（0x0D）收尾。
    /// </summary>
    /// <remarks>
    /// 该协议具备确定性帧边界，无需依赖时序静默。这一点在经
    /// TCP 转串口透传装置传输时尤为重要——串口侧的帧间静默
    /// 在以太网侧不被保证保留。
    /// </remarks>
    internal static bool TryGetFrameLength(ReadOnlySpan<byte> received, out int totalLength)
    {
        totalLength = 0;

        // 首字节必须是 '%' 或扩展头 '<'，否则该流已错位
        if (received.Length >= 1 && received[0] != (byte)'%' && received[0] != (byte)'<')
        {
            totalLength = -1;
            return true;
        }

        // 扫描 CR（0x0D）：MEWTOCOL 帧以回车为确定性边界
        for (int i = 0; i < received.Length; i++)
        {
            if (received[i] == 0x0D)
            {
                totalLength = i + 1;
                return true;
            }
        }

        return false;   // 尚未收到 CR
    }

    // -------------------------------------------------------------------------
    // 内部辅助
    // -------------------------------------------------------------------------

    /// <summary>
    /// 根据访问单位选择写命令（WCS / WCC / WD）。
    /// </summary>
    private static OperationResult<byte[]> BuildWriteFrameInternal(
        MewtocolAddressInfo addr, byte[] payload)
        => addr.Access switch
        {
            // 触点写（WCS）：位地址 + 1 字节 payload
            MewtocolAccess.Bit
                => MewtocolFrame.BuildWriteContact(addr, payload[0] != 0),

            // 触点区按字写（WCC）
            MewtocolAccess.ContactWord
                => MewtocolFrame.BuildWriteContactWords(addr, PayloadToWords(payload)),

            // 数据字写（WD）
            _
                => MewtocolFrame.BuildWriteData(addr, PayloadToWords(payload)),
        };

    /// <summary>
    /// 将字节 payload 转换为大端 ushort 数组（奇数字节末尾补 0）。
    /// </summary>
    private static ushort[] PayloadToWords(byte[] payload)
    {
        int wordCount = (payload.Length + 1) / 2;
        var words     = new ushort[wordCount];
        for (int i = 0; i < wordCount; i++)
        {
            // 大端：高字节在前；奇数字节末尾补 0，避免漏写半个字
            byte hi = payload[i * 2];
            byte lo = i * 2 + 1 < payload.Length ? payload[i * 2 + 1] : (byte)0;
            words[i] = (ushort)((hi << 8) | lo);
        }
        return words;
    }
}
