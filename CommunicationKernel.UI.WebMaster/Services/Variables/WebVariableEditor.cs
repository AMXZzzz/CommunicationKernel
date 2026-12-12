// -----------------------------------------------------------------------------
// 文件: Services/Variables/WebVariableEditor.cs
// 层级: UI 层 — Web 服务（变量）
// 作用: 变量表的改动入口——增改、删、清空残留路由、套用 / 解除模板、导入、批量改地址，
//       以及「左栏有哪些设备」的合并规则。变量页只负责表单状态、筛选与横幅。
//
// 为什么要有这个类:
//   这些规则此前都写在 VariablesPage 的 @code 里（一千多行），页面直接改变量表：
//     · 保存时的去空白、长度下限、扫描周期下限、模板行哪些字段不许改……
//       写在页面里就没法测，换个入口（将来的批量编辑）就得再写一遍；
//     · 套用模板必须先展开引用模板（ResolveSlots），漏了不报错、只是少几个变量——
//       页面记得这件事，是靠一行注释；
//     · 导入前的预检自己反序列化一遍，用的选项与真导入不是同一套。
//   与设备那边（IWebDeviceService）同一个做法：凡是改动都经服务，页面只读。
//
// 不在这里的:
//   读写 PLC 在 IWebVariableService（要走 gRPC、要按字节序编解码）。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

// ============================================================================
// 结果与输入
// ============================================================================

/// <summary>左栏设备列表与表单下拉框共用的一项。</summary>
/// <param name="RouteId">路由 Id，作为去重键与提交值。</param>
/// <param name="Name">显示名。取不到设备配置时回落为 RouteId 本身。</param>
/// <param name="ProtocolId">协议 Id。孤儿路由无从得知，为空串。</param>
/// <param name="Orphan">
/// 孤儿：宿主没有这条路由，本地也没有对应的设备配置，只有变量还挂在它名下。
/// 多半是设备被删了而变量没跟着删。
/// </param>
public sealed record VariableRouteChoice(string RouteId, string Name, string ProtocolId, bool Orphan = false);

/// <summary>表单拼出来的一条变量，保存前的原样输入。</summary>
/// <param name="EditingId">正在编辑的变量 Id；空串表示新增。</param>
/// <param name="Name">名称。</param>
/// <param name="RouteId">所属路由。</param>
/// <param name="Address">设备地址，原样下发，不解析。</param>
/// <param name="DataType">数据类型名。</param>
/// <param name="Length">读取字节数。</param>
/// <param name="Decimals">小数位。</param>
/// <param name="ScanRateMs">轮询周期（毫秒）。</param>
/// <param name="Access">读写方向。</param>
/// <param name="Note">备注。</param>
/// <param name="Unit">单位。</param>
public sealed record VariableDraft(
    string EditingId,
    string Name,
    string RouteId,
    string Address,
    string DataType,
    int Length,
    int Decimals,
    int ScanRateMs,
    VariableAccess Access,
    string Note,
    string Unit,
    RawVariableOptions? InitialRawOptions = null,
    RawVariableOptions? OriginalRawOptions = null);

/// <summary>保存的结局。</summary>
public enum VariableSaveStatus
{
    /// <summary>新增了一条。</summary>
    Added,

    /// <summary>更新了一条。</summary>
    Updated,

    /// <summary>校验没过，什么都没改。</summary>
    Invalid,

    /// <summary>要编辑的那条已经不在了（表单打开期间被别处删掉）。</summary>
    Gone,
}

/// <summary>一次保存的结果。</summary>
/// <param name="Status">结局。</param>
/// <param name="Name">保存后的名称（已去空白）；校验没过时为空串。</param>
/// <param name="Error">校验没过的原因；其余情况为空串。</param>
public sealed record VariableSaveResult(VariableSaveStatus Status, string Name, string Error);

/// <summary>删除单条变量的结局。</summary>
public enum VariableRemoveStatus
{
    /// <summary>删掉了。</summary>
    Removed,

    /// <summary>来自模板，拒绝单条删除——下次同步模板还会加回来。</summary>
    FromTemplate,

    /// <summary>本来就不在了。目标状态已经达成。</summary>
    Gone,
}

/// <summary>一次模板同步的结果。</summary>
/// <param name="Found">模板是否存在；不存在时什么都没做。</param>
/// <param name="TemplateName">模板名。</param>
/// <param name="Changed">改动处数（名称 / 类型 / 长度 / 备注 / 增删）；0 表示本来就一致。</param>
public sealed record TemplateSyncResult(bool Found, string TemplateName, int Changed);

