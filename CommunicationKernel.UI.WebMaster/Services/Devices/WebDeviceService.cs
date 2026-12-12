// -----------------------------------------------------------------------------
// 文件: Services/Devices/WebDeviceService.cs
// 层级: UI 层 — Web 服务
// 作用: 设备的保存、连接 / 断开（单台与一键）、删除，以及宿主侧清单查询，
//       是 Blazor 页面唯一的设备改动入口。
// 调用链:
//   DevicesPage.razor → IWebDeviceService → IHostingClient → 引擎（本进程的，或共用本机先开的那个）
//
// 为什么要有这个类:
//   Web 端此前没有任何设备服务抽象，DevicesPage.razor 直接持有 Session.Client
//   发 gRPC——752 行的页面里 507 行是 @code，其中夹着注册、注销、失败分类与日志。
//   带来的问题：
//     1) 设备操作无法脱离 Blazor 渲染上下文测试；
//     2) 同一套失败分类逻辑在页面里散落多处，改一处漏一处；
//     3) 视图与传输细节耦合，换传输实现要动页面。
//   WPF 端的对应实现是 UI.Wpf/Services/Devices/GrpcDeviceService.cs：两端各写各的，
//   对齐的是行为（连 / 断 / 删 / 自动连接的规则），不共享代码。
//
// 职责边界:
//   本服务负责"做操作 + 判定结果性质 + 记日志 + 操作后刷新路由清单"，
//   不产出横幅措辞与样式——那由页面根据 <see cref="DeviceOperationResult.FailureKind"/> 决定，
//   同一个失败在设备页和 MES 页可能要用不同说法，那是视图的事。
//   唯一的例外是保存前的校验原因：它说的是"哪个字段没填"，与在哪个页面无关。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

// ============================================================================
// 结果类型
// ============================================================================

/// <summary>
/// 一次设备操作的结果。
/// </summary>
/// <remarks>
/// 派生自 <see cref="HostingOperationResult"/>，与 SDK 的失败形态保持同一形状，
/// 额外携带 <see cref="FailureKind"/> 供界面决定措辞——
/// "目标不可达"要提示检查现场，"配置错误"要提示去改参数，两者动作不同。
/// </remarks>
/// <param name="Success">操作是否成功。</param>
/// <param name="ErrorCode">错误码，仅在失败时有意义。</param>
/// <param name="ErrorMessage">面向操作员的错误描述。</param>
/// <param name="FailureKind">失败性质；成功时为 <see cref="RegisterFailureKind.None"/>。</param>
public sealed record DeviceOperationResult(
    bool Success,
    string ErrorCode,
    string ErrorMessage,
    RegisterFailureKind FailureKind)
    : HostingOperationResult(Success, ErrorCode, ErrorMessage)
{
    /// <summary>构造成功结果。刻意不叫 Ok，避免遮蔽基类的 HostingOperationResult.Ok()。</summary>
    public static DeviceOperationResult Succeeded() =>
        new(true, string.Empty, string.Empty, RegisterFailureKind.None);

    /// <summary>
    /// 由错误码构造失败结果，失败性质自动分类。
    /// </summary>
    public static DeviceOperationResult Failed(string code, string message) =>
        new(false,
            code ?? string.Empty,
            message ?? string.Empty,
            RegisterFailure.Classify(code));
}

/// <summary>
/// 保存设备配置的结果。
/// </summary>
/// <param name="Saved">是否已落库；校验没过时为 false。</param>
/// <param name="Error">校验没过的原因（给人看的一句话）；已落库时为空串。</param>
/// <param name="Connect">保存后若尝试了连接，是那一次的结果；没有尝试时为 null。</param>
public sealed record DeviceSaveResult(bool Saved, string Error, DeviceOperationResult? Connect)
{
    /// <summary>校验没过：没落库。</summary>
    public static DeviceSaveResult Invalid(string error) => new(false, error, null);
}

/// <summary>「一键断开」的结果。</summary>
/// <param name="Connected">本次要求暂停的设备台数，包含离线设备。</param>
/// <param name="Succeeded">断开成功的台数。</param>
/// <param name="FirstFailedRouteId">第一台断开失败的路由 ID；全部成功时为空串。</param>
/// <param name="FirstFailure">第一台失败的结果；全部成功时为 null。</param>
/// <remarks>
/// 只留第一条失败：几十台一起失败时，横幅里堆满同样的文案没有意义，
/// 每一条都已经写进了应用日志。
/// </remarks>
public sealed record BatchDisconnectResult(
    int Connected, int Succeeded, string FirstFailedRouteId, DeviceOperationResult? FirstFailure);

