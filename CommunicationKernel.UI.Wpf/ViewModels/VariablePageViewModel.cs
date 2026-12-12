#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/VariablePageViewModel.cs
// 层级: UI 层 — WPF 变量配置页 ViewModel
// 作用: 封装设备选中、变量 CRUD、批量添加与协议写入；Popup 仍由页面处理。
// 调用链:
//   VariableConfigPage → VariablePageViewModel
//     → IVariableService.Add/Update/Remove/WriteAsync
//       → LocalVariableStore → HostingClient
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>
/// 变量配置页（VariableConfigPage）的 ViewModel。
/// 负责设备选中状态、变量 CRUD、批量添加、协议写入；
/// 不碰 Popup / Visibility——由 <c>VariableConfigPage</c> 处理。
/// </summary>
public sealed class VariablePageViewModel : ViewModelBase {

    // ============================================================================
    // 私有字段
    // ============================================================================

    /// <summary>变量服务，变量的增删改查都经它。</summary>
    private readonly IVariableService _variables;
    /// <summary>设备服务，用于取当前设备信息与校验选中。</summary>
    /// <summary>
    /// 界面绑定的设备集合。
    /// </summary>
    /// <remarks>
    /// 本页只读设备列表（选设备、查字节序），不做任何增删连断，
    /// 因此持有列表模型而非 <c>IDeviceService</c>——少一条依赖就少一处能误用的入口。
    /// </remarks>
    private readonly DeviceListModel _devices;
    /// <summary>应用日志记录器，可为 null（此时不记录日志）。</summary>
    private readonly IAppLogger       _log;

    /// <summary>
    /// 轮询服务，用于「读」按钮的单次读取。可为 null（测试里不注入）。
    /// </summary>
    /// <remarks>
    /// 单次读走轮询服务而不是变量存储：解码（字节序、小数位换算）与回填必须
    /// 与轮询共用同一份实现，另写一份会让手动读和轮询读给出不同的值。
    /// </remarks>
    private readonly VariablePollingService _poller;

    /// <summary><see cref="SelectedDeviceId"/> 的后备字段。</summary>
    private string _selectedDeviceId;
    private readonly Dictionary<string, VariableWriteState> _writes = new();

    internal VariableWriteState WriteStateFor(string id)
    {
        if (!_writes.TryGetValue(id, out var state))
            _writes.Add(id, state = new VariableWriteState());
        return state;
    }


    // ============================================================================
    // 公开属性
    // ============================================================================

    /// <summary>供页面给子控件属性注入。</summary>
    public IVariableService VariableService => _variables;

    /// <summary>供页面给子控件属性注入（子控件只读设备列表）。</summary>
    public DeviceListModel DeviceList => _devices;

    /// <summary>左侧当前选中的设备 Id。</summary>
    public string SelectedDeviceId {
        get => _selectedDeviceId;
        private set => SetField(ref _selectedDeviceId, value);
    }

    // ============================================================================
    // 事件（VM → View）
    // ============================================================================

    /// <summary>请求页面刷新变量表和左侧设备列表。</summary>
    public event Action RequestRefresh;

    /// <summary>请求页面弹出主题 Info 框：(标题, 正文)。</summary>
    public event Action<string, string> RequestShowInfo;

    // ============================================================================
    // 构造函数
    // ============================================================================

    /// <param name="variables">变量管理服务（必须非 null）。</param>
    /// <param name="devices">界面绑定的设备集合模型（必须非 null）。</param>
    /// <param name="logger">可选日志记录器，为 null 时不记录日志。</param>
    public VariablePageViewModel(
        IVariableService variables,
        DeviceListModel  devices,
        IAppLogger       logger = null,
        VariablePollingService poller = null) {
        // 变量服务与设备列表必填；日志器与轮询服务可空
        _variables = variables ?? throw new ArgumentNullException(nameof(variables));
        _devices   = devices   ?? throw new ArgumentNullException(nameof(devices));
        _log       = logger;
        _poller    = poller;
    }

    // ============================================================================
    // 公开操作
    // ============================================================================

