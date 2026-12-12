#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/Devices/GrpcDeviceService.cs
// 层级: UI 层 — WPF 服务（设备）
// 作用: IDeviceService 的 gRPC 实现——设备的增删改、列表合并，以及人点的「连接 / 断开」。
//
// 本文件<b>不引用 System.Windows</b>，也不持有任何界面集合。
//   此前它持有 ObservableCollection<DeviceInfo>，并在 9 处用
//   Application.Current.Dispatcher.InvokeAsync 切回 UI 线程改集合与改属性。
//   现在改为：只产出数据、发事件，切线程由订阅方（ViewModels/DeviceListModel）负责。
//   除了分层洁癖，这样做还修掉一个真实故障：Application.Current 在应用退出途中
//   会变成 null，那几处 InvokeAsync 会被整段跳过且不留任何日志。
//
// 与同目录两个类的分工:
//   · RouteStatusWatcher —— 每台设备的状态流（挂、换、停、关窗口时收口）；
//   · DeviceAutoConnector —— 后台每 5 秒对账、变量轮询 / MES 的按需重注册，
//     以及「手动断开」与退避的那本账（Ledger）。
//   本类只做人发起的动作，并把它们记到那本账上。三者此前是同一个 1400 行的类。
//
// 连接 / 断开的语义:
//   · 连接 = 按本地配置向宿主注册路由，并挂上状态流；
//   · 断开 = 从宿主<b>注销</b>路由（真的松开串口与 socket），本地配置保留，
//     宿主暂停后台重连，直到有人点「连接」。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services.Devices
{
    /// <summary>
    /// <see cref="IDeviceService"/> 的 gRPC 实现。
    /// 通过 <see cref="HostingClient"/> 与 Hosting.App 通信，
    /// 将路由信息映射为本地 <see cref="DeviceInfo"/> 对象。
    /// </summary>
    public sealed class GrpcDeviceService : IDeviceService, IDisposable
    {
        // ============================================================================
        // 私有字段
        // ============================================================================

        /// <summary>gRPC 客户端，用于调用 RegisterRoute / QueryRoutes / RemoveRoute。</summary>
        private readonly HostingClient _client;

        /// <summary>应用日志记录器，可为 null（此时不记录日志）。</summary>
        private readonly IAppLogger _log;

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

        /// <summary>自动连接：人点的连接 / 断开要记在它的账上，注册期间还要让它让路。</summary>
        private readonly DeviceAutoConnector _connector;

        /// <summary>状态流登记表。</summary>
        private readonly RouteStatusWatcher _watcher;

        /// <summary>是否已释放（退订事件）。容器与显式调用可能各调一次，必须幂等。</summary>
        private bool _disposed;

        /// <summary>「手动断开」与退避的那本账，与自动连接共用。</summary>
        private RouteAutoConnectTracker Ledger => _connector.Ledger;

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
        /// <param name="connector">自动连接（必须非 null，与本服务共用同一本账）。</param>
        /// <param name="watcher">状态流登记表（必须非 null）。</param>
        /// <param name="log">可选日志记录器，为 null 时不记录日志。</param>
        /// <remarks>
        /// <paramref name="config"/> 由 DI 注入而不是在这里 <c>new</c>：
        /// 变量轮询与写入也要按 RouteId 查设备的字节序，各自再造一个实例
        /// 会得到两份内存镜像抢同一个 devices.json——一侧的保存会被另一侧覆盖，
        /// 且不报任何错。
        /// </remarks>
        public GrpcDeviceService(
            HostingClient client,
            DeviceConfigStore config,
            DeviceAutoConnector connector,
            RouteStatusWatcher watcher,
            IAppLogger log = null)
        {
            // 依赖一律必填；日志可空
            _client    = client    ?? throw new ArgumentNullException(nameof(client));
            _config    = config    ?? throw new ArgumentNullException(nameof(config));
            _connector = connector ?? throw new ArgumentNullException(nameof(connector));
            _watcher   = watcher   ?? throw new ArgumentNullException(nameof(watcher));
            _log       = log;

            // 状态流推来的状态原样转给订阅方；自动连接注册上了新路由就刷新列表
            _watcher.StatusChanged      += OnWatcherStatus;
            _connector.RoutesRegistered += Load;
        }

        // ============================================================================
        // 列表
        // ============================================================================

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
                    var snapshot = await _client
                        .QueryRouteSnapshotAsync()
                        .ConfigureAwait(false);

                    // 合并成纯数据快照后发事件；落到界面集合是订阅方的事
                    Ledger.ApplyHostPauses(snapshot.PausedRouteIds);
                    DevicesChanged?.Invoke(BuildSnapshot(snapshot.Routes));
                }
                catch (Exception ex)
                {
                    // 宿主不可达时保留本地列表，只记日志
                    _log?.Error("Device", "加载设备列表失败", ex);
                }
            });
        }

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
                Parity = record.Parity,
                DataBits = record.DataBits,
                StopBits = record.StopBits,
                TransportKind     = record.TransportKind ?? string.Empty,
                ExtraSettingsJson = record.ExtraSettingsJson ?? string.Empty,

                // 漏掉这一行的后果是隐性的：卡片建出来时是 0，操作员改个名字触发
                // Update，就把现场调好的帧间静默悄悄写回 0 了，且不报任何错
                MinIoIntervalMs   = record.MinIoIntervalMs,
                ByteOrder         = record.ByteOrder,

                // 运行期状态不持久化：显示一个从未验证过的连接状态比不显示更糟
                StatusType        = DeviceStatusType.Offline,
                IsConnected       = false,

                // 手动断开由宿主维护，显示本地最近一次同步的值，
                // 否则卡片上「已断开 · 不自动重连」一刷新就变回「未连接」
                IsHeld            = Ledger.IsHeld(record.Id),
            };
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
        ///     现在保留并标 PresentOnHost=false，由后台自动连接补注册。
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
                        Parity = r.Parity,
                        DataBits = r.DataBits,
                        StopBits = r.StopBits,
                        TransportKind = r.TransportKind,

                        // 站号数值形式：编辑表单只回填 StationNo，不看 Station 字符串。
                        // 漏了它，编辑一台站号 3 的设备时表单显示成缺省的 1，一点保存站号就被改掉。
                        // 宿主侧的 Station 字符串是权威值，优先从它解析，解析不出再退回本地记录
                        StationNo     = int.TryParse(r.Station, out int stationNo) ? stationNo
                                        : (meta != null ? meta.StationNo : 0),

                        // 从本地记录取，不从 RouteDto 取：gRPC 的路由模型里没有这一项。
                        // 漏了会把现场调好的帧间静默在下次 Update 时悄悄写回 0
                        MinIoIntervalMs = meta != null ? meta.MinIoIntervalMs : 0,

                        // 同上：字节序也只在本地记录里，RouteDto 不带它
                        ByteOrder     = meta != null ? meta.ByteOrder : "ABCD",

                        // 同上：扩展配置只在本地记录里，漏了会在下次 Update 时被表单的 "{}" 覆盖
                        ExtraSettingsJson = meta != null ? (meta.ExtraSettingsJson ?? string.Empty) : string.Empty,

                        // 状态一律从离线起步；真实状态只由 WatchRouteStatus 流推送。
                        // 订阅方对已存在的条目会保留其当前状态，不会被这里覆盖
                        StatusType    = DeviceStatusType.Offline,
                        IsConnected   = false,
                        IsHeld        = Ledger.IsHeld(r.RouteId),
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

        // ============================================================================
        // 增 / 改
        // ============================================================================

        /// <summary>
        /// 保存新设备并向宿主注册路由，完成后刷新本地设备列表。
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

            // 先落盘：Load() 回填时据此还原名称，注册也按这份配置发
            _config.Save(routeId, info);

            // 后台注册，成功后 Load() 刷新卡片
            Task.Run(() => RegisterAsync(routeId, isNew: true));
        }

        /// <summary>
        /// 保存设备的新参数；原本连着的，先注销再按新参数注册。
        /// </summary>
        /// <param name="info">已修改参数的设备信息，Id 须与现有设备匹配。</param>
        public void Update(DeviceInfo info)
        {
            // 更新必须带已有 RouteId
            if (info == null || string.IsNullOrWhiteSpace(info.Id)) return;

            // 先更新本地配置，即使后续 RPC 失败名称也不会丢
            _config.Save(info.Id, info);

            // 参数改了，之前的退避作废：一台已经退避到 60 秒的设备改好了 IP，
            // 不该再干等将近一分钟才按新参数试。手动断开的保持不动——改参数不等于要连
            Ledger.ResetBackoff(info.Id);

            // Hosting.App 的 RegisterRoute 拒绝重复 RouteId，因此改参数必须先注销再注册。
            Task.Run(async () =>
            {
                (bool removed, string rmCode, string rmMsg) =
                    await _client.RemoveRouteAsync(info.Id).ConfigureAwait(false);

                // 宿主上本来就没有这条路由：这台设备当前没连着（添加时没连上、
                // 被断开过、或宿主重启后还没对账）。配置上面已经存好了，这就够了——
                // 不替人去连，也不报错。此前这里一律按「注销失败」处理，改个名字保存
                // 就弹一句「无法注销原有连接（route not found）」，而配置其实早已存下。
                if (!removed && RouteRegistration.IsRouteAbsent(rmCode))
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

                await RegisterAsync(info.Id, isNew: false).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// 按刚落盘的配置执行一次 RegisterRoute 并处理结果。
        /// 成功则刷新列表并挂状态流；失败则记录日志并通过 <see cref="OperationFailed"/> 上报，
        /// 避免注册失败后设备"悄无声息地不出现"。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="isNew">
        /// true = 添加；false = 更新。只决定措辞与「连不上时弹不弹框」——
        /// 两者失败后都保留本地配置，见下方失败分支。
        /// </param>
        private async Task RegisterAsync(string routeId, bool isNew)
        {
            string actionLabel = isNew ? "添加设备" : "更新设备";

            // 配置在落盘与这里之间被删了（人手快，刚加就删）：不注册，不让删掉的设备复活
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null) return;

            (bool success, string code, string msg) =
                await RouteRegistration.RegisterAsync(_client, record, CancellationToken.None).ConfigureAwait(false);

            // RouteBusy = 宿主上已经有这个 RouteId 了。有了后台自动连接，这是正常竞态：
            // 配置先落盘、再发注册，两步之间对账那一拍看见它，先一步注册上了。
            // 必须按成功处理——RouteBusy 被归在「配置错误」里，走下面的失败分支
            // 会把刚存下的配置当场删掉，设备凭空消失。
            if (!success && RouteRegistration.IsAlreadyOnHost(code))
                success = true;

            if (!success && code == "RoutePaused")
            {
                Ledger.Hold(routeId);
                ShowOfflinePlaceholder(routeId);
                return;
            }
            if (!success)
            {
                // 注册会真的去建连接。PLC 没上电、Modbus RTU 的 TCP 转串口网关
                // 还没接、设备临时拔线——这些情况下连接必然失败，
                // 但操作员填的配置完全正确。
                //
                // 配置已先行落盘，这里只需把设备补进当前列表并置为离线；
                // 否则界面上「什么都没发生」，要重启上位机才看得到那台设备，
                // 操作员只会以为自己没保存成功，于是反复重录。
                if (RegisterFailure.ShouldKeepConfiguration(code))
                {
                    _log?.Warn("Device", string.Format(
                        "{0}：{1} 暂时连不上，配置已保留 [{2}] {3}",
                        actionLabel, routeId, code, msg));

                    // 新增设备连不上时<b>不弹框</b>：在办公室里先把现场的设备配好是常态，
                    // 那时 PLC 本来就不在线。弹一个「目标计算机积极拒绝」，人第一反应是
                    // 「添加失败了」，而配置其实已经存下，卡片上写着「未连接 · 点下方「连接」」。
                    // 改参数（更新设备）照旧弹：那是在改一台原本连着的设备，改完连不上值得说一声
                    if (!isNew)
                        RaiseFailure(string.Format(
                            "{0}：目标暂时连不上（{1}）。配置已保存，设备以离线显示；可达后在卡片上点「连接」。",
                            actionLabel, string.IsNullOrWhiteSpace(msg) ? code : msg));

                    // 记一次失败：后台自动连接从 10 秒后接着试，而不是紧跟着再撞一次
                    Ledger.NoteFailure(routeId);

                    ShowOfflinePlaceholder(routeId);
                    return;
                }

                // 配置本身有问题（协议不存在、介质不支持、参数非法、和另一台设备撞了端点）
                _log?.Error("Device",
                    string.Format("{0}失败 route={1} protocol={2} code={3}: {4}",
                        actionLabel, routeId, record.Protocol, code, msg));
                RaiseFailure(string.Format("{0}失败：{1}", actionLabel, RouteRegistration.Describe(code, msg)));

                // 新增与更新一律<b>保留</b>本地配置。
                //
                // 曾经新增失败会 _config.Delete(routeId)，理由是「永远起不来的条目留着没用」。
                // 但那等于把人刚填的一整屏参数判为作废并当场删掉，而页面上写的是
                // 「添加设备只写本地配置，不需要引擎在线，也不会立刻建立连接」——
                // 说好只写本地，结果不但连了，连错了还把配置删了。
                //
                // 而且这一类失败多半是改一个字段就能过的：端口和另一台撞了、站号填错、
                // 协议选错。人要的是「把那个字段改回来」，不是「整台重新录一遍」。
                // 失败就留着、标为离线、把错误如实说出来，由人决定改还是删。
                //
                // Web 端一直是这个做法（WebDeviceService：连接失败不动本地配置）。
                Ledger.NoteFailure(routeId);
                ShowOfflinePlaceholder(routeId);
                return;
            }

            // 成功后刷新列表，合并服务端路由与本地元数据
            _log?.Info("Device", string.Format("{0}成功: {1}", actionLabel, record.Name ?? routeId));
            Ledger.NoteSuccess(routeId);
            Load();

            // 注册成功就是连上了：挂上状态流，卡片当场亮起来。
            // 此前这里不挂，新加的设备明明已经连着，卡片却一直写「未连接」，
            // 要人再点一次「连接」才变绿——那一下点击什么也没做，只是补挂了状态流。
            // 改参数（更新设备）时路由被注销又重建，旧的状态流也要换新
            if (!Ledger.IsHeld(routeId))
                _watcher.Start(routeId);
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

        // ============================================================================
        // 删
        // ============================================================================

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

            bool wasHeld = Ledger.IsHeld(id);
            Ledger.Hold(id);

            // 1. 先停止该设备的状态流监听
            _watcher.Stop(id);
            RaiseStatus(id, connected: false, DeviceStatusType.Offline);

            Task.Run(async () =>
            {
                // 2. 通知服务端注销路由；Unimplemented 时客户端内部已视为成功
                (bool success, string code, string msg) =
                    await _client.RemoveRouteAsync(id).ConfigureAwait(false);

                if (!success && !RouteRegistration.IsRouteAbsent(code))
                {
                    // 服务端未能注销：绝不本地删除。
                    // 否则界面上设备消失、服务端却仍持有该路由与 PLC 连接，
                    // 两侧状态从此分叉，且该 RouteId 再也无法重新注册。
                    //
                    // 设备还在，恢复删之前的样子：原本就手动断开的仍旧保持，
                    // 否则撤掉保持，下一拍对账会把状态流重新挂上
                    if (!wasHeld) Ledger.Unhold(id);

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
                Ledger.Forget(id);

                // 4. 通知订阅方移除界面条目
                DeviceRemoved?.Invoke(id);
            });
        }

        // ============================================================================
        // 连接 / 断开
        // ============================================================================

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
            Ledger.Resume(id);

            // 这一次注册由人发起，对账这一拍别再对它发一次
            _connector.BeginManualConnect(id);

            // 卡片先显示「连接中」，真正结果由状态流推送
            RaiseStatus(id, connected: false, DeviceStatusType.Connecting, held: false);

            // 先注册、成了再挂流。换流在注册之前：人紧跟着点「断开」时，
            // 断开能把还在注册中的这一次一并取消
            _watcher.Start(id, async token =>
            {
                try
                {
                    // 此前这里只挂状态流、不注册——添加时 PLC 没上电、路由没注册成的设备，
                    // 事后点多少次「连接」都只会得到一个红点，永远连不上，
                    // 只能删掉重建。宿主重启后丢了路由的设备也一样。
                    (bool present, bool pending, string reason) =
                        await RegisterForConnectAsync(id, token).ConfigureAwait(false);

                    if (present)
                    {
                        Ledger.NoteSuccess(id);
                        return true;
                    }

                    // 被取消（人又点了断开，或对账已换上了新的状态流）：不是失败，
                    // 这时再标红会盖掉新状态流推来的真实状态
                    if (token.IsCancellationRequested) return false;

                    // 另一次注册正卡在建链上：本次连发都没发出去。
                    // 标红是错的（那边可能正连得好好的）、退避是错的（没试过谈何失败）、
                    // 说「连接失败」更是错的——人会去查一个可能并不存在的线路问题。
                    // 只说明情况，真实结果由那一次自己的状态流推上来
                    if (pending)
                    {
                        RaiseFailure(reason);
                        return false;
                    }

                    RaiseStatus(id, connected: false, DeviceStatusType.Error);

                    // 人亲手点的「连接」，失败必须说原因——那是一次明确的动作，不是后台对账
                    RaiseFailure("连接失败：" + reason);

                    // 后台从 10 秒后接着试，而不是紧跟着再撞一次
                    Ledger.NoteFailure(id);
                    return false;
                }
                finally
                {
                    _connector.EndManualConnect(id);
                }
            }, ct);

            return Task.CompletedTask;
        }

        /// <summary>
        /// 为「连接」按本地配置注册路由。
        /// </summary>
        /// <param name="routeId">路由 ID。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>
        /// (宿主上是否已有这条路由, 是否还没出结果, 原因)。已经注册过的路由也算成功——
        /// 宿主拒绝同一 RouteId 重复注册（RouteBusy），而「已经在」正是连接想要的结果。
        /// <para>
        /// 第二项单列出来，是因为「还没出结果」既不能按成功也不能按失败处理：
        /// 按成功就是谎报（那一次可能正在连一台连不通的 PLC），
        /// 按失败则会标红、退避，并对人说一个可能并不存在的故障。
        /// </para>
        /// </returns>
        /// <remarks>
        /// 不走自动连接的 EnsureRouteAsync：那是后台用的，失败只记日志、并守退避。
        /// 人亲手点「连接」时，要的是这一次的真实结果和原因，不能被上一次对账排下的退避挡掉。
        /// </remarks>
        private async Task<(bool Present, bool Pending, string Reason)> RegisterForConnectAsync(string routeId, CancellationToken ct)
        {
            DeviceConfigStore.DeviceRecord record = _config.Get(routeId);
            if (record == null)
                return (false, false, "本地找不到这台设备的配置");

            try
            {
                (bool success, string code, string msg) =
                    await RouteRegistration.RegisterAsync(_client, record, ct, resumeManually: true).ConfigureAwait(false);

                if (success || RouteRegistration.IsAlreadyOnHost(code))
                    return (true, false, null);

                // 「另一次注册正在进行」不是失败，别记成失败——现场查日志时
                // 一串「连接失败」会把人引向根本不存在的线路问题
                if (RouteRegistration.IsRegistrationInFlight(code))
                {
                    _log?.Info("Device", string.Format("连接 {0}：另一次注册正在进行，本次未发起", routeId));
                    return (false, true, RouteRegistration.Describe(code, msg));
                }

                _log?.Warn("Device", string.Format("连接 {0} 失败 [{1}] {2}", routeId, code, msg));
                return (false, false, RouteRegistration.Describe(code, msg));
            }
            catch (OperationCanceledException)
            {
                return (false, false, "已取消");
            }
            catch (Exception ex)
            {
                _log?.Warn("Device", string.Format("连接 {0} 异常: {1}", routeId, ex.Message));
                return (false, false, ex.Message);
            }
        }

        /// <summary>
        /// 断开一台设备：从宿主<b>注销</b>路由（真的松开串口与 socket），本地配置保留。
        /// 此后后台不再自动连它，直到有人点「连接」。
        /// </summary>
        /// <param name="id">目标路由 ID。</param>
        /// <remarks>
        /// 此前桌面版只是停掉状态流、把卡片标成离线，路由原样留在宿主上——
        /// PLC 连接还开着、串口还占着，别的调试软件照样打不开它。
        /// </remarks>
        public void Disconnect(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;

            // 先记「人手动断开了」，再注销——顺序不能反。
            // 后台自动连接每 5 秒一拍，会把「有配置、宿主上没有」的设备注册回去；
            // 先注销后记的话，两步之间赶上一拍，它就又被连回去了。
            Ledger.Hold(id);

            _watcher.Stop(id);
            RaiseStatus(id, connected: false, DeviceStatusType.Offline, held: true);

            _ = Task.Run(async () =>
            {
                try
                {
                    (bool ok, string code, string msg) =
                        await _client.PauseRouteAsync(id).ConfigureAwait(false);

                    if (code == "LOCAL_PAUSE_ONLY")
                    {
                        _log?.Warn("Device", _config.NameForLog(id) + "：" + msg);
                        RaiseFailure(msg);
                        return;
                    }

                    if (ok)
                    {
                        _log?.Info("Device", "已断开 " + _config.NameForLog(id) + "（不再自动重连，点「连接」恢复）");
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
                _watcher.Start(id);
            });
        }

        // ============================================================================
        // 事件出口
        // ============================================================================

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

        /// <summary>状态流推来的状态：原样转给订阅方。</summary>
        private void OnWatcherStatus(DeviceStatusUpdate update) => DeviceStatusChanged?.Invoke(update);

        /// <summary>
        /// 退订状态流与自动连接的事件。幂等。
        /// </summary>
        /// <remarks>
        /// 状态流与自动连接是容器里的独立单例，由容器各自释放（收口状态流、停循环）；
        /// 本类只负责不再接它们的事件——关闭途中它们若还发一条，订阅方可能已经拆了。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _watcher.StatusChanged      -= OnWatcherStatus;
            _connector.RoutesRegistered -= Load;
        }
    }
}
