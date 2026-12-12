#nullable disable

// -----------------------------------------------------------------------------
// 文件: Domain/Models/VariableItem.cs
// 层级: UI 层 — WPF 领域模型
// 作用: 本地变量定义，绑定 DataGrid / VariableTable；含地址、类型、轮询与最近读值。
// -----------------------------------------------------------------------------

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CommunicationKernel.UI.Wpf.Domain.Enums;

namespace CommunicationKernel.UI.Wpf.Domain.Models;

/// <summary>
/// 本地 PLC 变量定义，实现 INotifyPropertyChanged 以支持 UI 实时绑定。
/// 每个变量对应一个 gRPC Read/Write 操作的目标地址。
/// </summary>
public sealed class VariableItem : INotifyPropertyChanged {

    /// <summary>属性变更通知。WPF 数据绑定引擎订阅此事件以侦测变更。</summary>
    public event PropertyChangedEventHandler PropertyChanged;

    /// <summary>触发属性变更通知，刷新 DataGrid 与轮询结果列。</summary>
    /// <param name="name">属性名，由编译器按调用点自动填入，不要手写。</param>
    private void Notify([CallerMemberName] string name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ============================================================================
    // 标识
    // ============================================================================

    private string _id = Guid.NewGuid().ToString();
    /// <summary>变量唯一标识，使用 Guid 字符串。在应用生命周期内全局唯一。</summary>
    public string Id { get => _id; set { _id = value; Notify(); } }

    private string _deviceId = string.Empty;
    /// <summary>所属设备的路由 ID，对应 DeviceInfo.Id。读写时通过此字段确定目标路由。</summary>
    public string DeviceId { get => _deviceId; set { _deviceId = value; Notify(); } }

    // ============================================================================
    // 配置
    // ============================================================================

    private string _name = string.Empty;
    /// <summary>变量显示名称，例如 "传送带速度"。仅用于 UI 展示，不影响通信逻辑。</summary>
    public string Name { get => _name; set { _name = value; Notify(); } }

    private string _address = string.Empty;
    /// <summary>
    /// gRPC 数据地址字符串，传递给 HostingClient.ReadAsync/WriteAsync。
    /// 格式取决于协议，例如 Modbus 为 "40001"，S7 为 "DB10.DBW0"。
    /// </summary>
    public string Address { get => _address; set { _address = value; Notify(); } }

    private VariableDataType _dataType = VariableDataType.Int16;
    /// <summary>数据类型。影响写入时的字节序列化方式。</summary>
    public VariableDataType DataType { get => _dataType; set { _dataType = value; Notify(); } }

    private VariableAccess _access = VariableAccess.ReadWrite;
    /// <summary>访问权限：只读、只写或读写均支持。</summary>
    public VariableAccess Access { get => _access; set { _access = value; Notify(); Notify(nameof(CanRead)); Notify(nameof(CanWrite)); } }

    /// <summary>
    /// 能否读取。只写点位（脉冲指令）不可读。
    /// </summary>
    /// <remarks>
    /// 只写点位 PLC 收到后立即动作并自行清零，回读恒为 0。
    /// 给它开轮询只会得到一列恒零的假数据，而界面上与真实读值毫无区别——
    /// 因此轮询服务与界面都以此属性为准拦截，见 VariablePollingService。
    /// </remarks>
    public bool CanRead => _access != VariableAccess.WriteOnly;

    /// <summary>能否写入。只读点位（测量值）不可写。</summary>
    public bool CanWrite => _access != VariableAccess.ReadOnly;

    private int _length = 2;
    /// <summary>读取字节数，传递给 gRPC ReadRequest.Length。默认 2 字节（对应 int16）。</summary>
    public int Length { get => _length; set { _length = value; Notify(); } }

    private string _unit = string.Empty;
    /// <summary>工程单位，仅用于 UI 展示，例如 "mm/s", "°C"。</summary>
    public string Unit { get => _unit; set { _unit = value; Notify(); } }

    private string _category = string.Empty;
    /// <summary>分类标签，用于变量列表的分组或过滤，例如 "运动控制", "温度"。</summary>
    public string Category { get => _category; set { _category = value; Notify(); } }

    private string _description = string.Empty;
    /// <summary>变量描述，详细说明此变量的用途，供操作员参考。</summary>
    public string Description { get => _description; set { _description = value; Notify(); } }

    // ============================================================================
    // 运行时状态
    // ============================================================================

    private string _lastValue = string.Empty;
    /// <summary>最近一次读取到的值（字符串形式）。</summary>
    public string LastValue { get => _lastValue; set { _lastValue = value; Notify(); } }

    private string _lastError = string.Empty;
    /// <summary>最近一次读取的错误信息。成功时为空字符串。</summary>
    public string LastError { get => _lastError; set { _lastError = value; Notify(); } }

    // ============================================================================
    // 轮询配置
    // ============================================================================

    private bool _isPollingEnabled = false;
    /// <summary>是否启用轮询读取。true = 由轮询服务按 ScanRateMs 周期自动读取。</summary>
    public bool IsPollingEnabled { get => _isPollingEnabled; set { _isPollingEnabled = value; Notify(); } }

    private int _scanRateMs = 200;
    /// <summary>轮询间隔（毫秒），仅在 IsPollingEnabled 为 true 时生效。默认 200ms。</summary>
    public int ScanRateMs { get => _scanRateMs; set { _scanRateMs = value; Notify(); } }

    private DateTime? _lastReadAt;

    /// <summary>
    /// 最近一次读取回来的时刻；从没读过时为 null。
    /// </summary>
    /// <remarks>
    /// 读成功和读失败<b>都</b>记，它回答的是「这条变量还有没有人在读」，
    /// 不是「读得对不对」。
    /// <para>
    /// 没有它就分不出「这个值是刚读到的」和「轮询十分钟前就停了，这是当时那个数」——
    /// 两者在界面上长得一模一样，而后者会让操作员拿着十分钟前的状态去下判断。
    /// MES 监控页据此判定读数是否陈旧（见 MesDataSource.IsStale）。
    /// </para>
    /// <para>
    /// 不落盘：它描述的是本次运行期的采集情况，重启后一切从头开始。
    /// 此前注释这么写、却没标 JsonIgnore，上一次运行的时刻会被写进 variables.json 又读回来。
    /// </para>
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? LastReadAt { get => _lastReadAt; set { _lastReadAt = value; Notify(); } }

    private DateTime? _lastGoodAt;

    /// <summary>
    /// 最近一次<b>读成功</b>的时刻；从没读成功过时为 null。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="LastReadAt"/> 分开：那个读失败也记，回答「还有没有人在读」；
    /// 这个只在读成功时记，回答「数据是什么时候的」。
    /// MES 页工具条的数据指示用它——设备掉线后轮询还在每秒读、每秒失败，
    /// 拿 <see cref="LastReadAt"/> 判的话，指示会一直写「实时」、时刻照走。不落盘。
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? LastGoodAt { get => _lastGoodAt; set { _lastGoodAt = value; Notify(); } }

    private int _decimals;

    /// <summary>
    /// 显示时保留几位小数；0 表示按整数显示。
    /// </summary>
    /// <remarks>
    /// 这是「这个寄存器怎么解释」的约定，属于设备型号而不是某一台的现场设置——
    /// 一台温控器把 235 读作 23.5℃ 是它的固有特性，因此随寄存器模板一起下发。
    /// <para>
    /// 不带小数位的后果不是难看：235 和 23.5 在报警阈值比较里是两个数量级，
    /// 而界面上看不出哪个才是工程量。
    /// </para>
    /// </remarks>
    public int Decimals { get => _decimals; set { _decimals = value; Notify(); } }

    private string _templateId = string.Empty;

    /// <summary>
    /// 这条变量由哪个寄存器模板生成；手工建的为空串。
    /// </summary>
    /// <remarks>
    /// 同步模板时要据此决定哪些行可以删：模板里去掉一个功能之后，
    /// 对应的变量应当一并消失，否则变量表里会攒下一堆再也没人维护的孤儿。
    /// <para>
    /// 但<b>只删打了模板标记的</b>。没有这个字段就只能按名称猜，
    /// 而操作员手工加的变量完全可能与某个槽位重名——
    /// 那样一次同步会把人自己配的地址悄悄删掉，且没有任何提示。
    /// </para>
    /// </remarks>
    public string TemplateId { get => _templateId; set { _templateId = value ?? string.Empty; Notify(); } }

    /// <summary>这条变量是不是模板生成的。</summary>
    public bool FromTemplate => _templateId.Length > 0;

    // ============================================================================
    // 规则
    // ============================================================================

    /// <summary>
    /// 允许的最大小数位。
    /// </summary>
    /// <remarks>
    /// 与 Web 端同一个数（各自一份，见两端独立的约定）。四位已覆盖现场绝大多数场景；
    /// 再多会让 Int16 的量程只剩 ±3.2——填得进去，一到现场就溢出。
    /// </remarks>
    public const int MaxDecimals = 4;

    /// <summary>
    /// 该数据类型能不能配小数位。
    /// </summary>
    /// <param name="dataType">数据类型。</param>
    /// <returns>数值类型（含浮点）为真；Bool / String 没有小数可言，为假。</returns>
    public static bool SupportsDecimals(VariableDataType dataType) =>
        dataType is not (VariableDataType.Bool or VariableDataType.String
                         or VariableDataType.StringFp or VariableDataType.Hex);

    /// <summary>
    /// 用编辑表单的内容生成这条变量的新版本。
    /// </summary>
    /// <param name="form">
    /// 编辑面板给出的对象，只认表单上有的几项：名称、地址、类型、读写、单位、分类、说明、小数位。
    /// </param>
    /// <returns>新对象；本对象不动。</returns>
    /// <remarks>
    /// 此前编辑保存是拿表单新建的对象<b>整条替换</b>，表单上没有的字段全回到默认值：
    /// 表格里开着的轮询被悄悄关掉、扫描周期回到 200、模板标记丢失
    /// （之后模板删掉这个功能时这行成了孤儿）。改个单位就这样，且没有任何提示。
    /// <para>
    /// 现在只改表单管的那几项，其余原样带过来。类型换成不支持小数的，小数位清零——
    /// 否则那一格从界面上消失了，值却还在生效。模板生成的变量，编辑面板上小数位是只读的，
    /// 表单带回来的就是原值。读取长度不在这里算，由变量表入库时按类型统一纠正。
    /// </para>
    /// <para>
    /// 地址、类型、小数位都没变时，运行期的最近读值也带过来，免得保存后那一格空一下；
    /// 变了的话旧值读的是另一个寄存器、按另一种类型解出来的、或按另一个位数换算的，带过来就是错的数。
    /// </para>
    /// </remarks>
    public VariableItem EditedBy(VariableItem form) {
        if (form == null) throw new ArgumentNullException(nameof(form));

        int decimals = SupportsDecimals(form.DataType) ? Math.Clamp(form.Decimals, 0, MaxDecimals) : 0;
        bool sameSource = form.DataType == DataType
            && decimals == Decimals
            && string.Equals(form.Address, Address, StringComparison.Ordinal);

        VariableItem edited = new VariableItem {
            // 身份与归属：不由表单决定
            Id = Id,
            DeviceId = DeviceId,
            TemplateId = TemplateId,

            // 表单管的
            Name = form.Name,
            Address = form.Address,
            DataType = form.DataType,
            Access = form.Access,
            Unit = form.Unit,
            Category = form.Category,
            Description = form.Description,
            Decimals = decimals,

            // 表单管不到的
            Length = Length,
            IsPollingEnabled = IsPollingEnabled,
            ScanRateMs = ScanRateMs,
        };

        if (sameSource) {
            edited.LastValue = LastValue;
            edited.LastError = LastError;
            edited.LastReadAt = LastReadAt;
            edited.LastGoodAt = LastGoodAt;
        }
        return edited;
    }
}
