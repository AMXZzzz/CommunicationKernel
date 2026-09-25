// -----------------------------------------------------------------------------
// 文件: Services/EngineSession.cs
// 层级: UI 层 — Blazor Server
// 作用: 持有当前 IHostingClient、健康轮询、全量状态流、路由清单、设备对账。
//       页面禁止各自开 WatchRouteStatus：N 条流会在断线时把卡片钉死在「在线」。
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;
using CommunicationKernel.Hosting.App;
using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>Web UI 对内嵌 Hosting.App 的会话门面。经 HostingClient 连本进程 gRPC。</summary>
public sealed class EngineSession : IHostedService, IAsyncDisposable {
    /// <summary>框架日志器，记录会话循环自身的异常。</summary>
    private readonly ILogger<EngineSession> _logger;

    /// <summary>本地设备配置库，引擎重启后按它对账重新注册。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>面向操作员的日志。</summary>
    private readonly AppLogStore _log;

    /// <summary>
    /// 各路由的最新状态，来自 WatchRouteStatus 流。
    /// </summary>
    /// <remarks>
    /// 用 <see cref="ConcurrentDictionary{TKey,TValue}"/> 而非加锁：写入方是状态流线程，
    /// 读取方是每次页面渲染（<see cref="IsRouteOnline"/> 在表格里逐行调用），
    /// 读多写少且要求无锁快路径。
    /// </remarks>
    private readonly ConcurrentDictionary<string, RouteStatusDto> _status = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前通讯客户端。连本进程 Hosting.App 的 gRPC。</summary>
    private readonly IHostingClient _client;

    /// <summary>保护 <see cref="_routes"/> 引用替换的锁。</summary>
    private readonly object _routesGate = new();

    /// <summary>两个后台循环的取消源；<see cref="StartAsync"/> 时重建，停止时取消。</summary>
    private CancellationTokenSource _loopCts = new();

    /// <summary>
    /// 对账限流闸门，0 = 空闲，1 = 对账进行中。
    /// </summary>
    /// <remarks>
    /// 宿主恢复瞬间健康循环与状态流可能同时察觉，各自触发一次对账。
    /// 并发对账会对同一批设备重复发起注册，宿主侧表现为大量 RouteBusy。
    /// 用 <see cref="Interlocked"/> 保证同一时刻只有一次在跑。
    /// </remarks>
    private int _reconcileGate;

    /// <summary>
    /// 自动连接的记账：哪些设备被人手动断开了、连不上的退避到什么时候。
    /// </summary>
    /// <remarks>
    /// 对账此前<b>只在宿主离线→在线的跃迁时跑一次</b>。本进程自带宿主，
    /// 那一跃迁一辈子只发生一次——于是开机时还没上电的 PLC、网线还没插上的设备，
    /// 注册失败之后就再也没有人管它，只能等操作员自己去设备页点「连接」。
    /// 而客户要的是配好之后打开就能用。
    /// <para>
    /// 现在每个健康节拍都会来对账一次，靠它退避：连不上的设备一次比一次
    /// 等得久（10 → 20 → 40 → 60 秒封顶）。没有退避的话，一台拔了网线的设备
    /// 会让每个节拍都卡在 TCP 连接超时上，健康循环跟着一起停摆。
    /// </para>
    /// <para>
    /// 「手动断开」也记在这里。对账常驻之后，点「断开」注销掉的路由
    /// 下一个节拍（5 秒内）就会被当成「宿主上丢了」注册回去——断开形同虚设。
    /// 规则与桌面版共用同一个类，两边不会各走各的。
    /// </para>
    /// </remarks>
    private readonly RouteAutoConnectTracker _autoConnect = new();

    /// <summary>0 = 存活，1 = 已释放。见 <see cref="DisposeAsync"/> 中关于重复释放的说明。</summary>
    private int _disposed;

