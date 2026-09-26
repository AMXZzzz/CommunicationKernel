#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/TemplatePageViewModel.cs
// 层级: UI 层 — WPF 寄存器模板页 ViewModel
// 作用: 维护设备功能槽（名称 / 类型 / 读写 / 小数位 / 备注），以及模板之间的引用；
//       并把展开后的清单同步到某台设备的变量表。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Components/Pages/TemplatesPage.razor。
//   两端各一份实现，规则逐条一致。
//
// 模板里没有地址：
//   地址是每一台设备各自的，同型号设备装在不同产线上，寄存器起始地址往往不同。
//   模板负责「该有哪些条」，地址在变量表按设备逐条填。
//
// 关于绑定：
//   与产线配置页同一套做法——DeviceTemplate / TemplateSlot 是序列化模型，
//   不实现 INotifyPropertyChanged。TwoWay 写回 POCO，写完调 Touch() 重算摘要。
//   结构变了（增删槽位 / 增删引用 / 换模板）走 Rebuild()。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;

using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.Services;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>
/// 寄存器模板页 ViewModel。
/// </summary>
/// <remarks>单例：模板库是全局状态。</remarks>
public sealed class TemplatePageViewModel : ViewModelBase, IDisposable {

    // =========================================================================
    // 依赖
    // =========================================================================

    /// <summary>模板库。</summary>
    private readonly TemplateStore _store;

    /// <summary>变量表，同步的目的地。</summary>
    private readonly LocalVariableStore _vars;

    /// <summary>设备表，供「同步到哪台设备」的下拉使用。</summary>
    private readonly IDeviceService _devices;

    /// <summary>应用日志。</summary>
    private readonly IAppLogger _log;

    /// <summary>日志分类名。</summary>
    private const string Cat = "模板";

    /// <summary>是否已释放。</summary>
    private bool _disposed;

    /// <param name="store">模板库。</param>
    /// <param name="vars">变量表。</param>
    /// <param name="devices">设备表。</param>
    /// <param name="log">应用日志。</param>
    public TemplatePageViewModel(
        TemplateStore store,
        LocalVariableStore vars,
        IDeviceService devices,
        IAppLogger log = null) {

        _store = store;
        _vars = vars;
        _devices = devices;
        _log = log;

        AddTemplateCommand = new RelayCommand(AddTemplate);
        RemoveTemplateCommand = new RelayCommand(RemoveTemplate, () => Selected != null);
        SaveCommand = new RelayCommand(Save);

        AddSlotCommand = new RelayCommand(AddSlot, () => Selected != null);
        RemoveSlotCommand = new RelayCommand<TemplateSlot>(RemoveSlot);
        MoveSlotUpCommand = new RelayCommand<TemplateSlot>(s => MoveSlot(s, -1));
        MoveSlotDownCommand = new RelayCommand<TemplateSlot>(s => MoveSlot(s, +1));

        AddIncludeCommand = new RelayCommand(AddInclude, CanAddInclude);
        RemoveIncludeCommand = new RelayCommand<IncludeItem>(RemoveInclude);

        SyncCommand = new RelayCommand(Sync, CanSync);

        _store.Changed += OnStoreChanged;
        _devices.DevicesChanged += OnDevicesChanged;
        _devices.DeviceUpserted += OnDeviceUpserted;
        _devices.DeviceRemoved += OnDeviceRemoved;

        ReloadTemplates();
        ReloadDevices();
    }

    // =========================================================================
    // 模板列表
    // =========================================================================

    /// <summary>全部模板，左栏绑定这里。</summary>
    public ObservableCollection<TemplateItem> Templates { get; } =
        new ObservableCollection<TemplateItem>();

    /// <summary>当前选中的模板。</summary>
    private DeviceTemplate _selected;

