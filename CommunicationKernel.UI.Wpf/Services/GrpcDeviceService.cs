#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/GrpcDeviceService.cs
// 层级: UI 层 — WPF 服务实现
// 作用: IDeviceService 的 gRPC 实现，封装路由注册/查询/状态流，并作为 IRouteReconciler 恢复丢失路由。
//
// 本文件<b>不引用 System.Windows</b>，也不持有任何界面集合。
//   此前它持有 ObservableCollection<DeviceInfo>，并在 9 处用
//   Application.Current.Dispatcher.InvokeAsync 切回 UI 线程改集合与改属性。
//   现在改为：只产出数据、发事件，切线程由订阅方（ViewModels/DeviceListModel）负责。
//
//   除了分层洁癖，这样做还修掉一个真实故障：Application.Current 在应用退出途中
//   会变成 null，那几处 InvokeAsync 会被整段跳过且不留任何日志——
//   表现是关闭过程中最后一批状态更新静默丢失。
//
// 连接 / 断开 / 自动连接，与 Web 端（WebDeviceService + EngineSession）同一套规则:
//   · 连接 = 按本地配置向宿主注册路由，并挂上状态流；
//   · 断开 = 从宿主<b>注销</b>路由（真的松开串口与 socket），本地配置保留；
//   · 自动连接 = 每 5 秒对账一次，把「本地有配置、宿主上没有」的设备注册回去，
//     连不上的按 10 → 20 → 40 → 60 秒退避——配好之后打开就能用，不必逐台点「连接」；
//   · 人点过「断开」的设备，本次运行期间后台不再去连，直到有人点「连接」。
//   退避与「手动断开」的记账是两端共用的 RouteAutoConnectTracker（Hosting.Sdk）。
//
//   此前桌面版的「断开」只是停掉状态流、路由原样留在宿主上；也没有后台自动连接，
//   开机时没上电的 PLC 上电之后，得有人去设备页点「连接」才会接上。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.Core.Enums;
using CommunicationKernel.UI.Wpf.Core.Interfaces;
using CommunicationKernel.UI.Wpf.Core.Logging;
using CommunicationKernel.UI.Wpf.Core.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>
    /// <see cref="IDeviceService"/> 的 gRPC 实现。
    /// 通过 <see cref="HostingClient"/> 与 Hosting.App 通信，
    /// 将路由信息映射为本地 <see cref="DeviceInfo"/> 对象。
    /// </summary>
    public sealed class GrpcDeviceService : IDeviceService, IRouteReconciler, IDisposable
    {
        // ============================================================================
        // 私有字段
        // ============================================================================

        /// <summary>gRPC 客户端，用于调用 RegisterRoute / QueryRoutes / WatchRouteStatus。</summary>
        private readonly HostingClient _client;

        /// <summary>应用日志记录器，可为 null（此时不记录日志）。</summary>
        private readonly IAppLogger _log;

        /// <summary>
        /// 每个路由的状态监听取消令牌源，Key = RouteId。
        /// 调用 Disconnect 时通过此字典找到对应的 CTS 并取消。
        /// </summary>
        private readonly Dictionary<string, CancellationTokenSource> _watchTasks
            = new Dictionary<string, CancellationTokenSource>();

        /// <summary>用于保护 _watchTasks 与 _manualConnecting 的同步锁。</summary>
        private readonly object _watchLock = new object();

        /// <summary>
        /// 人点了「连接」、注册还在路上的设备。后台对账见到它们就让过去，
        /// 不对同一台同时发两次注册（后到的那次只会得到 RouteBusy）。
        /// </summary>
        private readonly HashSet<string> _manualConnecting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 是否已释放。
        /// </summary>
        /// <remarks>
        /// 容器会在关闭时调一次 Dispose，若将来 OnExit 里再显式调一次就是第二次，
        /// 因此这里必须幂等——重复释放同一个 CTS 会抛 ObjectDisposedException。
        /// </remarks>
        private bool _disposed;

        /// <summary>
        /// 设备配置的本地持久化存储，Key = RouteId。
        /// </summary>
        /// <remarks>
        /// 它同时承担两个职责：
        /// <list type="number">
        ///   <item>
        ///     留存 gRPC 路由模型里没有的展示元数据（Name / Model）。
        ///     不留存的话，注册成功后 Load() 回填时名称会被 RouteId 覆盖。
        ///   </item>
        ///   <item>
        ///     作为重新注册的依据。宿主重启后其内存路由全部消失，
        ///     只有这份配置能把设备重新推回去。
        ///   </item>
        /// </list>
        /// </remarks>
        private readonly DeviceConfigStore _config;

        /// <summary>
        /// 重注册闸门：只负责把同一路由上的<b>并发</b>请求合并成一次。
        /// </summary>
        /// <remarks>
        /// 最小间隔设为零：重试节奏统一归 <see cref="_autoConnect"/> 管（10 → 60 秒退避）。
        /// 此前这里另有一个 5 秒间隔，与自动连接的退避是两套节奏，谁先到谁算。
        /// </remarks>
        private readonly RouteReconcileGate _reconcileGate
            = new RouteReconcileGate(TimeSpan.Zero);

        /// <summary>
        /// 自动连接节拍（秒）。与 Web 端健康节拍一致，两边设备上电后接上的快慢相同。
        /// </summary>
        private const int AutoConnectIntervalSeconds = 5;

        /// <summary>
        /// RouteBusy：宿主上已经有这个 RouteId 了（或正有另一请求在注册它）。各处按成功处理。
        /// </summary>
        /// <remarks>
        /// 端点被<b>另一台</b>设备占着是 RouteConflict，不在此列——它照常走失败分支、照常退避。
        /// 两者曾共用 RouteBusy，那时撞了端点的设备会被当成「已连接」：
        /// 界面报成功、设备其实不在宿主上，后台每一拍还去真机上建一次链再回滚。
        /// </remarks>
        private const string RouteBusyCode = "RouteBusy";

        /// <summary>RouteConflict：端点被另一台设备占着。配置问题，只在给人看的原因里单独翻译。</summary>
        private const string RouteConflictCode = "RouteConflict";

        /// <summary>
        /// 自动连接的记账：哪些设备被人手动断开了、连不上的退避到什么时候。
        /// </summary>
        /// <remarks>与 Web 端 EngineSession 用的是同一个类，规则不会两边各走各的。</remarks>
        private readonly RouteAutoConnectTracker _autoConnect = new RouteAutoConnectTracker();

        /// <summary>自动连接循环的取消源；<see cref="Dispose"/> 时触发。</summary>
        private readonly CancellationTokenSource _loopCts = new CancellationTokenSource();

        /// <summary>自动连接循环是否已启动，0 = 否，1 = 是。防止起第二个循环。</summary>
        private int _loopStarted;

        /// <summary>
        /// 对账闸门，0 = 空闲，1 = 进行中。
        /// </summary>
        /// <remarks>
        /// 一拍对账里可能有几台设备在等 TCP 超时，耗时会超过节拍间隔；
        /// 不拦的话下一拍会对同一批设备再发一轮注册，宿主侧全是 RouteBusy。
        /// </remarks>
        private int _reconciling;

        /// <summary>自动连接循环上一次记下的异常消息；同样的异常不重复记，免得每 5 秒刷一条。</summary>
        private string _lastLoopError;

        // ============================================================================
        // 事件
        // ============================================================================

        /// <inheritdoc />
        public event Action<string> OperationFailed;

        /// <inheritdoc />
        public event Action<IReadOnlyList<DeviceListItem>> DevicesChanged;

        /// <inheritdoc />
        public event Action<DeviceListItem> DeviceUpserted;

        /// <inheritdoc />
        public event Action<string> DeviceRemoved;

        /// <inheritdoc />
        public event Action<DeviceStatusUpdate> DeviceStatusChanged;

        // ============================================================================
        // 构造函数
        // ============================================================================

        /// <summary>
        /// 初始化 GrpcDeviceService。
        /// </summary>
        /// <param name="client">已初始化的 gRPC 客户端。</param>
        /// <param name="config">设备配置存储（必须非 null）。</param>
        /// <param name="log">可选日志记录器，为 null 时不记录日志。</param>
        /// <remarks>
        /// <paramref name="config"/> 由 DI 注入而不是在这里 <c>new</c>：
        /// 变量轮询与写入也要按 RouteId 查设备的字节序，各自再造一个实例
        /// 会得到两份内存镜像抢同一个 devices.json——一侧的保存会被另一侧覆盖，
        /// 且不报任何错。
        /// </remarks>
        public GrpcDeviceService(HostingClient client, DeviceConfigStore config, IAppLogger log = null)
        {
            // gRPC 客户端与配置存储必填；日志可空
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _log    = log;
        }

        /// <inheritdoc />
        /// <remarks>
        /// 未与宿主对账过，因此一律按「宿主侧没有」给出：订阅方据此把设备显示为离线。
        /// 订阅方应当先取本快照做初始填充，再订阅事件——
        /// 宿主没起来时 <see cref="Load"/> 会失败，若等它返回才填列表，
        /// 界面就是空的，操作员看不出「设备还在、只是宿主连不上」。
        /// </remarks>
        public IReadOnlyList<DeviceListItem> Snapshot()
            => _config.GetAll()
                .Select(record => new DeviceListItem {
                    Device = ToDeviceInfo(record), PresentOnHost = false,
                })
                .ToList();

        /// <summary>把持久化记录还原成界面用的设备对象（状态一律从离线起步）。</summary>
        private DeviceInfo ToDeviceInfo(DeviceConfigStore.DeviceRecord record)
        {
            return new DeviceInfo
            {
                Id                = record.Id,
                Name              = string.IsNullOrWhiteSpace(record.Name) ? record.Id : record.Name,
                Model             = record.Model ?? string.Empty,

                Protocol          = record.Protocol ?? string.Empty,
                Ip                = record.Ip ?? string.Empty,
                Port              = record.Port,
                Station           = record.Station ?? string.Empty,
                StationNo         = record.StationNo,
                SerialPort        = record.SerialPort ?? string.Empty,
                BaudRate          = record.BaudRate,
                TransportKind     = record.TransportKind ?? string.Empty,
                ExtraSettingsJson = record.ExtraSettingsJson ?? string.Empty,

                // 漏掉这一行的后果是隐性的：卡片建出来时是 0，操作员改个名字触发
                // Update，就把现场调好的帧间静默悄悄写回 0 了，且不报任何错
                MinIoIntervalMs   = record.MinIoIntervalMs,
                ByteOrder         = record.ByteOrder,

                // 运行期状态不持久化：显示一个从未验证过的连接状态比不显示更糟
                StatusType        = DeviceStatusType.Offline,
                IsConnected       = false,

                // 手动断开也是运行期状态，但列表刷新时不能把它冲掉，
                // 否则卡片上「已断开 · 不自动重连」一刷新就变回「未连接」
                IsHeld            = _autoConnect.IsHeld(record.Id),
            };
        }

        // ============================================================================
        // IDeviceService 实现
        // ============================================================================

        /// <summary>
        /// 从 gRPC 后端拉取路由列表，与本地配置合并后经 <see cref="DevicesChanged"/> 发布。
        /// </summary>
        /// <remarks>
        /// 立即返回，实际工作在后台线程；事件也在该后台线程触发。
        /// 宿主不可达时只记日志、不发事件——保留界面上的现有列表，
        /// 清空它会让操作员以为设备丢了。
        /// </remarks>
        public void Load()
        {
            // 后台拉取，避免 QueryRoutes 阻塞设备页
            Task.Run(async () =>
            {
                try
                {
                    // 向 Hosting.App 查询当前内存中的全部路由
                    IReadOnlyList<RouteDto> routes = await _client
                        .QueryRoutesAsync()
                        .ConfigureAwait(false);

                    // 合并成纯数据快照后发事件；落到界面集合是订阅方的事
                    DevicesChanged?.Invoke(BuildSnapshot(routes));
                }
                catch (Exception ex)
                {
                    // 宿主不可达时保留本地列表，只记日志
                    _log?.Error("Device", "加载设备列表失败", ex);
                }
            });
        }

        /// <summary>
        /// 把「宿主侧路由」与「本地配置」合并成当前应有的设备集合。
        /// </summary>
        /// <remarks>
        /// <para>
        /// 结果 = 宿主侧路由 ∪ 本地配置。两个来源都要保留，理由不同：
        /// </para>
        /// <list type="bullet">
        ///   <item>
        ///     只在宿主侧的路由：别的上位机注册的，或本机配置被手工删过。
        ///     显示出来才能让操作员看到"这条链路确实存在"。
        ///   </item>
        ///   <item>
        ///     只在本地配置的设备：宿主重启丢了内存路由。此前的实现直接删掉，
        ///     导致宿主一重启界面上的设备全部消失、只能手工重录。
        ///     现在保留并标 PresentOnHost=false，由后台自动连接（<see cref="ReconcileAllAsync"/>）补注册。
        ///   </item>
        /// </list>
        /// <para>
        /// 两边都没有的条目自然不在结果里，订阅方据此移除——
        /// 那是上一轮从宿主同步来的临时条目，宿主删了就该消失。
        /// </para>
        /// </remarks>
        private List<DeviceListItem> BuildSnapshot(IReadOnlyList<RouteDto> routes)
        {
            var result = new List<DeviceListItem>();
            var seen   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. 宿主侧路由：元数据以宿主为准，名称等本地专有字段从配置补
            foreach (RouteDto r in routes)
            {
                DeviceConfigStore.DeviceRecord meta = _config.Get(r.RouteId);

                result.Add(new DeviceListItem {
                    PresentOnHost = true,
                    Device = new DeviceInfo {
                        Id            = r.RouteId,
                        Name          = meta != null && !string.IsNullOrWhiteSpace(meta.Name)
                            ? meta.Name
                            : r.RouteId,
                        Model         = meta != null ? (meta.Model ?? string.Empty) : string.Empty,
                        Protocol      = r.ProtocolId,
                        Ip            = r.Address,
                        Port          = r.Port,
                        Station       = r.Station,
                        SerialPort    = r.SerialPort,
                        BaudRate      = r.BaudRate,
                        TransportKind = r.TransportKind,

                        // 从本地记录取，不从 RouteDto 取：gRPC 的路由模型里没有这一项。
                        // 漏了会把现场调好的帧间静默在下次 Update 时悄悄写回 0
                        MinIoIntervalMs = meta != null ? meta.MinIoIntervalMs : 0,

                        // 同上：字节序也只在本地记录里，RouteDto 不带它
                        ByteOrder     = meta != null ? meta.ByteOrder : "ABCD",

                        // 状态一律从离线起步；真实状态只由 WatchRouteStatus 流推送。
                        // 订阅方对已存在的条目会保留其当前状态，不会被这里覆盖
                        StatusType    = DeviceStatusType.Offline,
                        IsConnected   = false,
                        IsHeld        = _autoConnect.IsHeld(r.RouteId),
                    },
                });
                seen.Add(r.RouteId);
            }

            // 2. 仅存在于本地配置的设备：宿主重启丢了路由，保留并标为不在宿主侧
            foreach (DeviceConfigStore.DeviceRecord record in _config.GetAll())
            {
                if (record.Id == null || seen.Contains(record.Id)) continue;

                result.Add(new DeviceListItem {
                    Device = ToDeviceInfo(record), PresentOnHost = false,
                });
            }

            return result;
        }

        /// <summary>
        /// 向 gRPC 后端注册新路由，完成后刷新本地设备列表。
        /// </summary>
        /// <param name="info">包含连接参数的新设备信息。</param>
        public void Add(DeviceInfo info)
        {
            // 空对象无法注册路由
            if (info == null) return;

            // 未指定 Id 时生成 Guid，作为 RegisterRoute 的 RouteId
            string routeId = string.IsNullOrWhiteSpace(info.Id)
                ? Guid.NewGuid().ToString("N")
                : info.Id;

            // 先留存本地元数据，Load() 回填时据此还原名称，避免被 RouteId 覆盖
            SaveMeta(routeId, info);

            // 后台注册，成功后 Load() 刷新卡片
            Task.Run(() => RegisterAsync(routeId, info, "添加设备"));
        }

        /// <summary>
        /// 以新参数重新注册已有路由（Hosting.App 支持幂等 RegisterRoute），
        /// 完成后刷新本地设备列表。
        /// </summary>
        /// <param name="info">已修改参数的设备信息，Id 须与现有设备匹配。</param>
        public void Update(DeviceInfo info)
        {
            // 更新必须带已有 RouteId
            if (info == null || string.IsNullOrWhiteSpace(info.Id)) return;

            // 先更新本地配置，即使后续 RPC 失败名称也不会丢
            SaveMeta(info.Id, info);

            // 参数改了，之前的退避作废：一台已经退避到 60 秒的设备改好了 IP，
            // 不该再干等将近一分钟才按新参数试。手动断开的保持不动——改参数不等于要连
            _autoConnect.ResetBackoff(info.Id);

            // Hosting.App 的 RegisterRoute 拒绝重复 RouteId，因此改参数必须先注销再注册。
            Task.Run(async () =>
            {
                (bool removed, string rmCode, string rmMsg) =
                    await _client.RemoveRouteAsync(info.Id).ConfigureAwait(false);

                // 宿主上本来就没有这条路由：这台设备当前没连着（添加时没连上、
                // 被断开过、或宿主重启后还没对账）。配置上面已经存好了，这就够了——
                // 与 Web 端「编辑只存配置」一致，不替人去连，也不报错。
                // 此前这里一律按「注销失败」处理，改个名字保存就弹一句
                // 「无法注销原有连接（route not found）」，而配置其实早已存下。
                if (!removed && IsRouteAbsent(rmCode))
                {
                    ShowOfflinePlaceholder(info.Id);
                    return;
                }

                if (!removed)
                {
                    // 注销失败则不再尝试注册，否则必然撞上 "route_id already registered"
                    _log?.Warn("Device",
                        string.Format("更新设备前注销旧路由失败 route={0} code={1}: {2}",
                            info.Id, rmCode, rmMsg));
                    RaiseFailure(string.Format("更新设备失败：无法注销原有连接（{0}）", rmMsg));
                    return;
                }

                await RegisterAsync(info.Id, info, "更新设备").ConfigureAwait(false);
            });
        }

        /// <summary>
        /// 执行一次 RegisterRoute 并处理结果。
        /// 成功则刷新列表；失败则记录日志并通过 <see cref="OperationFailed"/> 上报，
        /// 避免注册失败后设备"悄无声息地不出现"。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="info">设备参数。</param>
        /// <param name="actionLabel">用于错误提示的操作名称，如"添加设备"。</param>
        private async Task RegisterAsync(string routeId, DeviceInfo info, string actionLabel)
        {
            // 传输介质：空值一律按 Tcp 处理。
            // 注意必须用 IsNullOrWhiteSpace 判断——DeviceInfo 的字符串字段默认是
            // string.Empty 而非 null，用 ?? 兜底会失效（历史缺陷即源于此）。
            string transportKind = string.IsNullOrWhiteSpace(info.TransportKind)
                ? "Tcp"
                : info.TransportKind.Trim();

            // 站号：Station 为空时回落到 StationNo，两者都为空则传空串
            string station = !string.IsNullOrWhiteSpace(info.Station)
                ? info.Station.Trim()
                : (info.StationNo > 0 ? info.StationNo.ToString() : string.Empty);

            // 向 Hosting.App 注册路由（协议、介质、地址、站号、串口参数）
            //
            // minIoIntervalMs 必须显式传：省略会落到 SDK 签名上的默认值 100，
            // 而引擎只要收到正数就原样采用，TCP 路由也会被塞进 100ms 帧间静默，
            // 把链路限死在 10 次 I/O／秒。传 0 才是"按介质取引擎默认"。
            (bool success, string code, string msg, string _) =
                await _client.RegisterRouteAsync(
                    routeId,
                    info.Protocol ?? string.Empty,
                    transportKind,
                    info.Ip ?? string.Empty,
                    info.Port,
                    station,
                    info.SerialPort ?? string.Empty,
                    info.BaudRate,
                    info.MinIoIntervalMs
                ).ConfigureAwait(false);

            // RouteBusy = 宿主上已经有这条路由了。有了后台自动连接，这是正常竞态：
            // 配置先落盘、再发注册，两步之间对账那一拍看见它，先一步注册上了。
            // 必须按成功处理——RouteBusy 被归在「配置错误」里，走下面的失败分支
            // 会把刚存下的配置当场删掉，设备凭空消失。
            if (!success && string.Equals(code, RouteBusyCode, StringComparison.OrdinalIgnoreCase))
                success = true;

            if (!success)
            {
                // 注册会真的去建连接。PLC 没上电、Modbus RTU 的 TCP 转串口网关
                // 还没接、设备临时拔线——这些情况下连接必然失败，
                // 但操作员填的配置完全正确。
                //
                // 配置在 Add/Update 里已先行落盘，这里只需把设备补进当前列表并置为离线；
                // 否则界面上「什么都没发生」，要重启上位机才看得到那台设备，
                // 操作员只会以为自己没保存成功，于是反复重录。
                if (RegisterFailure.ShouldKeepConfiguration(code))
                {
                    _log?.Warn("Device", string.Format(
                        "{0}：{1} 暂时连不上，配置已保留 [{2}] {3}",
                        actionLabel, routeId, code, msg));

                    // 新增设备连不上时<b>不弹框</b>，与 Web 端「保存只写配置」一致：
                    // 在办公室里先把现场的设备配好是常态，那时 PLC 本来就不在线。
                    // 弹一个「目标计算机积极拒绝」，人第一反应是「添加失败了」，
                    // 而配置其实已经存下，卡片上写着「未连接 · 点下方「连接」」。
                    // 改参数（更新设备）照旧弹：那是在改一台原本连着的设备，改完连不上值得说一声
                    if (actionLabel != "添加设备")
                        RaiseFailure(string.Format(
                            "{0}：目标暂时连不上（{1}）。配置已保存，设备以离线显示；可达后在卡片上点「连接」。",
                            actionLabel, string.IsNullOrWhiteSpace(msg) ? code : msg));

                    // 记一次失败：后台自动连接从 10 秒后接着试，而不是紧跟着再撞一次
                    _autoConnect.NoteFailure(routeId);

                    ShowOfflinePlaceholder(routeId);
                    return;
                }

                // 配置本身有问题（协议不存在、介质不支持、参数非法、和另一台设备撞了端点）
                _log?.Error("Device",
                    string.Format("{0}失败 route={1} protocol={2} code={3}: {4}",
                        actionLabel, routeId, info.Protocol, code, msg));
                RaiseFailure(string.Format("{0}失败：{1}", actionLabel, DescribeRegisterFailure(code, msg)));

                // 新增：保存下来只会得到一个永远起不来的条目，连带清掉本地配置，等于这次添加没发生。
                //
                // 更新<b>不删</b>：那是一台原本就在的设备，改错了一个参数就让它整条消失，
                // 连同名下变量的归属一起成了孤儿——人要的是「改回来」，不是「重新录一遍」。
                // 新参数留着、设备以离线显示，人看了报错去改即可。
                // 后台自动连接照常按退避去试，失败日志按 1、10、20… 次限流
                if (actionLabel == "添加设备")
                {
                    _config.Delete(routeId);
                    return;
                }

                _autoConnect.NoteFailure(routeId);
                ShowOfflinePlaceholder(routeId);
                return;
            }

            // 成功后刷新列表，合并服务端路由与本地元数据
            _log?.Info("Device", string.Format("{0}成功: {1}", actionLabel, info.Name ?? routeId));
            _autoConnect.NoteSuccess(routeId);
            Load();

            // 注册成功就是连上了：挂上状态流，卡片当场亮起来。
            // 此前这里不挂，新加的设备明明已经连着，卡片却一直写「未连接」，
            // 要人再点一次「连接」才变绿——那一下点击什么也没做，只是补挂了状态流。
            // 改参数（更新设备）时路由被注销又重建，旧的状态流也要换新
            if (!_autoConnect.IsHeld(routeId))
                StartWatch(routeId);
        }

        /// <summary>
        /// 把一台「配置已保存、但宿主侧尚未注册成功」的设备补进列表并置为离线。
        /// </summary>
        /// <remarks>
        /// 目标不可达时走这条路径。设备必须当场出现在界面上——
        /// 界面上什么都不发生的话，操作员只会以为没保存成功，于是反复重录同一台设备。
        /// 幂等：已在列表里就只更新状态，不重复添加。
        /// </remarks>
        private void ShowOfflinePlaceholder(string routeId)
        {
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null) return;

            // PresentOnHost=false：宿主侧注册没成功，订阅方据此把它显示为离线。
            // 幂等由订阅方保证——它按 Id 决定是新增还是就地更新
            DeviceUpserted?.Invoke(new DeviceListItem {
                Device = ToDeviceInfo(record), PresentOnHost = false,
            });
        }

        /// <summary>发布一条面向操作员的失败描述。</summary>
        /// <remarks>
        /// 在当前（后台）线程直接触发，不做线程切换——切回 UI 线程是订阅方的责任。
        /// 此前这里用 Application.Current.Dispatcher 转发，且在 Application.Current
        /// 为 null（应用退出途中）时直接 return，导致最后一批错误提示被静默吞掉。
        /// </remarks>
        private void RaiseFailure(string message) => OperationFailed?.Invoke(message);

        /// <summary>发布一台设备的连接状态变化。</summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="connected">是否已连接。</param>
        /// <param name="status">卡片状态。</param>
        /// <param name="held">是否被人手动断开；null = 不变（状态流推来的更新都不带它）。</param>
        private void RaiseStatus(string routeId, bool connected, DeviceStatusType status, bool? held = null)
            => DeviceStatusChanged?.Invoke(new DeviceStatusUpdate {
                RouteId = routeId, IsConnected = connected, Status = status, Held = held,
            });

        /// <summary>
        /// 把设备配置写入本地持久化存储。
        /// </summary>
        /// <remarks>
        /// 存两类东西：gRPC 路由模型没有的展示元数据（名称、型号），
        /// 以及重新注册这条路由所需的全部连接参数。后者是宿主重启后
        /// 能自动恢复的前提——宿主侧路由是纯内存的。
        /// </remarks>
        private void SaveMeta(string routeId, DeviceInfo info)
        {
            // 写入 devices.json，供 Load 还原名称以及 EnsureRouteAsync 重注册
            _config.Save(routeId, info);
        }

        // ============================================================================
        // IRouteReconciler 实现
        // ============================================================================

        /// <inheritdoc />
        public Task<bool> EnsureRouteAsync(string routeId, CancellationToken ct)
            => EnsureCoreAsync(routeId, respectBackoff: true, ct);

        /// <inheritdoc />
        public Task<bool> ConnectNowAsync(string routeId, CancellationToken ct)
            => EnsureCoreAsync(routeId, respectBackoff: false, ct);

        /// <summary>两个对账入口的共同实现，只差「守不守退避」。</summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="respectBackoff">后台路径为 true；人按下去的动作为 false。</param>
        /// <param name="ct">取消令牌。</param>
        private Task<bool> EnsureCoreAsync(string routeId, bool respectBackoff, CancellationToken ct)
        {
            // 空 ID 无法对账
            if (string.IsNullOrWhiteSpace(routeId))
                return Task.FromResult(false);

            // 分支1：本地没有这台设备的配置——可能是操作员刚删掉的，不要复活它
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null)
                return Task.FromResult(false);

            // 分支2：人在设备页点过「断开」。变量轮询、MES 下发都不许替人连回去——
            // 断开往往是为了检修时让上位机松开串口，后台偷偷抢回去比不能断开更糟
            if (_autoConnect.IsHeld(routeId))
                return Task.FromResult(false);

            // 分支3：后台路径守退避，与自动连接循环同一本账。
            // 此前这条路另有一个 5 秒闸门：一台拔了线的设备，自动连接已经退避到 60 秒，
            // 变量轮询这边照样每 5 秒撞一次、每次都记一条警告——同一条路由两套重试节奏
            if (respectBackoff && !_autoConnect.IsDue(routeId))
                return Task.FromResult(false);

            // 并发合并由闸门负责：一台设备上挂几十个变量时，
            // 宿主重启会让它们同时收到 RouteNotFound，逐个发起会打爆宿主。
            return _reconcileGate.RunAsync(routeId, () => ReconcileCoreAsync(routeId, record, ct));
        }

        /// <inheritdoc />
        public bool IsManuallyDisconnected(string routeId) => _autoConnect.IsHeld(routeId);

        /// <summary>实际执行一次重新注册。</summary>
        private async Task<bool> ReconcileCoreAsync(
            string routeId, DeviceConfigStore.DeviceRecord record, CancellationToken ct)
        {
            try
            {
                // 用本地留存的连接参数重新 RegisterRoute。
                //
                // ct 必须传到底：注册会真的去建连接，串口打不开或 TCP 握手超时
                // 时这一步能耗掉数秒。不传的话，应用退出或对账被取消时这里
                // 仍在阻塞，关停要多等一条路由的建连超时——几十台设备就是几十倍。
                (bool success, string code, string msg) = await RegisterRecordAsync(record, ct).ConfigureAwait(false);

                // RouteBusy：后台自动连接赶在前面把它注册上了。路由已经在，就是想要的结果
                if (!success && string.Equals(code, RouteBusyCode, StringComparison.OrdinalIgnoreCase))
                {
                    _autoConnect.NoteSuccess(routeId);
                    if (!IsWatching(routeId)) StartWatch(routeId);
                    return true;
                }

                if (!success)
                {
                    // 重注册失败（宿主未起或 PLC 不可达）：记进同一本退避账，日志按同样的节奏限流
                    NoteReconnectFailure(routeId, "[" + code + "] " + msg);
                    return false;
                }

                // 注册途中人点了「断开」：那一下注销扑了空，替人撤掉
                if (await WithdrawIfHeldAsync(routeId).ConfigureAwait(false))
                    return false;

                int tries = _autoConnect.NoteSuccess(routeId);
                _log?.Info("Device", string.Format("已重新注册 {0}{1}", NameOf(routeId),
                    tries > 0 ? "（第 " + (tries + 1) + " 次尝试）" : string.Empty));

                // 宿主上的路由是新建的：状态流跟着换新，卡片马上跟上，不必等自动连接那一拍。
                // 刻意不在这里改 StatusType：重新注册只证明「路由存在」，
                // 不证明「与 PLC 通讯正常」，状态一律由状态流依据实际链路事件驱动。
                StartWatch(routeId);
                return true;
            }
            catch (OperationCanceledException)
            {
                // 轮询任务已取消，不再重试
                return false;
            }
            catch (Exception ex)
            {
                // 宿主整个连不上时会走到这里；同样记账、限流
                NoteReconnectFailure(routeId, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 记一次重连失败并按统一的节奏写日志：第一次与之后每 10 次各一条。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="reason">失败原因。</param>
        /// <remarks>
        /// 自动连接循环、变量轮询触发的重注册、MES 下发前的自动连接都走这里——
        /// 此前后两条路每失败一次就记一条警告，三台关机的设备一夜能刷出几千条。
        /// </remarks>
        private void NoteReconnectFailure(string routeId, string reason)
        {
            int failures = _autoConnect.NoteFailure(routeId);
            if (RouteAutoConnectTracker.ShouldLog(failures))
            {
                _log?.Warn("Device", string.Format(
                    "{0} 连接失败（第 {1} 次，稍后自动重试）{2}", NameOf(routeId), failures, reason));
            }
        }

        /// <summary>
        /// 为「连接」按本地配置注册路由。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>
        /// (宿主上是否已有这条路由, 失败原因)。已经注册过的路由也算成功——
        /// 宿主拒绝同一 RouteId 重复注册（RouteBusy），而「已经在」正是连接想要的结果。
        /// </returns>
        /// <remarks>
        /// 不走 <see cref="EnsureRouteAsync"/>：那是后台对账用的，失败只记日志、并守退避。
        /// 人亲手点「连接」时，要的是这一次的真实结果和原因，不能被上一次对账排下的退避挡掉。
        /// </remarks>
        private async Task<(bool Present, string Reason)> RegisterForConnectAsync(string routeId, CancellationToken ct)
        {
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null)
                return (false, "本地找不到这台设备的配置");

            try
            {
                (bool success, string code, string msg) = await RegisterRecordAsync(record, ct).ConfigureAwait(false);

                if (success || string.Equals(code, RouteBusyCode, StringComparison.OrdinalIgnoreCase))
                    return (true, null);

                _log?.Warn("Device", string.Format("连接 {0} 失败 [{1}] {2}", routeId, code, msg));
                return (false, DescribeRegisterFailure(code, msg));
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消");
            }
            catch (Exception ex)
            {
                _log?.Warn("Device", string.Format("连接 {0} 异常: {1}", routeId, ex.Message));
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// 把一次注册失败说成给人看的原因。
        /// </summary>
        /// <param name="code">RegisterRoute 返回的错误码字面量。</param>
        /// <param name="msg">RegisterRoute 返回的错误描述。</param>
        /// <returns>一句原因；拿不出更好的说法时原样给出描述（描述为空则给错误码）。</returns>
        /// <remarks>
        /// 端点撞车单独说人话：原文是一串 RouteKey，操作员要知道的只是
        /// 「和另一台设备指向了同一台 PLC」，以及该去改哪里。
        /// </remarks>
        private static string DescribeRegisterFailure(string code, string msg)
        {
            if (string.Equals(code, RouteConflictCode, StringComparison.OrdinalIgnoreCase))
                return "它和另一台设备的协议、地址、端口、站号完全相同，宿主不允许两条路由指向同一台物理设备。"
                     + "请编辑参数，或删掉重复的那台（" + msg + "）";

            return string.IsNullOrWhiteSpace(msg) ? code : msg;
        }

        /// <summary>
        /// 服务端是不是「本来就没有这条路由」。
        /// </summary>
        /// <param name="errorCode">RemoveRoute 返回的错误码字面量。</param>
        /// <returns>是则删除可以照常往下走。</returns>
        /// <remarks>
        /// 与 Web 端 <c>WebDeviceService.UnregisterForDeleteAsync</c> 的判断一致：
        /// 注销的目的就是「这条路由不在服务端上」，它本来就不在，等于目的已达成。
        /// </remarks>
        private static bool IsRouteAbsent(string errorCode)
            => string.Equals(errorCode, "RouteNotFound", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 删除设备：注销宿主侧路由，成功后清掉本地配置并通知订阅方。
        /// </summary>
        /// <param name="id">要移除的路由 ID。</param>
        /// <remarks>
        /// 顺序：保持 → 停状态流 → 注销 → 删配置 → 发事件。
        /// 先保持住，是为了挡住后台自动连接：注销与删配置之间若赶上一拍对账，
        /// 它看见「有配置、宿主上没有」，会把刚注销的设备又注册回去——
        /// 删掉的设备在宿主上复活，还占着串口。
        /// </remarks>
        public void Remove(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;

            bool wasHeld = _autoConnect.IsHeld(id);
            _autoConnect.Hold(id);

            // 1. 先停止该设备的状态流监听
            StopWatch(id);
            RaiseStatus(id, connected: false, DeviceStatusType.Offline);

            Task.Run(async () =>
            {
                // 2. 通知服务端注销路由；Unimplemented 时客户端内部已视为成功
                (bool success, string code, string msg) =
                    await _client.RemoveRouteAsync(id).ConfigureAwait(false);

                if (!success && !IsRouteAbsent(code))
                {
                    // 服务端未能注销：绝不本地删除。
                    // 否则界面上设备消失、服务端却仍持有该路由与 PLC 连接，
                    // 两侧状态从此分叉，且该 RouteId 再也无法重新注册。
                    //
                    // 设备还在，恢复删之前的样子：原本就手动断开的仍旧保持，
                    // 否则撤掉保持，下一拍对账会把状态流重新挂上
                    if (!wasHeld) _autoConnect.Unhold(id);

                    _log?.Error("Device",
                        string.Format("删除设备失败 route={0} code={1}: {2}", id, code, msg));
                    RaiseFailure(string.Format("删除设备失败：{0}",
                        string.IsNullOrWhiteSpace(msg) ? code : msg));
                    return;
                }

                // 服务端压根没有这条路由：照删不误。
                //
                // 这不是异常情况，而是常态：添加设备时若 PLC 连不上，配置会被保留、
                // 路由却没注册成（见 RegisterAsync）。此时服务端回 RouteNotFound，
                // 若按失败处理，这台设备就再也删不掉了——界面上删一次报一次
                // 「route not found」，而它本来就不在服务端，删除的前提已经满足。
                if (!success)
                    _log?.Info("Device", string.Format(
                        "删除设备 {0}：服务端没有这条路由（多半是当初没连上没注册成），按已注销处理", id));

                // 3. 配置随设备一并清除：既避免同 RouteId 复用时残留旧名称，
                //    也确保自动连接不会把操作员刚删掉的设备又注册回去。
                //
                //    必须排在发事件之前：订阅方收到 DeviceRemoved 后可能立刻
                //    重新取快照，那时配置若还在，删掉的设备会当场复活
                _config.Delete(id);

                // 配置已经没了，保持与退避一并忘掉：将来同一个 ID 再建（导入旧配置时会发生）
                // 不能被当成「人手动断开过」而永远不自动连
                _autoConnect.Forget(id);

                // 4. 通知订阅方移除界面条目
                DeviceRemoved?.Invoke(id);
            });
        }

        /// <summary>
        /// 连接一台设备：按本地配置向宿主注册路由，再挂上状态流。
        /// </summary>
        /// <param name="id">目标路由 ID。</param>
        /// <param name="ct">外部取消令牌，取消后停止监听。</param>
        /// <remarks>
        /// 同步完成：本方法只发一条「连接中」并把工作交给后台，不等待任何 I/O。
        /// 真正的连接结果由 <see cref="DeviceStatusChanged"/> 异步推送。
        /// </remarks>
        public Task ConnectAsync(string id, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(id)) return Task.CompletedTask;

            // 人亲手点了「连接」：撤掉「断开」留下的保持，也清掉退避。
            // 这一次连不上的话，后台自动连接会接着按退避去试——人的意图是「要连它」
            _autoConnect.Resume(id);

            // 若该路由已有状态流，先换掉旧的，避免两条流争相推送同一设备的状态
            CancellationTokenSource cts = ReplaceWatch(id, ct);
            CancellationToken token = cts.Token;

            // 这一次注册由人发起，对账这一拍别再对它发一次（见 ReconcileAllAsync）
            lock (_watchLock) _manualConnecting.Add(id);

            // 卡片先显示「连接中」，真正结果由状态流推送
            RaiseStatus(id, connected: false, DeviceStatusType.Connecting, held: false);

            // 后台：先确保宿主上有这条路由，再消费 WatchRouteStatus 流
            _ = Task.Run(async () =>
            {
                try
                {
                    // 与 Web 端「连接」同一语义：按本地配置向宿主注册路由。
                    //
                    // 此前这里只挂状态流、不注册——添加时 PLC 没上电、路由没注册成的设备，
                    // 事后点多少次「连接」都只会得到一个红点，永远连不上，
                    // 只能删掉重建。宿主重启后丢了路由的设备也一样。
                    (bool present, string reason) = await RegisterForConnectAsync(id, token).ConfigureAwait(false);
                    lock (_watchLock) _manualConnecting.Remove(id);

                    if (!present)
                    {
                        // 被取消（人又点了断开，或对账已换上了新的状态流）：不是失败，
                        // 这时再标红会盖掉新状态流推来的真实状态
                        if (token.IsCancellationRequested) return;

                        RaiseStatus(id, connected: false, DeviceStatusType.Error);

                        // 人亲手点的「连接」，失败必须说原因——那是一次明确的动作，不是后台对账
                        RaiseFailure("连接失败：" + reason);

                        // 后台从 10 秒后接着试，而不是紧跟着再撞一次
                        _autoConnect.NoteFailure(id);
                        return;
                    }

                    _autoConnect.NoteSuccess(id);
                    await WatchAsync(id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 人点了断开 / 程序退出：正常收尾
                }
                catch (ObjectDisposedException)
                {
                    // 退出途中通道已释放：正常收尾
                }
                catch (Exception ex)
                {
                    _log?.Warn("Device", string.Format("连接 {0} 的状态流异常结束: {1}", NameOf(id), ex.Message));
                }
                finally
                {
                    lock (_watchLock) _manualConnecting.Remove(id);
                    DropWatch(id, cts);
                }
            });

            return Task.CompletedTask;
        }

        /// <summary>
        /// 断开一台设备：从宿主<b>注销</b>路由（真的松开串口与 socket），本地配置保留。
        /// 此后后台不再自动连它，直到有人点「连接」。
        /// </summary>
        /// <param name="id">目标路由 ID。</param>
        /// <remarks>
        /// 与 Web 端「断开」同一语义。此前桌面版只是停掉状态流、把卡片标成离线，
        /// 路由原样留在宿主上——PLC 连接还开着、串口还占着，别的调试软件照样打不开它。
        /// </remarks>
        public void Disconnect(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;

            // 先记「人手动断开了」，再注销——顺序不能反。
            // 后台自动连接每 5 秒一拍，会把「有配置、宿主上没有」的设备注册回去；
            // 先注销后记的话，两步之间赶上一拍，它就又被连回去了。
            _autoConnect.Hold(id);

            StopWatch(id);
            RaiseStatus(id, connected: false, DeviceStatusType.Offline, held: true);

            _ = Task.Run(async () =>
            {
                try
                {
                    (bool ok, string code, string msg) =
                        await _client.RemoveRouteAsync(id).ConfigureAwait(false);

                    // RouteNotFound = 宿主上本来就没有它（没连上过，或正连到一半）。
                    // 断开要的就是「不在宿主上、也别自己连回去」，保持已经记下，目的达成
                    if (ok || IsRouteAbsent(code))
                    {
                        _log?.Info("Device", "已断开 " + NameOf(id) + "（不再自动重连，点「连接」恢复）");
                        return;
                    }

                    _log?.Warn("Device", string.Format("断开 {0} 失败 code={1}: {2}", id, code, msg));
                    RaiseFailure("断开失败：" + (string.IsNullOrWhiteSpace(msg) ? code : msg));
                }
                catch (Exception ex)
                {
                    _log?.Warn("Device", string.Format("断开 {0} 异常: {1}", id, ex.Message));
                    RaiseFailure("断开失败：" + ex.Message);
                }

                // 没断成，路由还在宿主上、连接还开着：把状态流挂回去，卡片如实显示，
                // 不能停在一个「已断开」的假象上。保持不撤——人的意图仍是断开
                StartWatch(id);
            });
        }

        // ============================================================================
        // 后台自动连接
        // ============================================================================

        /// <summary>
        /// 启动后台自动连接：每 5 秒对账一次。重复调用无副作用。
        /// </summary>
        /// <param name="hostOnline">宿主当前是否在线，取自 HostingSessionService。离线的节拍直接跳过。</param>
        /// <remarks>
        /// 宿主离线时不对账：那时 QueryRoutes 按 SDK 的约定返回<b>空清单</b>，
        /// 看上去就像「宿主上一条路由都没有」，对账会对全部设备发起注册，
        /// 每一条都失败、每一条都记一次退避，宿主回来之后还得等退避走完才接上。
        /// Web 端只在健康探测成功的节拍里对账，是同一个道理。
        /// </remarks>
        public void StartAutoConnect(Func<bool> hostOnline)
        {
            if (hostOnline == null) throw new ArgumentNullException(nameof(hostOnline));
            if (_disposed || Interlocked.Exchange(ref _loopStarted, 1) != 0) return;

            CancellationToken ct = _loopCts.Token;
            _ = Task.Run(() => AutoConnectLoopAsync(hostOnline, ct), ct);
        }

        /// <summary>自动连接循环，直到令牌取消。</summary>
        /// <remarks>
        /// 任何异常都不退出循环：循环一旦停摆，之后上电的设备再也不会自己接上，
        /// 而界面上没有任何迹象。同样的异常只记一次，免得每 5 秒刷一条。
        /// </remarks>
        private async Task AutoConnectLoopAsync(Func<bool> hostOnline, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (hostOnline())
                    {
                        await ReconcileAllAsync(ct).ConfigureAwait(false);
                        _lastLoopError = null;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    // 退出途中通道已释放
                    return;
                }
                catch (Exception ex)
                {
                    if (!string.Equals(ex.Message, _lastLoopError, StringComparison.Ordinal))
                    {
                        _lastLoopError = ex.Message;
                        _log?.Warn("Device", "自动连接对账出错（稍后重试）: " + ex.Message);
                    }
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(AutoConnectIntervalSeconds), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// 对账一次：本地配置里、宿主上没有的设备注册回去；宿主上有、但没人盯状态的挂上状态流。
        /// </summary>
        /// <param name="ct">取消令牌。</param>
        /// <remarks>
        /// <para>
        /// 与 Web 端 EngineSession.ReconcileAsync 同一套规则：已经在线的跳过并清退避，
        /// 人手动断开的不碰，连不上的按退避来，真正发起注册的只有「到点该重试的那几台」。
        /// </para>
        /// <para>
        /// 注册是逐台串行的：几十台同时去建连接，宿主侧会有一波并发 I/O；
        /// 这里不赶时间，串行更稳，日志里的先后也看得懂。
        /// </para>
        /// </remarks>
        internal async Task ReconcileAllAsync(CancellationToken ct)
        {
            // 上一拍还没跑完（有设备在等 TCP 超时）：这一拍让过去
            if (Interlocked.CompareExchange(ref _reconciling, 1, 0) != 0) return;
            try
            {
                IReadOnlyList<RouteDto> live = await _client.QueryRoutesAsync(ct: ct).ConfigureAwait(false);
                var present = new HashSet<string>(live.Select(r => r.RouteId), StringComparer.OrdinalIgnoreCase);

                IReadOnlyList<DeviceConfigStore.DeviceRecord> records = _config.GetAll();

                // 配置里已经没有的设备，保持与退避一并忘掉（删设备、导入替换都走这里兜底）
                _autoConnect.Prune(records.Select(r => r.Id).Where(id => !string.IsNullOrWhiteSpace(id)));

                bool touched = false;

                foreach (DeviceConfigStore.DeviceRecord record in records)
                {
                    ct.ThrowIfCancellationRequested();

                    string id = record.Id;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    // 人手动断开的：不注册，也不挂状态流
                    if (_autoConnect.IsHeld(id)) continue;

                    if (present.Contains(id))
                    {
                        _autoConnect.NoteSuccess(id);

                        // 路由在，但没人盯它的状态：程序刚起而宿主是别的进程带起来的、
                        // 变量轮询 / MES 下发替它注册的、或上一条状态流已经结束。
                        // 不挂的话它明明连着，卡片却一直写「未连接」
                        if (!IsWatching(id)) StartWatch(id);
                        continue;
                    }

                    // 人刚点了「连接」、注册还在路上：让它自己完成，这一拍别再发一次
                    lock (_watchLock)
                    {
                        if (_manualConnecting.Contains(id)) continue;
                    }

                    // 还在退避窗口里的，这一拍不碰
                    if (!_autoConnect.IsDue(id)) continue;

                    touched = true;
                    (bool ok, string code, string msg) = await RegisterRecordAsync(record, ct).ConfigureAwait(false);

                    // RouteBusy = 拉清单之后别处刚把它注册上了。路由已经在，不是失败
                    bool busy = string.Equals(code, RouteBusyCode, StringComparison.OrdinalIgnoreCase);

                    if (ok && await WithdrawIfHeldAsync(id).ConfigureAwait(false))
                        continue;

                    if (ok || busy)
                    {
                        int tries = _autoConnect.NoteSuccess(id);
                        if (ok)
                        {
                            _log?.Info("Device", string.Format("已自动连接 {0}{1}", NameOf(id),
                                tries > 0 ? "（自动重试第 " + (tries + 1) + " 次）" : string.Empty));
                        }

                        // 宿主上的路由是新建的，旧的状态流（若有）跟着换新
                        StartWatch(id);
                    }
                    else
                    {
                        // 连不上：卡片保持原样（「未连接」），不弹框——这是后台在试，不是人点的。
                        // 日志只记第一次与之后每 10 次，三台关机的设备不该一夜刷出几千条
                        NoteReconnectFailure(id, "[" + code + "] " + msg);
                    }
                }

                // 刚注册上的设备要从「仅本地配置」变成「宿主上有」，刷新一次列表
                if (touched) Load();
            }
            finally
            {
                Interlocked.Exchange(ref _reconciling, 0);
            }
        }

        /// <summary>
        /// 注册刚成功，但人在注册途中点了「断开」：替人把它撤掉。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <returns>撤掉了（调用方应按「没连」处理）则 true。</returns>
        /// <remarks>
        /// 人点断开时路由还没建好，那一下注销回的是 RouteNotFound，扑了空；
        /// 等这边注册完成，它又在宿主上了。不撤的话，断开就只断了一半。
        /// </remarks>
        private async Task<bool> WithdrawIfHeldAsync(string routeId)
        {
            if (!_autoConnect.IsHeld(routeId)) return false;

            await _client.RemoveRouteAsync(routeId).ConfigureAwait(false);
            _log?.Info("Device", NameOf(routeId) + " 在自动连接途中被手动断开，已撤回");
            return true;
        }

        /// <summary>按本地留存的配置注册一条路由。</summary>
        /// <param name="record">设备配置。</param>
        /// <param name="ct">取消令牌，必须传到底：注册会真的去建连接，超时能耗掉数秒。</param>
        /// <returns>(是否成功, 错误码, 错误描述)。</returns>
        /// <remarks>
        /// minIoIntervalMs 必须显式传：省略会落到 SDK 签名上的默认值 100，
        /// TCP 路由也会被塞进 100ms 帧间静默，把链路限死在 10 次 I/O／秒。
        /// </remarks>
        private async Task<(bool Ok, string Code, string Message)> RegisterRecordAsync(
            DeviceConfigStore.DeviceRecord record, CancellationToken ct)
        {
            // 空介质按 Tcp；站号优先用字符串，否则回落 StationNo
            string transportKind = string.IsNullOrWhiteSpace(record.TransportKind)
                ? "Tcp"
                : record.TransportKind.Trim();

            string station = !string.IsNullOrWhiteSpace(record.Station)
                ? record.Station.Trim()
                : (record.StationNo > 0 ? record.StationNo.ToString() : string.Empty);

            (bool success, string code, string msg, string _) =
                await _client.RegisterRouteAsync(
                    record.Id,
                    record.Protocol ?? string.Empty,
                    transportKind,
                    record.Ip ?? string.Empty,
                    record.Port,
                    station,
                    record.SerialPort ?? string.Empty,
                    record.BaudRate,
                    record.MinIoIntervalMs,
                    ct
                ).ConfigureAwait(false);

            return (success, code, msg);
        }

        // ============================================================================
        // 状态流
        // ============================================================================

        /// <summary>
        /// 消费一台设备的 WatchRouteStatus 流，直到令牌取消。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        private Task WatchAsync(string id, CancellationToken ct)
            => _client.WatchRouteStatusAsync(id, dto =>
            {
                // 在线绿灯；离线时无错误码视为正常断开，有错误码标红
                RaiseStatus(
                    dto.RouteId,
                    dto.Online,
                    dto.Online
                        ? DeviceStatusType.Success
                        : string.IsNullOrEmpty(dto.ErrorCode)
                            ? DeviceStatusType.Offline
                            : DeviceStatusType.Error);

                return Task.CompletedTask;
            },
            // 流中断回调：立刻把设备置为错误态，避免界面残留虚假的"已连接"绿灯。
            // 客户端会自动退避重连，恢复后状态流会推来真实状态。
            onDisconnected: () =>
            {
                RaiseStatus(id, connected: false, DeviceStatusType.Error);
                return Task.CompletedTask;
            },
            ct: ct);

        /// <summary>
        /// 为一台<b>已在宿主上</b>的设备挂上状态流（旧的若有则换掉）。不注册、不改保持。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        private void StartWatch(string id)
        {
            if (_disposed) return;

            CancellationTokenSource cts = ReplaceWatch(id, CancellationToken.None);
            CancellationToken token = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await WatchAsync(id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 被换掉、被断开或程序退出：正常收尾
                }
                catch (ObjectDisposedException)
                {
                    // 退出途中通道已释放：正常收尾
                }
                catch (Exception ex)
                {
                    _log?.Warn("Device", string.Format("{0} 的状态流异常结束: {1}", NameOf(id), ex.Message));
                }
                finally
                {
                    // 流结束了就从表里摘掉，下一拍对账看见「在宿主上、没人盯」会重新挂
                    DropWatch(id, cts);
                }
            });
        }

        /// <summary>这台设备眼下有没有状态流在跑。</summary>
        /// <param name="id">路由 ID。</param>
        private bool IsWatching(string id)
        {
            lock (_watchLock) return _watchTasks.ContainsKey(id);
        }

        /// <summary>
        /// 换上一个新的状态流取消源；旧的（若有）取消并释放。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="ct">外部取消令牌，与新取消源绑在一起。</param>
        /// <returns>新的取消源，已登记在 <see cref="_watchTasks"/> 里。</returns>
        private CancellationTokenSource ReplaceWatch(string id, CancellationToken ct)
        {
            CancellationTokenSource fresh = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationTokenSource old;
            lock (_watchLock)
            {
                _watchTasks.TryGetValue(id, out old);
                _watchTasks[id] = fresh;
            }

            // 在锁外取消：Cancel 会同步跑延续，那些延续可能回头访问 _watchTasks
            CancelQuietly(old);
            return fresh;
        }

        /// <summary>停掉一台设备的状态流（若有）。</summary>
        /// <param name="id">路由 ID。</param>
        private void StopWatch(string id)
        {
            CancellationTokenSource cts = null;
            lock (_watchLock)
            {
                if (_watchTasks.TryGetValue(id, out cts))
                    _watchTasks.Remove(id);
            }

            CancelQuietly(cts);
        }

        /// <summary>
        /// 状态流自己结束了：若表里登记的还是它，摘掉并释放。
        /// </summary>
        /// <param name="id">路由 ID。</param>
        /// <param name="cts">这条流的取消源。</param>
        /// <remarks>
        /// 只摘「还是它」的那一条：流在被换掉之后才走到这里时，表里已经是新的那条，
        /// 摘错了会让新流失去登记，下一拍对账再挂一条，同一台设备两条流。
        /// 被换掉的旧取消源由换它的人释放，这里不重复释放。
        /// </remarks>
        private void DropWatch(string id, CancellationTokenSource cts)
        {
            bool mine;
            lock (_watchLock)
            {
                mine = _watchTasks.TryGetValue(id, out CancellationTokenSource current)
                       && ReferenceEquals(current, cts);
                if (mine) _watchTasks.Remove(id);
            }

            if (mine) cts.Dispose();
        }

        /// <summary>取消并释放一个取消源；已释放的忽略。</summary>
        /// <param name="cts">取消源，可为 null。</param>
        private static void CancelQuietly(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // 已释放过：它的流早就结束了
            }
        }

        /// <summary>日志里用的设备名：有名字写名字，没有写路由 ID。</summary>
        /// <param name="id">路由 ID。</param>
        private string NameOf(string id)
        {
            string name = _config.Get(id)?.Name;
            return string.IsNullOrWhiteSpace(name) ? id : name + "（" + id + "）";
        }

        /// <summary>
        /// 停掉自动连接循环，取消所有仍在运行的状态流，释放对应的取消令牌源。
        /// </summary>
        /// <remarks>
        /// 每台连着的设备都挂着一条 WatchRouteStatus 长流（人点的连接、后台自动连接都会挂），
        /// 只有「断开」会把它撤下来。用户直接关窗口时没人点断开，
        /// 于是有几台设备就剩几条流卡在 gRPC 读取上：
        ///   · 进程要等这些后台任务连同 HTTP/2 连接一起超时，关闭明显拖慢；
        ///   · 流中断回调还会在关闭途中继续 RaiseStatus，订阅方此时可能已经拆了。
        /// 所以这里统一收口。不 Cancel 而只 Dispose 是不够的——Dispose 不会叫醒
        /// 正卡在 await 上的读取。
        /// <para>
        /// 自动连接循环要<b>先</b>停：它若在收口之后又跑一拍，会给刚清空的表挂上新的状态流。
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            CancelQuietly(_loopCts);

            // 先把字典整个取走再逐个取消：Cancel 会同步跑延续，而那些延续可能回头
            // 访问 _watchTasks，在锁里调用就会自锁
            List<CancellationTokenSource> pending;
            lock (_watchLock)
            {
                pending = _watchTasks.Values.ToList();
                _watchTasks.Clear();
            }

            // 已被「断开」释放过的，CancelQuietly 会忽略
            foreach (CancellationTokenSource cts in pending)
                CancelQuietly(cts);
        }
    }
}
