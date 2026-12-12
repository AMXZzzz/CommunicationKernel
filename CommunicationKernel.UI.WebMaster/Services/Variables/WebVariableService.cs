// -----------------------------------------------------------------------------
// 文件: Services/WebVariableService.cs
// 层级: UI 层 — Web 服务
// 作用: 变量的读取与写入，负责按设备配置的字节序编解码。
// 调用链:
//   VariablesPage.razor / VariablePoller → IWebVariableService → IHostingClient → 引擎（本进程的，或共用本机先开的那个）
//
// 为什么要有这个类:
//   读写此前散落在两处且<b>行为不一致</b>——
//   VariablesPage 解码时传了设备配置的字节序，VariablePoller 没传（取默认 ABCD）。
//   于是同一个配置成 CDAB 的设备，手动读一个值、后台轮询列显示另一个值，
//   而两边都报成功，没有任何报错提示这件事。
//   把"取字节序 → 调 gRPC → 编解码"收进一个方法后，这类分叉在结构上就不可能再发生。
//
// 职责边界:
//   本服务返回已解码的显示值与结构化的失败信息，不产出横幅文案或 CSS 类。
//   读写方向（只读 / 只写）在这里的入口各挡一次：界面上禁用按钮只是护栏，
//   一个在方向被改之前就打开着的页面，它的按钮仍然可点。
//   写入成功记审计日志——那是会改变现场设备状态的操作，由哪个页面发起都得留痕。
// -----------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

// ============================================================================
// 结果类型
// ============================================================================

/// <summary>
/// 一次变量读取的结果。
/// </summary>
/// <param name="Success">读取是否成功。</param>
/// <param name="ErrorCode">错误码，仅在失败时有意义。</param>
/// <param name="ErrorMessage">面向操作员的错误描述。</param>
/// <param name="DisplayValue">
/// 已按设备字节序解码的显示值；失败时为空字符串。
/// </param>
public sealed record VariableReadOutcome(
    bool Success, string ErrorCode, string ErrorMessage, string DisplayValue)
    : HostingOperationResult(Success, ErrorCode, ErrorMessage);

// ============================================================================
// 契约
// ============================================================================

/// <summary>点击写入时捕获的设备、点位和输入，同时用于实际 I/O 与操作回执。</summary>
public sealed record VariableWriteRequest(
    string RouteId, string Address, string Name, string DataType, int Length, int Decimals, VariableAccess Access, string Value);

/// <summary>
/// Web 端变量读写契约。页面与后台轮询器都只依赖本接口。
/// </summary>
public interface IWebVariableService
{
    /// <summary>
    /// 读取一个变量并按其所属设备的字节序解码。
    /// </summary>
    /// <remarks>只写点位不发 I/O，直接返回 <c>WRITE_ONLY</c>：它回读恒为 0，显示出来会被当成「设备停着」。</remarks>
    Task<VariableReadOutcome> ReadAsync(WebVariable row, CancellationToken ct = default);

    /// <summary>
    /// 读取一个变量，并把结果回填到变量表（当前值、是否出错、读取时刻）。
    /// </summary>
    /// <remarks>
    /// 页面手动读与后台轮询共用这一步。回填失败时填的是<b>错误码</b>而非描述：
    /// 表格那一格很窄，完整描述会被截断成看不懂的半句；描述在通讯日志里。
    /// 只写点位不回填——把 <c>WRITE_ONLY</c> 标红填进那一格，会让人以为它坏了。
    /// </remarks>
    Task<VariableReadOutcome> RefreshAsync(WebVariable row, CancellationToken ct = default);

    /// <summary>
    /// 逐条读取并回填一批变量，跳过只写点位。
    /// </summary>
    /// <returns>(读成功的条数, 实际去读的条数)。</returns>
    /// <remarks>
    /// 刻意<b>串行</b>：同一路由的并发读会被 Router 合并或排队，并发发起没有收益；
    /// 而串口设备还有帧间静默要求，并发只会制造超时。
    /// 单条失败不中断整批——现场常有个别地址配错，不该因此读不到其余变量。
    /// </remarks>
    Task<(int Ok, int Total)> RefreshManyAsync(IReadOnlyList<WebVariable> rows, CancellationToken ct = default);

    /// <summary>
    /// 把本次操作提供的文本按设备字节序编码后写入。
    /// </summary>
    /// <remarks>
    /// 只读变量不发 I/O，直接返回 <c>READ_ONLY</c>；
    /// 编码失败（例如把 "abc" 当 Int16）同样不发 I/O，返回 <c>PARSE_ERROR</c>。
    /// 写成功记一条审计日志。
    /// </remarks>
    Task<HostingOperationResult> WriteAsync(WebVariable row, string value, CancellationToken ct = default);

    /// <summary>按页面已捕获的快照写入。</summary>
    Task<HostingOperationResult> WriteAsync(VariableWriteRequest request, CancellationToken ct = default);

    /// <summary>
    /// 查询某条路由所配置的字节序，用于界面提示。
    /// </summary>
    /// <remarks>
    /// 路由不存在或未配置时返回 <see cref="ByteOrder.ABCD"/>——
    /// 那是所有协议插件上抛数据的原始排列。
    /// </remarks>
    ByteOrder OrderOf(string routeId);
}

// ============================================================================
// 实现
// ============================================================================

/// <summary>
/// <see cref="IWebVariableService"/> 的 gRPC 实现。
/// </summary>
public sealed class WebVariableService : IWebVariableService
{
    /// <summary>会话，提供 <see cref="HostingClient"/>。</summary>
    private readonly EngineSession _session;

    /// <summary>设备配置库，字节序的来源。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>变量表：读完回填当前值。</summary>
    private readonly WebVariableStore _store;

