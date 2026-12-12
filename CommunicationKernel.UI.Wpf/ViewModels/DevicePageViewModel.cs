#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/DevicePageViewModel.cs
// 层级: UI 层 — WPF 设备管理页 ViewModel
// 作用: 设备列表、汇总计数、连接 / 断开 / 编辑 / 删除；View 不持有 IDeviceService。
// 调用链:
//   DevicePage（工具条与卡片按钮直接绑命令）→ DevicePageViewModel
//     → IDeviceService.Add/Update/Remove/ConnectAsync/Disconnect
//       → GrpcDeviceService → HostingClient
//
// 与 Web 端的关系：
//   对应 WebMaster 的 DevicesPage.razor——工具条上「设备 N · 在线 N · 异常 N · 未连接 N」，
//   卡片右下角「连接 / 编辑 / 删除」，删除时问要不要连带删掉它名下的变量。
//
//   此前 WPF 的删除是工具条上的「删除 → 勾选 → 确认删除」多选模式：
//   要删一台得点三下，确认时不告诉删的是什么，名下的变量也不管——
//   它们留在一条已不存在的路由名下，变成变量页里的残留设备。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Views.Pages.Device;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>删除一台设备前要向人确认的内容。</summary>
public sealed class RemoveDeviceAsk {

    /// <summary>设备。</summary>
    public DeviceInfo Device { get; init; }

    /// <summary>名下变量条数。</summary>
    public int VariableCount { get; init; }
}

/// <summary>设备管理页（DevicePage）的 ViewModel。</summary>
public sealed class DevicePageViewModel : ViewModelBase {

    // ============================================================================
    // 私有字段
    // ============================================================================

    /// <summary>设备服务，所有设备增删连断都经它。</summary>
    private readonly IDeviceService _devices;

    /// <summary>
    /// 供界面绑定的设备集合。
    /// </summary>
    /// <remarks>
    /// 集合与失败提示都从这里取，不从 <see cref="_devices"/> 取：
    /// 服务在后台线程发事件，由本模型统一切回 UI 线程。
    /// </remarks>
    private readonly DeviceListModel _list;

    /// <summary>变量表：删设备时数它名下有几条、按需一起删。</summary>
    private readonly IVariableService _vars;

    /// <summary>应用日志记录器，可为 null（此时不记录日志）。</summary>
    private readonly IAppLogger _log;

    /// <summary>
    /// 已确认「连同变量一起删」、正等引擎注销结果的设备。
    /// </summary>
    /// <remarks>
    /// 删设备是异步的：先向引擎注销路由，成功了才从列表里拿掉。注销失败时设备保留——
    /// 这时变量要是已经先删了，人看到的是「删除失败」，却发现变量凭空少了一批。
    /// 所以变量等设备真的从列表里消失那一刻再删，见 <see cref="OnDevicesChanged"/>。
    /// </remarks>
    private readonly HashSet<string> _dropVarsOnRemoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前订阅了 PropertyChanged 的设备；列表重建时逐个退订。</summary>
    private readonly List<DeviceInfo> _watched = new List<DeviceInfo>();

    // ============================================================================
    // 构造函数
    // ============================================================================

    /// <param name="devices">设备管理服务（必须非 null）。</param>
    /// <param name="list">界面绑定的设备集合模型（必须非 null）。</param>
    /// <param name="vars">变量表（必须非 null）。</param>
    /// <param name="logger">可选日志记录器，为 null 时不记录日志。</param>
    public DevicePageViewModel(IDeviceService devices, DeviceListModel list, IVariableService vars, IAppLogger logger = null) {
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _list    = list    ?? throw new ArgumentNullException(nameof(list));
        _vars    = vars    ?? throw new ArgumentNullException(nameof(vars));
        _log     = logger;

        ConnectAllCommand    = new RelayCommand(() => _ = ConnectAllAsync(), () => PendingCount + FaultCount > 0);
        DisconnectAllCommand = new RelayCommand(DisconnectAll, () => _list.Devices.Any(d => !d.IsHeld || d.IsConnected));
        RefreshCommand       = new RelayCommand(Refresh);
        AddCommand           = new RelayCommand(OpenAdd);

        ToggleCommand = new RelayCommand<DeviceInfo>(d => _ = ToggleAsync(d), d => d != null);
        EditCommand   = new RelayCommand<DeviceInfo>(OpenEdit, d => d != null);
        RemoveCommand = new RelayCommand<DeviceInfo>(AskRemove, d => d != null);

        _list.Devices.CollectionChanged += OnDevicesChanged;

        // Add / Update 是即发即忘，失败只能通过此事件让用户看到原因。
        //
        // 订阅 _list 而不是 _devices：服务在后台线程发事件，_list 已经替我们
        // 切回了 UI 线程。直接订服务的话，RequestShowError 会在后台线程弹框，
        // WPF 会当场抛线程异常，而且是在事件处理器里抛——没人接得住。
        _list.OperationFailed += msg => {
            _log?.Error("Device", msg);
            RequestShowError?.Invoke(msg);
        };

        RebuildDisplayList();
    }

