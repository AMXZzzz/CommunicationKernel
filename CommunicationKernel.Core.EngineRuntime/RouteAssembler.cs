// -----------------------------------------------------------------------------
// 文件: RouteAssembler.cs
// 层级: Core.EngineRuntime
// 作用: 从工厂集合装配一条路由：选工厂 → 建连接 → 造驱动 → 组装 RouteEntry。
// -----------------------------------------------------------------------------

using System.Globalization;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRuntime.Models;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.EngineRouter.Abstractions;
using CommunicationKernel.Core.EngineRouter.Models;
using Microsoft.Extensions.Logging;

namespace CommunicationKernel.Core.EngineRuntime;

/// <summary>
/// 从工厂集合装配一条路由：选工厂 → 建连接 → 造驱动 → 组装 RouteEntry。
/// </summary>
/// <remarks>
/// 工厂<b>从哪来</b>是两种装配服务的唯一差异：
/// <see cref="PluginRouteAssemblyService"/> 扫描目录动态加载，
/// <see cref="StaticRouteAssemblyService"/> 由调用方编译期提供。
/// 装配过程本身完全相同，因此收敛到本类，避免两份实现随时间漂移。
/// </remarks>
internal sealed class RouteAssembler {

    private readonly IReadOnlyList<ITransportFactory> _transportFactories;
    private readonly IReadOnlyList<IProtocolDriverFactory> _protocolFactories;
    private readonly int _defaultSerialMinIoIntervalMs;
    private readonly ILogger _logger;
    private readonly SerialBusPool _serialBuses = new();

    /// <param name="transportFactories">可用的传输插件工厂，按 TransportKind 选取。</param>
    /// <param name="protocolFactories">可用的协议插件工厂，按 ProtocolId 选取。</param>
    /// <param name="defaultSerialMinIoIntervalMs">串口路由未指定时的默认帧间静默；负值钳到 0。</param>
    /// <param name="logger">日志记录器。</param>
    internal RouteAssembler(
        IReadOnlyList<ITransportFactory> transportFactories,
        IReadOnlyList<IProtocolDriverFactory> protocolFactories,
        int defaultSerialMinIoIntervalMs,
        ILogger logger) {

        _transportFactories           = transportFactories;
        _protocolFactories            = protocolFactories;
        // 负间隔无物理含义；串口默认静默窗口至少为 0
        _defaultSerialMinIoIntervalMs = Math.Max(0, defaultSerialMinIoIntervalMs);
        _logger                       = logger;
    }

