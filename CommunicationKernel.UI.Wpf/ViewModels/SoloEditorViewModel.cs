#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/SoloEditorViewModel.cs
// 层级: UI 层 — WPF MES 监控页的「添加 / 编辑离散设备」
// 作用: 给某条产线挂上一台只监视、不控制的设备（变频器、伺服、温湿度计），
//       并选出卡片上显示哪四条变量。
//
// 为什么入口在 MES 页而不在产线配置页（与 Web 端 Index.razor 一致）：
//   这类设备只在 MES 页显示读数，卡片就在眼前，改哪一台点哪一张；
//   放到产线配置里要先跳页、再找到那条线，而那一页讲的是工艺流编排，
//   离散设备本来就不在工艺流上。
//
// 写的是 LineConfigStore——产线编排的唯一出处，本页不另存一份。
// 注意存储交出来的是内存里那份对象本身：此刻若产线配置页还有没保存的改动，
// 这里的保存会把它们一并写下去。与 Web 端同一语义。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>下拉里的一项：值 + 显示文字。</summary>
public sealed class SoloOption {

    /// <param name="id">值。</param>
    /// <param name="label">显示文字。</param>
    public SoloOption(string id, string label) {
        Id = id ?? "";
        Label = label ?? "";
    }

    /// <summary>值（设备 RouteId 或变量 Id）；空串表示「不选」。</summary>
    public string Id { get; }

    /// <summary>显示文字。</summary>
    public string Label { get; }

    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>卡片上的一个显示格。</summary>
/// <remarks>
/// 下拉绑的是<b>选项对象</b>（<see cref="Selected"/>）而不是变量 Id 字符串：
/// 选项列表一重建，下拉框就丢了选中项、把 SelectedValue 置空；再把同一个空串
/// 赋回去，下拉框不一定认，于是格子一直空着，连「— 不显示 —」都不显示。
/// 绑对象的话，每次重建都是新实例，引用一变，下拉框必然重新选中。
/// </remarks>
public sealed class SoloField : ViewModelBase {

    /// <summary>可选项（与编辑器共用同一个集合）。第一项是「— 不显示 —」。</summary>
    private readonly IList<SoloOption> _options;

    /// <summary><see cref="Selected"/> 的后备字段。</summary>
    private SoloOption _selected;

    /// <param name="index">第几格，从 1 起。</param>
    /// <param name="options">可选项。</param>
    public SoloField(int index, IList<SoloOption> options) {
        Index = index;
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>第几格，从 1 起。</summary>
    public int Index { get; }

    /// <summary>格名，形如「字段 1」。</summary>
    public string Label => "字段 " + Index;

    /// <summary>下拉里选中的那一项。</summary>
    public SoloOption Selected {
        get => _selected;
        set {
            if (SetField(ref _selected, value))
                OnPropertyChanged(nameof(VariableId));
        }
    }

    /// <summary>
    /// 选中的变量 Id；空串表示这一格不显示。
    /// </summary>
    /// <remarks>赋一个不在当前选项里的 Id（例如变量已被删除）等同于「不显示」。</remarks>
    public string VariableId {
        get => _selected?.Id ?? "";
        set => Selected = _options.FirstOrDefault(o => o.Id == (value ?? "")) ?? NoneOption();
    }

    /// <summary>置为「不显示」。选项列表刚重建过时必须调它，见类说明。</summary>
    public void Clear() => Selected = NoneOption();

    /// <summary>当前列表里的「— 不显示 —」那一项。</summary>
    private SoloOption NoneOption() => _options.FirstOrDefault(o => o.Id.Length == 0);
}

/// <summary>「添加 / 编辑离散设备」弹窗的 ViewModel。</summary>
public sealed class SoloEditorViewModel : ViewModelBase {

    /// <summary>卡片版式就是两行两列，固定四格。</summary>
    /// <remarks>
    /// 定长而不是可变列表：用列表的话「删掉第二个」之后剩下的会往前挤，
    /// 与卡片上的格位对不上。
    /// </remarks>
    public const int FieldCount = 4;

    /// <summary>产线编排。</summary>
    private readonly LineConfigStore _lines;

    /// <summary>设备清单（本地配置），取名称、协议与连接。</summary>
    private readonly IDeviceService _devices;

    /// <summary>变量表，取可选的显示字段。</summary>
    private readonly IVariableService _vars;

    /// <summary><see cref="SelectedRouteId"/> 的后备字段。</summary>
    private string _selectedRouteId = "";