    // ============================================================================
    // 公开属性
    // ============================================================================

    /// <summary>
    /// 展示列表：各台设备，末尾一个 <see cref="AddDeviceMarker"/>（虚线「添加设备」卡）。
    /// </summary>
    public ObservableCollection<object> DisplayList { get; } = new ObservableCollection<object>();

    /// <summary>设备总数。</summary>
    public int DeviceCount => _list.Devices.Count;

    /// <summary>在线（状态流报通）的台数。</summary>
    public int OnlineCount => Count(DeviceStatusType.Success);

    /// <summary>
    /// 异常的台数：连过、但现在不通。
    /// </summary>
    /// <remarks>
    /// 与「未连接」分开数：未连接是还没点过连接的正常中间态，点一下就好；
    /// 异常是真故障，要去查线路和 PLC。合成一个「离线 N」，人不知道该做哪件事。
    /// </remarks>
    public int FaultCount => Count(DeviceStatusType.Error) + Count(DeviceStatusType.Warning);

    /// <summary>还没连接的台数。</summary>
    public int PendingCount => Count(DeviceStatusType.Offline);

    /// <summary>正在连接的台数。</summary>
    public int ConnectingCount => Count(DeviceStatusType.Connecting);

    /// <summary>有在线的（汇总条里那一项才显示）。</summary>
    public bool HasOnline => OnlineCount > 0;

    /// <summary>有异常的。</summary>
    public bool HasFault => FaultCount > 0;

    /// <summary>有未连接的。</summary>
    public bool HasPending => PendingCount > 0;

    /// <summary>一台设备都没有（显示空状态）。</summary>
    public bool IsEmpty => _list.Devices.Count == 0;

    // ============================================================================
    // 命令
    // ============================================================================

    /// <summary>连接所有未连接 / 异常的设备。</summary>
    public RelayCommand ConnectAllCommand { get; }

    /// <summary>断开所有已连接 / 连接中的设备。本地配置全部保留。</summary>
    public RelayCommand DisconnectAllCommand { get; }

    /// <summary>刷新：与引擎对账后重建列表。</summary>
    public RelayCommand RefreshCommand { get; }

    /// <summary>打开新增面板。只写本地配置，不需要引擎在线。</summary>
    public RelayCommand AddCommand { get; }

    /// <summary>卡片主按钮：未连接 / 异常时连接，已连接 / 连接中时断开。参数为设备。</summary>
    public RelayCommand<DeviceInfo> ToggleCommand { get; }

    /// <summary>卡片「编辑」。参数为设备。</summary>
    public RelayCommand<DeviceInfo> EditCommand { get; }

    /// <summary>卡片「删除」：先确认。参数为设备。</summary>
    public RelayCommand<DeviceInfo> RemoveCommand { get; }

    // ============================================================================
    // 事件（VM → View）
    // ============================================================================

    /// <summary>请求打开新增面板。</summary>
    public event Action RequestOpenAdd;

    /// <summary>请求打开编辑面板并传入当前设备信息。</summary>
    public event Action<DeviceInfo> RequestOpenEdit;

    /// <summary>请求显示错误消息对话框。</summary>
    public event Action<string> RequestShowError;

    /// <summary>
    /// 删除前向人确认：返回 (是否删, 是否连带删变量)。
    /// </summary>
    /// <remarks>由页面挂上真正的对话框；没挂时（测试）一律不删。</remarks>
    public Func<RemoveDeviceAsk, (bool Ok, bool AlsoVariables)> ConfirmRemove { get; set; }