/// <summary>删除设备的结果。</summary>
/// <param name="Unregister">从宿主注销那一步的结果；失败时本地配置与变量都没动。</param>
/// <param name="VariablesRemoved">连带删掉的变量条数。</param>
public sealed record DeviceRemoveResult(DeviceOperationResult Unregister, int VariablesRemoved);

// ============================================================================
// 契约
// ============================================================================

/// <summary>
/// Web 端设备操作契约。页面只依赖本接口，不直接接触 <see cref="IHostingClient"/>。
/// </summary>
/// <remarks>
/// <b>凡是改动</b>——存配置、连 / 断、一键连 / 断、删除——都经这里。
/// 页面只读会话与配置库来画卡片，并把结果翻译成横幅。
/// 此前「一键连接 / 一键断开 / 保存 / 删除」四件事写在 DevicesPage 里，
/// 页面直接改配置库、直接动自动连接的账、直接触发对账，而页面文件头写着
/// 「所有设备操作一律经 IWebDeviceService」——约定与实现两张皮。
/// </remarks>
public interface IWebDeviceService
{
    /// <summary>
    /// 按本地配置连接一台设备（向宿主注册路由并真正建链），完成后刷新路由清单。
    /// </summary>
    /// <param name="routeId">目标路由 ID，必须已存在于本地配置库。</param>
    /// <param name="ct">取消令牌。</param>
    Task<DeviceOperationResult> ConnectAsync(string routeId, CancellationToken ct = default);
    /// <summary>按需连接。尊重操作员设置的暂停状态。</summary>
    Task<DeviceOperationResult> EnsureConnectedAsync(string routeId, CancellationToken ct = default) => ConnectAsync(routeId, ct);

    /// <summary>
    /// 断开一台设备（从宿主注销路由），本地配置保留，完成后刷新路由清单。
    /// 此后后台对账不再自动连它，直到有人点「连接」或「一键连接」。
    /// </summary>
    Task<DeviceOperationResult> DisconnectAsync(string routeId, CancellationToken ct = default);

    /// <summary>
    /// 这台设备是不是被人手动断开了（后台不会去连它，别的功能也不许替人连）。
    /// </summary>
    /// <param name="routeId">路由 ID。</param>
    /// <remarks>
    /// 设备页据此把它与「还没连上」区分开写；MES 下发前的自动连接据此跳过它。
    /// </remarks>
    bool IsManuallyDisconnected(string routeId);

    /// <summary>尚未注册时的最近一次连接失败；注册成功或暂停后清除。</summary>
    ConnectionFailure? GetConnectionFailure(string routeId);

    /// <summary>
    /// 检查一份配置能不能存。
    /// </summary>
    /// <param name="record">表单拼出来的配置。</param>
    /// <param name="isNew">true = 新增（要查 ID 撞车）；false = 编辑既有设备。</param>
    /// <returns>能存返回空串；否则是给人看的一句原因。</returns>
    /// <remarks>
    /// 单独公开，是为了让页面在关掉表单<b>之前</b>就知道要不要留着表单让人改——
    /// <see cref="SaveAsync"/> 里带着连接，一台连不上的设备要等好几秒，
    /// 不能让表单开着陪它等。<see cref="SaveAsync"/> 自己也会再查一遍，不依赖调用方先查。
    /// </remarks>
    string ValidateForSave(WebDeviceRecord record, bool isNew);

    /// <summary>
    /// 校验并保存设备配置，可选地随后连接。
    /// </summary>
    /// <param name="record">表单拼出来的配置。</param>
    /// <param name="isNew">true = 新增；false = 编辑既有设备。</param>
    /// <param name="thenConnect">保存后是否立即连接（宿主在线时才会去连）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <remarks>
    /// 编辑一台<b>原本连着</b>的设备时会先断后连，让新参数生效——
    /// 宿主的路由参数在注册时就固定了，不重连的话界面显示新参数、实际跑的还是旧参数。
    /// </remarks>
    Task<DeviceSaveResult> SaveAsync(WebDeviceRecord record, bool isNew, bool thenConnect, CancellationToken ct = default);