    /// <summary>应用日志：写入的审计记录。</summary>
    private readonly AppLogStore _log;

    /// <param name="session">会话服务，必填。</param>
    /// <param name="devices">设备配置库，必填。</param>
    /// <param name="store">变量表，必填。</param>
    /// <param name="log">应用日志，必填。</param>
    public WebVariableService(EngineSession session, WebDeviceStore devices, WebVariableStore store, AppLogStore log)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _store   = store   ?? throw new ArgumentNullException(nameof(store));
        _log     = log     ?? throw new ArgumentNullException(nameof(log));
    }

    /// <inheritdoc />
    public ByteOrder OrderOf(string routeId) =>
        ValueCodec.ParseOrder(_devices.Get(routeId)?.ByteOrder);

    /// <inheritdoc />
    public async Task<VariableReadOutcome> RefreshAsync(WebVariable row, CancellationToken ct = default)
    {
        VariableReadOutcome r = await ReadAsync(row, ct).ConfigureAwait(false);
        if (!row.CanRead) return r;

        if (r.Success)
            _store.ApplyRead(row.Id, r.DisplayValue, error: false);
        else
            _store.ApplyRead(row.Id, r.ErrorCode == "RouteBusy" && r.ErrorMessage.Contains("自由协议", StringComparison.Ordinal)
                ? "自由协议收发中" : r.ErrorCode, error: true);
        return r;
    }

    /// <inheritdoc />
    public async Task<(int Ok, int Total)> RefreshManyAsync(
        IReadOnlyList<WebVariable> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        int ok = 0, total = 0;
        foreach (WebVariable row in rows)
        {
            if (!row.CanRead) continue;

            total++;
            if ((await RefreshAsync(row, ct).ConfigureAwait(false)).Success) ok++;
        }
        return (ok, total);
    }

    /// <inheritdoc />
    public async Task<VariableReadOutcome> ReadAsync(
        WebVariable row, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (row.IsRaw)
            return new VariableReadOutcome(false, "RAW_CHANNEL", "请从该变量的「收发」接收数据", string.Empty);
        if (!row.CanRead)
            return new VariableReadOutcome(false, "WRITE_ONLY", row.Name + " 是只写点位，读不出有效值", string.Empty);

        // 长度至少 1：0 会被部分协议判为非法请求而不是"读 0 个字节"。
        // ReadLength 处理「声明长度 ≠ 线上字节数」的类型：松下 STRING[n]
        // 还要多读 2 个字的长度头，这笔换算不能散落到各调用点。
        ReadResultDto result = await _session.Client
            .ReadAsync(
                row.RouteId, row.Address,
                Math.Max(1, ValueCodec.ReadLength(row.DataType, row.Length)), ct)
            .ConfigureAwait(false);

        if (!result.Success)
            return new VariableReadOutcome(
                false, result.ErrorCode, result.ErrorMessage, string.Empty);

        // 字节序必须在这里取：调用方（页面或轮询器）不该各自记得要传这个参数——
        // 之前正是因为轮询器忘了传，才出现两处显示值不一致
        string display = ValueCodec.Decode(
            result.Data ?? Array.Empty<byte>(), row.DataType, OrderOf(row.RouteId));

        // 小数位换算也必须收在这里，理由与字节序完全相同：
        // 页面手动读、后台轮询、将来的 MES 卡片都走这个方法，
        // 谁漏乘一次除一次，同一个点位就会在两个页面上差十倍，而且两边都报成功
        display = VariableScale.Display(display, row.DataType, row.Decimals);

        return new VariableReadOutcome(true, string.Empty, string.Empty, display);
    }

    /// <inheritdoc />
    public Task<HostingOperationResult> WriteAsync(WebVariable row, string value, CancellationToken ct = default) =>
        WriteAsync(_store.CaptureWriteRequest(row, value), ct);

    /// <inheritdoc />
    public async Task<HostingOperationResult> WriteAsync(VariableWriteRequest request, CancellationToken ct = default)
    {
        var (routeId, address, name, dataType, length, decimals, access, value) = request;
        if (dataType == WebVariable.RawType)
            return HostingOperationResult.Fail("RAW_CHANNEL", "请从该变量的「收发」发送报文");
        if (!VariableAccessInfo.CanWrite(access))
            return HostingOperationResult.Fail("READ_ONLY", name + " 是只读变量，不能写入");

        // 先把工程量换算回设备里的整数：填 50.4、配了 1 位小数，写下去的是 504
        if (!VariableScale.TryToRaw(
                value, dataType, decimals, out string raw, out string scaleErr))
        {
            return HostingOperationResult.Fail("PARSE_ERROR", scaleErr);
        }

        // 先编码再发起 I/O：格式错误就没必要打扰 PLC
        if (!ValueCodec.TryEncode(
                raw, dataType, length,
                out byte[] data, out string err, OrderOf(routeId)))
        {
            // 换算过就把换算结果一并说出来。否则操作员填的是 50.4，
            // 报错却在说 504000 超出范围，看不出这两个数是同一回事
            string hint = VariableScale.IsActive(dataType, decimals)
                ? err + "（输入 " + value.Trim() + " 按 " + decimals + " 位小数换算为 " + raw + "）"
                : err;

            return HostingOperationResult.Fail("PARSE_ERROR", hint);
        }

        WriteResultDto result = await _session.Client
            .WriteAsync(routeId, address, data, ct)
            .ConfigureAwait(false);

        // 审计：谁在什么时候把哪个点位改成了什么，事后追查全靠这条。
        // 读取不记，否则日志会被轮询淹没
        if (result.Success)
            _log.Info("Variables", "写入 " + name + "（" + routeId + " " + address + "）= " + value.Trim());

        return result;
    }
}