/// <summary>导入前的预检。</summary>
/// <param name="Count">文件里的变量条数。</param>
/// <param name="Error">读不懂的原因；读得懂时为空串。</param>
public sealed record VariableImportPreview(int Count, string Error, int MatchingRoute = 0);

/// <summary>批量改地址的预览。</summary>
/// <param name="Changes">真正会变化的条目。</param>
/// <param name="Error">算不出来的原因（正则写错、超时等）；算得出来时为空串。</param>
public sealed record AddressRewritePreview(IReadOnlyList<AddressRewrite> Changes, string Error)
{
    /// <summary>没有输入时的空预览。</summary>
    public static AddressRewritePreview Empty { get; } = new(Array.Empty<AddressRewrite>(), string.Empty);
}

// ============================================================================
// 契约
// ============================================================================

/// <summary>
/// 变量表的改动入口。变量页只依赖本接口改表，对变量表只读。
/// </summary>
public interface IWebVariableEditor
{
    /// <summary>左栏设备列表与表单下拉框的候选项。</summary>
    IReadOnlyList<VariableRouteChoice> RouteChoices();

    /// <summary>校验、规范化并保存一条变量（新增或编辑）。</summary>
    VariableSaveResult Save(VariableDraft draft);

    /// <summary>切换一条变量的轮询开关并落盘。</summary>
    /// <param name="id">变量 Id。</param>
    void TogglePolling(string id);

    /// <summary>删除一条变量。模板行拒绝。</summary>
    VariableRemoveStatus Remove(string id);

    /// <summary>清空某条路由下的全部变量（设备配置已删、变量还在的残留）。</summary>
    /// <returns>删掉的条数。</returns>
    int PurgeRoute(string routeId);

    /// <summary>某路由当前套用的模板 Id；没有时为空串。</summary>
    string BoundTemplateOf(string routeId);

    /// <summary>按模板同步某路由的变量（按功能名对齐，地址一律保留）。</summary>
    TemplateSyncResult SyncTemplate(string routeId, string templateId);

    /// <summary>某路由上模板行的概况，用于「解除模板」前的确认。</summary>
    TemplateRowSummary SummarizeTemplateRows(string routeId);

    /// <summary>解除模板：删掉该路由的全部模板行。</summary>
    /// <returns>删掉的条数。</returns>
    int DetachTemplate(string routeId);

    /// <summary>整张变量表导出成 JSON。</summary>
    string ExportJson();

    /// <summary>导入前的预检：读得懂吗、有几条。不改动变量表。</summary>
    VariableImportPreview PreviewImport(string json, string? routeId = null);

    /// <summary>按范围导入。</summary>
    /// <param name="json">变量表 JSON。</param>
    /// <param name="mode">覆盖范围。</param>
    /// <param name="routeId"><see cref="VariableImportMode.ReplaceRoute"/> 时的目标路由。</param>
    VariableImportResult Import(string json, VariableImportMode mode, string? routeId);

    /// <summary>算出批量改地址会改哪些，不落库。</summary>
    /// <param name="scopeRouteId">范围：路由 Id；空串表示全部设备。</param>
    /// <param name="find">查找内容。</param>
    /// <param name="replaceWith">替换为。</param>
    /// <param name="useRegex">是否按正则。</param>
    AddressRewritePreview PreviewRewrite(string scopeRouteId, string find, string replaceWith, bool useRegex);

    /// <summary>把批量改地址的预览落库，并记一条日志。</summary>
    /// <param name="changes">预览结果。</param>
    /// <param name="scopeRouteId">范围，只用于日志。</param>
    /// <returns>实际改了的条数。</returns>
    int ApplyRewrite(IReadOnlyList<AddressRewrite> changes, string scopeRouteId);
}

// ============================================================================
// 实现
// ============================================================================

/// <summary><see cref="IWebVariableEditor"/> 的实现。</summary>
public sealed class WebVariableEditor : IWebVariableEditor
{
    /// <summary>
    /// 轮询周期的下限（毫秒）。
    /// </summary>
    /// <remarks>更短的周期会让轮询挤占整条链路，写入与手动读都得排队。</remarks>
    public const int MinScanRateMs = 200;

    /// <summary>变量表。</summary>
    private readonly WebVariableStore _store;

    /// <summary>设备配置：候选项的显示名与协议。</summary>
    private readonly WebDeviceStore _devices;

    /// <summary>模板库。</summary>
    private readonly WebTemplateStore _templates;

    /// <summary>会话：宿主上当前有哪些路由。</summary>
    private readonly EngineSession _session;