    /// <summary>
    /// 「一键连接」：逐台显式恢复并注册所有已配置设备。
    /// </summary>
    Task ConnectAllAsync(CancellationToken ct = default);

    /// <summary>
    /// 「一键断开」：保持全部设备（连同正在后台重试的），逐台断开已连接的。
    /// </summary>
    Task<BatchDisconnectResult> DisconnectAllAsync(CancellationToken ct = default);

    /// <summary>
    /// 删除设备：先从宿主注销路由，成功后才删本地配置，按需连带删它名下的变量。
    /// </summary>
    /// <param name="routeId">路由 ID。</param>
    /// <param name="alsoVariables">是否连带删掉它名下的变量。</param>
    /// <param name="ct">取消令牌。</param>
    Task<DeviceRemoveResult> RemoveAsync(string routeId, bool alsoVariables, CancellationToken ct = default);

    /// <summary>查询宿主当前加载的协议清单。</summary>
    Task<IReadOnlyList<ProtocolDescriptorDto>> GetProtocolsAsync(CancellationToken ct = default);

    /// <summary>查询宿主所在机器上可用的串口。</summary>
    Task<IReadOnlyList<SerialPortDto>> GetSerialPortsAsync(CancellationToken ct = default);
}

// ============================================================================
// 实现
// ============================================================================

/// <summary>
/// <see cref="IWebDeviceService"/> 的 gRPC 实现，作用域随 <see cref="EngineSession"/>。
/// </summary>
public sealed class WebDeviceService : IWebDeviceService
{
    /// <summary>会话，提供当前的 <see cref="IHostingClient"/> 与在线状态。</summary>
    private readonly EngineSession _session;

    /// <summary>本地设备配置库，连接时从中取参数。</summary>
    private readonly WebDeviceStore _store;

    /// <summary>应用日志。</summary>
    private readonly AppLogStore _log;

    /// <summary>变量表：删设备时按需连带删它名下的变量。</summary>
    private readonly WebVariableStore _variables;

    /// <summary>
    /// 设备对账器：人的每个动作（连 / 断 / 删 / 改参数）都要在它的账上留一笔，
    /// 后台据此决定哪些设备该去连。
    /// </summary>
    private readonly DeviceReconciler _reconciler;

    /// <param name="session">会话服务，必填。</param>
    /// <param name="store">本地配置库，必填。</param>
    /// <param name="log">应用日志，必填。</param>
    /// <param name="variables">变量表，必填。</param>
    /// <param name="reconciler">设备对账器，必填。</param>
    public WebDeviceService(
        EngineSession session,
        WebDeviceStore store,
        AppLogStore log,
        WebVariableStore variables,
        DeviceReconciler reconciler)
    {
        _session    = session    ?? throw new ArgumentNullException(nameof(session));
        _store      = store      ?? throw new ArgumentNullException(nameof(store));
        _log        = log        ?? throw new ArgumentNullException(nameof(log));
        _variables  = variables  ?? throw new ArgumentNullException(nameof(variables));
        _reconciler = reconciler ?? throw new ArgumentNullException(nameof(reconciler));
    }

    // ========================================================================
    // 连接 / 断开
    // ========================================================================

    /// <inheritdoc />
    public ConnectionFailure? GetConnectionFailure(string routeId) => _reconciler.Ledger.GetFailure(routeId);

    /// <inheritdoc />
    public bool IsManuallyDisconnected(string routeId) => _reconciler.Ledger.IsHeld(routeId);

