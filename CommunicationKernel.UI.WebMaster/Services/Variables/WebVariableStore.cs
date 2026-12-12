// -----------------------------------------------------------------------------
// 文件: Services/WebVariableStore.cs
// 层级: UI 层 — Blazor Server
// 作用: 持久化变量定义。变量是上位机配置，不属于 Hosting.App。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>一条本地变量定义。当前值不落盘。</summary>
public sealed class WebVariable
{
    /// <summary>稳定标识，增删改与轮询记账都用它；构造即生成，导入时可能被重新分配。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>面向操作员的变量名，例如「传送带速度」。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>所属路由 Id，决定这条变量读写哪台设备。</summary>
    public string RouteId { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string? ImportedDeviceId { set { if (string.IsNullOrEmpty(RouteId)) RouteId = value ?? string.Empty; } }

    /// <summary>
    /// 设备地址，例如 <c>40001</c> / <c>DB1.DBW0</c> / <c>DT100</c>。
    /// </summary>
    /// <remarks>
    /// 对 UI 是<b>不透明字符串</b>，原样下发给协议插件解释。
    /// 本层不得解析其格式——地址语法属于协议知识，只能存在于插件 DLL 内。
    /// </remarks>
    public string Address { get; set; } = string.Empty;

    /// <summary>Bool / Int16 / UInt16 / Int32 / UInt32 / Float / Hex。</summary>
    public string DataType { get; set; } = "Int16";

    public const string RawType = "Raw";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRaw => DataType == RawType;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RawVariableOptions? RawOptions { get; set; }

    /// <summary>读取字节数。定长类型由类型决定，String / Hex 需按现场实际区域大小填。</summary>
    public int Length { get; set; } = 2;

    /// <summary>是否纳入后台轮询。会落盘——重启浏览器后应当继续轮询。</summary>
    public bool Polling { get; set; }

    /// <summary>轮询周期（毫秒）。实际生效值不低于 200ms。</summary>
    public int ScanRateMs { get; set; } = 200;

    /// <summary>工程单位，例如「rpm」「℃」；纯展示用，不参与编解码。</summary>
    public string Unit { get; set; } = string.Empty;

    /// <summary>
    /// 小数位。0 表示不换算。
    /// </summary>
    /// <remarks>
    /// PLC 寄存器只有整数，现场靠<b>约定</b>表达小数：填 1 时，
    /// 设备里的 504 显示成 50.4，界面上输入 50.4 写下去的是 504。
    /// 这个约定本来只存在于图纸上，落到这里之后读写两侧就自动对齐了。
    /// <para>
    /// 只对整数类型生效，换算规则见 <see cref="VariableScale"/>。
    /// </para>
    /// </remarks>
    public int Decimals { get; set; }

    /// <summary>
    /// 读写方向。详见 <see cref="VariableAccess"/>。
    /// </summary>
    /// <remarks>
    /// 由模板带下来（<c>WebDeviceTemplateSlot.Access</c>），也可逐条手改。
    /// <para>
    /// 这是<b>界面护栏</b>而非安全边界——真正的权限在 PLC 侧。因此除了禁用控件，
    /// <c>WriteAsync</c> / <c>ReadAsync</c> 入口还要各挡一次：
    /// 禁用按钮挡不住在方向被改之前就打开着的页面。
    /// </para>
    /// </remarks>
    public VariableAccess Access { get; set; } = VariableAccess.ReadWrite;

    /// <summary>兼容上一版的布尔字段，只用于读入旧配置；理由见模板侧同名成员。</summary>
    public bool ReadOnly
    {
        set { if (value) Access = VariableAccess.ReadOnly; }
    }

    /// <summary>是否允许读取（含轮询）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRead => !IsRaw && VariableAccessInfo.CanRead(Access);

    /// <summary>是否允许写入。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanWrite => !IsRaw && VariableAccessInfo.CanWrite(Access);

    /// <summary>备注。模板带下来，本机点也可填。</summary>
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? ImportedDescription { set { if (string.IsNullOrEmpty(Note)) Note = value ?? string.Empty; } }

    /// <summary>保留桌面端对点位的分类，供交换文件往返。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; set; }

    /// <summary>
    /// 所属功能模板 Id。非空表示由模板生成，变量表不得删除。
    /// </summary>
    public string TemplateId { get; set; } = string.Empty;

    /// <summary>是否来自模板（锁定删除）。</summary>
    public bool FromTemplate => !string.IsNullOrWhiteSpace(TemplateId);

    // ------------------------------------------------------------------------
    // 以下为运行期状态，一律 JsonIgnore：它们是"此刻读到什么"而非配置。
    // 落盘会把磁盘写穿（轮询每秒更新若干次），
    // 且重启后显示上一次的陈旧读数比显示 "--" 更危险——
    // 操作员会以为那是当前值。
    // ------------------------------------------------------------------------

    /// <summary>已解码的当前值；失败时是错误码。初始 "--" 表示尚未读取。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayValue { get; set; } = "--";

    /// <summary>最近一次读取是否失败，决定该行是否标红。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsError { get; set; }

    /// <summary>
    /// 最近一次读取的时刻；null 表示从未读过。
    /// </summary>
    /// <remarks>
    /// 存时间戳而不是格式化字符串：界面要算「距上次刷新多久」——
    /// 值本身正确但已经是十几秒前的，和读失败一样危险，而前者不会标红，
    /// 只能靠这个年龄暴露。字符串形式由 <see cref="LastUpdated"/> 派生。
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? LastReadAt { get; set; }

    /// <summary>
    /// 最近一次<b>读成功</b>的时刻；从没读成功过时为 null。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="LastReadAt"/> 分开：那个读失败也记，回答「还有没有人在读」；
    /// 这个只在读成功时记，回答「数据是什么时候的」。
    /// MES 页工具栏的数据指示用它——设备掉线后轮询还在每秒读、每秒失败，
    /// 拿 <see cref="LastReadAt"/> 判的话，指示会一直写「实时」、时刻照走。与桌面版同名字段一致。
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? LastGoodAt { get; set; }

    /// <summary>最近一次读取时刻（HH:mm:ss），作为值单元格的 tooltip。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string LastUpdated =>
        LastReadAt is null ? string.Empty : LastReadAt.Value.ToString("HH:mm:ss");
}

/// <summary>导入变量时的覆盖范围。</summary>
public enum VariableImportMode
{
    /// <summary>
    /// 追加到现有表尾，Id 冲突的自动换新 Id。
    /// </summary>
    /// <remarks>
    /// 默认模式。导入多半是把另一条产线的变量表并进来，
    /// 直接覆盖会静默清空现场好不容易配好的表，且无法撤销。
    /// </remarks>
    Append = 0,