    /// <summary>更新当前选中设备。</summary>
    public void SelectDevice(string deviceId) {
        // 记录左侧列表选中的 RouteId，后续 CRUD 都挂到这台设备
        SelectedDeviceId = deviceId;
    }

    /// <summary>
    /// 未选设备时弹出提示并返回 false；
    /// 已选设备时返回 true，调用方可继续操作。
    /// </summary>
    public bool EnsureDeviceSelected() {
        // 已选设备则允许继续新增/批量添加
        if (!string.IsNullOrEmpty(SelectedDeviceId))
            return true;

        // 提示用户先选择设备
        RaiseInfo("提示", "请先选择左侧设备");
        return false;
    }

    /// <summary>
    /// 当前选中设备的协议标识（对应 RouteDto.ProtocolId）；未选中或查不到时返回空串。
    /// </summary>
    /// <remarks>
    /// 只供编辑弹层决定地址栏下面说什么用。地址本身一律原样下发，UI 不解析协议格式。
    /// </remarks>
    public string GetSelectedDeviceProtocol() {
        if (string.IsNullOrEmpty(SelectedDeviceId))
            return "";

        DeviceInfo d = _devices.Devices
            .FirstOrDefault(x => x != null && x.Id == SelectedDeviceId);

        return d?.Protocol ?? "";
    }

    /// <summary>
    /// 当前设备显示标题：名称 · 型号。
    /// 未选中设备时返回空字符串。
    /// </summary>
    public string GetSelectedDeviceTitle() {
        // 未选中则标题栏留空
        if (string.IsNullOrEmpty(SelectedDeviceId))
            return "";

        // 在设备列表中查找当前选中设备
        DeviceInfo d = _devices.Devices
            .FirstOrDefault(x => x != null && x.Id == SelectedDeviceId);
        if (d == null)
            return "";

        // 名称优先，无名称则用 Id；有型号时拼接
        string name = string.IsNullOrEmpty(d.Name) ? d.Id : d.Name;
        return string.IsNullOrEmpty(d.Model) ? name : (name + " · " + d.Model);
    }

    /// <summary>当前设备下的变量条数。</summary>
    public int CountCurrentVariables() {
        // 未选中设备时计数为 0
        if (string.IsNullOrEmpty(SelectedDeviceId))
            return 0;
        // 只统计挂在当前 RouteId 下的变量
        return _variables.Variables.Count(
            v => v != null && v.DeviceId == SelectedDeviceId);
    }

    /// <summary>
    /// 保存单条变量（新增或更新）。
    /// <paramref name="item"/> 的 DeviceId 若为空则补当前选中设备。
    /// 校验失败或操作异常时通过 <see cref="RequestShowInfo"/> 通知页面。
    /// </summary>
    /// <param name="item">编辑面板给出的变量；更新时只认表单上有的几项，见 <see cref="VariableItem.EditedBy"/>。</param>
    /// <param name="isNew">true = 新增；false = 更新。</param>
    public void SaveVariable(VariableItem item, bool isNew) {
        // 空对象无法入库
        if (item == null) return;

        if (isNew) {
            // 编辑面板未填 DeviceId 时补当前选中设备
            if (string.IsNullOrEmpty(item.DeviceId))
                item.DeviceId = SelectedDeviceId;

            // 仍无设备则无法确定读写目标路由
            if (string.IsNullOrEmpty(item.DeviceId)) {
                RaiseInfo("提示", "请先选择左侧设备");
                return;
            }
        }

        try {
            if (isNew) {
                _variables.Add(item);
            } else {
                // 在原变量上改表单管的那几项：拿表单对象整条替换的话，
                // 轮询开关、扫描周期、小数位、模板标记全会回到默认值。
                // 设备也由原变量决定，不看左侧此刻选中的是哪台
                VariableItem current = _variables.Variables.FirstOrDefault(v => v != null && v.Id == item.Id);
                if (current == null) {
                    RaiseInfo("保存失败", "这条变量已被删除（可能是模板同步或删除设备时连带删掉的）");
                    return;
                }
                _variables.Update(current.EditedBy(item));
            }

            // 通知页面刷新变量表
            RequestRefresh?.Invoke();
        } catch (Exception ex) {
            _log?.Warn("Variable", "保存失败: " + ex.Message);
            RaiseInfo("保存失败", ex.Message);
        }
    }

