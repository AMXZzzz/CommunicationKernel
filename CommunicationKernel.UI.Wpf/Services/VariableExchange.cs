#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/VariableExchange.cs
// 层级: UI 层 — WPF 服务
// 作用: 变量表的 JSON 导入 / 导出规则。变量配置页的导入、导出两个弹层只负责
//       选文件、摆预览、调这里；规则都在这里，能单独测。
//
// 文件格式（与此前的导出兼容，老文件照样能导入）:
//   [
//     { "deviceId": "plc1", "name": "频率给定", "address": "40001",
//       "dataType": "Int16", "access": "R/W", "unit": "Hz", "category": "参数",
//       "description": "…", "length": 2, "decimals": 1, "polling": true, "scanRateMs": 500 },
//     …
//   ]
//   access 写 R / W / R/W；dataType 写类型名。length / decimals / polling / scanRateMs / templateId 是后加的，
//   老文件里没有就按默认值。templateId 只在变量来自模板时写，与设备 Id 一样不受勾选控制。
//
// 此前的问题（都在两个弹层的 code-behind 里）:
//   导出手拼字符串，只转义了 \ " 换行 回车：备注里有个 Tab，写出来的文件就不是合法 JSON，
//     自己都导不回来。
//   导入用正则切对象、只认字符串值：值里带花括号就切错；写成数字的值（"address": 40001）
//     读成空、整行被跳过；\u 转义不解码。
//   导出不带长度、小数位、轮询设置：导出再导入，模板带来的小数位没了，开着的轮询全关了。
//   勾了「清空已有变量」时，预览仍拿将被清掉的旧行去重：把导出的文件改几处再清空导入，
//     原有的行全被判成「地址重复」跳过，接着清空把它们删掉——最后只剩新加的那几行。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>导出时写哪些字段。设备 Id 总是写，不在此列。</summary>
    [Flags]
    public enum VariableExportFields
    {
        /// <summary>只写设备 Id。</summary>
        None = 0,

        /// <summary>名称。</summary>
        Name = 1,

        /// <summary>地址。</summary>
        Address = 2,

        /// <summary>数据类型，连同读取长度与小数位——三者一起才说清这个寄存器怎么解释。</summary>
        Type = 4,

        /// <summary>读写方向。</summary>
        Access = 8,

        /// <summary>单位。</summary>
        Unit = 16,

        /// <summary>分类。</summary>
        Category = 32,

        /// <summary>用途说明。</summary>
        Description = 64,

        /// <summary>轮询开关与扫描周期。</summary>
        Polling = 128,

        /// <summary>全部。</summary>
        All = Name | Address | Type | Access | Unit | Category | Description | Polling,
    }

    /// <summary>
    /// 一次导入的预检结果：将写入哪些、跳过多少、为什么跳过、要先清掉什么。
    /// </summary>
    public sealed class VariableImportPlan
    {
        /// <param name="problem">整份文件用不了的原因；能用时为空串。</param>
        /// <param name="items">将写入的变量。</param>
        /// <param name="raw">桌面端无法采集的自由协议变量数。</param>
        /// <param name="invalid">缺名称或地址、或者根本不是对象的条目数。</param>
        /// <param name="unknownDevice">按文件分配设备时，设备不存在的条目数。</param>
        /// <param name="duplicates">地址与已有变量或本批其它行重复的条目数。</param>
        /// <param name="clearDevices">导入前要清空变量的设备；没勾清空时为空。</param>
        /// <param name="clearCount">将被清掉的已有变量条数。</param>
        internal VariableImportPlan(
            string problem, IReadOnlyList<VariableItem> items,
            int invalid, int raw, int unknownDevice, int duplicates,
            IReadOnlyList<string> clearDevices, int clearCount)
        {
            Problem = problem;
            Items = items;
            Invalid = invalid;
            Raw = raw;
            UnknownDevice = unknownDevice;
            Duplicates = duplicates;
            ClearDevices = clearDevices;
            ClearCount = clearCount;
        }

        /// <summary>整份文件用不了的原因（不是 JSON、不是数组）；能用时为空串。</summary>
        public string Problem { get; }

        /// <summary>将写入的变量。</summary>
        public IReadOnlyList<VariableItem> Items { get; }

        /// <summary>缺名称或地址、或者根本不是对象的条目数。</summary>
        public int Invalid { get; }

        /// <summary>桌面端无法导入的自由协议行。</summary>
        public int Raw { get; }

        /// <summary>按文件分配设备时，设备不存在的条目数。</summary>
        public int UnknownDevice { get; }

        /// <summary>地址与已有变量或本批其它行重复的条目数。</summary>
        public int Duplicates { get; }

        /// <summary>跳过的总条数。</summary>
        public int Skipped => Invalid + Raw + UnknownDevice + Duplicates;

        /// <summary>导入前要清空变量的设备；没勾清空时为空。</summary>
        public IReadOnlyList<string> ClearDevices { get; }

        /// <summary>将被清掉的已有变量条数。</summary>
        public int ClearCount { get; }

        /// <summary>能不能导：文件可用且至少有一条可写入。</summary>
        public bool CanImport => Problem.Length == 0 && Items.Count > 0;

        /// <summary>整份用不了时的结果。</summary>
        internal static VariableImportPlan Failed(string problem) =>
            new VariableImportPlan(problem, Array.Empty<VariableItem>(), 0, 0, 0, 0, Array.Empty<string>(), 0);
    }

    /// <summary>变量表的 JSON 导入 / 导出。</summary>
    public static class VariableExchange
    {
        /// <summary>
        /// 导入时扫描周期的下限（毫秒）。
        /// </summary>
        /// <remarks>
        /// 与 Web 端同一个数。文件是可以手改的，一个写成 1 的周期会让这条变量每毫秒读一次，
        /// 把串口 / 慢速 PLC 占满，别的变量都排不上队。
        /// </remarks>
        public const int MinScanRateMs = 200;

        /// <summary>没写分类时用的分类。</summary>
        public const string DefaultCategory = "状态点";

        /// <summary>解析选项：容忍手改文件里常见的尾逗号与注释。</summary>
        private static readonly JsonDocumentOptions ParseOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        };

        // ============================================================================
        // 导出
        // ============================================================================

        /// <summary>
        /// 取要导出的变量。
        /// </summary>
        /// <param name="all">全部变量。</param>
        /// <param name="deviceId">只导这台设备的；为空导全部。</param>
        /// <returns>变量，顺序与变量表一致。</returns>
        public static IReadOnlyList<VariableItem> Select(IEnumerable<VariableItem> all, string deviceId) =>
            (all ?? Enumerable.Empty<VariableItem>())
                .Where(v => v != null && (string.IsNullOrEmpty(deviceId) || SameDevice(v.DeviceId, deviceId)))
                .ToList();

        /// <summary>
        /// 把变量写成 JSON 文本。
        /// </summary>
        /// <param name="items">要导出的变量。</param>
        /// <param name="fields">写哪些字段；设备 Id 总是写——没有它，文件再导入时不知道挂到哪台设备。</param>
        /// <returns>UTF-8 文本（调用方按无 BOM 的 UTF-8 写盘）。</returns>
        /// <remarks>
        /// 用 <see cref="Utf8JsonWriter"/> 而不是手拼：转义交给它，Tab、控制字符、引号一律正确。
        /// 编码器用宽松模式，中文原样写出，打开文件能直接看懂；控制字符与引号照样转义。
        /// </remarks>
        public static string ToJson(IEnumerable<VariableItem> items, VariableExportFields fields)
        {
            using MemoryStream ms = new MemoryStream();
            using (Utf8JsonWriter w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                w.WriteStartArray();
                foreach (VariableItem v in items ?? Enumerable.Empty<VariableItem>())
                {
                    if (v == null) continue;

                    w.WriteStartObject();
                    w.WriteString("deviceId", v.DeviceId ?? "");
                    w.WriteString("id", v.Id);
                    // 模板标记：清空后重新导入时靠它保住「这行由模板维护」，否则模板删掉这个功能时这行成了孤儿
                    if (v.FromTemplate) w.WriteString("templateId", v.TemplateId);
                    if (fields.HasFlag(VariableExportFields.Name)) w.WriteString("name", v.Name ?? "");
                    if (fields.HasFlag(VariableExportFields.Address)) w.WriteString("address", v.Address ?? "");
                    if (fields.HasFlag(VariableExportFields.Type))
                    {
                        w.WriteString("dataType", v.DataType.ToString());
                        w.WriteNumber("length", v.Length);
                        w.WriteNumber("decimals", v.Decimals);
                    }
                    if (fields.HasFlag(VariableExportFields.Access)) w.WriteString("access", AccessText(v.Access));
                    if (fields.HasFlag(VariableExportFields.Unit)) w.WriteString("unit", v.Unit ?? "");
                    if (fields.HasFlag(VariableExportFields.Category)) w.WriteString("category", v.Category ?? "");
                    if (fields.HasFlag(VariableExportFields.Description)) w.WriteString("description", v.Description ?? "");
                    if (fields.HasFlag(VariableExportFields.Polling))
                    {
                        w.WriteBoolean("polling", v.IsPollingEnabled);
                        w.WriteNumber("scanRateMs", v.ScanRateMs);
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
        }

        /// <summary>读写方向 → 文件里的写法：R / W / R/W。</summary>
        /// <param name="access">读写方向。</param>
        /// <returns>文案。</returns>
        public static string AccessText(VariableAccess access) => access switch
        {
            VariableAccess.ReadOnly => "R",
            VariableAccess.WriteOnly => "W",
            _ => "R/W",
        };

        // ============================================================================
        // 导入
        // ============================================================================

        /// <summary>
        /// 预检一份导入文件。
        /// </summary>
        /// <param name="json">文件内容。</param>
        /// <param name="targetDeviceId">
        /// 非空：全部导入到这台设备，文件里的 deviceId 不看；
        /// 为空：按文件里每行的 deviceId 分配，设备不存在的跳过。
        /// </param>
        /// <param name="clearFirst">导入前是否清空目标设备上已有的变量。</param>
        /// <param name="existing">变量表当前的内容。</param>
        /// <param name="deviceIds">现有设备的 Id，按文件分配时据此校验。</param>
        /// <returns>预检结果；不改动任何东西。</returns>
        /// <remarks>
        /// 去重键是「设备 + 地址」，忽略大小写。勾了清空时，将被清掉的那些设备上的旧变量
        /// <b>不参与</b>去重——它们马上就没了，拿它们去重只会把文件里对应的行跳过，
        /// 结果是清空之后这些行一条也没导进来。
        /// <para>
        /// 按文件分配时要清的设备是「文件里出现过、且确实存在」的那几台：
        /// 不在文件里的设备，变量一条不动。
        /// </para>
        /// </remarks>
        public static VariableImportPlan Plan(
            string json, string targetDeviceId, bool clearFirst,
            IReadOnlyList<VariableItem> existing, IEnumerable<string> deviceIds)
        {
            if (string.IsNullOrWhiteSpace(json))
                return VariableImportPlan.Failed("文件是空的");

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json, ParseOptions);
            }
            catch (JsonException ex)
            {
                string where = ex.LineNumber.HasValue ? "第 " + (ex.LineNumber.Value + 1) + " 行附近" : "";
                return VariableImportPlan.Failed("不是有效的 JSON" + (where.Length > 0 ? "：" + where : ""));
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return VariableImportPlan.Failed("JSON 格式不对：最外层应当是数组 [...]");

                return PlanRows(doc.RootElement, targetDeviceId, clearFirst,
                    existing ?? Array.Empty<VariableItem>(),
                    deviceIds ?? Enumerable.Empty<string>());
            }
        }

        /// <summary>
        /// 按预检结果执行导入：先清空（若勾了），再逐条写入。
        /// </summary>
        /// <param name="variables">变量表。</param>
        /// <param name="plan">预检结果，应当在点「导入」的这一刻按当前变量表重新算过。</param>
        /// <returns>写入的条数。</returns>
        public static int Apply(IVariableService variables, VariableImportPlan plan)
        {
            if (variables == null) throw new ArgumentNullException(nameof(variables));
            if (plan == null || !plan.CanImport) return 0;

            foreach (string device in plan.ClearDevices)
                variables.RemoveByRoute(device);

            foreach (VariableItem v in plan.Items)
                variables.Add(v);

            return plan.Items.Count;
        }

        /// <summary>逐行映射、校验、去重。</summary>
        private static VariableImportPlan PlanRows(
            JsonElement array, string targetDeviceId, bool clearFirst,
            IReadOnlyList<VariableItem> existing, IEnumerable<string> deviceIds)
        {
            // 设备 Id 大小写不敏感地认，写入时用设备自己的写法
            Dictionary<string, string> devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in deviceIds)
            {
                if (!string.IsNullOrEmpty(id) && !devices.ContainsKey(id))
                    devices[id] = id;
            }

            bool toTarget = !string.IsNullOrEmpty(targetDeviceId);
            int invalid = 0, raw = 0, unknown = 0;
            List<VariableItem> mapped = new List<VariableItem>();

            foreach (JsonElement row in array.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    invalid++;
                    continue;
                }

                Row r = new Row(row);
                if (string.Equals(r.Text("dataType").Trim(), "Raw", StringComparison.OrdinalIgnoreCase))
                {
                    raw++;
                    continue;
                }
                string name = r.Text("name").Trim();
                string address = r.Text("address").Trim();
                if (name.Length == 0 || address.Length == 0)
                {
                    invalid++;
                    continue;
                }

                string deviceId;
                if (toTarget)
                {
                    deviceId = targetDeviceId;
                }
                else if (!devices.TryGetValue(r.Text("deviceId", "routeId").Trim(), out deviceId))
                {
                    unknown++;
                    continue;
                }

                var item = ToItem(r, deviceId, name, address);
                string sourceId = r.Text("id").Trim();
                // 同设备恢复需保留产线/MES 的点位引用；复制到另一设备则是一个新点位。
                if (sourceId.Length > 0 && SameDevice(deviceId, r.Text("deviceId", "routeId").Trim()))
                    item.Id = sourceId;
                mapped.Add(item);
            }

            // 要先清空的设备：当前设备模式就是那一台；按文件分配时是文件里出现过的那几台
            List<string> clear = !clearFirst
                ? new List<string>()
                : toTarget
                    ? new List<string> { targetDeviceId }
                    : mapped.Select(v => v.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            HashSet<string> clearSet = new HashSet<string>(clear, StringComparer.OrdinalIgnoreCase);
            HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            int clearCount = 0;
            foreach (VariableItem v in existing)
            {
                if (v == null) continue;
                if (clearSet.Contains(v.DeviceId ?? ""))
                {
                    clearCount++;
                    continue;
                }
                usedIds.Add(v.Id);
                if (!string.IsNullOrEmpty(v.Address))
                    taken.Add(Key(v.DeviceId, v.Address));
            }

            int duplicates = 0;
            List<VariableItem> items = new List<VariableItem>();
            foreach (VariableItem v in mapped)
            {
                if (!taken.Add(Key(v.DeviceId, v.Address)))
                {
                    duplicates++;
                    continue;
                }
                while (!usedIds.Add(v.Id)) v.Id = Guid.NewGuid().ToString();
                items.Add(v);
            }

            // 一条都导不进来时不清空：清空是为了换成文件里的内容，没内容可换就不该动
            if (items.Count == 0)
            {
                clear.Clear();
                clearCount = 0;
            }

            return new VariableImportPlan(string.Empty, items, invalid, raw, unknown, duplicates, clear, clearCount);
        }

        /// <summary>一行 → 变量。名称、地址、设备已由调用方校验过。</summary>
        private static VariableItem ToItem(Row r, string deviceId, string name, string address)
        {
            VariableDataType dataType = ParseDataType(r.Text("dataType"));

            int decimals = r.Int("decimals") ?? 0;
            decimals = VariableItem.SupportsDecimals(dataType)
                ? Math.Clamp(decimals, 0, VariableItem.MaxDecimals)
                : 0;

            int scanRate = r.Int("scanRateMs") ?? 0;
            string category = r.Text("category").Trim();

            return new VariableItem
            {
                DeviceId = deviceId,
                Name = name,
                Address = address,
                DataType = dataType,
                Access = r.Bool("readOnly") == true ? VariableAccess.ReadOnly : ParseAccess(r.Text("access")),
                Unit = r.Text("unit").Trim(),
                Category = category.Length > 0 ? category : DefaultCategory,
                Description = r.Text("description", "note").Trim(),
                TemplateId = r.Text("templateId").Trim(),
                Length = LocalVariableStore.LengthFor(dataType, r.Int("length") ?? 0),
                Decimals = decimals,
                IsPollingEnabled = r.Bool("polling") ?? false,
                ScanRateMs = scanRate > 0 ? Math.Max(MinScanRateMs, scanRate) : 200,
            };
        }

        /// <summary>
        /// 解析数据类型。
        /// </summary>
        /// <param name="s">类型名，大小写不敏感。</param>
        /// <returns>认出来的类型；认不出来时为 Int16。</returns>
        /// <remarks>
        /// 认不出来回落 Int16 而不是跳过：文件常来自别的工具，类型名五花八门，
        /// 为一个类型名让整行进不来得不偿失；类型错了在表里一眼能看见，也能直接改。
        /// <para>
        /// <b>只认名字，不认数字。</b><c>Enum.TryParse("3")</c> 会得到 Int32、
        /// <c>"99"</c> 也会「成功」得到一个不存在的类型——两端的枚举编号不同，按数字认必然认错。
        /// </para>
        /// </remarks>
        public static VariableDataType ParseDataType(string s)
        {
            string name = (s ?? "").Trim();
            foreach (VariableDataType t in Enum.GetValues<VariableDataType>())
            {
                if (string.Equals(t.ToString(), name, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            return VariableDataType.Int16;
        }

        /// <summary>兼容两端的读写方向：R / ReadOnly / 1 为只读，W / WriteOnly / 2 为只写。</summary>
        /// <param name="s">文案，大小写不敏感。</param>
        /// <returns>读写方向。</returns>
        public static VariableAccess ParseAccess(string s)
        {
            string a = (s ?? "").Trim().ToUpperInvariant();
            if (a == "1" || a == "R" || a == "READONLY") return VariableAccess.ReadOnly;
            if (a == "2" || a == "W" || a == "WRITEONLY") return VariableAccess.WriteOnly;
            return VariableAccess.ReadWrite;
        }

        /// <summary>去重键。</summary>
        private static string Key(string deviceId, string address) => (deviceId ?? "") + "|" + (address ?? "");

        /// <summary>两个设备 Id 是否指同一台（忽略大小写，与变量表按设备删改的口径一致）。</summary>
        private static bool SameDevice(string a, string b) =>
            string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 一行 JSON 对象的宽容读取：键名大小写不敏感，值写成字符串、数字、布尔都认。
        /// </summary>
        /// <remarks>
        /// 文件常被人在 Excel / 记事本里改过、或由别的工具生成：
        /// <c>"Address": 40001</c> 与 <c>"address": "40001"</c> 应当是一回事。
        /// 同名键出现多次时取第一个。
        /// </remarks>
        private readonly struct Row
        {
            /// <summary>键 → 值。</summary>
            private readonly Dictionary<string, JsonElement> _props;

            /// <param name="obj">JSON 对象。</param>
            public Row(JsonElement obj)
            {
                _props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty p in obj.EnumerateObject())
                {
                    if (!_props.ContainsKey(p.Name))
                        _props[p.Name] = p.Value;
                }
            }

            /// <summary>取文本；没有或是 null / 对象 / 数组时为空串。</summary>
            public string Text(string key, string alias = null)
            {
                if (!_props.TryGetValue(key, out JsonElement e) && (alias == null || !_props.TryGetValue(alias, out e))) return "";
                return e.ValueKind switch
                {
                    JsonValueKind.String => e.GetString() ?? "",
                    JsonValueKind.Number => e.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => "",
                };
            }

            /// <summary>取整数；没有或不是整数时为 null。</summary>
            public int? Int(string key)
            {
                if (!_props.TryGetValue(key, out JsonElement e)) return null;
                if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int n)) return n;
                if (e.ValueKind == JsonValueKind.String &&
                    int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                    return n;
                return null;
            }

            /// <summary>取布尔；认 true/false、1/0 与它们的字符串写法；认不出来时为 null。</summary>
            public bool? Bool(string key)
            {
                if (!_props.TryGetValue(key, out JsonElement e)) return null;
                switch (e.ValueKind)
                {
                    case JsonValueKind.True: return true;
                    case JsonValueKind.False: return false;
                    case JsonValueKind.Number when e.TryGetInt32(out int n): return n != 0;
                    case JsonValueKind.String:
                        string s = (e.GetString() ?? "").Trim();
                        if (bool.TryParse(s, out bool b)) return b;
                        if (s == "1") return true;
                        if (s == "0") return false;
                        return null;
                    default: return null;
                }
            }
        }
    }
}
