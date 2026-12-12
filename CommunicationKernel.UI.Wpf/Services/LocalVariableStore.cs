#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/LocalVariableStore.cs
// 层级: UI 层 — WPF 服务实现
// 作用: IVariableService 的内存+磁盘实现；CRUD 后触发轮询重建，写入经 gRPC WriteAsync。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>
    /// <see cref="IVariableService"/> 的内存+磁盘实现。
    /// 变量列表存储在 List&lt;VariableItem&gt; 中，写入时通过 <see cref="HostingClient"/> 发送。
    /// 每次 Add / Update / Remove 后触发 <see cref="VariablesChanged"/> 事件，
    /// 供 <c>VariablePollingService</c> 同步轮询任务集合；同时异步持久化到本地 JSON 文件。
    /// </summary>
    public sealed class LocalVariableStore : IVariableService
    {
        // ============================================================================
        // 持久化路径
        // ============================================================================

        /// <summary>
        /// 变量定义持久化文件路径。默认是本端独立目录下的 variables.json，见 <see cref="WpfPaths"/>。
        /// </summary>
        /// <remarks>
        /// 做成实例字段而不是静态常量，是为了能在测试里指向临时文件——
        /// 与 <see cref="LineConfigStore"/>、<see cref="TemplateStore"/> 同一个理由：
        /// 写死成静态的话，几个用例会同时读写同一份真实配置，彼此打架，
        /// 还会把开发机上真配好的变量冲掉。
        /// </remarks>
        private readonly string _persistPath;

        /// <summary>JSON 序列化选项：枚举写字符串，缩进输出便于调试查看。</summary>
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions {
            WriteIndented    = true,
            Converters       = { new JsonStringEnumConverter() },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // ============================================================================
        // 私有字段
        // ============================================================================

        /// <summary>gRPC 客户端，用于执行 WriteAsync。</summary>
        private readonly HostingClient _client;

        /// <summary>设备配置，按 RouteId 查字节序。</summary>
        private readonly DeviceConfigStore _devices;

        /// <summary>内存变量列表，所有 CRUD 操作均在此列表上进行。</summary>
        private readonly List<VariableItem> _items = new List<VariableItem>();

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>保护 _items 列表的同步锁（支持多线程访问）。</summary>
        private readonly object _lock = new object();

        /// <summary>
        /// 落盘队列的队尾。每次改动接在它后面排队写，一次只写一个。
        /// </summary>
        /// <remarks>
        /// 此前每次改动各自 <c>Task.Run(PersistAsync)</c>，互不等待，而它们写的是<b>同一个</b>
        /// 临时文件。连着改两下（表格里连续编辑、按设备批量删变量）就会：
        /// 要么两个任务抢同一个 .tmp，后一个被占用异常打断——异常被吞，最新状态没写进去；
        /// 要么先快照的那个后写完，把新文件盖回旧内容。两种情况界面上都看不出来，
        /// 重启后改动凭空消失。排成队、并在轮到自己时才取快照，最后写进去的必然是最新状态。
        /// </remarks>
        private Task _persistTail = Task.CompletedTask;

        /// <summary>保护 <see cref="_persistTail"/> 的锁。</summary>
        private readonly object _persistLock = new object();

        // ============================================================================
        // IVariableService — 事件
        // ============================================================================

        /// <summary>
        /// 变量列表发生变化（Add / Update / Remove）时触发。
        /// 触发线程与调用方一致（通常是 UI 线程或后台线程均有可能）。
        /// 回调可能在任意线程触发，订阅方需自行切换线程。
        /// </summary>
        public event Action VariablesChanged;

        // ============================================================================
        // 构造函数
        // ============================================================================

        /// <summary>
        /// 初始化 LocalVariableStore，并从磁盘加载上次保存的变量列表。
        /// </summary>
        /// <param name="client">已初始化的 gRPC 客户端，用于写入操作。</param>
        /// <param name="devices">设备配置存储，用于按 RouteId 查该设备的字节序。</param>
        /// <param name="filePath">
        /// 持久化文件路径；留空用默认位置。测试指向临时文件用。
        /// </param>
        /// <param name="log">应用日志；为 null 时读盘失败只能静默，不推荐。</param>
        /// <remarks>
        /// 写入必须按<b>目标设备</b>的字节序编码，不能一律大端：
        /// 同样是 Modbus，跨寄存器的 32 位值有的设备是 ABCD、有的是 CDAB。
        /// 编错的表现是写进去的数字与界面上填的完全不同，且不报任何错。
        /// </remarks>
        public LocalVariableStore(
            HostingClient client, DeviceConfigStore devices, string filePath = null, IAppLogger log = null)
        {
            // gRPC 客户端与设备配置必填，写入走 WriteAsync；日志可空
            _client  = client  ?? throw new ArgumentNullException(nameof(client));
            _devices = devices ?? throw new ArgumentNullException(nameof(devices));
            _log     = log;

            _persistPath = string.IsNullOrWhiteSpace(filePath) ? WpfPaths.VariablesFile : filePath;

            // 启动时从磁盘恢复；读不出来时以空表继续，原文件挪去存档（见 LoadFromDisk）
            LoadFromDisk();
        }

        // ============================================================================
        // IVariableService 实现
        // ============================================================================

        /// <summary>
        /// 返回当前变量列表的只读快照。
        /// 每次调用返回新的数组，调用方对其修改不影响内部列表。
        /// </summary>
        public IReadOnlyList<VariableItem> Variables
        {
            get
            {
                lock (_lock)
                {
                    // 返回内部列表的副本以保证线程安全
                    return _items.ToArray();
                }
            }
        }

        /// <summary>
        /// 添加新变量到内存列表，并持久化到磁盘。
        /// 若 item.Id 为空或 null，自动生成新 Guid。
        /// </summary>
        /// <param name="item">要添加的变量定义。</param>
        public void Add(VariableItem item)
        {
            // 空对象无法入库
            if (item == null)
                throw new ArgumentNullException(nameof(item));

            // 若 Id 未设置，自动生成 Guid
            if (string.IsNullOrWhiteSpace(item.Id))
                item.Id = Guid.NewGuid().ToString();

            // 读取长度按类型定，见 LengthFor
            item.Length = LengthFor(item.DataType, item.Length);

            lock (_lock)
            {
                _items.Add(item);
            }

            // 通知轮询服务同步轮询任务集合，并将最新列表写入磁盘
            VariablesChanged?.Invoke();
            SchedulePersist();
        }

        /// <summary>
        /// 更新已有变量的定义，并持久化到磁盘。
        /// 根据 item.Id 在列表中查找并替换，未找到则忽略（幂等）。
        /// </summary>
        /// <param name="item">已修改的变量定义。</param>
        public void Update(VariableItem item)
        {
            // 空对象无法更新
            if (item == null)
                throw new ArgumentNullException(nameof(item));

            // 类型可能改了：长度随之重算，见 LengthFor
            item.Length = LengthFor(item.DataType, item.Length);

            bool found = false;
            lock (_lock)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Id == item.Id)
                    {
                        // 整对象替换，可能改了轮询开关或扫描周期
                        _items[i] = item;
                        found = true;
                        break;
                    }
                }
            }

            if (found)
            {
                // 通知轮询服务同步轮询任务集合（Update 可能修改了 IsPollingEnabled / ScanRateMs）
                VariablesChanged?.Invoke();
                SchedulePersist();
            }
        }

        /// <summary>
        /// 从内存列表移除指定 Id 的变量，并持久化到磁盘。
        /// 未找到则忽略（幂等）。
        /// </summary>
        /// <param name="id">要移除的变量 Id。</param>
        public void Remove(string id)
        {
            bool found = false;
            lock (_lock)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Id == id)
                    {
                        // 按 Id 移除，随后通知轮询停止该任务
                        _items.RemoveAt(i);
                        found = true;
                        break;
                    }
                }
            }

            if (found)
            {
                // 通知轮询服务停止被删除变量的轮询任务
                VariablesChanged?.Invoke();
                SchedulePersist();
            }
        }

        /// <summary>删掉某台设备名下的全部变量：一次删完，只通知一次、只落一次盘。</summary>
        /// <param name="routeId">设备 RouteId，不区分大小写。</param>
        /// <returns>删掉的条数。</returns>
        /// <remarks>
        /// 不走接口的逐条默认实现：那样每删一条就通知一次轮询服务重建任务、
        /// 排一次整表落盘，一台设备几十条变量就是几十轮。
        /// </remarks>
        public int RemoveByRoute(string routeId)
        {
            if (string.IsNullOrEmpty(routeId)) return 0;

            int removed;
            lock (_lock)
            {
                removed = _items.RemoveAll(v => SameRoute(v.DeviceId, routeId));
            }

            if (removed > 0)
            {
                VariablesChanged?.Invoke();
                SchedulePersist();
            }

            return removed;
        }

        /// <summary>
        /// 把模板功能槽同步到指定设备：按名称对齐。
        /// </summary>
        /// <param name="routeId">目标设备 RouteId。</param>
        /// <param name="templateId">模板 Id，会写进变量的 TemplateId 作为标记。</param>
        /// <param name="slots">
        /// <b>展开后</b>的功能槽清单，由 <see cref="TemplateStore.ResolveSlots"/> 给出。
        /// </param>
        /// <returns>实际发生变化的条数；一条都没变时为 0。</returns>
        /// <remarks>
        /// 已有行更新类型/备注/长度/读写方向/小数位并打上模板标记，缺的补上；
        /// 本设备上<b>来自任意模板</b>、名称已不在当前模板里的行删掉。
        /// 没有模板标记的手工变量一律保留，<b>地址一律不覆盖</b>——
        /// 地址是现场一条条填的，模板不知道也不该知道。
        /// <para>
        /// 槽位由调用方传入而不是从 <c>template.Slots</c> 直接读：模板可以引用
        /// 其它模板，<c>Slots</c> 只有自有的那部分，直接读会漏掉所有引用进来的
        /// 功能——而且是静默漏，同步完看起来「成功了」，只是少了几个变量。
        /// 做成必传参数而非可选参数，就是为了让每个调用点都必须显式决定用哪份清单。
        /// </para>
        /// </remarks>
        public int ApplyTemplate(string routeId, string templateId, IReadOnlyList<TemplateSlot> slots)
        {
            if (slots == null) throw new ArgumentNullException(nameof(slots));
            if (string.IsNullOrWhiteSpace(routeId) || string.IsNullOrWhiteSpace(templateId))
                return 0;

            int changed = 0;

            lock (_lock)
            {
                HashSet<string> names = new HashSet<string>(
                    slots.Select(s => (s.Name ?? "").Trim()).Where(n => n.Length > 0),
                    StringComparer.OrdinalIgnoreCase);

                foreach (TemplateSlot slot in slots)
                {
                    string name = (slot.Name ?? "").Trim();
                    if (name.Length == 0) continue;

                    VariableItem existing = _items.FirstOrDefault(v =>
                        SameRoute(v.DeviceId, routeId) &&
                        string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

                    int length = LengthOf(slot);

                    if (existing == null)
                    {
                        _items.Add(new VariableItem
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            Name = name,
                            DeviceId = routeId,
                            // 地址留空：由人在变量表按这台设备的实际接线填
                            Address = "",
                            DataType = slot.DataType,
                            Length = length,
                            Description = slot.Note ?? "",
                            Access = slot.Access,
                            Decimals = slot.Decimals,
                            TemplateId = templateId,
                            ScanRateMs = 200,
                        });

                        changed++;
                        continue;
                    }

                    // 只在确有差异时计数。无条件 changed++ 会让「模板没改过」
                    // 也报出一堆更新，用户无法判断这次同步到底动没动东西，
                    // 也就永远看不到「已经一致」这个结论
                    string note = slot.Note ?? "";
                    bool same =
                        existing.DataType == slot.DataType &&
                        existing.Length == length &&
                        existing.Description == note &&
                        existing.Access == slot.Access &&
                        existing.Decimals == slot.Decimals &&
                        existing.TemplateId == templateId;

                    if (same) continue;

                    existing.DataType = slot.DataType;
                    existing.Length = length;
                    existing.Description = note;
                    existing.Access = slot.Access;
                    existing.Decimals = slot.Decimals;
                    existing.TemplateId = templateId;
                    // Address 不动：见方法注释
                    changed++;
                }

                // 模板里去掉的功能，对应的变量一并消失，否则变量表里会攒下
                // 一堆再也没人维护的孤儿。只删打了模板标记的——手工加的变量
                // 完全可能与某个槽位重名，误删会把人自己填的地址悄悄弄丢
                changed += _items.RemoveAll(v =>
                    SameRoute(v.DeviceId, routeId) &&
                    v.FromTemplate &&
                    !names.Contains(v.Name));
            }

            if (changed > 0)
            {
                VariablesChanged?.Invoke();
                SchedulePersist();
            }

            return changed;
        }

        /// <summary>
        /// 一个槽位应当占几个寄存器。
        /// </summary>
        /// <param name="slot">槽位。</param>
        /// <returns>长度。</returns>
        private static int LengthOf(TemplateSlot slot) => LengthFor(slot.DataType, slot.Length);

        /// <summary>
        /// 一条变量该读几个字节。
        /// </summary>
        /// <param name="dataType">数据类型。</param>
        /// <param name="requested">填的长度；0 或负数表示没填。</param>
        /// <returns>
        /// 定长类型按类型算（Bool 1、Int16 2、Float 4、Double 8……），不看填的值；
        /// String 用填的值，没填给一个起始值。
        /// </returns>
        /// <remarks>
        /// 定长类型不看填的值：否则一个填了 8 的 Int16 会去读 8 个寄存器，
        /// 读回来的多半是隔壁那几个功能的数据。
        /// <para>
        /// 变量表的每个入口（Add / Update / 载入）都过这一道。此前只有模板同步算长度，
        /// 手动添加、批量添加、导入出来的变量一律是模型默认的 2：Float / Int32 只读回
        /// 2 个字节解不出来，界面上显示成一串十六进制；Double / Int64 同理。
        /// </para>
        /// </remarks>
        public static int LengthFor(VariableDataType dataType, int requested)
        {
            string codecType = ValueParser.ToCodecType(dataType);

            if (!ValueCodec.IsVariableLength(codecType))
                return ValueCodec.DefaultLength(codecType);

            return requested > 0 ? requested : ValueCodec.DefaultLength(codecType);
        }

        /// <summary>
        /// 判断两个设备 Id 是否指同一台。
        /// </summary>
        /// <param name="a">其一。</param>
        /// <param name="b">其二。</param>
        /// <returns>忽略大小写相等则为真。</returns>
        /// <remarks>
        /// <b>必须忽略大小写。</b>设备清单在别处是按 OrdinalIgnoreCase 去重的，
        /// 两边不一致时会出现这样的场景：配置里存的是 <c>B</c>、界面上选中的是
        /// <c>b</c>，于是同步报出 0 条、点了也不会有任何变化，
        /// 而界面上那几行明明还在——既没有报错，也看不出原因。
        /// </remarks>
        private static bool SameRoute(string a, string b) =>
            string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 向 PLC 写入指定变量的值。
        /// 按小数位换算、再按 DataType 与设备字节序编成字节（见 <see cref="EncodeForWrite"/>），
        /// 然后通过 gRPC WriteAsync 发送到 Hosting.App。
        /// </summary>
        /// <param name="id">目标变量的 Id。</param>
        /// <param name="value">
        /// 要写入的<b>工程量</b>——界面上看到的那个数（配了小数位的整数点位，填 50.4 而不是 504）。
        /// 可以是文本，也可以是已解析的值。
        /// </param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>操作结果，Success = true 表示写入成功。</returns>
        /// <remarks>
        /// 换算放在这里而不是各个调用方：变量页的「写入」与 MES 的参数下发都经过这一个入口，
        /// 各自换算的话，漏掉一处就是写进 PLC 的数差 10 的 n 次方倍，且不报任何错。
        /// </remarks>
        public async Task<HostingOperationResult> WriteAsync(string id, object value, CancellationToken ct)
        {
            VariableItem variable = null;
            lock (_lock)
            {
                foreach (VariableItem v in _items)
                {
                    if (v.Id == id)
                    {
                        variable = v;
                        break;
                    }
                }
            }

            // 变量已被删除或 Id 错误
            if (variable == null)
                return HostingOperationResult.Fail("NOT_FOUND", string.Format("变量 {0} 不存在", id));

            byte[] bytes;
            try
            {
                // 按小数位换算、再按 DataType 与「目标设备的字节序」编成字节。
                // 字节序取自设备配置而非写死大端——见 SerializeValue 的注释。
                bytes = EncodeForWrite(variable, value, OrderOf(variable.DeviceId));
            }
            catch (Exception ex)
            {
                // 类型转换失败（例如把 "abc" 当 Int16），或配了小数位的点位填的不是数
                return HostingOperationResult.Fail("PARSE_ERROR", ex.Message);
            }

            // 经 gRPC 下发到指定路由的地址
            WriteResultDto result = await _client.WriteAsync(
                variable.DeviceId,
                variable.Address,
                bytes,
                ct).ConfigureAwait(false);

            // 直接上抛。WriteResultDto 派生自 HostingOperationResult，字段形状完全一致，
            // 无需再拆开重装——此前那次转换纯属把三个字段搬进另一个同形状对象，
            // 除了制造错位机会没有任何收益。
            return result;
        }

        // ============================================================================
        // 持久化
        // ============================================================================

        /// <summary>
        /// 从磁盘加载变量列表。文件不存在时保持空表；解析失败时以空表继续，并把原文件挪去存档。
        /// 在构造函数中调用，不触发 VariablesChanged（避免启动时轮询服务尚未订阅）。
        /// </summary>
        private void LoadFromDisk()
        {
            try
            {
                // 首次启动尚无文件，保持空列表
                if (!File.Exists(_persistPath))
                    return;

                // 读取并反序列化变量定义（含轮询配置）
                string json = File.ReadAllText(_persistPath, Encoding.UTF8);
                List<VariableItem> loaded = JsonSerializer.Deserialize<List<VariableItem>>(json, JsonOpts);
                if (loaded == null || loaded.Count == 0)
                    return;

                int corrected = 0;
                lock (_lock)
                {
                    _items.Clear();
                    foreach (VariableItem item in loaded)
                    {
                        // 过滤无效条目（Id 为空时跳过）
                        if (item != null && !string.IsNullOrWhiteSpace(item.Id))
                        {
                            // 清除运行时状态，避免上次崩溃时的错误值显示在界面上
                            item.LastValue = null;
                            item.LastError = null;

                            // 早先手动加的 Float / Int32 等存的是默认长度 2，这里一并纠正（见 LengthFor）。
                            // 只改内存，下次有改动落盘时自然写回
                            int length = LengthFor(item.DataType, item.Length);
                            if (length != item.Length)
                            {
                                item.Length = length;
                                corrected++;
                            }
                            _items.Add(item);
                        }
                    }
                }

                if (corrected > 0)
                    _log?.Info("Variable", "已按数据类型纠正 " + corrected + " 条变量的读取长度");
            }
            catch (Exception ex)
            {
                // JSON 损坏或版本不兼容：不能挡住启动，但也不能让空表的下一次落盘
                // 把现场一条条填的地址整份盖掉——先把原文件挪去存档，见 ConfigQuarantine。
                // 此前这里一句日志都没有：人只看到变量全没了，不知道是文件读坏了
                // 挪文件单独先做，不能写进 _log?.Error(…) 的参数里：没有日志器时 ?. 会连参数一起跳过
                string kept = ConfigQuarantine.MoveAside(_persistPath);
                _log?.Error("Variable", "载入变量表失败，将以空表启动: " + ex.Message + kept);
            }
        }

        /// <summary>把一次落盘排进队尾。</summary>
        private void SchedulePersist()
        {
            lock (_persistLock)
            {
                // Persist 不抛异常（失败记日志），队列不会因为某一次写失败而断掉
                _persistTail = _persistTail.ContinueWith(
                    _ => Persist(), CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        /// <summary>
        /// 等已排队的落盘全部写完。
        /// </summary>
        /// <returns>队尾任务；没有待写的改动时立即完成。</returns>
        /// <remarks>退出程序前要等它：落盘是后台做的，进程先走一步，最后一次改动就没了。</remarks>
        public Task FlushAsync()
        {
            lock (_persistLock)
            {
                return _persistTail;
            }
        }

        /// <summary>
        /// 将当前内存变量列表写入磁盘（在落盘队列的后台线程上执行）。
        /// </summary>
        /// <remarks>
        /// 原子写入交给 <see cref="JsonFileStore"/>，与设备、产线、模板同一条路径。
        /// <para>
        /// 失败<b>要记日志</b>：此前这里 <c>catch { }</c> 整个吞掉——磁盘满、目录没权限、
        /// 文件被杀毒软件占着，界面上一切照常，重启后这段时间的改动全没了，
        /// 而日志里一个字都没有，没人知道从哪查起。
        /// 失败不抛：内存里的变量表仍然有效，下次改动会再写一次。
        /// </para>
        /// </remarks>
        private void Persist()
        {
            // 获取当前列表快照，避免持锁时进行 I/O 操作
            VariableItem[] snapshot;
            lock (_lock)
            {
                snapshot = _items.ToArray();
            }

            if (!JsonFileStore.Save(_persistPath, snapshot, JsonOpts, out string error))
                _log?.Warn("Variable", error + "；内存里的变量表仍然有效，下次改动时会再写一次");
        }

        // ============================================================================
        // 私有辅助方法
        // ============================================================================

        /// <summary>
        /// 把要写入的工程量编成设备字节：先按小数位换算，再按类型与字节序编码。
        /// </summary>
        /// <param name="variable">目标变量（取其类型与小数位）。</param>
        /// <param name="value">工程量，文本或已解析的值。</param>
        /// <param name="order">目标设备的字节序。</param>
        /// <returns>写入设备的字节。</returns>
        /// <exception cref="InvalidOperationException">不是数、类型不支持或数值超范围；消息可直接给人看。</exception>
        /// <remarks>
        /// 整数点位配了小数位时，50.4 → 504 再编码（见 <see cref="VariableScale.TryToRaw"/>）；
        /// 浮点与没配小数位的原样编码。换算后编码失败（多半是超出类型范围），
        /// 消息里带上「输入 X 按 N 位小数换算为 Y」——不说的话，人看到的是一个自己从没填过的数越界了。
        /// </remarks>
        internal static byte[] EncodeForWrite(VariableItem variable, object value, ByteOrder order)
        {
            if (!VariableScale.ConvertsOnWrite(variable.DataType, variable.Decimals))
                return SerializeValue(variable.DataType, variable.Length, value, order);

            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (!VariableScale.TryToRaw(text, variable.DataType, variable.Decimals, out string raw, out string error))
                throw new InvalidOperationException(error);

            try
            {
                return SerializeValue(variable.DataType, variable.Length, raw, order);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    ex.Message + "（输入 " + text.Trim() + " 按 " + variable.Decimals + " 位小数换算为 " + raw + "）", ex);
            }
        }

        /// <summary>
        /// 把界面值编成写入设备的字节。
        /// </summary>
        /// <remarks>
        /// 换算本体在 <see cref="ValueCodec"/>——WPF 与 Web 共用同一份。
        /// 这里原本手写了一整套大端移位（约 70 行），与 Web 端各写一份；
        /// Web 那份曾把字节序写反，写 8 进 PLC 变成 2048。
        /// 同类逻辑分成两处、只有一处出错，正是本项目反复栽的跟头。
        /// </remarks>
        /// <exception cref="InvalidOperationException">类型不支持或数值超范围。</exception>
        /// <param name="order">
        /// 目标设备的字节序。<b>不能一律传 ABCD</b>：Modbus 规范只规定 16 位寄存器
        /// 内部是大端，跨寄存器的 32 位值怎么摆完全没规定，同样是 Modbus，
        /// 不同品牌的变频器/PLC 可能是 ABCD 也可能是 CDAB。
        /// 编错时写进 PLC 的数字与界面上填的完全不同，且不报任何错。
        /// </param>
        private static byte[] SerializeValue(
            VariableDataType dataType, int declaredLength, object value, ByteOrder order)
        {
            string codecType = ValueParser.ToCodecType(dataType);

            // 定长类型传 0：它们的字节数由类型本身决定，传了反而会按变量上那个
            // 长度再截断补零一次。变长的三种（String / StringFp / Hex）必须传——
            // 松下 STRING 还要靠它写出正确的「最大字节数」长度头。
            int length = ValueCodec.IsVariableLength(codecType) ? declaredLength : 0;

            if (!ValueCodec.TryEncodeValue(
                    value,
                    codecType,
                    length,
                    out byte[] bytes,
                    out string error,
                    order))
            {
                throw new InvalidOperationException(error);
            }

            return bytes;
        }

        /// <summary>取某条路由所属设备的字节序；无配置时回落大端。</summary>
        /// <remarks>
        /// 回落而不是抛异常：设备配置可能刚被删、或变量指向了一个已不存在的路由，
        /// 那种情况下写入本来就会失败在下游，不该在这里先炸一个不相干的异常。
        /// </remarks>
        private ByteOrder OrderOf(string routeId)
            => ValueCodec.ParseOrder(_devices.Get(routeId)?.ByteOrder);
    }
}