    /// <summary>删除指定 Id 的变量。</summary>
    public bool DeleteVariable(string id) {
        var variable = _variables.Variables.FirstOrDefault(v => v.Id == id);
        if (variable == null || variable.FromTemplate) return false;
        try {
            _variables.Remove(id);
            _writes.Remove(id);
            RequestRefresh?.Invoke();
            return true;
        } catch (Exception ex) {
            _log?.Warn("Variable", "删除失败: " + ex.Message);
            RaiseInfo("删除失败", ex.Message);
            return false;
        }
    }

    /// <summary>批量添加变量，统一挂到当前选中设备。</summary>
    public void SaveBatch(IList<VariableItem> items) {
        // 无条目或未选设备则忽略
        if (items == null || string.IsNullOrEmpty(SelectedDeviceId)) return;

        try {
            foreach (VariableItem v in items) {
                if (v == null) continue;
                // 批量添加一律归属当前左侧选中设备
                v.DeviceId = SelectedDeviceId;
                _variables.Add(v);
            }
            RequestRefresh?.Invoke();
        } catch (Exception ex) {
            _log?.Warn("Variable", "批量添加失败: " + ex.Message);
            RaiseInfo("批量添加失败", ex.Message);
        }
    }

    /// <summary>
    /// 读取某个变量一次。
    /// </summary>
    /// <param name="variableId">目标变量 Id。</param>
    /// <remarks>
    /// 结果不弹框：成败都会经轮询服务的 ValueUpdated 回填到那一行的
    /// 「当前值」与「刷新」两列——读失败时该格转红并带上错误文本。
    /// 为一次读取弹一个模态框，在逐条点读时会变成连续的打断。
    /// </remarks>
    public Task<bool> ReadVariableAsync(string variableId) =>
        _poller?.ReadOnceAsync(variableId, CancellationToken.None) ?? Task.FromResult(false);

    public async Task WriteVariableAsync(string variableId, string writeText) {
        if (string.IsNullOrWhiteSpace(variableId)) return;
        var state = WriteStateFor(variableId);
        if (!state.TryBegin()) return;

        string kind = "error", message = "写入失败";
        try {
            var variable = _variables.Variables.FirstOrDefault(v => v.Id == variableId);
            if (variable == null || !variable.CanWrite) {
                message = variable == null ? "变量已删除" : "只读变量无法写入";
                return;
            }

            object value = writeText ?? "";
            if (!VariableScale.ConvertsOnWrite(variable.DataType, variable.Decimals)
                && !ValueParser.TryParse(variable.DataType, writeText, out value, out string parseError)) {
                message = "写入失败 · " + (parseError ?? "格式不正确");
                return;
            }

            var result = await _variables.WriteAsync(variableId, value, CancellationToken.None);
            if (result.Success) {
                kind = "ok";
                message = "已写入 · " + writeText;
                if (state.Draft == writeText) state.Draft = "";
            } else {
                // 未收到完整回执时设备可能已经执行过，保留草稿供人核对。
                bool hostReportedUnknown = result.ErrorMessage?.Contains("结果未知") == true;
                bool unknown = hostReportedUnknown || (result.ErrorCode ?? "").ToUpperInvariant() is
                    "TIMEOUT" or "RPC_ERROR" or "TRANSPORTIOERROR" or "TRANSPORTUNAVAILABLE" or "CANCELLED" or "UNKNOWN";
                kind = unknown ? "unknown" : "error";
                string error = VariablePollingService.IoError(result.ErrorCode, result.ErrorMessage);
                if (hostReportedUnknown) message = result.ErrorMessage;
                else if (error == VariablePollingService.RawChannelInUse) message = error;
                else message = (unknown ? "结果未知，请核对设备" : "写入失败") + " · " + error;
            }
        } catch (Exception ex) {
            kind = "unknown";
            message = "结果未知，请核对设备 · " + ex.Message;
        } finally {
            state.Complete(kind, message);
        }
    }

    private void RaiseInfo(string title, string message) =>
        RequestShowInfo?.Invoke(title, message ?? "");
}