    /// <summary>最近一次拉到的路由清单，见 <see cref="Routes"/>。</summary>
    private IReadOnlyList<RouteDto> _routes = Array.Empty<RouteDto>();

    /// <param name="client">进程内引擎客户端，由组合根注入。</param>
    /// <param name="logger">框架日志器。</param>
    /// <param name="devices">本地设备配置库。</param>
    /// <param name="log">操作员日志。</param>
    public EngineSession (
        IHostingClient client,
        ILogger<EngineSession> logger,
        WebDeviceStore devices,
        AppLogStore log,
        IConfiguration config) {
        _client = client;
        _logger = logger;
        _devices = devices;
        _log = log;
        Address = "http://127.0.0.1:" + config.GetValue("Hosting:GrpcPort", HostingComposition.DefaultGrpcPort);
    }

    /// <summary>当前通讯客户端。每次经本属性取用。</summary>
    public IHostingClient Client => _client;

    /// <summary>本进程 Hosting.App 的回环地址。</summary>
    public string Address { get; }

    /// <summary>内嵌引擎是否就绪。由健康循环维护。</summary>
    public bool Online { get; private set; }

    /// <summary>宿主版本号；离线时为 "--"。</summary>
    public string HostVersion { get; private set; } = "--";

    /// <summary>宿主当前登记的路由条数；离线时保留最后一次的值。</summary>
    public int RouteCount { get; private set; }

    /// <summary>
    /// 已占位但还没装配完的路由数；离线时为 0。
    /// </summary>
    /// <remarks>
    /// 持续大于 0 说明有路由卡在建连上（多半在等 TCP 超时，或串口被占）。
    /// 取自诊断 RPC——服务端早有这个接口，此前客户端从没调用过。
    /// </remarks>
    public int PendingRouteCount { get; private set; }

    /// <summary>最近一次连接失败的原因，显示在底部状态栏；连上后清空。</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// 自动连接的记账。「连接 / 断开 / 删除 / 改参数」都要在这里留一笔，
    /// 对账据此决定哪些设备该由后台去连。
    /// </summary>
    public RouteAutoConnectTracker AutoConnect => _autoConnect;

    /// <summary>这台设备是不是被人手动断开了（后台不会去连它）。</summary>
    public bool IsRouteHeld (string routeId) => _autoConnect.IsHeld(routeId);

    /// <summary>最近一次从宿主拉到的路由清单。Host 离线时保留快照，卡片仍能画出来。</summary>
    public IReadOnlyList<RouteDto> Routes {
        get { lock (_routesGate) return _routes; }
    }

    /// <summary>后台线程触发；页面必须 InvokeAsync(StateHasChanged)。</summary>
    public event Action? Changed;

    /// <summary>
    /// 某条路由当前是否在线。
    /// </summary>
    /// <remarks>
    /// 状态表里<b>没有</b>该路由时返回 false——未知一律按离线处理。
    /// 反过来（未知按在线）会让刚添加、还没建连接的设备显示成绿灯，
    /// 操作员据此以为可以读写。
    /// </remarks>
    public bool IsRouteOnline (string routeId) =>
        _status.TryGetValue(routeId, out RouteStatusDto? dto) && dto.Online;

    /// <summary>取某条路由的完整状态；未知时返回 null（注意与「已知离线」的区别）。</summary>
    public RouteStatusDto? GetStatus (string routeId) =>
        _status.TryGetValue(routeId, out RouteStatusDto? dto) ? dto : null;