    /// <summary>装配一条路由，失败时保证已建立的连接被释放。</summary>
    internal async Task<OperationResult<RouteAssemblyResult>> AssembleAsync(
        RegisterRouteCommand command, CancellationToken cancellationToken) {

        // 命令体缺失无法选工厂/建链
        ArgumentNullException.ThrowIfNull(command);

        // ProtocolId 是插件匹配键，空值无法定位协议工厂
        if (string.IsNullOrWhiteSpace(command.ProtocolId))
            return Fail("必须指定 protocol_id", KernelErrorCode.InvalidArgument);

        // ── 选协议工厂 ──
        IProtocolDriverFactory? protocolFactory = _protocolFactories.FirstOrDefault(f =>
            string.Equals(f.Metadata.ProtocolId, command.ProtocolId, StringComparison.OrdinalIgnoreCase));

        // 未装对应插件（或 ProtocolId 填成了展示名）：尽快失败，避免后续误连
        if (protocolFactory is null) {
            _logger.LogError("装配路由失败：找不到协议插件 '{ProtocolId}'。", command.ProtocolId);
            return Fail($"找不到协议插件：{command.ProtocolId}", KernelErrorCode.ProtocolNotFound);
        }

        // ── 解析传输介质 ──
        if (!Enum.TryParse(command.TransportKind, ignoreCase: true, out TransportKind transportKind))
            return Fail($"无效的传输介质：'{command.TransportKind}'（应为 Tcp 或 Serial）",
                KernelErrorCode.InvalidArgument);

        // 协议须声明支持该介质。缺少此校验时，把 Modbus TCP 配到串口上
        // 只会在建链后的首次读写才暴露，且错误信息与真实原因无关。
        if (protocolFactory.Metadata.SupportedTransports is { Count: > 0 } supported
            && !supported.Contains(transportKind)) {

            string list = string.Join(" / ", supported);
            return Fail(
                $"协议 {command.ProtocolId} 不支持 {transportKind} 介质，仅支持：{list}",
                KernelErrorCode.InvalidArgument);
        }

        // ── 选传输工厂 ──
        ITransportFactory? transportFactory = _transportFactories.FirstOrDefault(f =>
            f.Kind == transportKind
            && (string.IsNullOrWhiteSpace(command.TransportId)
                || string.Equals(f.TransportId, command.TransportId, StringComparison.OrdinalIgnoreCase)));

        // 介质插件未装（例如纯以太网部署却选了 Serial）或 TransportId 不匹配
        if (transportFactory is null) {
            _logger.LogError("装配路由失败：找不到传输插件 kind={Kind}, id={Id}。", transportKind, command.TransportId);
            return Fail(
                $"找不到传输插件：介质={transportKind}，transport_id={command.TransportId}",
                KernelErrorCode.TransportUnavailable);
        }

        // 组装路由唯一键；Station 空白视为无站号，避免 " " 与 null 被当成两条路由。
        //
        // 串口设备的身份是「哪个口 + 哪个站」：它的 Address / Port 分别是空串和 0，
        // 原样放进键里的话串口名就不在键里，COM3 与 COM4 上的同号从站会被判成同一台，
        // 第二台永远注册不上。Windows 的 COM 名不分大小写，统一转大写
        bool serial = transportKind == TransportKind.Serial;
        var routeKey = new RouteKey(
            command.ProtocolId.Trim(),
            transportKind,
            serial
                ? SerialBusPool.PortKey(command.SerialPort)
                : (command.Address?.Trim() ?? string.Empty),
            serial ? 0 : command.Port,
            string.IsNullOrWhiteSpace(command.Station) ? null : command.Station.Trim());

        // 把注册命令投影为传输层端点（TCP 地址端口或串口名/波特率）
        TransportEndpoint endpoint = BuildEndpoint(transportKind, command);

        IProtocolDriver protocolDriver = protocolFactory.CreateDriver(
            new ProtocolDriverContext { Station = command.Station ?? string.Empty });

        ITransportClient transportClient;
        SerialBusPool.Bus? bus = null;
        if (serial) {
            var lease = await _serialBuses.AcquireAsync(transportFactory, endpoint, cancellationToken).ConfigureAwait(false);
            if (!lease.Success) return Fail(lease.ErrorMessage, lease.ErrorCode);
            bus = lease.Value;
            transportClient = bus.Client;
        } else {
            var connected = await OpenAsync(transportFactory, endpoint, cancellationToken).ConfigureAwait(false);
            if (!connected.Success) return Fail(connected.ErrorMessage, connected.ErrorCode);
            transportClient = connected.Value;
        }

        // 调用方指定了间隔则用指定值；否则串口走默认静默窗口，TCP 不节流
        int minIoInterval = command.MinIoIntervalMs > 0
            ? command.MinIoIntervalMs
            : (transportKind == TransportKind.Serial ? _defaultSerialMinIoIntervalMs : 0);

        // 把连接、驱动、节流参数打成 RouteEntry，后续读写经其独占门控串行化
        var routeEntry = new RouteEntry {
            Key             = routeKey,
            TransportClient = transportClient,
            ProtocolDriver  = protocolDriver,
            MinIoIntervalMs = minIoInterval,
            IoGate = bus?.Gate ?? new RouteIoGate(),
            ReleaseConnection = bus is null ? null : () => _serialBuses.ReleaseAsync(endpoint.SerialPort!, bus)
        };

        // 落表失败时由 EngineRuntime 调用：断开并释放刚建立的物理连接
        async Task RollbackAsync(CancellationToken ct) {
            await routeEntry.DisposeAsync().ConfigureAwait(false);
            _logger.LogWarning("装配路由：已回滚 {RouteKey} 的连接。", routeKey);
        }

        return OperationResult<RouteAssemblyResult>.Ok(new RouteAssemblyResult {
            RouteKey        = routeKey,
            Endpoint        = endpoint,
            TransportId     = transportFactory.TransportId,
            IsSerialRoute   = transportKind == TransportKind.Serial,
            MinIoIntervalMs = minIoInterval,
            RouteEntry      = routeEntry,
            RollbackAsync   = RollbackAsync
        });
    }

    internal static async Task<OperationResult<ITransportClient>> OpenAsync(
        ITransportFactory factory, TransportEndpoint endpoint, CancellationToken ct) {
        var client = factory.CreateClient();
        bool opened = false;
        try {
            var result = await client.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            opened = result.Success;
            return opened ? OperationResult<ITransportClient>.Ok(client)
                : OperationResult<ITransportClient>.Fail(result.ErrorMessage, result.ErrorCode);
        } finally {
            if (!opened) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>由注册命令构建传输端点。</summary>
    private static TransportEndpoint BuildEndpoint(TransportKind transportKind, RegisterRouteCommand command) {
        var endpoint = new TransportEndpoint {
            Kind       = transportKind,
            Address    = command.Address?.Trim() ?? string.Empty,
            Port       = command.Port,
            SerialPort = string.IsNullOrWhiteSpace(command.SerialPort) ? null : command.SerialPort.Trim(),
            BaudRate   = command.BaudRate > 0 ? command.BaudRate : null
        };

        // 串口线路参数经 Properties 透传给传输插件。
        // 引擎不解释其含义，只做搬运——具体取值由串口插件校验。
        // 缺省留空即为插件的默认 8N1。
        if (!string.IsNullOrWhiteSpace(command.Parity))
            endpoint.Properties["Parity"] = command.Parity.Trim();
        if (command.DataBits > 0)
            endpoint.Properties["DataBits"] = command.DataBits.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(command.StopBits))
            endpoint.Properties["StopBits"] = command.StopBits.Trim();

        return endpoint;
    }

    /// <summary>构造装配失败结果的简写，纯粹为了让上面的失败分支保持单行可读。</summary>
    private static OperationResult<RouteAssemblyResult> Fail(string message, KernelErrorCode code)
        => OperationResult<RouteAssemblyResult>.Fail(message, code);
}