    /// <summary>当前选中的模板；未选时为 null。</summary>
    public DeviceTemplate Selected {
        get => _selected;
        set {
            if (!SetProperty(ref _selected, value)) return;

            // 换模板之后「可以引用谁」整套都变了——候选里要排除自己，
            // 还要排除任何会成环的。留着上一份的话，选下去会被拒，
            // 而界面上那一项看起来完全正常
            _includeCandidateId = "";
            OnPropertyChanged(nameof(IncludeCandidateId));

            RefreshAll();
        }
    }

    /// <summary>有没有模板。</summary>
    public bool HasTemplates => Templates.Count > 0;

    /// <summary>没有模板时显示引导区。</summary>
    public Visibility EmptyVisibility => HasTemplates ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>有模板时才显示主体。</summary>
    public Visibility BodyVisibility => HasTemplates ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>选了模板才显示右侧详情。</summary>
    public Visibility DetailVisibility =>
        Selected != null ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 引用
    // =========================================================================

    /// <summary>当前模板引用了哪些模板。</summary>
    public ObservableCollection<IncludeItem> Includes { get; } =
        new ObservableCollection<IncludeItem>();

    /// <summary>
    /// 可以被当前模板引用的模板。
    /// </summary>
    /// <remarks>
    /// 已排除自己、已引用的，以及任何会成环的。让操作员当场看不到「不能选的」，
    /// 比事后在展开时静默截断要好得多——后者的表现是模板莫名少了几个槽位。
    /// </remarks>
    public ObservableCollection<TemplateItem> IncludeCandidates { get; } =
        new ObservableCollection<TemplateItem>();

    /// <summary>「添加引用」下拉里选中的模板 Id。</summary>
    private string _includeCandidateId = "";