    /// <summary>
    /// 先删掉<b>指定路由</b>下的全部变量，再导入文件中属于该路由的条目。
    /// </summary>
    /// <remarks>
    /// 换 PLC 型号时用这个：同一台设备、同一批变量，只是地址体系全换了。
    /// 文件里属于别的路由的条目会被跳过并如实计数。
    /// </remarks>
    ReplaceRoute = 1,

    /// <summary>清空整张变量表后再导入。</summary>
    /// <remarks>破坏性最强，调用方必须二次确认。</remarks>
    ReplaceAll = 2,
}

/// <summary>一次导入的结果计数。</summary>
/// <param name="Imported">实际写入的条数。</param>
/// <param name="Removed">因覆盖而删除的原有条数。</param>
/// <param name="SkippedOtherRoute">
/// 因归属别的路由而被跳过的条数，仅 <see cref="VariableImportMode.ReplaceRoute"/> 下非 0。
/// </param>
public sealed record VariableImportResult(int Imported, int Removed, int SkippedOtherRoute);

/// <summary>某路由上模板行的概况，供「不使用模板」前的确认提示使用。</summary>
/// <param name="Count">模板行总数。</param>
/// <param name="WithAddress">
/// 其中已填了地址的条数。这部分是操作员自己录的、模板里没有的信息，
/// 解除模板会一并删掉，所以要单独告诉他。
/// </param>
public sealed record TemplateRowSummary(int Count, int WithAddress);

/// <summary>变量表磁盘镜像。线程安全。</summary>
/// <remarks>
/// 单例。写入方是 Blazor 渲染线程（增删改）与后台轮询线程（回填读值），
/// 读取方是各页面的渲染，因此全部操作都在锁内完成。
/// </remarks>
public sealed class WebVariableStore
{
    /// <summary>导入导出用的 JSON 选项；落盘选项在 <see cref="JsonFileStore"/> 中统一定义。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new ExchangeAccessConverter() },
    };