    // ============================================================================
    // 公开操作
    // ============================================================================

    /// <summary>触发"打开新增面板"事件。</summary>
    public void OpenAdd() => RequestOpenAdd?.Invoke();

    /// <summary>触发"打开编辑面板"事件，并传入目标设备信息。</summary>
    /// <param name="info">目标设备；null 时不打开。</param>
    public void OpenEdit(DeviceInfo info) {
        if (info != null)
            RequestOpenEdit?.Invoke(info);
    }

    /// <summary>
    /// 保存设备（新增或更新）。不抛异常。
    /// </summary>
    /// <param name="info">待保存的设备信息。</param>
    /// <param name="isNew">true = 新增；false = 更新。</param>
    /// <returns>成功为 null；否则是给人看的原因。</returns>
    /// <remarks>
    /// 把原因<b>返回</b>而不是走 <see cref="RequestShowError"/>：那条路会弹框，
    /// 而页面在弹框前会收起编辑面板——填了一屏的参数就此消失，人得从头再录一遍。
    /// 校验没过时面板必须留在原地，错误就地显示。
    /// </remarks>
    public string SaveDevice(DeviceInfo info, bool isNew) {
        if (info == null) return "没有可保存的内容";

        // 名称和协议是 RegisterRoute 的最低要求
        if (string.IsNullOrWhiteSpace(info.Name) || string.IsNullOrWhiteSpace(info.Protocol))
            return "名称和协议不能为空";

        // 连接参数缺一不可，必须在这里拦住。
        //
        // 放过去的话：注册路由时插件会拒绝（串口是「SerialPort name is required」），
        // 而那属于「配置本身有问题」，处理方式是连本地配置一起删掉——
        // 操作员看到的是一句英文报错 + 刚填的一屏全没了，只能凭记忆重录。
        if (IsSerial(info.TransportKind)) {
            if (string.IsNullOrWhiteSpace(info.SerialPort))
                return "串口号不能为空；下拉为空时可直接输入，如 COM3";
        } else {
            if (string.IsNullOrWhiteSpace(info.Ip))
                return "IP 地址不能为空";

            // 端口填 0 会在连接时报「invalid TCP endpoint」，那条信息看不出是端口的问题。
            // 此前表单还会把 0 悄悄换成 502——人以为存的是自己填的数，直到连上另一台设备才发现
            if (info.Port <= 0)
                return "TCP 端口必须大于 0";
        }

        // 和另一台设备指向同一台物理设备：宿主会以 RouteConflict 拒绝，存下来也永远连不上。
        // 口径与引擎的唯一键一致（协议 + 介质 + 地址端口或串口名 + 站号）。引擎仍是最终裁决，
        // 这里只是让人在表单里就看到，而不是保存之后连接时才碰壁
        DeviceInfo twin = _list.Devices.FirstOrDefault(d =>
            d != null
            && !string.Equals(d.Id, info.Id, StringComparison.OrdinalIgnoreCase)
            && SameEndpoint(d, info));
        if (twin != null)
            return "和「" + twin.Name + "」的协议、地址、端口、站号完全相同，两台设备不能指向同一台 PLC";

        try {
            if (isNew) _devices.Add(info);
            else       _devices.Update(info);
            _log?.Info("Device", (isNew ? "新增" : "更新") + "设备: " + info.Name);
            return null;
        } catch (Exception ex) {
            _log?.Error("Device", "保存设备失败", ex);
            return ex.Message;
        }
    }

    /// <summary>
    /// 删除设备（已确认过）。
    /// </summary>
    /// <param name="id">设备 RouteId。</param>
    /// <param name="alsoVariables">设备真的删掉之后，是否连带删掉它名下的变量。</param>
    public void RemoveDevice(string id, bool alsoVariables) {
        if (string.IsNullOrEmpty(id)) return;

        // 这一次的选择覆盖上一次：先前勾过「连同变量」但注销失败、
        // 这次又选了「保留变量」，就不能沿用旧的勾选
        if (alsoVariables) _dropVarsOnRemoved.Add(id);
        else _dropVarsOnRemoved.Remove(id);

        try {
            // 停止状态监听 → 引擎注销路由 → 成功后本地列表与配置一并删除
            _devices.Remove(id);
            _log?.Info("Device", "删除设备: " + id);
        } catch (Exception ex) {
            _dropVarsOnRemoved.Remove(id);
            RequestShowError?.Invoke(ex.Message);
            _log?.Error("Device", "删除设备失败", ex);
        }
    }