    /// <summary>应用日志。</summary>
    private readonly AppLogStore _log;

    /// <param name="store">变量表，必填。</param>
    /// <param name="devices">设备配置，必填。</param>
    /// <param name="templates">模板库，必填。</param>
    /// <param name="session">会话，必填。</param>
    /// <param name="log">应用日志，必填。</param>
    public WebVariableEditor(
        WebVariableStore store,
        WebDeviceStore devices,
        WebTemplateStore templates,
        EngineSession session,
        AppLogStore log)
    {
        _store     = store     ?? throw new ArgumentNullException(nameof(store));
        _devices   = devices   ?? throw new ArgumentNullException(nameof(devices));
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _session   = session   ?? throw new ArgumentNullException(nameof(session));
        _log       = log       ?? throw new ArgumentNullException(nameof(log));
    }

    // ========================================================================
    // 候选项
    // ========================================================================

    /// <inheritdoc />
    public IReadOnlyList<VariableRouteChoice> RouteChoices() =>
        BuildRouteChoices(_session.Routes, _devices.GetAll(), _store.GetAll());

    /// <summary>
    /// 汇总三个来源，构造路由候选列表。
    /// </summary>
    /// <param name="hostRoutes">宿主当前登记的路由。</param>
    /// <param name="devices">本地设备配置。</param>
    /// <param name="variables">变量表。</param>
    /// <remarks>
    /// <para>三个来源缺一不可，各自覆盖一种现实情况：</para>
    /// <list type="number">
    ///   <item><b>宿主已注册的路由</b>——当前真正能读写的设备。</item>
    ///   <item><b>本地设备配置</b>——已配好但还没连接的设备。变量要能<b>提前</b>配好，
    ///         不能等设备上线才允许录入。这一步同时用本地的显示名覆盖宿主给的
    ///         裸 RouteId，让下拉框显示「一号线主控」而不是「PLC-1」。</item>
    ///   <item><b>变量表里出现过的路由</b>——设备配置被删了但变量还在，
    ///         若不补进来，这些变量在左栏里会归属到一个不存在的分组而彻底看不见。</item>
    /// </list>
    /// <para>
    /// 用字典按 RouteId 去重，顺序即优先级：本地名字优先于宿主的裸 Id，
    /// 而孤儿变量只在前两者都没有时才补位。比较器用 <c>OrdinalIgnoreCase</c>：
    /// RouteId 在不同来源可能大小写不一致，但显然应当算同一条路由。
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<VariableRouteChoice> BuildRouteChoices(
        IEnumerable<RouteDto> hostRoutes,
        IEnumerable<WebDeviceRecord> devices,
        IEnumerable<WebVariable> variables)
    {
        Dictionary<string, VariableRouteChoice> map = new(StringComparer.OrdinalIgnoreCase);

        // 来源一：宿主当前登记的路由，此时只有裸 RouteId 可用作显示名
        foreach (RouteDto r in hostRoutes)
            map[r.RouteId] = new VariableRouteChoice(r.RouteId, r.RouteId, r.ProtocolId);

        // 来源二：本地设备配置，提供人类可读的名字；未连接的设备也在这里
        foreach (WebDeviceRecord d in devices)
        {
            // 名字留空的设备回落到 RouteId，避免下拉框出现空白项
            string name = string.IsNullOrWhiteSpace(d.Name) ? d.RouteId : d.Name;

            map[d.RouteId] = map.TryGetValue(d.RouteId, out VariableRouteChoice? existing)
                // 宿主已有该路由：只替换显示名，保留宿主给的 ProtocolId（那是权威值）
                ? existing with { Name = name }
                // 设备已配置但未连接，整条都取自本地
                : new VariableRouteChoice(d.RouteId, name, d.ProtocolId);
        }

        // 来源三：孤儿变量所引用的路由（设备配置已删但变量还在）
        foreach (WebVariable v in variables)
        {
            if (string.IsNullOrWhiteSpace(v.RouteId) || map.ContainsKey(v.RouteId)) continue;

            // 协议未知，留空字符串；至少让这些变量在左栏有个可见的归属
            map[v.RouteId] = new VariableRouteChoice(v.RouteId, v.RouteId, string.Empty, Orphan: true);
        }

        return map.Values.ToList();
    }