    /// <summary>
    /// 启动健康探测与状态流两个后台循环。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 两个循环职责不同，缺一不可：健康循环回答"宿主还在不在"，
    /// 状态流回答"每条路由通不通"。宿主在线但某台 PLC 掉线是常态。
    /// </para>
    /// <para>
    /// 立即返回已完成的 Task：<see cref="IHostedService.StartAsync"/> 会阻塞应用启动，
    /// 在这里 await 循环会让 Web 服务器永远起不来。
    /// </para>
    /// <para>
    /// 先取旧令牌源的引用再替换、随后释放：支持在切换 Host 地址后重启循环，
    /// 不释放旧的会在每次切换地址时泄漏一个 <see cref="CancellationTokenSource"/>。
    /// </para>
    /// </remarks>
    public Task StartAsync (CancellationToken cancellationToken) {
        CancellationTokenSource previous = _loopCts;
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        previous.Dispose();

        CancellationToken ct = _loopCts.Token;
        _ = Task.Run(() => HealthLoopAsync(ct), ct);
        _ = Task.Run(() => WatchLoopAsync(ct), ct);

        _log.Info("Host", "会话已启动，Hosting.App 内嵌于本进程 " + Address);
        return Task.CompletedTask;
    }

    /// <summary>停止两个后台循环。</summary>
    public async Task StopAsync (CancellationToken cancellationToken) {
        await CancelLoopsAsync().ConfigureAwait(false);
    }