    /// <summary>对某台设备的删除确认，数好它名下的变量。</summary>
    /// <param name="info">设备。</param>
    /// <returns>确认内容。</returns>
    public RemoveDeviceAsk BuildRemoveAsk(DeviceInfo info) => new RemoveDeviceAsk {
        Device = info,
        VariableCount = _vars.CountByRoute(info?.Id),
    };

    // ============================================================================
    // 内部操作
    // ============================================================================

    /// <summary>卡片「删除」：问过人再删。</summary>
    /// <param name="info">设备。</param>
    private void AskRemove(DeviceInfo info) {
        if (info == null || string.IsNullOrEmpty(info.Id)) return;

        (bool ok, bool alsoVars) = ConfirmRemove?.Invoke(BuildRemoveAsk(info)) ?? (false, false);
        if (ok) RemoveDevice(info.Id, alsoVars);
    }

    /// <summary>卡片主按钮：通着就断开，不通就连接。</summary>
    /// <param name="info">设备。</param>
    /// <returns>连接任务。</returns>
    private async Task ToggleAsync(DeviceInfo info) {
        if (info == null || string.IsNullOrEmpty(info.Id)) return;

        // 已连接或连接中 → 断开 / 取消
        if (info.IsConnected || info.StatusType == DeviceStatusType.Connecting) {
            _devices.Disconnect(info.Id);
            return;
        }

        info.StatusType  = DeviceStatusType.Connecting;
        info.IsConnected = false;

        try {
            await _devices.ConnectAsync(info.Id, CancellationToken.None).ConfigureAwait(true);
        } catch (Exception ex) {
            info.IsConnected = false;
            info.StatusType  = DeviceStatusType.Error;
            _log?.Error("Device", "连接失败: " + info.Name + " — " + ex.Message, ex);
        }
    }

    /// <summary>连接所有未连接 / 异常的设备（串行，单台失败不影响其他）。</summary>
    /// <returns>连接任务。</returns>
    private async Task ConnectAllAsync() {
        List<DeviceInfo> targets = _list.Devices
            .Where(d => d != null && !d.IsConnected && d.StatusType != DeviceStatusType.Connecting)
            .ToList();

        // 先全部标成「连接中」，让卡片立刻变色，不必等前面那台连完
        foreach (DeviceInfo d in targets) {
            d.StatusType  = DeviceStatusType.Connecting;
            d.IsConnected = false;
        }

        foreach (DeviceInfo d in targets) {
            try {
                await _devices.ConnectAsync(d.Id, CancellationToken.None).ConfigureAwait(true);
            } catch (Exception ex) {
                d.IsConnected = false;
                d.StatusType  = DeviceStatusType.Error;
                _log?.Error("Device", "连接失败: " + d.Name, ex);
            }
        }
    }

    /// <summary>
    /// 断开全部设备，并让后台不再自动去连它们。
    /// </summary>
    /// <remarks>
    /// 连着的、没连着的<b>一律</b>断开：一键断开是为了检修、换线时让上位机松开全部串口与 socket。
    /// 只断连着的那几台的话，眼下没连上、正在后台重试的设备一上电就会被自动连接抢回去。
    /// 与 Web 端「一键断开」同一规则。没连着的设备断开时宿主回 RouteNotFound，按已断开处理，不报错。
    /// </remarks>
    private void DisconnectAll() {
        foreach (DeviceInfo d in _list.Devices.ToList()) {
            if (d == null || string.IsNullOrEmpty(d.Id)) continue;
            _devices.Disconnect(d.Id);
        }
    }

    /// <summary>从服务层重新拉取设备列表并重建 DisplayList。</summary>
    private void Refresh() {
        _devices.Load();
        RebuildDisplayList();
        _log?.Info("Device", "已刷新设备列表");
    }