    /// <param name="lines">产线编排。</param>
    /// <param name="devices">设备服务。</param>
    /// <param name="vars">变量表。</param>
    public SoloEditorViewModel(LineConfigStore lines, IDeviceService devices, IVariableService vars) {
        _lines = lines ?? throw new ArgumentNullException(nameof(lines));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _vars = vars ?? throw new ArgumentNullException(nameof(vars));

        for (int i = 1; i <= FieldCount; i++)
            Fields.Add(new SoloField(i, VariableOptions));
    }

    // ============================================================================
    // 状态
    // ============================================================================

    /// <summary>所属产线 Id。</summary>
    public string LineId { get; private set; } = "";

    /// <summary>正在编辑的设备 RouteId；空串表示新增。</summary>
    public string EditingRouteId { get; private set; } = "";

    /// <summary>是不是编辑已有的那台。</summary>
    public bool IsEditing => EditingRouteId.Length > 0;

    /// <summary>设备下拉能不能改：编辑时锁定——换设备等于删一台加一台，四个字段也全得重选。</summary>
    public bool CanChangeDevice => !IsEditing;

    /// <summary>弹窗标题。</summary>
    public string Title => IsEditing ? "编辑离散设备" : "添加离散设备";

    /// <summary>标题下那行产线名。</summary>
    public string LineName {
        get {
            LineInfo line = _lines.Get(LineId);
            if (line == null) return "";
            return string.IsNullOrWhiteSpace(line.Name) ? line.Id : line.Name;
        }
    }

    /// <summary>可选设备：本线还没用到的那些；编辑时把自己放在最前面。</summary>
    public ObservableCollection<SoloOption> Candidates { get; } = new ObservableCollection<SoloOption>();

    /// <summary>一台可选设备都没有（新增时才有意义）。</summary>
    public bool NoCandidates => !IsEditing && Candidates.Count == 0;

    /// <summary>所选设备的变量，第一项是「— 不显示 —」。</summary>
    public ObservableCollection<SoloOption> VariableOptions { get; } = new ObservableCollection<SoloOption>();

    /// <summary>四个显示格。</summary>
    public ObservableCollection<SoloField> Fields { get; } = new ObservableCollection<SoloField>();

    /// <summary>
    /// 选中的设备。
    /// </summary>
    /// <remarks>
    /// 换设备必须清空四格：它们是<b>上一台设备</b>的变量 Id，
    /// 留着的话下拉里选不中（不在新设备的变量里），保存下去就是一张显示别人读数的卡。
    /// </remarks>
    public string SelectedRouteId {
        get => _selectedRouteId;
        set {
            if (!SetField(ref _selectedRouteId, value ?? "")) return;

            // 先换选项、再清空：顺序反过来的话，清空时下拉还挂着旧列表，列表一换又丢了选中项
            RebuildVariableOptions();
            foreach (SoloField f in Fields) f.Clear();
            OnPropertyChanged(nameof(CanSave));
        }
    }

    /// <summary>选了设备才能保存。</summary>
    public bool CanSave => _selectedRouteId.Length > 0;

    // ============================================================================
    // 打开 / 保存 / 移除
    // ============================================================================

    /// <summary>
    /// 为某条线打开弹窗。
    /// </summary>
    /// <param name="lineId">产线 Id。</param>
    /// <param name="routeId">要编辑的设备 RouteId；null 或空串表示新增。</param>
    public void Begin(string lineId, string routeId) {
        LineId = lineId ?? "";
        EditingRouteId = routeId ?? "";

        RebuildCandidates();

        // 直接写后备字段：走属性的话会触发「换设备清空四格」
        _selectedRouteId = EditingRouteId;
        RebuildVariableOptions();

        foreach (SoloField f in Fields) f.Clear();

        // 编辑时回填已选字段；超出四个的忽略——卡片本来也只画四格
        SoloDeviceInfo existing = Find(EditingRouteId);
        if (existing != null) {
            for (int i = 0; i < Math.Min(FieldCount, existing.FieldVariableIds.Count); i++)
                Fields[i].VariableId = existing.FieldVariableIds[i] ?? "";
        }

        OnPropertyChanged(string.Empty);
    }

