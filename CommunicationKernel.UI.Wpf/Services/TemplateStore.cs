#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/TemplateStore.cs
// 层级: UI 层 — WPF 服务实现
// 作用: 寄存器模板库的磁盘持久化，并负责把引用展开成一份完整功能槽清单。
//
// 与 Web 端的关系：
//   对应 CommunicationKernel.UI.WebMaster/Services/Templates/WebTemplateStore.cs。
//   两端各存各的（本端 config\templates.json，Web 端 config\web-templates.json），
//   展开与环检测的规则逐条一致。
//
// 模板为什么要能互相引用：
//   一条产线上十几台设备，「通用启停」那几个槽位是一样的。不引用的话，
//   改一处要挨个模板改一遍，而漏改的那个不会报错——它只是比别人少一个功能，
//   要到同步完发现变量表里缺了一条才知道。
//
// 线程安全：所有公开方法内部加锁，与 DeviceConfigStore / LineConfigStore 一致。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Unicode;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services {

    /// <summary>寄存器模板库的磁盘持久化。线程安全。</summary>
    public sealed class TemplateStore {

        // ============================================================================
        // 常量与字段
        // ============================================================================

        /// <summary>日志分类名。</summary>
        private const string Cat = "模板";

        /// <summary>导出文件的格式标识，导入时据此拒绝不相干的 JSON。</summary>
        private const string SchemaId = "ck.device-template.v1";

        /// <summary>
        /// 配置文件完整路径。
        /// </summary>
        /// <remarks>
        /// 做成实例字段而不是静态常量，是为了能在测试里指向临时文件——
        /// 写死的话几个用例会同时读写同一份真实配置，还会把开发机上配好的模板冲掉。
        /// </remarks>
        private readonly string _filePath;

        /// <summary>保护 <see cref="_items"/> 与落盘的互斥锁。</summary>
        private readonly object _lock = new object();

        /// <summary>内存中的模板列表，顺序即界面顺序。</summary>
        private readonly List<DeviceTemplate> _items = new List<DeviceTemplate>();

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>
        /// 导入导出的序列化选项。
        /// </summary>
        /// <remarks>
        /// <c>UnsafeRelaxedJsonEscaping</c> 与 <see cref="JsonFileStore"/> 同理：
        /// 默认编码器会把中文模板名转义成 \uXXXX，导出的文件用记事本打开是一片乱码，
        /// 而导出文件的用途正是发给别人看、别人改。
        /// <para>
        /// <c>PropertyNameCaseInsensitive</c> 是必须的：导出写的是 PascalCase，
        /// 而人手工编辑或用别的工具生成时多半写成 camelCase。区分大小写的话，
        /// 那种文件会被解析成一个所有字段都为 null 的空壳——
        /// 表现是「导入成功了，但一个模板都没有」，而 JSON 本身完全合法。
        /// </para>
        /// <para>
        /// <b>枚举一律写成名字</b>（<c>"Bool"</c>、<c>"ReadOnly"</c>），读时名字与数字都认。
        /// 写数字的话，读写方向在两端的编号不一样——Web 是 ReadWrite=0 / ReadOnly=1 / WriteOnly=2，
        /// 本端是 ReadOnly=0 / WriteOnly=1 / ReadWrite=2——同一个 1，Web 那边是只读，
        /// 到这边成了只写，导入时不报任何错。名字没有这个歧义。
        /// 本端自己的 templates.json 也用这套选项读写，老文件里的数字照样读得出来。
        /// </para>
        /// </remarks>
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        };

        /// <summary>模板库有变。</summary>
        public event Action Changed;

        /// <param name="log">应用日志。</param>
        /// <param name="filePath">配置文件路径；留空用默认位置。</param>
        public TemplateStore(IAppLogger log = null, string filePath = null) {
            _filePath = string.IsNullOrWhiteSpace(filePath) ? WpfPaths.TemplatesFile : filePath;
            _log = log;

            LoadFromDisk();
        }

        // ============================================================================
        // 读取
        // ============================================================================

        /// <summary>全部模板，按界面顺序。</summary>
        /// <returns>一份快照副本，调用方改它不影响库。</returns>
        public IReadOnlyList<DeviceTemplate> GetAll() {
            lock (_lock)
                return _items.ToList();
        }

        /// <summary>按 Id 取模板。</summary>
        /// <param name="id">模板 Id。</param>
        /// <returns>模板；不存在时为 null。</returns>
        public DeviceTemplate Get(string id) {
            if (string.IsNullOrWhiteSpace(id)) return null;

            lock (_lock)
                return _items.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        // ============================================================================
        // 增删改
        // ============================================================================

        /// <summary>新建一个模板。</summary>
        /// <param name="name">模板名。</param>
        /// <returns>新建的模板。</returns>
        public DeviceTemplate Add(string name) {
            DeviceTemplate t = new DeviceTemplate { Name = name ?? "" };

            lock (_lock) {
                _items.Add(t);
                SaveToDisk_NoLock();
            }

            Raise();
            return t;
        }

        /// <summary>
        /// 删除一个模板。
        /// </summary>
        /// <param name="id">模板 Id。</param>
        /// <remarks>
        /// 同时把别的模板对它的引用摘掉。不摘的话会留下一个指向空处的引用，
        /// 展开时静默跳过——那个模板会比昨天少几个槽位，而界面上什么也不说。
        /// </remarks>
        public void Remove(string id) {
            if (string.IsNullOrWhiteSpace(id)) return;

            lock (_lock) {
                _items.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

                foreach (DeviceTemplate t in _items) {
                    int n = t.Includes.RemoveAll(
                        x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

                    if (n > 0)
                        _log?.Warn(Cat, "模板「" + t.Name + "」引用的模板已删除，该引用已一并移除");
                }

                SaveToDisk_NoLock();
            }

            Raise();
        }

        /// <summary>把当前内存状态写盘。</summary>
        public void Save() {
            lock (_lock)
                SaveToDisk_NoLock();

            Raise();
        }

        /// <summary>丢掉内存状态，从磁盘重新载入。</summary>
        public void Reload() {
            lock (_lock) {
                _items.Clear();
                LoadFromDisk_NoLock();
            }

            Raise();
        }

        // ============================================================================
        // 展开
        // ============================================================================

        /// <summary>
        /// 展开一个模板的完整功能槽清单：先按顺序展开引用，再接自有槽位。
        /// </summary>
        /// <param name="id">模板 Id。</param>
        /// <returns>去重后的槽位清单；模板不存在时返回空表。</returns>
        /// <remarks>
        /// <b>同名槽位由自有定义覆盖引用来的。</b>「通用启停」里已有「启动」，
        /// 引用它的模板又自己写了「启动」时，取<b>自有</b>那个——写在这里就是为了改它，
        /// 与 CSS、配置叠加等所有组合体系一致：更具体的覆盖更通用的。
        /// <para>
        /// 位置仍按首次出现确定：被覆盖的槽位留在原位，只换内容。
        /// 否则改一下类型，这一项就会跳到列表末尾，看起来像被删了又加回来。
        /// </para>
        /// <para>
        /// <b>环引用会被截断而不是抛异常。</b> A 引用 B、B 又引用 A 时，
        /// 第二次遇到已在展开路径上的模板就停下并记一条警告。抛异常会让整个
        /// 模板页打不开——配置写坏不该导致界面不可用。正常情况下写不出环
        /// （<see cref="WouldCreateCycle"/> 在添加前就挡住了），这里防的是
        /// 手工编辑 JSON 或导入外部文件。
        /// </para>
        /// </remarks>
        public IReadOnlyList<TemplateSlot> ResolveSlots(string id)
            => ResolveDetailed(id).Select(r => r.Slot).ToList();

        /// <summary>
        /// 与 <see cref="ResolveSlots"/> 相同，但额外给出每一项的来源模板。
        /// </summary>
        /// <param name="id">模板 Id。</param>
        /// <returns>带来源的槽位清单。</returns>
        /// <remarks>
        /// 界面需要按行标出「这一项是自有还是从谁那儿来的」——只有自有项能就地
        /// 编辑，继承项要到来源模板里改。不给来源的话，操作员对着一张混合表
        /// 无从判断哪些能动。
        /// <para>
        /// 同步到变量表只关心槽位本身，因此 <see cref="ResolveSlots"/> 保留为
        /// 简单投影；两者共用同一次展开，规则不会分叉。
        /// </para>
        /// </remarks>
        public IReadOnlyList<ResolvedSlot> ResolveDetailed(string id) {
            lock (_lock) {
                // order 记首次出现顺序，defs 记最终定义。分开两份是因为
                // 「排在哪」与「用谁的定义」是两件事：被覆盖的槽位保持原位置，
                // 只是内容换成覆盖者的
                List<string> order = new List<string>();
                Dictionary<string, ResolvedSlot> defs =
                    new Dictionary<string, ResolvedSlot>(StringComparer.OrdinalIgnoreCase);

                Expand_NoLock(
                    id, id, order, defs,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                return order.Select(n => defs[n]).ToList();
            }
        }

        /// <summary>递归展开。调用方须持有 <see cref="_lock"/>。</summary>
        /// <param name="id">当前展开的模板 Id。</param>
        /// <param name="rootId">最外层模板 Id，用于判定某一项是否「自有」。</param>
        /// <param name="order">按首次出现顺序记录功能名，决定最终排列。</param>
        /// <param name="defs">功能名 → 当前生效的定义；后写入者覆盖先写入者。</param>
        /// <param name="path">当前展开路径上的模板 Id，用于识别环。</param>
        private void Expand_NoLock(
            string id,
            string rootId,
            List<string> order,
            Dictionary<string, ResolvedSlot> defs,
            HashSet<string> path) {

            if (string.IsNullOrWhiteSpace(id)) return;

            // 已在当前路径上 → 成环，截断
            if (!path.Add(id)) {
                _log?.Warn(Cat, "模板引用成环，已截断：" + id);
                return;
            }

            DeviceTemplate t = _items.FirstOrDefault(
                x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

            if (t == null) { path.Remove(id); return; }

            // 先展开引用、后写自有：自有因此是最后写入的，也就覆盖掉同名的引用项
            foreach (string child in t.Includes)
                Expand_NoLock(child, rootId, order, defs, path);

            foreach (TemplateSlot s in t.Slots) {
                string name = (s.Name ?? "").Trim();
                if (name.Length == 0) continue;

                // 位置只在首次出现时确定
                if (!defs.ContainsKey(name)) order.Add(name);

                // 定义永远取最后写入的；来源记的是「谁给出了这个生效定义」，
                // 因此被覆盖时来源也跟着换——界面才不会把一项标成继承却其实可编辑
                bool own = string.Equals(id, rootId, StringComparison.OrdinalIgnoreCase);

                defs[name] = new ResolvedSlot(
                    s.Clone(),
                    own ? "" : t.Id,
                    own ? "" : t.Name);
            }

            // 退出本层：兄弟分支各自引用同一个模板是合法的（菱形），不算环
            path.Remove(id);
        }

        /// <summary>
        /// 判断把 <paramref name="candidateInclude"/> 加进 <paramref name="templateId"/> 是否会成环。
        /// </summary>
        /// <param name="templateId">要加引用的模板。</param>
        /// <param name="candidateInclude">候选被引用的模板。</param>
        /// <returns>会成环则为真。</returns>
        /// <remarks>
        /// 在界面上「添加引用」之前调用。让操作员当场看到「不能选这个」，
        /// 比事后在展开时静默截断要好得多——后者的表现是模板莫名少了几个槽位。
        /// </remarks>
        public bool WouldCreateCycle(string templateId, string candidateInclude) {
            if (string.IsNullOrWhiteSpace(templateId) || string.IsNullOrWhiteSpace(candidateInclude))
                return false;

            // 自引用是最直接的环
            if (string.Equals(templateId, candidateInclude, StringComparison.OrdinalIgnoreCase))
                return true;

            lock (_lock) {
                // 候选者（或它引用的任何一层）已经引用了本模板 → 加进来就成环
                return Reaches_NoLock(
                    candidateInclude, templateId,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        /// <summary>from 沿引用链能否到达 target。调用方须持有 <see cref="_lock"/>。</summary>
        /// <param name="from">起点模板 Id。</param>
        /// <param name="target">目标模板 Id。</param>
        /// <param name="visited">已访问集合，防止在已有的环里打转。</param>
        /// <returns>可达则为真。</returns>
        private bool Reaches_NoLock(string from, string target, HashSet<string> visited) {
            if (!visited.Add(from)) return false;

            if (string.Equals(from, target, StringComparison.OrdinalIgnoreCase)) return true;

            DeviceTemplate t = _items.FirstOrDefault(
                x => string.Equals(x.Id, from, StringComparison.OrdinalIgnoreCase));

            if (t == null) return false;

            return t.Includes.Any(child => Reaches_NoLock(child, target, visited));
        }

        // ============================================================================
        // 导入导出
        // ============================================================================

        /// <summary>把整个模板库导成 JSON。</summary>
        /// <returns>可直接落盘或粘贴的 JSON 文本。</returns>
        public string ExportJson() {
            lock (_lock)
                return JsonSerializer.Serialize(
                    new TemplatePack { Schema = SchemaId, Templates = _items },
                    JsonOptions);
        }

        /// <summary>
        /// 导入模板。
        /// </summary>
        /// <param name="json">JSON 文本。</param>
        /// <param name="replace">true = 清空后导入；false = 追加。</param>
        /// <param name="error">失败原因；成功时为 null。</param>
        /// <returns>导入的模板数；失败返回 0。</returns>
        /// <remarks>
        /// 解析失败<b>不抛异常</b>，把原因交回给调用方显示。
        /// 导入的多半是别人发来的文件，格式不对是常事，不该表现为程序崩溃。
        /// <para>
        /// 追加模式下会给 Id 冲突的模板<b>换一个新 Id</b>，而不是覆盖本地同 Id 的那个。
        /// 覆盖的话，两个厂区各自维护的模板库一合并，一方的改动会静默消失。
        /// 换 Id 的同时要把引用一并改写，否则引用会指到被换掉的那个身上。
        /// </para>
        /// </remarks>
        public int ImportJson(string json, bool replace, out string error) {
            error = null;

            if (string.IsNullOrWhiteSpace(json)) {
                error = "内容为空";
                return 0;
            }

            if (!PrepareImport(json, out json, out error))
                return 0;

            TemplatePack pack;
            try {
                pack = JsonSerializer.Deserialize<TemplatePack>(json, JsonOptions);
            } catch (JsonException ex) {
                error = "不是有效的 JSON：" + ex.Message;
                return 0;
            }

            if (pack == null) {
                error = "文件里没有模板";
                return 0;
            }

            // 格式标识先查。反过来的话，一个别的系统导出的 JSON 会被报成
            // 「文件里没有模板」——那句话把人引向文件内容，而真正的问题是
            // 拿错了文件
            if (!string.Equals(pack.Schema, SchemaId, StringComparison.Ordinal)) {
                error = "格式标识不是 " + SchemaId + "，可能不是模板导出文件";
                return 0;
            }

            if (pack.Templates == null) {
                error = "文件里没有模板";
                return 0;
            }

            List<DeviceTemplate> incoming = pack.Templates.Where(t => t != null).ToList();
            if (incoming.Count == 0) {
                error = "文件里没有模板";
                return 0;
            }

            lock (_lock) {
                if (replace) _items.Clear();

                // 旧 Id → 新 Id。换过 Id 的模板，其它模板对它的引用要跟着改
                Dictionary<string, string> remap =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (DeviceTemplate t in incoming) {
                    if (string.IsNullOrWhiteSpace(t.Id))
                        t.Id = Guid.NewGuid().ToString("N");

                    bool taken = _items.Any(
                        x => string.Equals(x.Id, t.Id, StringComparison.OrdinalIgnoreCase));

                    if (taken) {
                        string old = t.Id;
                        t.Id = Guid.NewGuid().ToString("N");
                        remap[old] = t.Id;

                        _log?.Warn(Cat, "导入的模板「" + t.Name + "」Id 与本地冲突，已换新 Id");
                    }

                    Normalize(t);
                }

                // 引用改写只在<b>导入进来的这批</b>内部做。本地已有模板的引用
                // 不动——它们指的本来就是本地那些，不该被外来文件牵走
                if (remap.Count > 0) {
                    foreach (DeviceTemplate t in incoming) {
                        for (int i = 0; i < t.Includes.Count; i++) {
                            string to;
                            if (remap.TryGetValue(t.Includes[i], out to))
                                t.Includes[i] = to;
                        }
                    }
                }

                _items.AddRange(incoming);
                SaveToDisk_NoLock();
            }

            Raise();
            return incoming.Count;
        }

        // ============================================================================
        // 落盘
        // ============================================================================

        /// <summary>从磁盘载入。</summary>
        private void LoadFromDisk() {
            lock (_lock)
                LoadFromDisk_NoLock();
        }

        /// <summary>
        /// 导入前先把「别人家」的写法翻成本端的。
        /// </summary>
        /// <param name="json">导入文件原文。</param>
        /// <param name="prepared">可以直接反序列化的 JSON；无需翻译时即原文。</param>
        /// <param name="error">不能导入时给人看的原因。</param>
        /// <returns>可以继续导入则为真。</returns>
        /// <remarks>
        /// 两端的导出文件格式标识相同（ck.device-template.v1），但早先的写法不同：
        /// <list type="bullet">
        /// <item>Web 把数据类型写成名字（"Bool"），读写方向写成<b>数字</b>，按 Web 的编号
        /// （ReadWrite=0 / ReadOnly=1 / WriteOnly=2）；</item>
        /// <item>本端早先两者都写数字，读写方向按本端编号（ReadOnly=0 / WriteOnly=1 / ReadWrite=2）。</item>
        /// </list>
        /// 同一个 1 在两边意思不同，直接按本端编号读 Web 的文件，只读会变成只写、
        /// 读写会变成只读，而且不报任何错。所以凭「数据类型是不是写成名字」认出 Web 的文件，
        /// 把它的读写方向数字按 Web 的编号换成名字。现在两端导出都写名字，不再有歧义。
        /// <para>
        /// Web 有本端没有的数据类型（Hex）。遇到时整份拒绝并点名是哪个槽位——
        /// 悄悄跳过那一槽的话，同步到变量表后设备会少一个功能，没有任何线索。
        /// </para>
        /// </remarks>
        internal static bool PrepareImport(string json, out string prepared, out string error) {
            prepared = json;
            error = null;

            JsonNode root;
            try {
                root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
            } catch (JsonException ex) {
                error = "不是有效的 JSON：" + ex.Message;
                return false;
            }

            // 顶层可能是 { Schema, Templates:[…] }，也可能是裸数组；认不出来就交给后面的正常流程报错
            JsonArray templates = root as JsonArray ?? Prop(root as JsonObject, "Templates") as JsonArray;
            if (templates == null) return true;

            List<string> unsupported = new List<string>();
            bool changed = false;

            foreach (JsonObject t in templates.OfType<JsonObject>()) {
                if (Prop(t, "Slots") is not JsonArray slots) continue;

                foreach (JsonObject slot in slots.OfType<JsonObject>()) {
                    // 数据类型写成名字的，是 Web 的写法；写成数字的是本端旧写法，不动
                    if (Prop(slot, "DataType") is not JsonValue dt || !dt.TryGetValue(out string typeName))
                        continue;

                    if (!Enum.TryParse(typeName, true, out VariableDataType parsed)
                        || !Enum.IsDefined(parsed)) {
                        string slotName = Prop(slot, "Name") is JsonValue nv && nv.TryGetValue(out string n) ? n : "?";
                        unsupported.Add(typeName + "（「" + slotName + "」）");
                        continue;
                    }

                    if (Prop(slot, "Access") is JsonValue av && av.TryGetValue(out int code)) {
                        string name = code switch {
                            0 => nameof(VariableAccess.ReadWrite),
                            1 => nameof(VariableAccess.ReadOnly),
                            2 => nameof(VariableAccess.WriteOnly),
                            _ => null,
                        };

                        if (name == null) {
                            error = "读写方向的取值 " + code + " 看不懂（槽位「" + slot["Name"] + "」）";
                            return false;
                        }

                        slot[KeyOf(slot, "Access")] = name;
                        changed = true;
                    }
                }
            }

            if (unsupported.Count > 0) {
                error = "包含本端不支持的数据类型：" + string.Join("、", unsupported.Distinct())
                      + "。请先在来源处把这些槽位改成本端有的类型再导出";
                return false;
            }

            if (changed) prepared = root.ToJsonString();
            return true;
        }

        /// <summary>不区分大小写地取属性：导出是 PascalCase，手写的多半是 camelCase。</summary>
        /// <param name="obj">对象；可为 null。</param>
        /// <param name="name">属性名。</param>
        /// <returns>属性值；没有时为 null。</returns>
        private static JsonNode Prop(JsonObject obj, string name) {
            if (obj == null) return null;

            foreach (KeyValuePair<string, JsonNode> kv in obj) {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }

            return null;
        }

        /// <summary>对象里实际用的那个键名（大小写以原文为准）。</summary>
        /// <param name="obj">对象。</param>
        /// <param name="name">属性名。</param>
        /// <returns>原文里的键名；没有时就是 <paramref name="name"/>。</returns>
        private static string KeyOf(JsonObject obj, string name) =>
            obj.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

        /// <summary>从磁盘载入。调用方须持有 <see cref="_lock"/>。</summary>
        private void LoadFromDisk_NoLock() {
            List<DeviceTemplate> loaded = JsonFileStore.Load<DeviceTemplate>(_filePath, JsonOptions, out string error);

            if (error != null) {
                // 配置损坏不应阻止程序启动。但空库的下一次保存会把原文件整个盖掉——
                // 先把它挪去存档，见 ConfigQuarantine
                // 挪文件单独先做，不能写进 _log?.Error(…) 的参数里：没有日志器时 ?. 会连参数一起跳过
                string kept = ConfigQuarantine.MoveAside(_filePath);
                _log?.Error(Cat, "载入模板库失败，将以空库启动: " + error + kept);
                return;
            }

            foreach (DeviceTemplate t in loaded) {
                if (t == null) continue;

                // 缺 Id 的条目补一个，不丢掉：一个模板是一条条功能敲出来的，
                // 因为少个 Id 就整个扔了，人会以为配置丢了，而日志里只有一行
                if (string.IsNullOrWhiteSpace(t.Id)) {
                    t.Id = Guid.NewGuid().ToString("N");
                    _log?.Warn(Cat, "模板「" + (t.Name ?? "") + "」缺少 Id，已补为 " + t.Id);
                }

                Normalize(t);
                _items.Add(t);
            }

            _log?.Info(Cat, string.Format("已载入 {0} 个寄存器模板", _items.Count));
        }

        /// <summary>写盘。调用方须持有 <see cref="_lock"/>。</summary>
        private void SaveToDisk_NoLock() {
            if (!JsonFileStore.Save(_filePath, _items, JsonOptions, out string error))
                _log?.Error(Cat, "保存模板库失败: " + error);
        }

        /// <summary>
        /// 补齐反序列化后可能为 null 的集合字段。
        /// </summary>
        /// <param name="t">待整理的模板。</param>
        /// <remarks>
        /// 老配置里没有的集合字段反序列化后是 null，这里一次性补齐，
        /// 免得界面和展开处处判空——漏判一处就是一次 NullReference。
        /// </remarks>
        private static void Normalize(DeviceTemplate t) {
            t.Name ??= "";
            t.Includes ??= new List<string>();
            t.Slots ??= new List<TemplateSlot>();

            foreach (TemplateSlot s in t.Slots) {
                if (s == null) continue;
                s.Name ??= "";
                s.Note ??= "";
            }

            // null 元素会让展开处 NullReference，而它来自手工编辑的 JSON
            t.Slots.RemoveAll(s => s == null);
            t.Includes.RemoveAll(string.IsNullOrWhiteSpace);
        }

        /// <summary>发出变更通知。</summary>
        private void Raise() {
            Action h = Changed;
            if (h != null) h();
        }

        /// <summary>导出文件的外层结构。</summary>
        private sealed class TemplatePack {

            /// <summary>格式标识。</summary>
            public string Schema { get; set; } = SchemaId;

            /// <summary>模板列表。</summary>
            public List<DeviceTemplate> Templates { get; set; } = new List<DeviceTemplate>();
        }
    }
}