    /// <summary>设备集合变化：删掉的设备按需带走变量，然后重建展示列表。</summary>
    /// <param name="sender">设备集合。</param>
    /// <param name="e">变化参数。</param>
    private void OnDevicesChanged(object sender, NotifyCollectionChangedEventArgs e) {
        if (e.OldItems != null && e.Action != NotifyCollectionChangedAction.Replace) {
            foreach (DeviceInfo gone in e.OldItems.OfType<DeviceInfo>()) {
                if (gone == null || !_dropVarsOnRemoved.Remove(gone.Id)) continue;

                // 设备在引擎上注销成功、已经从列表里拿掉了——这时再删变量
                int n = _vars.RemoveByRoute(gone.Id);
                if (n > 0)
                    _log?.Info("Device", "删除设备 " + gone.Id + "，连带删除 " + n + " 条变量");
            }
        }

        RebuildDisplayList();
    }

    /// <summary>
    /// 重建 DisplayList：设备条目 + 末尾「添加设备」卡；同时重挂状态订阅。
    /// </summary>
    private void RebuildDisplayList() {
        foreach (DeviceInfo d in _watched)
            d.PropertyChanged -= OnDevicePropertyChanged;
        _watched.Clear();

        DisplayList.Clear();
        foreach (DeviceInfo d in _list.Devices) {
            DisplayList.Add(d);
            if (d == null) continue;

            d.PropertyChanged += OnDevicePropertyChanged;
            _watched.Add(d);
        }

        DisplayList.Add(AddDeviceMarker.Instance);

        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(IsEmpty));
        RaiseCounts();
    }

    /// <summary>某台设备状态变了：汇总计数与工具条按钮跟着变。</summary>
    /// <param name="sender">设备。</param>
    /// <param name="e">变化的属性。</param>
    private void OnDevicePropertyChanged(object sender, PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(DeviceInfo.StatusType) || e.PropertyName == nameof(DeviceInfo.IsConnected) || e.PropertyName == nameof(DeviceInfo.IsHeld))
            RaiseCounts();
    }

    /// <summary>通知汇总计数与命令可用性。</summary>
    private void RaiseCounts() {
        OnPropertyChanged(nameof(OnlineCount));
        OnPropertyChanged(nameof(FaultCount));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(ConnectingCount));
        OnPropertyChanged(nameof(HasOnline));
        OnPropertyChanged(nameof(HasFault));
        OnPropertyChanged(nameof(HasPending));

        ConnectAllCommand.RaiseCanExecuteChanged();
        DisconnectAllCommand.RaiseCanExecuteChanged();
    }

    /// <summary>某种状态的台数。</summary>
    /// <param name="type">状态。</param>
    /// <returns>台数。</returns>
    private int Count(DeviceStatusType type) => _list.Devices.Count(d => d != null && d.StatusType == type);

    /// <summary>这台设备走的是不是串口。</summary>
    /// <param name="transportKind">介质标识，取值见编辑面板（Serial / Tcp）。</param>
    /// <returns>是串口则 true；空值按以太网处理，与注册路由时的兜底一致。</returns>
    private static bool IsSerial(string transportKind) =>
        string.Equals(transportKind, "Serial", StringComparison.OrdinalIgnoreCase);

    /// <summary>两台设备是不是指向同一台物理设备。</summary>
    /// <param name="a">一台。</param>
    /// <param name="b">另一台。</param>
    /// <returns>协议、介质、地址端口（串口则为串口名）、站号全部相同则 true。</returns>
    /// <remarks>
    /// 比较一律不分大小写：COM 名与主机名本就不分，协议 ID 大小写不同也不该当成两台。
    /// 站号的取法与注册路由时一致——Station 为空时回落到 StationNo。
    /// </remarks>
    private static bool SameEndpoint(DeviceInfo a, DeviceInfo b) {
        if (!SameText(a.Protocol, b.Protocol)) return false;

        bool serial = IsSerial(a.TransportKind);
        if (serial != IsSerial(b.TransportKind)) return false;
        if (!SameText(StationOf(a), StationOf(b))) return false;

        return serial
            ? SameText(a.SerialPort, b.SerialPort)
            : SameText(a.Ip, b.Ip) && a.Port == b.Port;
    }

    /// <summary>注册路由时实际使用的站号文本。</summary>
    private static string StationOf(DeviceInfo d) =>
        !string.IsNullOrWhiteSpace(d.Station)
            ? d.Station
            : (d.StationNo > 0 ? d.StationNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);

    /// <summary>去空白、不分大小写地比较两段文本；null 与空串视为相同。</summary>
    private static bool SameText(string x, string y) =>
        string.Equals((x ?? string.Empty).Trim(), (y ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
}