    /// <summary>保存并落盘。</summary>
    /// <returns>成功为 null；否则是给人看的原因。</returns>
    /// <remarks>
    /// 经存储原子地改：拷一份、改拷贝、换上去。不能直接改 <c>_lines.Get</c> 拿到的对象——
    /// 那是 MES 监控与下发正在读的已保存配置，下发的保持循环还在后台线程上遍历它。
    /// 「已经在本线上了」的检查也在同一次更新里做：弹窗开着的这段时间里，
    /// 同一台设备可能已被别处加进本线，先查后改的话两步之间就是一个窗口。
    /// </remarks>
    public string Save() {
        if (_lines.Get(LineId) == null) return "这条产线已经不在了（可能刚在产线配置页被删除）";
        if (_selectedRouteId.Length == 0) return "先选一台设备";

        List<string> fields = Fields.Select(f => f.VariableId).Where(id => id.Length > 0).ToList();
        string editing = EditingRouteId;
        string selected = _selectedRouteId;
        string problem = null;

        bool found = _lines.UpdateLine(LineId, line => {
            SoloDeviceInfo existing = editing.Length == 0
                ? null
                : line.Solo.FirstOrDefault(s => Same(s.RouteId, editing));

            if (existing != null) {
                existing.FieldVariableIds = fields;
                return;
            }

            if (line.Stations.Any(s => Same(s.RouteId, selected)) || line.Solo.Any(s => Same(s.RouteId, selected))) {
                problem = "这台设备已经在本线上了";
                return;
            }

            line.Solo.Add(new SoloDeviceInfo { RouteId = selected, FieldVariableIds = fields });
        });

        return found ? problem : "这条产线已经不在了（可能刚在产线配置页被删除）";
    }

    /// <summary>
    /// 把这台设备移出本线。
    /// </summary>
    /// <returns>成功为 null；否则是原因。</returns>
    /// <remarks>
    /// 只解除「归属这条线」，不动设备本身——设备管理里那条记录、
    /// 它的变量与轮询都照旧。删设备是另一页的事。
    /// </remarks>
    public string Remove() {
        if (Find(EditingRouteId) == null) return "这台设备已经不在本线上了";

        return _lines.RemoveSolo(LineId, EditingRouteId) ? null : "这台设备已经不在本线上了";
    }

    // ============================================================================
    // 私有
    // ============================================================================

    /// <summary>
    /// 重建可选设备。
    /// </summary>
    /// <remarks>
    /// 已在工艺流上的排除掉——同一台设备既是工站又是离散设备的话，
    /// 一屏上会出现两张卡画着同一个值，而其中一张不参与报警与控制。
    /// </remarks>
    private void RebuildCandidates() {
        Candidates.Clear();

        LineInfo line = _lines.Get(LineId);
        if (line == null) return;

        HashSet<string> used = new HashSet<string>(
            line.Stations.Select(s => s.RouteId).Concat(line.Solo.Select(s => s.RouteId)),
            StringComparer.OrdinalIgnoreCase);

        List<DeviceInfo> all = _devices.Snapshot()
            .Select(i => i?.Device)
            .Where(d => d != null && !string.IsNullOrEmpty(d.Id))
            .ToList();

        if (IsEditing) {
            DeviceInfo self = all.FirstOrDefault(d => Same(d.Id, EditingRouteId));
            Candidates.Add(self != null
                ? new SoloOption(self.Id, DeviceLabel(self))
                : new SoloOption(EditingRouteId, EditingRouteId + "（设备已删除）"));
        }

        foreach (DeviceInfo d in all.Where(d => !used.Contains(d.Id)))
            Candidates.Add(new SoloOption(d.Id, DeviceLabel(d)));
    }

    /// <summary>按所选设备重建变量下拉。</summary>
    private void RebuildVariableOptions() {
        VariableOptions.Clear();
        VariableOptions.Add(new SoloOption("", "— 不显示 —"));

        if (_selectedRouteId.Length == 0) return;

        foreach (VariableItem v in _vars.Variables.Where(v => v != null && Same(v.DeviceId, _selectedRouteId))) {
            string unit = string.IsNullOrWhiteSpace(v.Unit) ? "" : " · " + v.Unit;
            VariableOptions.Add(new SoloOption(v.Id, v.Name + " · " + v.Address + unit));
        }
    }

    /// <summary>按 RouteId 在当前线里找那台离散设备。</summary>
    private SoloDeviceInfo Find(string routeId) {
        if (string.IsNullOrEmpty(routeId)) return null;
        return _lines.Get(LineId)?.Solo.FirstOrDefault(s => Same(s.RouteId, routeId));
    }

    /// <summary>设备下拉里的一行：名称 · 协议 · 连接。</summary>
    private static string DeviceLabel(DeviceInfo d) =>
        (string.IsNullOrWhiteSpace(d.Name) ? d.Id : d.Name) + " · " + d.Protocol + " · " + d.Endpoint;

    /// <summary>RouteId 比较，不区分大小写。</summary>
    private static bool Same(string a, string b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
}