    internal static Dictionary<string, string> RouteLabels(IReadOnlyList<VariableRouteChoice> routes)
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in routes.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            bool duplicate = group.Count() > 1;
            foreach (var route in group)
                labels[route.RouteId] = duplicate ? $"{route.Name}（{route.RouteId}）" : route.Name;
        }
        return labels;
    }

    // ========================================================================
    // 增改删
    // ========================================================================

    /// <inheritdoc />
    /// <remarks>
    /// 变量只写本地，不触碰宿主——它是上位机的配置，不属于 Hosting.App。
    /// 因此本方法是同步的，也不要求宿主在线。
    /// </remarks>
    public VariableSaveResult Save(VariableDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.RouteId))
            return new(VariableSaveStatus.Invalid, string.Empty, "名称、路由为必填");
        if (draft.DataType != WebVariable.RawType && string.IsNullOrWhiteSpace(draft.Address))
            return new(VariableSaveStatus.Invalid, string.Empty, "普通变量的地址为必填");

        if (draft.DataType == WebVariable.RawType && draft.InitialRawOptions?.Problem() is { } problem)
            return new(VariableSaveStatus.Invalid, string.Empty, problem);

        return _store.SaveDefinition(draft, row =>
        {
            ApplyDefinition(row, draft);
            if (!row.FromTemplate)
            {
                row.Note = draft.Note.Trim();
                row.Access = draft.Access;
            }
            row.DisplayValue = "--";
            row.IsError = false;
            if (row.IsRaw) row.LastReadAt = row.LastGoodAt = null;
        });
    }

    /// <summary>
    /// 把表单里的定义字段规范化后写到变量上。新增与编辑共用，模板行也照样适用。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>去首尾空白：末尾空格会让 "PLC1" 与 "PLC1 " 被当成两条不同路由。</item>
    ///   <item>长度至少 1：0 会被部分协议判为非法请求。</item>
    ///   <item>小数位只对数值类型有意义：类型改成 Bool / String 之后还留着旧值，
    ///         表单上看不到（那一项已隐藏），却仍在换算。</item>
    ///   <item>轮询周期不低于 <see cref="MinScanRateMs"/>。</item>
    ///   <item>单位不归模板管——模板里根本没有这一项，模板行也照样能改。</item>
    /// </list>
    /// </remarks>
    private static void ApplyDefinition(WebVariable v, VariableDraft d)
    {
        v.Name = d.Name.Trim();
        v.RouteId = d.RouteId.Trim();
        v.DataType = d.DataType;
        v.Address = v.IsRaw ? string.Empty : d.Address.Trim();
        if (v.IsRaw)
        {
            if (d.OriginalRawOptions is { } original && d.InitialRawOptions is { } edited && v.RawOptions is { } current)
                v.RawOptions = current.ApplyEdits(original, edited);
            else
                v.RawOptions ??= d.InitialRawOptions ?? new();
            v.Polling = false;
        }
        else
        {
            v.RawOptions = null;
        }
        v.Length = v.IsRaw ? 0 : Math.Max(1, d.Length);
        v.Decimals = VariableScale.Supports(d.DataType) ? d.Decimals : 0;
        v.ScanRateMs = Math.Max(MinScanRateMs, d.ScanRateMs);
        v.Unit = v.IsRaw ? string.Empty : d.Unit.Trim();
    }

    /// <inheritdoc />
    /// <remarks>
    /// 轮询状态要持久化：现场重启浏览器后，操作员期望原先在轮询的变量继续在轮。
    /// </remarks>
    public void TogglePolling(string id)
    {
        WebVariable? row = _store.GetAll().FirstOrDefault(v => v.Id == id);
        if (row is null || !row.CanRead) return;

        row.Polling = !row.Polling;
        _store.Update(row);
    }

    /// <inheritdoc />
    public VariableRemoveStatus Remove(string id)
    {
        WebVariable? row = _store.GetAll().FirstOrDefault(v => v.Id == id);
        if (row is null) return VariableRemoveStatus.Gone;

        // 模板行由模板管：单删了，下次同步又会加回来。要去掉整套，走「解除模板」
        if (row.FromTemplate) return VariableRemoveStatus.FromTemplate;

        return _store.Remove(id) ? VariableRemoveStatus.Removed : VariableRemoveStatus.Gone;
    }

    /// <inheritdoc />
    public int PurgeRoute(string routeId)
    {
        int n = _store.RemoveByRoute(routeId);
        if (n > 0) _log.Info("Variables", "清空残留路由 " + routeId + " 的 " + n + " 条变量");
        return n;
    }

    // ========================================================================
    // 模板
    // ========================================================================

    /// <inheritdoc />
    public string BoundTemplateOf(string routeId) => _store.TemplateIdOf(routeId);

    /// <inheritdoc />
    /// <remarks>
    /// 用<b>展开后</b>的清单：模板可能引用了「启停」这类公共模板，
    /// 直接传 <c>template.Slots</c> 会漏掉引用进来的全部槽位，而且不报错——
    /// 同步完看起来成功了，只是少了几个变量。这件事收在这里，调用方不必记得。
    /// </remarks>
    public TemplateSyncResult SyncTemplate(string routeId, string templateId)
    {
        WebDeviceTemplate? tpl = _templates.Get(templateId);
        if (tpl is null || string.IsNullOrWhiteSpace(routeId))
            return new TemplateSyncResult(false, string.Empty, 0);

        int n = _store.ApplyTemplate(routeId, tpl, _templates.ResolveSlots(tpl.Id));
        if (n > 0) _log.Info("Variables", "按模板「" + tpl.Name + "」同步 " + routeId + "：" + n + " 处");
        return new TemplateSyncResult(true, tpl.Name, n);
    }

    /// <inheritdoc />
    public TemplateRowSummary SummarizeTemplateRows(string routeId) => _store.SummarizeTemplateRows(routeId);

    /// <inheritdoc />
    public int DetachTemplate(string routeId)
    {
        int n = _store.DetachTemplate(routeId);
        if (n > 0) _log.Info("Variables", "解除 " + routeId + " 的模板，删除 " + n + " 条模板变量");
        return n;
    }

    // ========================================================================
    // 导入导出
    // ========================================================================

    /// <inheritdoc />
    public string ExportJson() => _store.ExportJson();

    /// <inheritdoc />
    public VariableImportPreview PreviewImport(string json, string? routeId = null)
    {
        try
        {
            var rows = WebVariableStore.ReadExchangeFile(json);
            return rows.Count == 0
                ? new VariableImportPreview(0, "文件里没有变量")
                : new VariableImportPreview(rows.Count, string.Empty,
                    rows.Count(v => string.Equals(v.RouteId, routeId, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or ArgumentException)
        {
            // 语法错误、结构对不上（例如拿模板文件当变量表）对操作员是同一种处置：换个文件
            return new VariableImportPreview(0, "读不懂这个文件：" + ex.Message);
        }
    }

    /// <inheritdoc />
    public VariableImportResult Import(string json, VariableImportMode mode, string? routeId)
    {
        VariableImportResult r = _store.ImportJson(json, mode, routeId);
        _log.Info("Variables", "导入变量 " + r.Imported + " 条（" + mode
            + (mode == VariableImportMode.ReplaceRoute ? " " + routeId : string.Empty)
            + (r.Removed > 0 ? "，覆盖删除 " + r.Removed + " 条" : string.Empty) + "）");
        return r;
    }

    // ========================================================================
    // 批量改地址
    // ========================================================================

    /// <inheritdoc />
    /// <remarks>
    /// 计算委托给 <see cref="AddressRewriter"/>——它是纯函数且有测试覆盖，
    /// 正则超时、无效捕获组这类边角情况都在那里处理。
    /// </remarks>
    public AddressRewritePreview PreviewRewrite(string scopeRouteId, string find, string replaceWith, bool useRegex)
    {
        if (string.IsNullOrEmpty(find)) return AddressRewritePreview.Empty;

        IEnumerable<WebVariable> scope = _store.GetAll().Where(v => !v.IsRaw);
        if (!string.IsNullOrEmpty(scopeRouteId))
            scope = scope.Where(v => string.Equals(v.RouteId, scopeRouteId, StringComparison.OrdinalIgnoreCase));

        bool ok = AddressRewriter.TryPreview(
            scope.Select(v => new AddressCandidate(v.Id, v.Name, v.Address)),
            find, replaceWith, useRegex,
            out IReadOnlyList<AddressRewrite> changes, out string error);

        return new AddressRewritePreview(changes, ok ? string.Empty : (error ?? "预览失败"));
    }

    /// <inheritdoc />
    /// <remarks>
    /// 一次锁、一次落盘、一次事件——逐条更新会在几百条时把界面刷到卡顿。
    /// 要记日志：换 PLC 时一次改几百条地址，事后对不上时全靠这条记录。
    /// </remarks>
    public int ApplyRewrite(IReadOnlyList<AddressRewrite> changes, string scopeRouteId)
    {
        if (changes.Count == 0) return 0;

        int n = _store.ApplyAddressChanges(
            changes.ToDictionary(c => c.Id, c => c.NewAddress, StringComparer.Ordinal));

        _log.Info("Variables", "批量改地址 " + n + " 条（"
            + (string.IsNullOrEmpty(scopeRouteId) ? "全部设备" : scopeRouteId) + "）");
        return n;
    }
}