    /// <inheritdoc />
    public async Task<DeviceOperationResult> ConnectAsync(
        string routeId, CancellationToken ct = default)
    {
        DeviceOperationResult result = await ConnectCoreAsync(routeId, ct).ConfigureAwait(false);
        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public async Task<DeviceOperationResult> DisconnectAsync(
        string routeId, CancellationToken ct = default)
    {
        DeviceOperationResult result = await DisconnectCoreAsync(routeId, ct).ConfigureAwait(false);
        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc/>
    public async Task<DeviceOperationResult> EnsureConnectedAsync(string routeId, CancellationToken ct = default)
    {
        if (IsManuallyDisconnected(routeId))
            return DeviceOperationResult.Failed("RoutePaused", "设备已手动断开");
        var result = await ConnectCoreAsync(routeId, ct, resumeManually: false).ConfigureAwait(false);
        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 连接一台设备，不刷新路由清单。
    /// </summary>
    /// <remarks>
    /// 与公开的 <see cref="ConnectAsync"/> 分开，是为了让「保存后先断后连」
    /// 这类组合操作只在末尾刷新一次，而不是每一步都去拉一遍清单。
    /// </remarks>
    private async Task<DeviceOperationResult> ConnectCoreAsync(string routeId, CancellationToken ct, bool resumeManually = true)
    {
        // 连接参数一律取自本地配置库：页面上显示的行可能来自宿主快照，
        // 不含串口、波特率等仅存于本地的字段
        WebDeviceRecord? rec = _store.GetAll().FirstOrDefault(
            d => string.Equals(d.RouteId, routeId, StringComparison.OrdinalIgnoreCase));

        if (rec is null)
        {
            // 本地无配置说明列表与配置库不同步，属于配置问题而非现场问题
            _log.Warn("Devices", "连接失败：本地找不到 " + routeId + " 的配置");
            return DeviceOperationResult.Failed(
                "ConfigNotFound", "本地找不到 " + routeId + " 的配置");
        }

        // 人亲手点了「连接」：撤掉之前「断开」留下的保持，也清掉退避。
        // 这一次连不上的话，后台对账会接着按退避去试——人的意图是「要连它」
        if (resumeManually) _reconciler.Ledger.Resume(rec.RouteId);

        RegisterRouteResultDto result = await _session.Client.RegisterRouteAsync(
            new RouteConnectOptions(rec.Parity, rec.DataBits, rec.StopBits, resumeManually),
            rec.RouteId, rec.ProtocolId, rec.TransportKind,
            rec.Address, rec.Port, rec.Station,
            rec.SerialPort, rec.BaudRate, rec.MinIoIntervalMs, ct).ConfigureAwait(false);

        if (result.Success)
        {
            _log.Info("Devices", "已连接 " + rec.RouteId);
            return DeviceOperationResult.Succeeded();
        }

        // RouteBusy = 宿主上<b>此刻就有</b>这个 RouteId：多半是后台对账赶在前面把它连上了。
        // 「已经连着」正是点「连接」想要的结果，报失败只会让人去查一个不存在的问题。
        // 端点被<b>另一台</b>设备占着是 RouteConflict，那才是真失败，走下面的分支
        if (string.Equals(result.ErrorCode, "RouteBusy", StringComparison.OrdinalIgnoreCase))
            return DeviceOperationResult.Succeeded();

        // RouteRegistering = 另一次注册正卡在建链上，成功与否还不知道。
        // 这里<b>不能</b>按成功处理：那一次可能正在连一台连不通的 PLC，
        // 几秒后失败并把路由还回去，而界面已经报过「已连接」了。
        // 也不记失败——退避是给「试过且没成」的，这次根本没试成。
        if (string.Equals(result.ErrorCode, "RouteRegistering", StringComparison.OrdinalIgnoreCase)) {
            _log.Info("Devices", "连接 " + rec.RouteId + "：另一次注册正在进行，本次未发起");
            return DeviceOperationResult.Failed(result.ErrorCode, result.ErrorMessage);
        }

        // 连接失败不动本地配置——设备还在列表里，稍后可重试。
        // 记一次失败：后台从 10 秒后接着试。不记的话，上面 Resume 刚把退避清零，
        // 对账下一拍（至多 5 秒后）就紧跟着再撞一次
        _reconciler.Ledger.NoteFailure(rec.RouteId, string.IsNullOrWhiteSpace(result.ErrorMessage) ? result.ErrorCode : result.ErrorMessage);
        _log.Warn("Devices",
            "连接 " + rec.RouteId + " 失败: [" + result.ErrorCode + "] " + result.ErrorMessage);
        return DeviceOperationResult.Failed(result.ErrorCode, result.ErrorMessage);
    }

    /// <summary>
    /// 断开一台设备，不刷新路由清单（理由同 <see cref="ConnectCoreAsync"/>）。
    /// </summary>
    private async Task<DeviceOperationResult> DisconnectCoreAsync(string routeId, CancellationToken ct)
    {
        // 先记「人手动断开了」，再注销——顺序不能反。
        // 后台对账每 5 秒一拍，会把「有配置、宿主上没有」的设备注册回去；
        // 不记下来，断开之后几秒它就自己连回去了，现场检修时串口根本松不开。
        // 先注销后记的话，两步之间赶上一拍，照样会被连回去。
        _reconciler.Ledger.Hold(routeId);

        RemoveRouteResultDto result =
            await _session.Client.PauseRouteAsync(routeId, ct).ConfigureAwait(false);

        if (result.ErrorCode == "LOCAL_PAUSE_ONLY")
        {
            _log.Warn("Devices", routeId + "：" + result.ErrorMessage);
            return new(false, result.ErrorCode, result.ErrorMessage, RegisterFailureKind.Paused);
        }

        if (result.Success)
        {
            _log.Info("Devices", "已断开 " + routeId + "（不再自动重连，点「连接」恢复）");
            return DeviceOperationResult.Succeeded();
        }

        _log.Warn("Devices",
            "断开 " + routeId + " 失败: [" + result.ErrorCode + "] " + result.ErrorMessage);
        return DeviceOperationResult.Failed(result.ErrorCode, result.ErrorMessage);
    }

    // ========================================================================
    // 批量
    // ========================================================================

    /// <inheritdoc />
    public async Task ConnectAllAsync(CancellationToken ct = default)
    {
        foreach (var record in _store.GetAll())
        {
            ct.ThrowIfCancellationRequested();
            await ConnectCoreAsync(record.RouteId, ct).ConfigureAwait(false);
        }
        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// 与「一键连接」成对。现场检修、换线、挪设备时要先让上位机松开所有串口
    /// 与 socket，逐台点断开在几十台的规模下不现实。
    /// </para>
    /// <para>
    /// 逐台串行而非并发：断开会真的去关物理连接，几十条同时关会在宿主侧
    /// 掀起一波并发注销。这里不赶时间，串行更稳，也让失败计数是准的。
    /// </para>
    /// <para>
    /// 单台失败不中断整批——现场常见一两台已经掉线，为它们停下会让其余
    /// 设备保持连接，与操作员的意图（全部松开）相反。
    /// </para>
    /// </remarks>
    public async Task<BatchDisconnectResult> DisconnectAllAsync(CancellationToken ct = default)
    {
        // 先取快照：断开过程中路由清单会随刷新而变，边遍历边变会漏掉设备
        List<string> connected = _session.Routes.Select(r => r.RouteId)
            .Union(_store.GetAll().Select(r => r.RouteId), StringComparer.OrdinalIgnoreCase).ToList();

        if (connected.Count == 0)
            return new BatchDisconnectResult(0, 0, string.Empty, null);

        int ok = 0;
        string firstFailedId = string.Empty;
        DeviceOperationResult? firstFailure = null;
        foreach (string routeId in connected)
        {
            DeviceOperationResult result = await DisconnectCoreAsync(routeId, ct).ConfigureAwait(false);
            if (result.Success) { ok++; continue; }

            if (firstFailure is null)
            {
                firstFailedId = routeId;
                firstFailure = result;
            }
        }

        _log.Info("Devices", "一键断开：" + ok + " / " + connected.Count + " 台已断开");
        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return new BatchDisconnectResult(connected.Count, ok, firstFailedId, firstFailure);
    }

    // ========================================================================
    // 保存 / 删除
    // ========================================================================

    /// <inheritdoc />
    public string ValidateForSave(WebDeviceRecord record, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(record);

        // 设备名称接替了原来「路由 ID 必填」的位置：ID 现在是自动分配的，
        // 名字才是这台设备在界面上唯一能被认出来的东西
        if (string.IsNullOrWhiteSpace(record.Name))
            return "请填写设备名称";

        // 正常路径下不会走到：新增时已自动分配，编辑时从配置回填。
        // 留着是为了万一将来有别的入口打开表单而忘了给 ID
        if (string.IsNullOrWhiteSpace(record.RouteId))
            return "路由 ID 缺失，请关闭表单重新添加";

        if (string.IsNullOrWhiteSpace(record.ProtocolId))
            return "请选择协议";

        bool serial = string.Equals(record.TransportKind, "Serial", StringComparison.OrdinalIgnoreCase);
        if (!serial && string.IsNullOrWhiteSpace(record.Address))
            return "TCP 路由必须填写 IP";

        // 存出端口 0 会在连接时报「invalid TCP endpoint」，
        // 那条信息看不出是端口的问题，必须在这里拦下
        if (!serial && record.Port <= 0)
            return "TCP 端口必须大于 0";

        if (serial && string.IsNullOrWhiteSpace(record.SerialPort))
            return "串口路由必须填写端口名（来自宿主机器）";

        // 新增时不能撞已有 ID：同一 ID 会直接覆盖掉另一台设备的配置
        string routeId = record.RouteId.Trim();
        IReadOnlyList<WebDeviceRecord> all = _store.GetAll();
        if (isNew && all.Any(d => string.Equals(d.RouteId, routeId, StringComparison.OrdinalIgnoreCase)))
            return "路由 ID " + routeId + " 已存在，请换一个";

        // 和另一台设备指向同一台物理设备：宿主会以 RouteConflict 拒绝，存下来也永远连不上。
        // 口径与引擎的唯一键一致（协议 + 介质 + 地址端口或串口名 + 站号）。引擎仍是最终裁决，
        // 这里只是让人在表单里就看到，而不是保存之后连接时才碰壁
        WebDeviceRecord? twin = all.FirstOrDefault(d =>
            !string.Equals(d.RouteId, routeId, StringComparison.OrdinalIgnoreCase)
            && SameEndpoint(d, record));
        if (twin is not null)
            return "和「" + twin.Name + "」的协议、地址、端口、站号完全相同，两台设备不能指向同一台 PLC";

        return string.Empty;
    }

    /// <summary>两份配置是不是指向同一台物理设备。</summary>
    /// <remarks>
    /// 比较一律不分大小写：COM 名与主机名本就不分，协议 ID 大小写不同也不该当成两台。
    /// </remarks>
    private static bool SameEndpoint(WebDeviceRecord a, WebDeviceRecord b)
    {
        if (!SameText(a.ProtocolId, b.ProtocolId) || !SameText(a.Station, b.Station))
            return false;

        bool serial = string.Equals(a.TransportKind, "Serial", StringComparison.OrdinalIgnoreCase);
        if (serial != string.Equals(b.TransportKind, "Serial", StringComparison.OrdinalIgnoreCase))
            return false;

        return serial
            ? SameText(a.SerialPort, b.SerialPort)
            : SameText(a.Address, b.Address) && a.Port == b.Port;
    }

    /// <summary>去空白、不分大小写地比较两段文本；null 与空串视为相同。</summary>
    private static bool SameText(string? x, string? y) =>
        string.Equals((x ?? string.Empty).Trim(), (y ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<DeviceSaveResult> SaveAsync(
        WebDeviceRecord record, bool isNew, bool thenConnect, CancellationToken ct = default)
    {
        string error = ValidateForSave(record, isNew);
        if (error.Length > 0)
            return DeviceSaveResult.Invalid(error);

        string routeId = record.RouteId;

        // 编辑一台已连接的设备：宿主拒绝重复 RouteId，改参数必须先注销再注册。
        // 不重连的话，界面显示的是新参数、实际跑的还是旧参数——这种分叉最难排查
        bool wasConnected = !isNew && _session.Routes.Any(
            r => string.Equals(r.RouteId, routeId, StringComparison.OrdinalIgnoreCase));

        _store.Upsert(record);

        // 参数改了，退避作废：一台已经退避到 60 秒的设备改好 IP，
        // 不该再干等将近一分钟才按新参数试。手动断开的保持不动——改参数不等于要连
        _reconciler.Ledger.ResetBackoff(routeId);
        _log.Info("Devices", (isNew ? "已保存配置 " : "已更新配置 ") + routeId);

        DeviceOperationResult? connect = null;
        if (wasConnected)
        {
            // 先断再连，让新参数生效。断开失败也继续尝试连接——多半是宿主已经没有这条路由了
            _log.Info("Devices", routeId + " 参数已改，重连使新参数生效");
            var removed = await _session.Client.RemoveRouteAsync(routeId, ct).ConfigureAwait(false);
            connect = removed.Success || removed.ErrorCode == "RouteNotFound"
                ? await ConnectCoreAsync(routeId, ct, resumeManually: thenConnect).ConfigureAwait(false)
                : DeviceOperationResult.Failed(removed.ErrorCode, removed.ErrorMessage);
        }
        else if (thenConnect && _session.Online)
        {
            connect = await ConnectCoreAsync(routeId, ct).ConfigureAwait(false);
        }

        await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return new DeviceSaveResult(true, string.Empty, connect);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 顺序不能颠倒。先删本地会让界面上设备消失、而宿主仍持有连接与该 RouteId，
    /// 此后既看不到它也无法重新注册——只能重启宿主。
    /// </remarks>
    public async Task<DeviceRemoveResult> RemoveAsync(
        string routeId, bool alsoVariables, CancellationToken ct = default)
    {
        // 宿主离线、或宿主本来就没有这条路由，都算注销成功——
        // 这里要的终态是"它不在宿主上"，不是"必须亲手注销一次"
        DeviceOperationResult unregister = await UnregisterForDeleteAsync(routeId, ct).ConfigureAwait(false);

        // 注销失败就不删本地配置，否则界面上设备消失而宿主仍持有连接，
        // 且该 RouteId 再也无法重新注册
        if (!unregister.Success)
            return new DeviceRemoveResult(unregister, 0);

        _store.Remove(routeId);

        // 变量在设备配置之后删：反过来的话，注销失败提前返回时
        // 变量已经没了，而设备还在——用户看到的是"删除失败"，
        // 却发现变量凭空少了一批
        int vars = alsoVariables ? _variables.RemoveByRoute(routeId) : 0;

        _log.Info("Devices", "删除设备 " + routeId + (vars > 0 ? "，连带删除 " + vars + " 条变量" : ""));
        if (_session.Online)
            await _session.RefreshRoutesAsync(ct).ConfigureAwait(false);
        return new DeviceRemoveResult(unregister, vars);
    }

    /// <summary>
    /// 为删除设备而注销路由。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="DisconnectCoreAsync"/> 的差别只在容错：
    /// 宿主离线、或本就没有这条路由（RouteNotFound）时视为成功。
    /// </remarks>
    private async Task<DeviceOperationResult> UnregisterForDeleteAsync(string routeId, CancellationToken ct)
    {
        // 先保持住，再注销、再删配置。
        // 注销与删配置之间若赶上一拍后台对账，它看见「有配置、宿主上没有」，
        // 会把这台刚注销的设备又注册回去——删掉的设备在宿主上复活，还占着串口。
        // 保持不在这里撤：配置删掉之后，对账下一拍的 Prune 会把它清掉
        bool wasHeld = _reconciler.Ledger.IsHeld(routeId);
        _reconciler.Ledger.Hold(routeId);

        // 宿主离线时无需注销：本来就没有活动路由，直接放行让调用方删本地配置
        if (!_session.Online)
            return DeviceOperationResult.Succeeded();

        RemoveRouteResultDto result =
            await _session.Client.RemoveRouteAsync(routeId, ct).ConfigureAwait(false);

        // 宿主本就没有这条路由，等价于"已经不在宿主上"，是想要的终态
        bool alreadyGone = string.Equals(
            result.ErrorCode, "RouteNotFound", StringComparison.OrdinalIgnoreCase);

        if (result.Success || alreadyGone)
            return DeviceOperationResult.Succeeded();

        // 没删成，设备还留着：恢复删之前的样子。原本就是手动断开的仍旧保持
        if (!wasHeld)
            _reconciler.Ledger.Unhold(routeId);

        _log.Warn("Devices",
            "注销 " + routeId + " 失败: [" + result.ErrorCode + "] " + result.ErrorMessage);
        return DeviceOperationResult.Failed(result.ErrorCode, result.ErrorMessage);
    }

    // ========================================================================
    // 宿主侧清单
    // ========================================================================

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProtocolDescriptorDto>> GetProtocolsAsync(
        CancellationToken ct = default) =>
        await _session.Client.QueryProtocolsAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SerialPortDto>> GetSerialPortsAsync(
        CancellationToken ct = default) =>
        await _session.Client.QuerySerialPortsAsync(ct).ConfigureAwait(false);
}