    /// <summary>Web 旧文件用整数，桌面导出用 R、W、R/W。</summary>
    private sealed class ExchangeAccessConverter : JsonConverter<VariableAccess>
    {
        public override VariableAccess Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            string? value = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()?.Trim().ToUpperInvariant(),
                JsonTokenType.Number when reader.TryGetInt32(out int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null
            };
            return value switch
            {
                "0" or "R/W" or "READWRITE" => VariableAccess.ReadWrite,
                "1" or "R" or "READONLY" => VariableAccess.ReadOnly,
                "2" or "W" or "WRITEONLY" => VariableAccess.WriteOnly,
                _ => throw new JsonException("无法识别变量的读写方向")
            };
        }

        // 保持历史 Web 导出格式可由旧版本恢复。
        public override void Write(Utf8JsonWriter writer, VariableAccess value, JsonSerializerOptions options) =>
            writer.WriteNumberValue((int)value);
    }

    /// <summary>保护 <see cref="_items"/> 与落盘动作的互斥锁。</summary>
    private readonly object _lock = new();

    /// <summary>
    /// 变量表。
    /// </summary>
    /// <remarks>
    /// 用 <see cref="List{T}"/> 而非字典：变量表要保持<b>录入顺序</b>——
    /// 操作员是按产线工位的顺序录的，重排会让人在表格里找不到熟悉的位置。
    /// 按 Id 查找是低频操作，线性扫描在几百条的规模下完全够用。
    /// </remarks>
    private readonly List<WebVariable> _items = new();

    /// <summary>应用日志。</summary>
    private readonly AppLogStore _log;

    /// <summary>
    /// 表内容或读值变化时触发。
    /// </summary>
    /// <remarks>
    /// 可能在<b>后台线程</b>上触发（轮询回填），订阅方必须 <c>InvokeAsync</c> 回 UI 线程。
    /// 事件一律在锁<b>外</b>触发：订阅方的处理可能同步回调进本类，在锁内触发会死锁。
    /// </remarks>
    public event Action? Changed;

    /// <param name="log">应用日志，用于上报载入与落盘失败。</param>
    public WebVariableStore(AppLogStore log)
    {
        _log = log;
        Load();
    }

    /// <summary>取变量表快照。</summary>
    /// <remarks>
    /// 返回列表副本，元素仍是内部用于回填读数的实例。配置变更通过库方法保存。
    /// </remarks>
    public IReadOnlyList<WebVariable> GetAll()
    {
        lock (_lock)
            return _items.ToList();
    }

    // 编辑器在同一把锁下保存配置，确保本次 I/O 的地址、类型、权限都属于同一份定义。
    internal VariableWriteRequest CaptureWriteRequest(WebVariable row, string value)
    {
        ArgumentNullException.ThrowIfNull(row);
        lock (_lock)
            return new(row.RouteId, row.Address, row.Name, row.DataType, row.Length, row.Decimals, row.Access, value);
    }

    /// <summary>追加一条变量并落盘。</summary>
    /// <param name="item">变量定义；<c>Id</c> 为空时自动生成。</param>
    public void Add(WebVariable item)
    {
        ArgumentNullException.ThrowIfNull(item);

        lock (_lock)
        {
            // 导入来的条目可能没有 Id；没有 Id 就无法被更新或删除
            if (string.IsNullOrWhiteSpace(item.Id))
                item.Id = Guid.NewGuid().ToString("N");

            if (item.IsRaw && _items.Any(v => v.IsRaw && SameRoute(v.RouteId, item.RouteId)))
                throw new InvalidOperationException(RawConflict(item.RouteId));
            _items.Add(item);
            Persist_NoLock();
        }

        Changed?.Invoke();
    }

    /// <summary>按 Id 覆盖一条变量并落盘。Id 不存在时静默返回。</summary>
    /// <remarks>
    /// 找不到即返回而不新增：调用方是编辑表单，
    /// 目标不存在说明它在表单打开期间被删了，此时静默放弃比复活它更合理。
    /// </remarks>
    public void Update(WebVariable item)
    {
        ArgumentNullException.ThrowIfNull(item);

        lock (_lock)
        {
            int i = _items.FindIndex(v => v.Id == item.Id);
            if (i < 0) return;

            // 按下标替换而非先删后插，保持录入顺序不变
            _items[i] = item;
            Persist_NoLock();
        }

        Changed?.Invoke();
    }

    // 两个浏览器可能同时为同一设备建行。检查目标路由和提交定义必须共用这把锁。
    internal VariableSaveResult SaveDefinition(VariableDraft draft, Action<WebVariable> apply)
    {
        string routeId = draft.RouteId.Trim();
        string name = draft.Name.Trim();
        bool adding = string.IsNullOrEmpty(draft.EditingId);
        lock (_lock)
        {
            WebVariable? row = adding ? new WebVariable() : _items.Find(v => v.Id == draft.EditingId);
            if (row is null)
                return new(VariableSaveStatus.Gone, name, string.Empty);

            if (draft.DataType == WebVariable.RawType)
            {
                if (row.FromTemplate)
                    return new(VariableSaveStatus.Invalid, name, "模板变量不能改为自由协议");
                if (_items.Any(v => v.IsRaw && v.Id != row.Id && SameRoute(v.RouteId, routeId)))
                    return new(VariableSaveStatus.Invalid, name, RawConflict(routeId));
            }

            apply(row);
            if (adding) _items.Add(row);
            Persist_NoLock();
        }

        Changed?.Invoke();
        return new(adding ? VariableSaveStatus.Added : VariableSaveStatus.Updated, name, string.Empty);
    }

    private static string RawConflict(string routeId) => $"设备 {routeId} 只能有一行自由协议变量";

    // 打开的收发窗口绑定原来的变量和路由，别的浏览器删除、导入或迁移行后不能写回新定义。
    internal bool OwnsRawRow(WebVariable row, string routeId)
    {
        lock (_lock)
            return _items.Contains(row) && row.IsRaw && SameRoute(row.RouteId, routeId);
    }

    internal string? SaveRawOptions(WebVariable row, string routeId, RawVariableOptions before, RawVariableOptions after)
    {
        lock (_lock)
        {
            if (!OwnsRawRow(row, routeId)) return "该自由协议变量已变更";
            row.RawOptions = (row.RawOptions ?? before).ApplyEdits(before, after);
            return Persist_NoLock();
        }
    }

    /// <summary>按 Id 删除变量并落盘。来自模板的行拒绝删除。</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            WebVariable? hit = _items.FirstOrDefault(v => v.Id == id);
            if (hit is null) return false;
            if (hit.FromTemplate) return false;
            _items.RemoveAll(v => v.Id == id);
            Persist_NoLock();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// 把模板功能槽同步到指定路由：按名称对齐。
    /// 已有行更新类型/备注/长度并打上模板标记，缺的补上；
    /// 本路由上来自任意模板、名称已不在当前模板里的行删掉。
    /// 无 TemplateId 的本机变量一律保留，地址不覆盖。
    /// </summary>
    /// <param name="slots">
    /// <b>展开后</b>的功能槽清单，由 <see cref="WebTemplateStore.ResolveSlots"/> 给出。
    /// </param>
    /// <remarks>
    /// 槽位由调用方传入而不是从 <c>template.Slots</c> 直接读：模板可以引用其它模板，
    /// <c>Slots</c> 只有自有的那部分，直接读会漏掉所有引用进来的功能——
    /// 而且是静默漏，同步完看起来"成功了"，只是少了几个变量。
    /// <para>
    /// 做成必传参数而非带默认值的可选参数，就是为了让每个调用点都必须
    /// 显式决定用哪份清单；给默认值等于给了一条会安静出错的路。
    /// </para>
    /// </remarks>
    public int ApplyTemplate(
        string routeId, WebDeviceTemplate template, IReadOnlyList<WebDeviceTemplateSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(slots);
        if (string.IsNullOrWhiteSpace(routeId)) return 0;

        int changed = 0;
        lock (_lock)
        {
            var names = new HashSet<string>(
                slots.Select(s => s.Name.Trim()).Where(n => n.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            foreach (WebDeviceTemplateSlot slot in slots)
            {
                string name = slot.Name.Trim();
                if (name.Length == 0 || slot.DataType == WebVariable.RawType) continue;

                WebVariable? existing = _items.FirstOrDefault(v =>
                    !v.IsRaw && SameRoute(v.RouteId, routeId) &&
                    string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

                int length = ValueCodec.IsVariableLength(slot.DataType)
                    ? Math.Max(1, slot.Length == 0 ? ValueCodec.DefaultLength(slot.DataType) : slot.Length)
                    : ValueCodec.DefaultLength(slot.DataType);

                if (existing is null)
                {
                    _items.Add(new WebVariable
                    {
                        Name = name,
                        RouteId = routeId,
                        Address = string.Empty,
                        DataType = slot.DataType,
                        Length = length,
                        Note = slot.Note ?? string.Empty,
                        Access = slot.Access,
                        Decimals = slot.Decimals,
                        TemplateId = template.Id,
                        ScanRateMs = 200
                    });
                    changed++;
                    continue;
                }

                // 只在确有差异时计数。无条件 changed++ 会让「模板没改过」
                // 也报出一堆更新，用户无法判断这次同步到底动没动东西，
                // 也就永远看不到「已经一致」这个结论。
                string note = slot.Note ?? string.Empty;
                bool same =
                    existing.DataType == slot.DataType &&
                    existing.Length == length &&
                    existing.Note == note &&
                    existing.Access == slot.Access &&
                    existing.TemplateId == template.Id;

                if (same) continue;

                existing.DataType = slot.DataType;
                existing.Length = length;
                existing.Note = note;
                // 读写方向由模板统一管：一台变频器哪些能写、哪些只能读，
                // 是设备的固有属性，随模板下发省得逐台逐条重标
                existing.Access = slot.Access;
                // 小数位同理：它是「这个寄存器怎么解释」的约定，属于设备型号，
                // 不是某一台的现场设置
                existing.Decimals = slot.Decimals;
                existing.TemplateId = template.Id;
                changed++;
            }

            changed += _items.RemoveAll(v =>
                SameRoute(v.RouteId, routeId) &&
                v.FromTemplate &&
                !names.Contains(v.Name));

            if (changed > 0)
                Persist_NoLock();
        }

        if (changed > 0)
            Changed?.Invoke();
        return changed;
    }

    /// <summary>判断两个路由 Id 是否指同一条路由。</summary>
    /// <param name="a">其一。</param>
    /// <param name="b">其二。</param>
    /// <returns>忽略大小写相等则为真。</returns>
    /// <remarks>
    /// <b>必须忽略大小写。</b>界面上的路由清单是按 <c>OrdinalIgnoreCase</c> 去重的
    /// （见 VariablesPage.BuildRouteChoices），而本类此前几处比较用的是区分大小写的
    /// <c>==</c>。两边不一致时会出现这样的场景：配置里存的是 <c>B</c>、
    /// 界面上选中的是 <c>b</c>，于是「解除模板」的确认框报出 0 条、点了也不会有任何变化，
    /// 而界面上那几行明明还在——既没有报错，也看不出原因。
    /// <para>
    /// 收进一个具名方法而不是逐处写 <c>string.Equals</c>：这个规则要在本类里用五六处，
    /// 散着写迟早会漏一处，而漏掉的那处正是上面那种查不出来的故障。
    /// </para>
    /// </remarks>
    private static bool SameRoute(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 删除某路由名下的<b>全部</b>变量，不论是否来自模板。
    /// </summary>
    /// <param name="routeId">路由 Id。为空时不做任何事并返回 0。</param>
    /// <returns>实际删除的条数。</returns>
    /// <remarks>
    /// 与 <see cref="DetachTemplate"/> 的区别：那个只删模板生成的行，留下手工加的；
    /// 这个是「这条路由整个不要了」。两个场景确实不同——
    /// 换模板时手工加的变量应当留着，而删设备或清理孤儿路由时不该留下任何残留。
    /// <para>
    /// 调用方<b>必须</b>先确认。这里不弹任何提示，也无法撤销。
    /// </para>
    /// </remarks>
    public int RemoveByRoute(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return 0;

        int removed;
        lock (_lock)
        {
            removed = _items.RemoveAll(v => SameRoute(v.RouteId, routeId));
            if (removed > 0)
                Persist_NoLock();
        }

        if (removed > 0)
            Changed?.Invoke();
        return removed;
    }

    /// <summary>统计某路由名下的变量条数。</summary>
    /// <param name="routeId">路由 Id。为空时返回 0。</param>
    /// <returns>该路由的变量条数。</returns>
    /// <remarks>
    /// 供删除设备前的提示使用：要在确认框里如实写出「会连带删掉几条」，
    /// 而不是事后才让人发现变量没了。
    /// </remarks>
    public int CountByRoute(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return 0;

        lock (_lock)
            return _items.Count(v => SameRoute(v.RouteId, routeId));
    }

    /// <summary>统计某路由上的模板行，供解除模板前的确认提示使用。</summary>
    /// <param name="routeId">路由 Id。为空时返回全 0。</param>
    /// <returns>模板行总数，以及其中已填地址的条数。</returns>
    public TemplateRowSummary SummarizeTemplateRows(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return new TemplateRowSummary(0, 0);

        lock (_lock)
        {
            List<WebVariable> rows = _items
                .Where(v => SameRoute(v.RouteId, routeId) && v.FromTemplate)
                .ToList();

            return new TemplateRowSummary(
                rows.Count,
                rows.Count(v => !string.IsNullOrWhiteSpace(v.Address)));
        }
    }

    /// <summary>
    /// 解除某路由的模板：删掉该路由上全部模板行。
    /// </summary>
    /// <remarks>
    /// 补的是一个死结：<see cref="Remove"/> 拒绝删模板行（行尾按钮显示为「锁」），
    /// 而 <see cref="ApplyTemplate"/> 只按名称对齐、不处理「一个模板都不要了」。
    /// 没有本方法时，套过模板的设备再也去不掉那些行。
    /// <para>
    /// <b>会连带删掉操作员在这些行上填的地址</b>——地址不属于模板，是本机独有信息。
    /// 因此调用方必须先确认，不要直接挂在下拉框的变更事件上。
    /// 用 <see cref="SummarizeTemplateRows"/> 拿到会丢多少地址再问。
    /// </para>
    /// </remarks>
    /// <param name="routeId">路由 Id。为空时不做任何事。</param>
    /// <returns>实际删除的条数。</returns>
    public int DetachTemplate(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return 0;

        int removed;
        lock (_lock)
        {
            removed = _items.RemoveAll(v => SameRoute(v.RouteId, routeId) && v.FromTemplate);
            if (removed > 0)
                Persist_NoLock();
        }

        if (removed > 0)
            Changed?.Invoke();
        return removed;
    }

    /// <summary>只更新内存中的读值，不写盘。</summary>
    /// <param name="id">目标变量 Id；不存在时静默返回。</param>
    /// <param name="display">已解码的显示值，或失败时的错误码。</param>
    /// <param name="error">是否为错误状态，决定该行是否标红。</param>
    /// <remarks>
    /// <b>刻意不落盘。</b>读值是运行期数据不是配置，
    /// 而轮询每秒会调用本方法若干次——落盘会把磁盘写穿，
    /// 且重启后显示上一次的陈旧读数比显示 "--" 更危险。
    /// 对应地，<see cref="WebVariable"/> 的这三个字段都标了 <c>JsonIgnore</c>。
    /// </remarks>
    public void ApplyRead(string id, string display, bool error, WebVariable? rawSource = null, string? rawRoute = null)
    {
        lock (_lock)
        {
            WebVariable? v = _items.FirstOrDefault(x => x.Id == id);
            if (v is null) return;
            if (rawSource is not null && (!ReferenceEquals(v, rawSource) || !v.IsRaw ||
                !string.Equals(v.RouteId, rawRoute, StringComparison.OrdinalIgnoreCase))) return;

            v.DisplayValue = display;
            v.IsError = error;

            // 只记时分秒：表格那一列是 tooltip，日期对"这个值是不是刚读的"没有帮助
            v.LastReadAt = DateTime.Now;

            // 读成功才记：「数据是什么时候的」只能由成功的那一次回答
            if (!error) v.LastGoodAt = v.LastReadAt;
        }

        Changed?.Invoke();
    }

    /// <summary>把变量表序列化为 JSON 文本，供操作员复制或另存。</summary>
    public string ExportJson()
    {
        lock (_lock)
            return JsonSerializer.Serialize(_items, JsonOptions);
    }

    internal static List<WebVariable> ReadExchangeFile(string json)
    {
        var rows = JsonSerializer.Deserialize<List<WebVariable>>(json, JsonOptions) ?? [];
        if (rows.Any(v => v is null || string.IsNullOrWhiteSpace(v.RouteId) || string.IsNullOrWhiteSpace(v.Name)))
            throw new JsonException("每条变量都需要设备和名称");
        return rows;
    }

    /// <summary>
    /// 某路由当前套用的模板 Id；没有模板行时为空串。
    /// </summary>
    /// <param name="routeId">路由 ID。</param>
    public string TemplateIdOf(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return string.Empty;

        lock (_lock)
        {
            return _items.FirstOrDefault(v =>
                v.FromTemplate && string.Equals(v.RouteId, routeId, StringComparison.OrdinalIgnoreCase))
                ?.TemplateId ?? string.Empty;
        }
    }

    /// <summary>
    /// 从 JSON 文本导入变量。
    /// </summary>
    /// <param name="json">变量表 JSON，格式与 <see cref="ExportJson"/> 的输出一致。</param>
    /// <param name="replace">true 整表替换，false 追加到现有表尾。</param>
    /// <returns>成功导入的条数；内容为字面量 null 时返回 0。</returns>
    /// <exception cref="JsonException">JSON 语法错误，由调用方转成界面提示。</exception>
    /// <remarks>
    /// <para>
    /// <b>Id 冲突处理是这里的关键。</b>追加模式下，若导入文件与现有表存在相同 Id
    /// （常见于「先导出、改几条、再导回来」），不处理会让两条不同的变量共用一个 Id——
    /// 此后更新和删除都会命中错误的那条，而且完全没有报错。
    /// 因此冲突项一律重新分配 Id，宁可产生重复定义也不能破坏标识唯一性。
    /// </para>
    /// <para>
    /// 反序列化刻意放在锁<b>外</b>：解析可能耗时（大文件），
    /// 在锁内做会阻塞轮询线程回填读值，界面表现为导入期间数据卡住。
    /// </para>
    /// </remarks>
    /// <summary>
    /// 批量改写地址并一次性落盘。
    /// </summary>
    /// <param name="idToNewAddress">变量 Id → 新地址。</param>
    /// <returns>实际改动的条数。</returns>
    /// <remarks>
    /// <para>
    /// <b>一次锁、一次落盘。</b>逐条调 <see cref="Update"/> 也能达到同样结果，
    /// 但那样会写盘 N 次、发 N 次 Changed 事件，
    /// 几百条变量时界面会连续重绘到卡顿，且中途崩溃会留下改了一半的表。
    /// </para>
    /// <para>
    /// 改地址会让旧读值失效——它对应的是<b>另一个</b>寄存器。
    /// 因此一并把显示值清回 "--"，留着会让人以为那是新地址刚读回来的。
    /// </para>
    /// </remarks>
    public int ApplyAddressChanges(IReadOnlyDictionary<string, string> idToNewAddress)
    {
        ArgumentNullException.ThrowIfNull(idToNewAddress);
        if (idToNewAddress.Count == 0) return 0;

        int changed = 0;

        lock (_lock)
        {
            foreach (WebVariable v in _items)
            {
                if (v.IsRaw || !idToNewAddress.TryGetValue(v.Id, out string? newAddress)) continue;
                if (string.Equals(v.Address, newAddress, StringComparison.Ordinal)) continue;

                v.Address = newAddress;

                // 旧读值属于旧地址，必须作废
                v.DisplayValue = "--";
                v.IsError = false;
                changed++;
            }

            if (changed > 0) Persist_NoLock();
        }

        if (changed > 0) Changed?.Invoke();
        return changed;
    }

    /// <summary>
    /// 从 JSON 文本导入变量，覆盖范围由 <paramref name="mode"/> 决定。
    /// </summary>
    /// <param name="json">变量表 JSON，格式与 <see cref="ExportJson"/> 的输出一致。</param>
    /// <param name="mode">覆盖范围，见 <see cref="VariableImportMode"/>。</param>
    /// <param name="routeId">
    /// <see cref="VariableImportMode.ReplaceRoute"/> 时必填，其余模式忽略。
    /// </param>
    /// <returns>导入、删除、跳过的条数。</returns>
    /// <exception cref="ArgumentException">ReplaceRoute 模式下未提供 routeId。</exception>
    /// <exception cref="JsonException">JSON 语法错误，由调用方转成界面提示。</exception>
    /// <remarks>
    /// <para>
    /// <b>删除与写入必须在同一把锁内完成。</b>分成"先调删除、再调导入"两步的话，
    /// 中间那一瞬变量表是空的——轮询线程正好读到就会把界面刷成空列表，
    /// 而且删完若导入失败，用户的变量就没了。
    /// </para>
    /// <para>
    /// <b>Id 冲突处理。</b>追加模式下若导入文件与现有表存在相同 Id
    /// （常见于"先导出、改几条、再导回来"），不处理会让两条不同的变量共用一个 Id，
    /// 此后更新和删除都会命中错误的那条，且完全没有报错。
    /// 因此冲突项一律重新分配 Id。
    /// </para>
    /// <para>
    /// 反序列化刻意放在锁<b>外</b>：解析可能耗时（大文件），
    /// 在锁内做会阻塞轮询线程回填读值，界面表现为导入期间数据卡住。
    /// </para>
    /// </remarks>
    public VariableImportResult ImportJson(
        string json, VariableImportMode mode, string? routeId = null)
    {
        List<WebVariable> list = ReadExchangeFile(json);

        int skipped = 0;

        // 「只覆盖本设备」时，文件里属于别的路由的条目一律不收——
        // 收进来会让操作员以为只动了这台设备，实际却混进了别处的变量。
        // 跳过多少条要如实报出来，否则他会以为文件有问题。
        if (mode == VariableImportMode.ReplaceRoute)
        {
            if (string.IsNullOrWhiteSpace(routeId))
                throw new ArgumentException("ReplaceRoute 模式必须指定 routeId。", nameof(routeId));

            int before = list.Count;
            list = list
                .Where(v => string.Equals(v.RouteId, routeId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            skipped = before - list.Count;
        }

        // 零匹配也必须在库层拦住，不能先清空设备再报告导入零条。
        if (list.Count == 0) return new VariableImportResult(0, 0, skipped);

        foreach (WebVariable v in list)
        {
            // 手工编辑过的文件可能没有 Id
            if (string.IsNullOrWhiteSpace(v.Id))
                v.Id = Guid.NewGuid().ToString("N");

            // 导入的是定义不是读数：清掉文件里可能残留的运行期状态，
            // 否则会显示一个来自别处、且永远不会刷新的假值
            v.DisplayValue = "--";
            v.IsError = false;
        }

        int removed = 0;

        lock (_lock)
        {
            // 先检查导入后的整张表，再执行覆盖。文件内重复或追加冲突都保留原表。
            var rawRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (mode == VariableImportMode.Append)
                rawRoutes.UnionWith(_items.Where(v => v.IsRaw).Select(v => v.RouteId));
            foreach (WebVariable raw in list.Where(v => v.IsRaw))
            {
                if (string.IsNullOrWhiteSpace(raw.RouteId) || raw.FromTemplate)
                    throw new JsonException("自由协议变量必须属于一台设备，并且应为手工变量");
                raw.RouteId = raw.RouteId.Trim();
                if (!rawRoutes.Add(raw.RouteId)) throw new JsonException(RawConflict(raw.RouteId));
                raw.Polling = false;
                raw.Address = string.Empty;
                raw.RawOptions ??= new();
                if (raw.RawOptions.Problem() is { } error) throw new JsonException(error);
            }

            switch (mode)
            {
                case VariableImportMode.ReplaceAll:
                    removed = _items.Count;
                    _items.Clear();
                    break;

                case VariableImportMode.ReplaceRoute:
                    removed = _items.RemoveAll(
                        v => string.Equals(v.RouteId, routeId, StringComparison.OrdinalIgnoreCase));
                    break;
            }

            // 覆盖本设备时，别的设备仍持有自己的 ID；同一份文件里的行也必须各有一个 ID。
            var usedIds = _items.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            foreach (WebVariable item in list)
                while (!usedIds.Add(item.Id)) item.Id = Guid.NewGuid().ToString("N");

            _items.AddRange(list);
            Persist_NoLock();
        }

        Changed?.Invoke();
        return new VariableImportResult(list.Count, removed, skipped);
    }

    /// <summary>从磁盘载入。文件缺失或损坏时以空表起步，不阻断启动。</summary>
    private void Load()
    {
        // 读写都走 JsonFileStore：临时文件 + 原子替换，掉电不会留下半截 JSON
        List<WebVariable> list = JsonFileStore.Load<WebVariable>(
            WebPaths.VariablesFile, out string error);

        if (error is not null)
        {
            // 以空表继续前先把原文件挪去存档：否则空表的下一次保存会把它整个盖掉，见 ConfigQuarantine
            string kept = ConfigQuarantine.MoveAside(WebPaths.VariablesFile);
            _log.Error("Variables", "载入 web-variables.json 失败，将以空表启动: " + error + kept);
            return;
        }

        lock (_lock)
        {
            _items.Clear();
            _items.AddRange(list);
        }

        _log.Info("Variables", "已载入 " + _items.Count + " 条变量");
    }

    /// <summary>
    /// 写回磁盘。调用方必须已持有 <see cref="_lock"/>。
    /// </summary>
    /// <remarks>
    /// 此前是直接 File.WriteAllText 覆写，写入中途掉电会留下截断的 JSON。
    /// 现改为经 JsonFileStore 原子替换。
    /// </remarks>
    private string? Persist_NoLock()
    {
        if (JsonFileStore.Save(WebPaths.VariablesFile, _items, out string error)) return null;
        _log.Warn("Variables", "写入 web-variables.json 失败: " + error);
        return error;
    }
}