    /// <summary>「添加引用」下拉里选中的模板 Id。</summary>
    public string IncludeCandidateId {
        get => _includeCandidateId;
        set {
            if (SetProperty(ref _includeCandidateId, value ?? "")) RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 没有候选可选时的原因。
    /// </summary>
    /// <remarks>
    /// 下拉空着不说原因，人会以为是程序没加载出来。
    /// 「只有这一个模板」和「其余都会成环」是两回事，要分开说。
    /// </remarks>
    public string NoCandidateReason {
        get {
            if (Selected == null) return "";
            if (IncludeCandidates.Count > 0) return "";

            int others = Templates.Count - 1;
            if (others <= 0) return "只有这一个模板，先添加别的模板才能引用";

            int already = Selected.Includes.Count;
            if (already >= others) return "其余模板都已经引用了";

            return "其余模板引用了本模板，再反向引用会成环";
        }
    }

    /// <summary>有原因要说时才显示那一行。</summary>
    public Visibility NoCandidateVisibility =>
        NoCandidateReason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 功能槽
    // =========================================================================

    /// <summary>当前模板自有的功能槽，可就地编辑。</summary>
    public ObservableCollection<TemplateSlot> OwnSlots { get; } =
        new ObservableCollection<TemplateSlot>();

    /// <summary>展开后的完整清单，含来源标注，只读。</summary>
    public ObservableCollection<ResolvedItem> ResolvedSlots { get; } =
        new ObservableCollection<ResolvedItem>();

    /// <summary>数据类型下拉的取值。</summary>
    public IReadOnlyList<VariableDataType> DataTypes { get; } =
        Enum.GetValues(typeof(VariableDataType)).Cast<VariableDataType>().ToList();

    /// <summary>读写方向下拉的取值：值 + 中文名。</summary>
    /// <remarks>
    /// 带上中文名，不直接列枚举：直接列的话下拉里显示的是 ReadWrite / ReadOnly，
    /// 92 宽的框只露出「ReadWrit」，而下面展开结果里同一个值又写成「读写」，一页两种叫法。
    /// 顺序按常用程度排：读写最常见，放第一个。
    /// </remarks>
    public IReadOnlyList<KeyValuePair<VariableAccess, string>> AccessKinds { get; } =
        new[] { VariableAccess.ReadWrite, VariableAccess.ReadOnly, VariableAccess.WriteOnly }
            .Select(a => new KeyValuePair<VariableAccess, string>(a, AccessText(a)))
            .ToList();

    /// <summary>展开结果的摘要，形如「合计 12 项 · 自有 5 · 继承 7」。</summary>
    public string ResolvedSummary {
        get {
            if (Selected == null) return "";

            int own = ResolvedSlots.Count(r => r.IsOwn);
            return "合计 " + ResolvedSlots.Count + " 项 · 自有 " + own
                + " · 继承 " + (ResolvedSlots.Count - own);
        }
    }

    /// <summary>
    /// 被自有定义覆盖掉的继承项提示；没有时为空串。
    /// </summary>
    /// <remarks>
    /// 覆盖是有意设计的（更具体的覆盖更通用的），但必须说出来：
    /// 不说的话，人在被引用的模板里改了「启动」，回来发现这台设备上没生效，
    /// 而两边看起来都配好了。
    /// </remarks>
    public string OverrideNote {
        get {
            if (Selected == null) return "";

            HashSet<string> ownNames = new HashSet<string>(
                Selected.Slots.Select(s => (s.Name ?? "").Trim()).Where(n => n.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            if (ownNames.Count == 0) return "";

            List<string> shadowed = new List<string>();
            foreach (string id in Selected.Includes) {
                foreach (TemplateSlot s in _store.ResolveSlots(id)) {
                    string n = (s.Name ?? "").Trim();
                    if (n.Length > 0 && ownNames.Contains(n) && !shadowed.Contains(n))
                        shadowed.Add(n);
                }
            }

            return shadowed.Count == 0
                ? ""
                : "以下功能的继承定义已被本模板的自有定义覆盖：" + string.Join("、", shadowed);
        }
    }

    /// <summary>有覆盖时才显示那条提示。</summary>
    public Visibility OverrideVisibility =>
        OverrideNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // =========================================================================
    // 同步到变量表
    // =========================================================================

    /// <summary>全部设备，供「同步到哪台」的下拉使用。</summary>
    public ObservableCollection<DeviceChoice> Devices { get; } =
        new ObservableCollection<DeviceChoice>();

    /// <summary>同步目标设备的 RouteId。</summary>
    private string _syncRouteId = "";

    /// <summary>同步目标设备的 RouteId。</summary>
    public string SyncRouteId {
        get => _syncRouteId;
        set {
            if (SetProperty(ref _syncRouteId, value ?? "")) RaiseCanExecuteChanged();
        }
    }

    /// <summary>状态栏提示。</summary>
    private string _status = "尚无修改";

    /// <summary>状态栏提示。</summary>
    public string Status {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>有没有未保存的改动。</summary>
    private bool _dirty;

    /// <summary>有没有未保存的改动。</summary>
    public bool Dirty {
        get => _dirty;
        private set => SetProperty(ref _dirty, value);
    }

    // =========================================================================
    // 命令
    // =========================================================================

    /// <summary>新建模板。</summary>
    public RelayCommand AddTemplateCommand { get; }

    /// <summary>删除当前模板。</summary>
    public RelayCommand RemoveTemplateCommand { get; }

    /// <summary>保存到磁盘。</summary>
    public RelayCommand SaveCommand { get; }

    /// <summary>加一个功能槽。</summary>
    public RelayCommand AddSlotCommand { get; }

    /// <summary>删一个功能槽。</summary>
    public RelayCommand<TemplateSlot> RemoveSlotCommand { get; }

    /// <summary>把一个功能槽往前挪。</summary>
    public RelayCommand<TemplateSlot> MoveSlotUpCommand { get; }

    /// <summary>把一个功能槽往后挪。</summary>
    public RelayCommand<TemplateSlot> MoveSlotDownCommand { get; }

    /// <summary>添加一个引用。</summary>
    public RelayCommand AddIncludeCommand { get; }

    /// <summary>移除一个引用。</summary>
    public RelayCommand<IncludeItem> RemoveIncludeCommand { get; }

    /// <summary>把展开后的清单同步到选中的设备。</summary>
    public RelayCommand SyncCommand { get; }

    // =========================================================================
    // 命令实现
    // =========================================================================

    /// <summary>新建一个模板并选中它。</summary>
    private void AddTemplate() {
        DeviceTemplate t = _store.Add("模板 " + (Templates.Count + 1));

        ReloadTemplates();
        Selected = _store.Get(t.Id);
        Rebuild("已新建模板");
    }

    /// <summary>
    /// 删除当前模板。
    /// </summary>
    /// <remarks>
    /// 调用方（页面）负责先问一句。这里不弹窗——ViewModel 弹 MessageBox
    /// 会让它没法在测试里跑。
    /// </remarks>
    private void RemoveTemplate() {
        DeviceTemplate t = Selected;
        if (t == null) return;

        string name = t.Name.Length > 0 ? t.Name : t.Id;
        _store.Remove(t.Id);

        ReloadTemplates();
        Selected = Templates.Count > 0 ? _store.Get(Templates[0].Id) : null;
        Rebuild("已删除模板「" + name + "」");
    }

    /// <summary>保存到磁盘。</summary>
    private void Save() {
        _store.Save();
        Dirty = false;
        Status = "已保存 " + DateTime.Now.ToString("HH:mm:ss");
    }

    /// <summary>加一个功能槽。</summary>
    private void AddSlot() {
        if (Selected == null) return;

        // 名字留空：界面上那句「新功能」是占位提示（灰字），不是真值。
        // 填成真值的话，人得先把它删掉才能输入自己的名字，而且忘了改就会
        // 在变量表里同步出一批都叫「新功能」的行
        Selected.Slots.Add(new TemplateSlot());
        Rebuild("已加一个功能槽");
    }

    /// <summary>删一个功能槽。</summary>
    /// <param name="s">要删的槽位。</param>
    private void RemoveSlot(TemplateSlot s) {
        if (Selected == null || s == null) return;

        Selected.Slots.Remove(s);
        Rebuild("已删除功能槽");
    }

    /// <summary>把一个功能槽前后挪一位。</summary>
    /// <param name="s">要挪的槽位。</param>
    /// <param name="delta">-1 前移，+1 后移。</param>
    private void MoveSlot(TemplateSlot s, int delta) {
        if (Selected == null || s == null) return;

        int from = Selected.Slots.IndexOf(s);
        if (from < 0) return;

        int to = from + delta;
        if (to < 0 || to >= Selected.Slots.Count) return;

        Selected.Slots.RemoveAt(from);
        Selected.Slots.Insert(to, s);

        Rebuild("已调整功能顺序");
    }

    /// <summary>能不能添加当前选中的那个引用。</summary>
    /// <returns>能则为真。</returns>
    private bool CanAddInclude() {
        if (Selected == null || IncludeCandidateId.Length == 0) return false;

        return IncludeCandidates.Any(c =>
            string.Equals(c.Id, IncludeCandidateId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>添加一个引用。</summary>
    private void AddInclude() {
        if (!CanAddInclude()) return;

        // 候选列表已经排除了成环的，这里再挡一次：候选是上一次刷新时算的，
        // 中间别的地方改过引用的话，那份列表就过期了
        if (_store.WouldCreateCycle(Selected.Id, IncludeCandidateId)) {
            Status = "不能引用：会形成循环引用";
            _log?.Warn(Cat, "拒绝了一次会成环的引用：" + Selected.Name);
            return;
        }

        Selected.Includes.Add(IncludeCandidateId);
        IncludeCandidateId = "";

        Rebuild("已添加引用");
    }

    /// <summary>移除一个引用。</summary>
    /// <param name="item">要移除的引用。</param>
    private void RemoveInclude(IncludeItem item) {
        if (Selected == null || item == null) return;

        Selected.Includes.RemoveAll(
            x => string.Equals(x, item.Id, StringComparison.OrdinalIgnoreCase));

        Rebuild("已移除引用");
    }

    /// <summary>能不能同步：得选了模板、选了设备，且展开后有东西可同步。</summary>
    /// <returns>能则为真。</returns>
    private bool CanSync() =>
        Selected != null && SyncRouteId.Length > 0 && ResolvedSlots.Count > 0;

    /// <summary>
    /// 把展开后的清单同步到选中的设备。
    /// </summary>
    /// <remarks>
    /// 用 <b>展开后</b>的清单，不是 <c>Selected.Slots</c>——后者只有自有那部分，
    /// 直接用会漏掉所有引用进来的功能，而且是静默漏：同步完看起来成功了，
    /// 只是少了几个变量。
    /// </remarks>
    private void Sync() {
        if (!CanSync()) return;

        IReadOnlyList<TemplateSlot> slots = _store.ResolveSlots(Selected.Id);
        int n = _vars.ApplyTemplate(SyncRouteId, Selected.Id, slots);

        string dev = DeviceName(SyncRouteId);

        if (n == 0) {
            // 「一条没变」是个有用的结论，不是失败。不说清楚的话，
            // 人会反复点同步，以为没生效
            Status = dev + " 上的变量已经与模板一致，没有改动";
        } else {
            Status = "已同步到 " + dev + "：" + n + " 条变量新增或更新"
                + "　地址未改动，请到变量配置页按实际接线填写";
        }

        _log?.Info(Cat, "模板「" + Selected.Name + "」同步到 " + dev
            + "：展开 " + slots.Count + " 项，变动 " + n + " 条");
    }

    // =========================================================================
    // 供页面调用
    // =========================================================================

    /// <summary>按 Id 选中一个模板。</summary>
    /// <param name="id">模板 Id。</param>
    /// <remarks>
    /// 左栏列表项是 <see cref="TemplateItem"/>（轻量投影），而本类持有的是
    /// <see cref="DeviceTemplate"/> 本体，两者不是同一个对象，绑不到一起，
    /// 由页面调这个方法转换一次。
    /// </remarks>
    public void SelectById(string id) {
        DeviceTemplate t = _store.Get(id);
        if (t != null) Selected = t;
    }

    /// <summary>在状态栏说一句话，不标脏。</summary>
    /// <param name="what">要说的话。</param>
    /// <remarks>
    /// 导入导出这类操作已经自己落过盘了，不该让页面显示成「有未保存的修改」。
    /// </remarks>
    public void Note(string what) => Status = what ?? "";

    /// <summary>把整个模板库导成 JSON。</summary>
    /// <returns>可直接落盘的 JSON 文本。</returns>
    public string ExportJson() => _store.ExportJson();

    /// <summary>导入模板。</summary>
    /// <param name="json">JSON 文本。</param>
    /// <param name="replace">true = 清空后导入；false = 追加。</param>
    /// <param name="error">失败原因；成功时为 null。</param>
    /// <returns>导入的模板数。</returns>
    public int ImportJson(string json, bool replace, out string error) {
        int n = _store.ImportJson(json, replace, out error);

        if (error == null) {
            ReloadTemplates();
            Dirty = false;
        }

        return n;
    }

    /// <summary>有几个模板引用了指定模板。</summary>
    /// <param name="id">模板 Id。</param>
    /// <returns>引用者数量。</returns>
    /// <remarks>
    /// 删除前要把这个数字摆给人看：那些模板会因此少几个功能，
    /// 而这件事删完再说已经晚了。
    /// </remarks>
    public int CountTemplatesReferencing(string id) {
        if (string.IsNullOrWhiteSpace(id)) return 0;

        return _store.GetAll().Count(t =>
            !string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)
            && t.Includes.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 这次同步会删掉目标设备上几条变量。
    /// </summary>
    /// <returns>将被删除的条数。</returns>
    /// <remarks>
    /// 被删的是「由模板生成、而模板里已经没有对应功能」的那些。
    /// 它们上面可能已经填好地址了，删掉就得重填——所以同步前要先报个数。
    /// <para>
    /// 这里只数不删：真正的删除在 <see cref="LocalVariableStore.ApplyTemplate"/> 里，
    /// 判据必须与那边完全一致，否则报出来的数字和实际删的对不上。
    /// </para>
    /// </remarks>
    public int CountVariablesToRemove() {
        if (Selected == null || SyncRouteId.Length == 0) return 0;

        HashSet<string> names = new HashSet<string>(
            _store.ResolveSlots(Selected.Id)
                .Select(s => (s.Name ?? "").Trim())
                .Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        return _vars.Variables.Count(v =>
            string.Equals(v.DeviceId, SyncRouteId, StringComparison.OrdinalIgnoreCase)
            && v.FromTemplate
            && !names.Contains(v.Name));
    }

    // =========================================================================
    // 刷新
    // =========================================================================

    /// <summary>
    /// 界面改了某个字段之后调这个（轻量）。
    /// </summary>
    /// <param name="what">状态栏要显示的一句话。</param>
    /// <remarks>
    /// 与产线配置页同理：<b>不重建</b> OwnSlots——那个集合里装着输入框，
    /// 而本方法在每次编辑之后都会调，重建等于把用户正在打字的那个框换掉。
    /// </remarks>
    public void Touch(string what = null) {
        Dirty = true;
        Status = what ?? "有未保存的修改";

        // 展开结果是只读展示，重建无害，而且改一个名字就要跟着变
        RebuildResolved();
        RefreshSummaries();
    }

    /// <summary>结构变了之后调这个：连同自有槽位与引用一起重建。</summary>
    /// <param name="what">状态栏要显示的一句话。</param>
    private void Rebuild(string what = null) {
        Dirty = true;
        Status = what ?? "有未保存的修改";
        RefreshAll();
    }

    /// <summary>重算全部派生显示。</summary>
    private void RefreshAll() {
        RebuildOwnSlots();
        RebuildIncludes();
        RebuildCandidates();
        RebuildResolved();
        RefreshSummaries();
    }

    /// <summary>只重算摘要与可见性。</summary>
    private void RefreshSummaries() {
        OnPropertyChanged(nameof(ResolvedSummary));
        OnPropertyChanged(nameof(OverrideNote));
        OnPropertyChanged(nameof(OverrideVisibility));
        OnPropertyChanged(nameof(NoCandidateReason));
        OnPropertyChanged(nameof(NoCandidateVisibility));
        OnPropertyChanged(nameof(HasTemplates));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(BodyVisibility));
        OnPropertyChanged(nameof(DetailVisibility));

        // 左栏的副标题跟着展开结果变：一个纯引用组合而成的模板，
        // 只列自有槽位会显示成「空模板」，而它同步下去其实会生成一堆变量
        foreach (TemplateItem t in Templates)
            t.Subtitle = SubtitleOf(t.Id);

        RaiseCanExecuteChanged();
    }

    /// <summary>从库里重建模板列表，尽量保住当前选择。</summary>
    private void ReloadTemplates() {
        string keep = _selected?.Id;

        Templates.Clear();
        foreach (DeviceTemplate t in _store.GetAll())
            Templates.Add(new TemplateItem { Id = t.Id, Name = t.Name });

        DeviceTemplate again = _store.Get(keep) ?? _store.Get(Templates.FirstOrDefault()?.Id);

        // 直接写字段：走 setter 会把引用候选一起重置，而这里多数情况下
        // 只是列表内容变了，选的还是同一个模板
        if (!ReferenceEquals(again, _selected)) {
            _selected = again;
            OnPropertyChanged(nameof(Selected));
        }

        RefreshAll();
    }

    /// <summary>重建设备下拉。</summary>
    private void ReloadDevices() {
        Devices.Clear();

        foreach (DeviceListItem d in _devices.Snapshot()) {
            if (d?.Device == null) continue;

            Devices.Add(new DeviceChoice {
                RouteId = d.Device.Id,
                Label = string.IsNullOrWhiteSpace(d.Device.Name) ? d.Device.Id : d.Device.Name,
            });
        }

        RaiseCanExecuteChanged();
    }

    /// <summary>重建自有槽位集合。</summary>
    private void RebuildOwnSlots() {
        OwnSlots.Clear();
        if (Selected == null) return;

        foreach (TemplateSlot s in Selected.Slots)
            OwnSlots.Add(s);
    }

    /// <summary>重建已引用列表。</summary>
    private void RebuildIncludes() {
        Includes.Clear();
        if (Selected == null) return;

        foreach (string id in Selected.Includes) {
            DeviceTemplate t = _store.Get(id);

            Includes.Add(new IncludeItem {
                Id = id,
                // 引用指向一个已不存在的模板时要说出来，而不是显示成空白：
                // 空白看起来像「还没选」，而它其实是一条会被静默跳过的引用
                Name = t != null ? t.Name : "(已删除 " + Short(id) + ")",
                SlotCount = t != null ? _store.ResolveSlots(id).Count : 0,
                Missing = t == null,
            });
        }
    }

    /// <summary>重建可引用候选。</summary>
    private void RebuildCandidates() {
        IncludeCandidates.Clear();
        if (Selected == null) return;

        foreach (TemplateItem t in Templates) {
            // 已经引用的不再列
            if (Selected.Includes.Any(x => string.Equals(x, t.Id, StringComparison.OrdinalIgnoreCase)))
                continue;

            // 自引用与任何会成环的都不列
            if (_store.WouldCreateCycle(Selected.Id, t.Id)) continue;

            IncludeCandidates.Add(t);
        }
    }

    /// <summary>重建展开结果。</summary>
    private void RebuildResolved() {
        ResolvedSlots.Clear();
        if (Selected == null) return;

        foreach (ResolvedSlot r in _store.ResolveDetailed(Selected.Id)) {
            ResolvedSlots.Add(new ResolvedItem {
                Name = r.Slot.Name,
                DataType = r.Slot.DataType.ToString(),
                Access = AccessText(r.Slot.Access),
                Decimals = r.Slot.Decimals,
                Note = r.Slot.Note,
                IsOwn = r.IsOwn,
                Source = r.IsOwn ? "自有" : "来自 " + r.SourceTemplateName,
            });
        }
    }

    /// <summary>统一通知所有命令重算可用性。</summary>
    private void RaiseCanExecuteChanged() {
        RemoveTemplateCommand.RaiseCanExecuteChanged();
        AddSlotCommand.RaiseCanExecuteChanged();
        AddIncludeCommand.RaiseCanExecuteChanged();
        SyncCommand.RaiseCanExecuteChanged();
    }

    // =========================================================================
    // 标签
    // =========================================================================

    /// <summary>
    /// 左栏的副标题。
    /// </summary>
    /// <param name="id">模板 Id。</param>
    /// <returns>形如「12 项 · 引用 2」。</returns>
    /// <remarks>
    /// 显示的是<b>展开后</b>的数量。只列自有槽位的话，一个纯引用组合而成的
    /// 模板会显示成「空模板」，而它同步下去其实会生成一堆变量。
    /// </remarks>
    private string SubtitleOf(string id) {
        DeviceTemplate t = _store.Get(id);
        if (t == null) return "";

        int total = _store.ResolveSlots(id).Count;

        return t.Includes.Count > 0
            ? total + " 项 · 引用 " + t.Includes.Count
            : total + " 项";
    }

    /// <summary>设备显示名；查不到时说「已删除」而不是显示一串 Id。</summary>
    /// <param name="routeId">设备 RouteId。</param>
    /// <returns>可直接显示的名称。</returns>
    private string DeviceName(string routeId) {
        foreach (DeviceListItem d in _devices.Snapshot()) {
            if (d?.Device != null
                && string.Equals(d.Device.Id, routeId, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(d.Device.Name) ? routeId : d.Device.Name;
        }

        return "(已删除 " + Short(routeId) + ")";
    }

    /// <summary>读写方向的中文名。</summary>
    /// <param name="a">读写方向。</param>
    /// <returns>可直接显示的名称。</returns>
    private static string AccessText(VariableAccess a) {
        switch (a) {
            case VariableAccess.ReadOnly: return "只读";
            case VariableAccess.WriteOnly: return "只写";
            default: return "读写";
        }
    }

    /// <summary>取 Id 前几位用于「已删除 xxxxxx」这类提示。</summary>
    /// <param name="id">完整 Id。</param>
    /// <returns>截断后的短 Id。</returns>
    private static string Short(string id) {
        id ??= "";
        return id.Length <= 6 ? id : id.Substring(0, 6);
    }

    // =========================================================================
    // 外部变更
    // =========================================================================

    /// <summary>模板库被别处改了。</summary>
    private void OnStoreChanged() => OnUi(ReloadTemplates);

    /// <summary>设备表整体刷新。</summary>
    /// <param name="_">新列表，这里不用——一律从 Snapshot 重取。</param>
    private void OnDevicesChanged(IReadOnlyList<DeviceListItem> _) => OnUi(ReloadDevices);

    /// <summary>某台设备新增或更新。</summary>
    /// <param name="_">被改动的设备。</param>
    private void OnDeviceUpserted(DeviceListItem _) => OnUi(ReloadDevices);

    /// <summary>某台设备被删除。</summary>
    /// <param name="_">被删设备的 RouteId。</param>
    private void OnDeviceRemoved(string _) => OnUi(ReloadDevices);

    /// <summary>切回 UI 线程执行。</summary>
    /// <param name="action">要执行的动作。</param>
    /// <remarks>
    /// 设备事件来自后台线程（状态流）。直接改 ObservableCollection 会在集合
    /// 正被渲染时抛 NotSupportedException，而它落在后台线程上——界面只是静默不动。
    /// </remarks>
    private static void OnUi(Action action) {
        Application app = Application.Current;

        // 退出途中 Application.Current 会变成 null；此时界面已经不在了
        if (app == null) return;

        if (app.Dispatcher.CheckAccess())
            action();
        else
            app.Dispatcher.BeginInvoke(action);
    }

    /// <summary>退订全部外部事件。</summary>
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;

        _store.Changed -= OnStoreChanged;
        _devices.DevicesChanged -= OnDevicesChanged;
        _devices.DeviceUpserted -= OnDeviceUpserted;
        _devices.DeviceRemoved -= OnDeviceRemoved;
    }
}

/// <summary>左栏模板列表的一项。</summary>
public sealed class TemplateItem : ViewModelBase {

    /// <summary>模板 Id。</summary>
    public string Id { get; set; } = "";

    /// <summary>模板名。</summary>
    public string Name { get; set; } = "";

    /// <summary>副标题，展开后的项数与引用数。</summary>
    private string _subtitle = "";

    /// <summary>副标题。</summary>
    public string Subtitle {
        get => _subtitle;
        set => SetProperty(ref _subtitle, value);
    }
}

/// <summary>已引用列表的一项。</summary>
public sealed class IncludeItem {

    /// <summary>被引用模板的 Id。</summary>
    public string Id { get; set; } = "";

    /// <summary>被引用模板的名字。</summary>
    public string Name { get; set; } = "";

    /// <summary>被引用模板展开后有几项。</summary>
    public int SlotCount { get; set; }

    /// <summary>被引用的模板已不存在。</summary>
    public bool Missing { get; set; }

    /// <summary>一行摘要。</summary>
    public string Summary => Missing ? "该模板已删除，展开时会被跳过" : SlotCount + " 项";
}

/// <summary>展开结果的一行（只读）。</summary>
public sealed class ResolvedItem {

    /// <summary>功能名。</summary>
    public string Name { get; set; } = "";

    /// <summary>数据类型。</summary>
    public string DataType { get; set; } = "";

    /// <summary>读写方向。</summary>
    public string Access { get; set; } = "";

    /// <summary>小数位。</summary>
    public int Decimals { get; set; }

    /// <summary>备注。</summary>
    public string Note { get; set; } = "";

    /// <summary>是不是本模板自有的。</summary>
    public bool IsOwn { get; set; }

    /// <summary>来源说明。</summary>
    public string Source { get; set; } = "";
}