    /// <summary>取消循环并释放 gRPC 客户端。幂等。</summary>
    public async ValueTask DisposeAsync () {
        // 必须幂等——本实例在容器里被登记了两次：
        //   AddSingleton<EngineSession>()                           ← 捕获一次待释放
        //   AddHostedService(sp => sp.GetRequiredService<...>())  ← 工厂返回同一实例，再捕获一次
        // 容器不会去重，关站时同一个对象被释放两遍。第二遍再去 Cancel 已释放的
        // CancellationTokenSource 就会抛 ObjectDisposedException，
        // 表现为关站时冒出一个没人处理的异常。
        //
        // IAsyncDisposable 的契约本就要求可重复调用，所以这里用闸门兜住，
        // 而不是去迁就某种特定的注册写法。
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await CancelLoopsAsync().ConfigureAwait(false);
        _loopCts.Dispose();
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 取消后台循环。CTS 已被释放时视为「循环早就停了」，不再抛出。
    /// </summary>
    /// <remarks>
    /// StopAsync 与 DisposeAsync 都会走到这里，而宿主关站时两者都会被调用，
    /// 顺序与次数由框架决定——这里不能假设自己是第一个。
    /// </remarks>
    private async Task CancelLoopsAsync () {
        try {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        } catch (ObjectDisposedException) {
            // 已释放：循环早已随之结束，没有需要取消的东西
        }
    }

    /// <summary>
    /// 探测宿主健康状态并据此更新会话状态。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 在线时<b>每个节拍都对账</b>（见下方注释与 <see cref="ReconcileAsync"/>）。
    /// 此前这里写的是「只在离线 → 在线的跃迁时对账」，那是改成常驻对账之前的设计，
    /// 留下的 <c>wasOnline</c> 已经没人读了，一并删掉。
    /// </para>
    /// <para>
    /// 对账用弃元不等待：本方法在健康循环的节拍里调用，
    /// 等待对账完成（可能涉及几十台设备的建链）会让健康探测停摆，
    /// 界面上表现为宿主状态灯长时间不更新。
    /// </para>
    /// </remarks>
    public async Task ProbeAsync (CancellationToken ct = default) {
        IHostingClient client = Client;
        var (ok, version, count) = await client.HealthAsync(ct).ConfigureAwait(false);

        // 在线时顺带取诊断：只多一个装配中的路由数，同样只读快照、不碰 PLC
        int pending = 0;
        if (ok) {
            DiagnosticsResultDto diag = await client.GetDiagnosticsAsync(ct).ConfigureAwait(false);
            pending = diag.Ok ? diag.PendingRouteCount : 0;
        }

        Online = ok;
        HostVersion = ok ? version : "--";
        RouteCount = count;
        PendingRouteCount = pending;
        LastError = ok ? string.Empty : "本进程宿主无响应";

        // 每个节拍都对账。看着像"注册风暴"，其实不是：已经在线的设备会被直接跳过，
        // 连不上的按 _autoConnect 退避，被人手动断开的不碰，
        // 真正发起注册的只有"到点该重试的那几台"。
        //
        // 从"只在跃迁时对账"改成常驻，是因为本进程自带宿主——那一次跃迁
        // 一辈子只发生在开机，之后哪怕 PLC 上了电、网线插回去了，也没有人再去连它。
        if (ok)
            _ = ReconcileAsync(ct);

        // 宿主不可达时，所有路由状态一律置为离线——
        // 保留旧的"在线"会让操作员对着绿灯以为还能读写
        if (!ok)
            MarkAllOffline();
        RaiseChanged();
    }

    /// <summary>从宿主重新拉取路由清单。注册 / 注销后由页面显式调用。</summary>
    public async Task RefreshRoutesAsync (CancellationToken ct = default) {
        try {
            PublishRoutes(await Client.QueryRoutesAsync(ct: ct).ConfigureAwait(false));
        } catch (OperationCanceledException) { throw; } catch (Exception ex) {
            _logger.LogWarning(ex, "刷新路由清单失败");
        }
    }

    /// <summary>
    /// 把刚拉到的路由清单发布出去。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="RefreshRoutesAsync"/> 分开，是为了让对账能复用它<b>已经拉到</b>
    /// 的那一份，不必再发一次 QueryRoutes。
    /// <para>
    /// 内容没变就不触发 <see cref="Changed"/>：清单五秒拉一次，绝大多数时候
    /// 一模一样，每次都通知会让所有页面持续重绘。
    /// </para>
    /// </remarks>
    private void PublishRoutes (IReadOnlyList<RouteDto> live) {
        bool changed;
        lock (_routesGate) {
            changed = !SameRoutes(_routes, live);
            if (changed)
                _routes = live.ToList();
        }
        RouteCount = live.Count;
        if (changed)
            RaiseChanged();
    }

    /// <summary>操作员手动触发对账（Host 已在线但部分本地设备未上线路由）。</summary>
    public Task ReconcileNowAsync (CancellationToken ct = default) => ReconcileAsync(ct);

    /// <summary>
    /// 健康探测循环，5 秒一次。
    /// </summary>
    /// <remarks>
    /// 5 秒是权衡：更短会让离线期间的失败日志刷屏，更长则状态灯明显滞后于现实。
    /// 任何异常都不退出循环——宿主可能稍后恢复，
    /// 循环一旦停摆，界面会永久停在最后那一刻的状态且没有任何提示。
    /// </remarks>
    private async Task HealthLoopAsync (CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await ProbeAsync(ct).ConfigureAwait(false);
            } catch (OperationCanceledException) { return; }
            // 关站途中 _loopCts 已被释放：属于正常收尾，不是故障。
            // 若按普通异常记警告并继续，循环会在下一轮 Task.Delay 上再炸一次。
            catch (ObjectDisposedException) { return; } catch (Exception ex) {
                _logger.LogWarning(ex, "健康检查循环异常");
            }

            // Task.Delay 会在令牌上注册回调，CTS 已释放时抛 ObjectDisposedException——
            // 只捕获 OperationCanceledException 的话，这个异常会逃成未观测任务异常
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; } catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>
    /// 全站唯一的路由状态流循环，断线后自动重连。
    /// </summary>
    /// <remarks>
    /// <b>页面禁止各自开 WatchRouteStatus。</b>N 个页面开 N 条流时，
    /// 断线只会让其中一条察觉，其余仍停在最后收到的「在线」状态并把卡片钉死在绿灯上。
    /// 单条流集中维护 <see cref="_status"/>，所有页面读同一份，状态不可能分叉。
    /// </remarks>
    private async Task WatchLoopAsync (CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            IHostingClient client = Client;
            try {
                // 空 routeId = 订阅全部路由，全站共用一条流
                await client.WatchRouteStatusAsync(
                    routeId: string.Empty,
                    onStatus: dto => {
                        _status[dto.RouteId] = dto;
                        RaiseChanged();
                        return Task.CompletedTask;
                    },
                    onDisconnected: () => {
                        MarkAllOffline();
                        RaiseChanged();
                        return Task.CompletedTask;
                    },
                    ct: ct).ConfigureAwait(false);
            } catch (OperationCanceledException) { return; } catch (ObjectDisposedException) {
                // 两种来源都会走到这里：
                //   · 切换地址时旧客户端被释放 —— 应当继续，下一轮用新客户端；
                //   · 关站时 _loopCts 被释放 —— 应当退出。
                // 用取消状态区分：已请求取消就收尾，否则重试。
                if (ct.IsCancellationRequested) return;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "状态流循环异常");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; } catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>
    /// 把本地配置里尚未在 Host 上的路由注册回去。每个健康节拍跑一次。
    /// </summary>
    /// <remarks>
    /// 这是"配好之后打开就能用"的实现处：设备只要在本地配置里，就由它一直去连，
    /// 不需要人到设备页点「连接」。连不上的按 <see cref="_autoConnect"/> 退避，
    /// 上电之后自己会接上。人手动断开的除外，要等人再点「连接」。
    /// </remarks>
    private async Task ReconcileAsync (CancellationToken ct) {
        if (Interlocked.CompareExchange(ref _reconcileGate, 1, 0) != 0)
            return;
        try {
            IReadOnlyList<RouteDto> live = await Client.QueryRoutesAsync(ct: ct).ConfigureAwait(false);
            HashSet<string> present = new(live.Select(r => r.RouteId), StringComparer.OrdinalIgnoreCase);
            bool touched = false;

            IReadOnlyList<WebDeviceRecord> records = _devices.GetAll();

            // 配置里已经没有的设备，它的保持与退避一并忘掉。见 Prune 的说明：
            // 删除流程只保持不忘，由这里兜底
            _autoConnect.Prune(records.Select(r => r.RouteId));

            foreach (WebDeviceRecord rec in records) {
                if (string.IsNullOrWhiteSpace(rec.RouteId)) continue;

                // 已经在线：清掉退避记录，下次掉线时从最短间隔重新开始
                if (present.Contains(rec.RouteId)) {
                    _autoConnect.NoteSuccess(rec.RouteId);
                    continue;
                }

                // 被人手动断开的、还在退避窗口里的，这一拍都不碰
                if (!_autoConnect.IsDue(rec.RouteId)) continue;

                touched = true;
                var (ok, code, msg, _) = await Client.RegisterRouteAsync(
                    rec.RouteId,
                    rec.ProtocolId,
                    rec.TransportKind,
                    rec.Address,
                    rec.Port,
                    rec.Station,
                    rec.SerialPort,
                    rec.BaudRate,
                    rec.MinIoIntervalMs,
                    ct).ConfigureAwait(false);

                // RouteBusy = 这一拍拉清单之后，别处（人点了「连接」）刚把它注册上。
                // 路由已经在了，正是想要的结果，不是失败。
                // 端点被另一台设备占着是 RouteConflict：落进失败分支，照常退避——
                // 当成功的话它永远不在宿主上、又永远不退避，每一拍都去真机上建一次链再回滚
                bool busy = string.Equals(code, "RouteBusy", StringComparison.OrdinalIgnoreCase);

                if (ok && _autoConnect.IsHeld(rec.RouteId)) {
                    // 注册还在路上时人点了「断开」：那一下注销扑了空（路由还没建好），
                    // 等这里注册完成它又在宿主上了。替人把它撤掉，断开才算数
                    await Client.RemoveRouteAsync(rec.RouteId, ct).ConfigureAwait(false);
                    _log.Info("Reconcile", rec.RouteId + " 在自动连接途中被手动断开，已撤回");
                } else if (ok || busy) {
                    int tries = _autoConnect.NoteSuccess(rec.RouteId);
                    if (ok) {
                        _log.Info(
                            "Reconcile",
                            "已连接 " + rec.RouteId + (tries > 0 ? "（自动重试第 " + (tries + 1) + " 次）" : string.Empty));
                    }
                } else {
                    int failures = _autoConnect.NoteFailure(rec.RouteId);
                    if (RouteAutoConnectTracker.ShouldLog(failures)) {
                        _log.Warn(
                            "Reconcile",
                            rec.RouteId + " 连接失败（第 " + failures + " 次，稍后自动重试）: [" + code + "] " + msg);
                    }
                }
            }

            // 清单<b>每一拍都要发布</b>，不能只在本拍动过设备时才发。
            //
            // 对账改成常驻之后，这里曾写成「没动过就不发」——于是稳定运行时
            // _routes 永远停在最后一次注册那一刻。别的路径（操作员点「连接」、
            // 另一个浏览器会话增删设备）改动了路由，这一份就再也追不上，
            // 表现为设备卡右上角徽标写「在线」，下面「宿主」那行却写「未连接」，
            // 同一张卡自相矛盾，MES 页跟着把那台显示成离线。
            //
            // 不必再发一次 QueryRoutes——上面那次拉到的 live 就是最新的。
            // 内容没变时 PublishRoutes 自己会静默返回，不会引起重绘。
            if (touched) {
                // 刚注册过，上面那份 live 已经过期，重新拉一次
                await RefreshRoutesAsync(ct).ConfigureAwait(false);
            } else {
                PublishRoutes(live);
            }
        } catch (OperationCanceledException) { throw; } catch (Exception ex) {
            _log.Warn("Reconcile", "对账失败: " + ex.Message);
        } finally {
            Interlocked.Exchange(ref _reconcileGate, 0);
            RaiseChanged();
        }
    }

    /// <summary>把所有已知路由标记为离线。</summary>
    /// <remarks>
    /// 宿主不可达时调用。逐条改写而非清空字典：清空会让 <see cref="IsRouteOnline"/>
    /// 返回"未知"，页面上那些设备卡片会整个消失，而操作员需要看到它们仍在、只是断了。
    /// </remarks>
    private void MarkAllOffline () {
        foreach (string key in _status.Keys.ToArray()) {
            if (_status.TryGetValue(key, out RouteStatusDto? prev)) {
                _status[key] = prev with { Online = false, ErrorCode = "DISCONNECTED", ErrorMessage = "状态流中断" };
            }
        }
    }

    /// <summary>
    /// 判断两份路由清单在内容上是否一致。
    /// </summary>
    /// <remarks>
    /// 用于抑制无意义的重绘：路由清单每 5 秒拉一次，绝大多数时候完全没变，
    /// 每次都触发 <see cref="Changed"/> 会让所有页面持续重绘。
    /// 只比较影响显示的字段，逐项按序比对——宿主返回的顺序是稳定的。
    /// </remarks>
    private static bool SameRoutes (IReadOnlyList<RouteDto> left, IReadOnlyList<RouteDto> right) {
        if (left.Count != right.Count) return false;
        Dictionary<string, RouteDto> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (RouteDto item in left)
            map[item.RouteId] = item;
        foreach (RouteDto item in right) {
            if (!map.TryGetValue(item.RouteId, out RouteDto? prev) || prev != item) {
                return false;
            }
        }
        return true;
    }

    /// <summary>触发 <see cref="Changed"/>，通知所有订阅页面重绘。</summary>
    /// <remarks>
    /// 在<b>后台线程</b>上触发，订阅方负责切回 UI 线程。
    /// 本类刻意不引用 Blazor 的渲染上下文——那会让它无法在测试或其他宿主里复用。
    /// </remarks>
    private void RaiseChanged () {
        try { Changed?.Invoke(); } catch (Exception ex) { _logger.LogError(ex, "EngineSession.Changed 订阅方异常，已隔离"); }
    }
}
