#nullable disable

// -----------------------------------------------------------------------------
// 文件: ViewModels/DeviceFormModel.cs
// 层级: UI 层 — WPF 表单模型
// 作用: 设备新增 / 编辑面板背后的规则：协议、连接方式、字节序三者怎么联动，
//       表单文本怎么变成 DeviceInfo（缺省值、规范化），界面该显示哪些字段、提示什么。
//       不依赖 WPF，能单独测；DeviceEditPanel 只负责把它画到控件上、把人的操作转给它。
//
// 为什么单拎出来:
//   这些规则此前散在面板 code-behind 里，靠两个标志位（「人选过连接方式」「回填时别套默认值」）
//   维持，出过的问题全是「看起来一切正常」的那种：
//   · 换协议时连接方式停在上一个协议的默认值——一台串口 PLC 被按 127.0.0.1:502 注册；
//   · 回填既有设备时字节序被协议默认值覆盖——「改成 ABCD 保存，重开又变回 CDAB」；
//   · 编辑既有设备时协议清单还没到，清单一到就选中了第一个协议、字节序也被套了默认值，
//     点保存等于把这台设备改成了另一个协议。
//   没有一条测试。
//
// 本模型照旧<b>不认识任何协议名</b>：可选介质、是否要站号、默认字节序全来自服务端下发的描述符。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Enums;
using CommunicationKernel.UI.Wpf.Domain.Models;

namespace CommunicationKernel.UI.Wpf.ViewModels;

/// <summary>字节序下拉的一项。</summary>
/// <param name="Code">存盘用的四字母代码。</param>
/// <param name="Label">给人看的文字，带说明——只写「CDAB」现场判断不出该选哪个。</param>
public sealed record ByteOrderOption(string Code, string Label);

/// <summary>表单上的文本输入，与控件一一对应，原样（未 Trim、未解析）交给模型。</summary>
public sealed class DeviceFormText
{
    /// <summary>名称。</summary>
    public string Name { get; set; } = "";

    /// <summary>型号。</summary>
    public string Model { get; set; } = "";

    /// <summary>IP。</summary>
    public string Ip { get; set; } = "";

    /// <summary>端口。</summary>
    public string Port { get; set; } = "";

    /// <summary>串口名（可编辑下拉的 Text，手工输入的也算）。</summary>
    public string SerialPort { get; set; } = "";

    /// <summary>波特率。</summary>
    public string BaudRate { get; set; } = "";
    public string Parity { get; set; } = "None";
    public int DataBits { get; set; } = 8;
    public string StopBits { get; set; } = "1";

    /// <summary>帧间静默（毫秒）。</summary>
    public string MinIoIntervalMs { get; set; } = "";

    /// <summary>站号。</summary>
    public string StationNo { get; set; } = "";
}

/// <summary>按当前协议与连接方式，表单该显示什么。</summary>
/// <param name="IsSerial">是串口：显示串口 / 波特率 / 帧间静默，否则显示 IP / 端口。</param>
/// <param name="ShowTransportPicker">协议支持不止一种介质时才让人选。</param>
/// <param name="NeedStation">协议要站号时才显示站号框。</param>
/// <param name="StationHint">站号范围提示，来自插件；没有时为空串。</param>
/// <param name="TransportHint">「需要填哪些」的一句提示；协议清单未就绪时为空串。</param>
public sealed record DeviceFormLayout(
    bool IsSerial, bool ShowTransportPicker, bool NeedStation, string StationHint, string TransportHint);

/// <summary>设备新增 / 编辑表单的模型。一个面板一份，复用时每次 <see cref="Load"/> 都从头来。</summary>
/// <remarks>只在界面线程上用，不是线程安全的。</remarks>
public sealed class DeviceFormModel
{
    // ============================================================================
    // 常量
    // ============================================================================

    /// <summary>新增设备时端口框的初始值。</summary>
    public const int DefaultPort = 502;

    /// <summary>串口波特率没填或填错时用的值。</summary>
    public const int DefaultBaudRate = 9600;

    /// <summary>
    /// 字节序候选项。
    /// </summary>
    /// <remarks>
    /// 与 <c>Hosting.Sdk.ByteOrder</c> 枚举逐一对应，也与 WebMaster 设备页的列表一致。
    /// 顺序刻意固定为 ABCD 在前——它是默认值，也是绝大多数设备的排列。
    /// </remarks>
    public static IReadOnlyList<ByteOrderOption> ByteOrders { get; } = new[]
    {
        new ByteOrderOption("ABCD", "ABCD — 大端（标准）"),
        new ByteOrderOption("CDAB", "CDAB — 字交换"),
        new ByteOrderOption("BADC", "BADC — 字节交换"),
        new ByteOrderOption("DCBA", "DCBA — 小端（全反序）"),
    };

    // ============================================================================
    // 状态
    // ============================================================================

    /// <summary>
    /// 本次编辑中，人是否亲手选过「连接方式」。
    /// </summary>
    /// <remarks>
    /// 换协议时用它区分「这是人的选择，要留着」与「这只是上一个协议的默认值，该跟着换」。
    /// </remarks>
    private bool _transportPickedByUser;

    /// <summary>
    /// 这台设备存着的协议；协议清单还没到时先记着，清单一到就选它。
    /// </summary>
    private string _wantedProtocolId = "";

    /// <summary>这台设备存着的连接方式；新增时为 null。协议清单晚到时据此还原。</summary>
    private string _loadedTransport;

    /// <summary>编辑时原样保留的扩展 JSON，一期界面不改。</summary>
    private string _extraSettingsJson = "{}";

    /// <summary>正在编辑的设备 Id；新增时为空。</summary>
    public string EditingId { get; private set; } = "";

    /// <summary>是不是新增。</summary>
    public bool IsNew => EditingId.Length == 0;

    /// <summary>可选的协议（服务端下发的清单，已滤掉无效项）。</summary>
    public IReadOnlyList<ProtocolDescriptorDto> Protocols { get; private set; } = Array.Empty<ProtocolDescriptorDto>();

    /// <summary>选中的协议；清单为空时为 null。</summary>
    public ProtocolDescriptorDto Protocol { get; private set; }

    /// <summary>当前协议可选的连接方式；至少有一项（没有时按 Tcp）。</summary>
    public IReadOnlyList<string> Transports { get; private set; } = new[] { "Tcp" };

    /// <summary>选中的连接方式。</summary>
    public string Transport { get; private set; } = "Tcp";

    /// <summary>选中的字节序代码（ABCD / CDAB / BADC / DCBA）。</summary>
    public string ByteOrder { get; private set; } = "ABCD";

    // ============================================================================
    // 载入 / 人的操作
    // ============================================================================

    /// <summary>
    /// 开始编辑一台设备（或新增）。
    /// </summary>
    /// <param name="info">要编辑的设备；null 按空白新增。</param>
    /// <param name="isNew">是新增（忽略 info.Id）。</param>
    /// <param name="protocols">此刻手上的协议清单，可以是空的（引擎还没就绪）。</param>
    /// <remarks>
    /// 新增：选清单第一个协议，连接方式与字节序都取它的默认值。
    /// 编辑：协议、连接方式、字节序一律照存着的来，<b>不套协议默认值</b>——
    /// 否则「改成 ABCD 保存，重开又变回 CDAB」。
    /// </remarks>
    public void Load(DeviceInfo info, bool isNew, IEnumerable<ProtocolDescriptorDto> protocols)
    {
        info ??= new DeviceInfo();

        EditingId = isNew ? "" : (info.Id ?? "");
        _transportPickedByUser = false;
        _wantedProtocolId = isNew ? "" : (info.Protocol ?? "");
        _loadedTransport = isNew ? null : info.TransportKind;
        _extraSettingsJson = string.IsNullOrWhiteSpace(info.ExtraSettingsJson) ? "{}" : info.ExtraSettingsJson;

        Protocols = Clean(protocols);

        ProtocolDescriptorDto wanted = Find(_wantedProtocolId);

        // 编辑一台已有设备，而它的协议不在当前清单里——宿主离线、插件还没加载完，
        // 或者这台设备当初是在装了更多插件的机器上配的。
        //
        // 此前这里直接回落到清单第一个，等于静默改数据：打开编辑看一眼、点保存，
        // 设备协议就被换成了碰巧排第一的那个，界面上没有任何地方提示发生过替换。
        // 合成一个占位项顶上：协议 ID 原样保住，下拉里也照实写明它当前不可用。
        if (!isNew && wanted is null && !string.IsNullOrWhiteSpace(_wantedProtocolId))
        {
            wanted = new ProtocolDescriptorDto(
                _wantedProtocolId,
                _wantedProtocolId + "（当前不可用）",
                // 介质沿用这台设备已经存着的那种，别让表单把它也一起改了
                string.IsNullOrWhiteSpace(info.TransportKind)
                    ? new[] { "Tcp", "Serial" }
                    : new[] { info.TransportKind },
                // 原来填了站号就当它需要站号，免得保存时把站号一并丢掉
                !string.IsNullOrWhiteSpace(info.Station),
                string.Empty);

            List<ProtocolDescriptorDto> merged = new List<ProtocolDescriptorDto> { wanted };
            merged.AddRange(Protocols);
            Protocols = merged;
        }

        Protocol = wanted ?? Protocols.FirstOrDefault();

        if (IsNew)
        {
            ApplyProtocolDefaults(preferredTransport: null);
        }
        else
        {
            ByteOrder = ByteOrderCode(info.ByteOrder);
            SetTransports(preferred: _loadedTransport);
        }
    }

    /// <summary>
    /// 协议清单变了（引擎晚于面板就绪、宿主恢复后重新拉到）。
    /// </summary>
    /// <param name="protocols">新清单。</param>
    /// <remarks>
    /// 换的只是清单，不是人换了协议：已选的协议还在就留着，连接方式与字节序都不动。
    /// <para>
    /// 原来还没选上（打开面板时清单是空的）：编辑既有设备就选<b>它存着的那个</b>协议，
    /// 字节序照存着的；新增才选第一个并套默认值。此前一律选第一个并套默认值——
    /// 编辑一台松下串口 PLC 时引擎晚到一步，点保存就把它改成了 Modbus TCP。
    /// </para>
    /// </remarks>
    public void SetProtocols(IEnumerable<ProtocolDescriptorDto> protocols)
    {
        string selected = Protocol?.ProtocolId ?? "";
        Protocols = Clean(protocols);

        // 该选谁：这台设备存着的（或人刚选的）> 原来选中的 > 第一个
        ProtocolDescriptorDto next = Find(_wantedProtocolId) ?? Find(selected);
        if (next != null && string.Equals(next.ProtocolId, selected, StringComparison.OrdinalIgnoreCase))
        {
            // 同一个协议，描述符可能更新了（例如插件升级后多支持了一种介质）：连接方式按新描述符校一遍
            Protocol = next;
            SetTransports(preferred: Transport);
            return;
        }

        Protocol = next ?? Protocols.FirstOrDefault();
        if (IsNew)
            ApplyProtocolDefaults(preferredTransport: _transportPickedByUser ? Transport : null);
        else
            // 编辑：字节序照存着的不动；连接方式人选过就留着，否则回到存着的
            SetTransports(preferred: _transportPickedByUser ? Transport : _loadedTransport);
    }

    /// <summary>
    /// 人在下拉框里换了协议。
    /// </summary>
    /// <param name="protocolId">新协议。</param>
    /// <remarks>
    /// 字节序切到新协议声明的默认值：上一个协议的字序对新协议没有意义——
    /// 松下 FP 把 32 位值的低字放在低地址（CDAB），停在 ABCD 的话，DT3308 的 88888 被读成
    /// 1530396673，而 16 位值一切正常，很难往这里想。
    /// <para>
    /// 连接方式：人<b>自己选过</b>且新协议也支持，就留着；否则跟新协议的默认介质走。
    /// 此前无条件留着，而那多半只是上一个协议的默认值：从 modbus-tcp 换到 MEWTOCOL-COM
    /// （串口在前），连接方式仍停在「以太网」，一台串口 PLC 被按 127.0.0.1:502 注册。
    /// </para>
    /// </remarks>
    public void ChangeProtocol(string protocolId)
    {
        ProtocolDescriptorDto p = Find(protocolId);
        if (p == null || ReferenceEquals(p, Protocol)) return;

        Protocol = p;
        _wantedProtocolId = p.ProtocolId;
        ApplyProtocolDefaults(preferredTransport: _transportPickedByUser ? Transport : null);
    }

    /// <summary>人在下拉框里选了连接方式。</summary>
    /// <param name="kind">介质标识；当前协议不支持的忽略。</param>
    public void PickTransport(string kind)
    {
        string match = Transports.FirstOrDefault(t => string.Equals(t, kind, StringComparison.OrdinalIgnoreCase));
        if (match == null) return;

        Transport = match;
        _transportPickedByUser = true;
    }

    /// <summary>人在下拉框里选了字节序。</summary>
    /// <param name="codeOrLabel">代码或下拉项文字。</param>
    public void PickByteOrder(string codeOrLabel) => ByteOrder = ByteOrderCode(codeOrLabel);

    // ============================================================================
    // 布局与构建
    // ============================================================================

    /// <summary>按当前协议与连接方式，表单该显示什么。</summary>
    /// <remarks>
    /// 协议清单未就绪（<see cref="Protocol"/> 为 null）时退化为「显示站号」：
    /// 多显示一个字段远好过少显示——少了人根本不知道还需要填。
    /// </remarks>
    public DeviceFormLayout Layout
    {
        get
        {
            bool serial = IsSerial(Transport);
            bool needStation = Protocol == null || Protocol.RequiresStation;
            string stationHint = string.IsNullOrWhiteSpace(Protocol?.StationHint) ? "" : Protocol.StationHint;

            string hint = Protocol == null ? ""
                : serial
                    ? (needStation ? "串口连接：需填写串口号、波特率与站号" : "串口连接：需填写串口号与波特率")
                    : (needStation ? "以太网连接：需填写 IP、端口与站号" : "以太网连接：需填写 IP 与端口");

            return new DeviceFormLayout(serial, Transports.Count > 1, needStation, stationHint, hint);
        }
    }

    /// <summary>
    /// 把一台设备的字段变成表单初始文本。
    /// </summary>
    /// <param name="info">设备；null 按空白。</param>
    /// <returns>各输入框的初始值。</returns>
    /// <remarks>
    /// 没填过的给出现场最常见的值（端口 502、波特率 9600、站号 1）；
    /// 帧间静默没填就显示 0——0 的含义是「按介质取引擎默认」，不替人填一个像模像样的数字。
    /// </remarks>
    public static DeviceFormText TextOf(DeviceInfo info)
    {
        info ??= new DeviceInfo();
        return new DeviceFormText
        {
            Name = info.Name ?? "",
            Model = info.Model ?? "",
            Ip = info.Ip ?? "",
            Port = (info.Port > 0 ? info.Port : DefaultPort).ToString(),
            SerialPort = info.SerialPort ?? "",
            BaudRate = (info.BaudRate > 0 ? info.BaudRate : DefaultBaudRate).ToString(),
            Parity = SerialFraming.NormalizeParity(info.Parity),
            DataBits = info.DataBits,
            StopBits = SerialFraming.NormalizeStopBits(info.StopBits),
            MinIoIntervalMs = (info.MinIoIntervalMs > 0 ? info.MinIoIntervalMs : 0).ToString(),
            StationNo = (info.StationNo > 0 ? info.StationNo : 1).ToString(),
        };
    }

    /// <summary>
    /// 表单 → 可直接落盘、注册路由的设备对象。
    /// </summary>
    /// <param name="text">各输入框的文本。</param>
    /// <returns>设备。编辑时带原 Id，新增时 Id 留给存储层分配。</returns>
    /// <remarks>
    /// 只做「界面字段 → 数据字段」的搬运与缺省兜底，<b>不校验业务合法性</b>
    /// （名称是否为空、端点是否冲突由页面 / 服务判断）。也不解析地址或协议语义。
    /// </remarks>
    public DeviceInfo Build(DeviceFormText text)
    {
        text ??= new DeviceFormText();
        DeviceInfo d = new DeviceInfo();
        if (!IsNew) d.Id = EditingId;

        d.Name = (text.Name ?? "").Trim();
        d.Model = (text.Model ?? "").Trim();

        // 协议：写 ProtocolId（服务端匹配键），不能写展示名；清单为空时留空，由上层校验拦下
        d.Protocol = Protocol?.ProtocolId ?? "";

        bool serial = IsSerial(Transport);
        d.TransportKind = serial ? "Serial" : "Tcp";

        if (serial)
        {
            // 串口名取可编辑下拉的 Text：宿主清单里没有、手工输入的设备名同样要保留
            d.SerialPort = (text.SerialPort ?? "").Trim();
            d.BaudRate = PositiveOrKeepInvalid(text.BaudRate, DefaultBaudRate);
            d.Parity = text.Parity;
            d.DataBits = text.DataBits;
            d.StopBits = SerialFraming.NormalizeStopBits(text.StopBits);

            // 负数与空都按 0：0 的含义是「按介质取引擎默认」。
            // 不能悄悄替人填 15——单台设备直连时 15ms 会白白压掉三分之一的轮询速度
            d.MinIoIntervalMs = PositiveOr(text.MinIoIntervalMs, 0);
            d.Ip = "";
            d.Port = 0;
        }
        else
        {
            d.Ip = (text.Ip ?? "").Trim();
            d.Port = PositiveOrKeepInvalid(text.Port, DefaultPort);
            d.SerialPort = "";
            d.BaudRate = 0;

            // 以太网路由不带帧间静默：传给引擎的正数会被原样采用，
            // 把一条 TCP 链路限死在每秒十来次 I/O（与 Web 端一致）
            d.MinIoIntervalMs = 0;
        }

        if (Protocol != null && !Protocol.RequiresStation)
        {
            // 不需要站号的协议（如 S7）统一写 0，Station 字符串留空
            d.StationNo = 0;
            d.Station = "";
        }
        else
        {
            int station = PositiveOr(text.StationNo, 1);
            d.StationNo = station;

            // 同步写 Station 字符串：注册路由时传的是它，此前只写 StationNo 导致站号丢失
            d.Station = station.ToString();
        }

        d.ByteOrder = ByteOrder;
        d.ExtraSettingsJson = _extraSettingsJson;

        if (IsNew)
        {
            d.IsConnected = false;
            d.StatusType = DeviceStatusType.Offline;
        }
        return d;
    }

    // ============================================================================
    // 静态规则
    // ============================================================================

    /// <summary>
    /// 下拉项文字或代码 → 存盘用的四字母代码。
    /// </summary>
    /// <param name="value">如「CDAB — 字交换」或「cdab」。</param>
    /// <returns>四个候选之一；认不出来（配置文件被手工写坏）落到 ABCD，与 ValueCodec.ParseOrder 的回落一致。</returns>
    /// <remarks>
    /// 把带说明的整串写进 devices.json 会让 <c>ValueCodec.ParseOrder</c> 解析失败并静默回落大端，
    /// 表现为「选了 CDAB 却没生效」。
    /// </remarks>
    public static string ByteOrderCode(string value)
    {
        string s = (value ?? "").Trim();
        int dash = s.IndexOf('—');
        if (dash > 0) s = s.Substring(0, dash);
        s = s.Trim().ToUpperInvariant();

        return ByteOrders.Any(o => o.Code == s) ? s : "ABCD";
    }

    /// <summary>字节序代码在 <see cref="ByteOrders"/> 里的位置。</summary>
    /// <param name="code">代码。</param>
    /// <returns>下标；认不出来为 0（ABCD）。</returns>
    public static int ByteOrderIndex(string code)
    {
        string c = ByteOrderCode(code);
        for (int i = 0; i < ByteOrders.Count; i++)
        {
            if (ByteOrders[i].Code == c) return i;
        }
        return 0;
    }

    /// <summary>介质标识 → 给人看的文字；未知标识原样返回，不藏起来。</summary>
    /// <param name="kind">如 Tcp / Serial。</param>
    /// <returns>文字。</returns>
    public static string DescribeTransport(string kind)
    {
        if (string.Equals(kind, "Serial", StringComparison.OrdinalIgnoreCase)) return "串口直连（RS-232 / RS-485）";
        if (string.Equals(kind, "Tcp", StringComparison.OrdinalIgnoreCase)) return "以太网（含 TCP 转串口透传装置）";
        return kind ?? "";
    }

    /// <summary>是不是串口。</summary>
    private static bool IsSerial(string kind) =>
        string.Equals(kind, "Serial", StringComparison.OrdinalIgnoreCase);

    /// <summary>把字节序与连接方式换成当前协议的默认值。</summary>
    /// <param name="preferredTransport">想保留的连接方式；新协议不支持或为 null 时取协议默认。</param>
    private void ApplyProtocolDefaults(string preferredTransport)
    {
        ByteOrder = ByteOrderCode(Protocol?.DefaultByteOrder);
        SetTransports(preferredTransport);
    }

    /// <summary>按当前协议重建可选介质，并选中 <paramref name="preferred"/>（支持时）或首项。</summary>
    private void SetTransports(string preferred)
    {
        IReadOnlyList<string> kinds = Protocol?.SupportedTransports;
        Transports = kinds is { Count: > 0 }
            ? kinds.Where(k => !string.IsNullOrWhiteSpace(k)).ToList()
            : new[] { "Tcp" };
        if (Transports.Count == 0) Transports = new[] { "Tcp" };

        Transport = Transports.FirstOrDefault(t => string.Equals(t, preferred, StringComparison.OrdinalIgnoreCase))
                    ?? Transports[0];
    }

    /// <summary>按 Id 在当前清单里找协议（忽略大小写）。</summary>
    private ProtocolDescriptorDto Find(string protocolId) =>
        string.IsNullOrWhiteSpace(protocolId)
            ? null
            : Protocols.FirstOrDefault(p => string.Equals(p.ProtocolId, protocolId, StringComparison.OrdinalIgnoreCase));

    /// <summary>滤掉空项与没有 Id 的项。</summary>
    private static IReadOnlyList<ProtocolDescriptorDto> Clean(IEnumerable<ProtocolDescriptorDto> protocols) =>
        (protocols ?? Enumerable.Empty<ProtocolDescriptorDto>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.ProtocolId))
            .ToList();

    /// <summary>解析正整数；没填、填错或不是正数时用 <paramref name="fallback"/>。</summary>
    private static int PositiveOr(string text, int fallback) =>
        int.TryParse((text ?? "").Trim(), out int n) && n > 0 ? n : fallback;

    /// <summary>
    /// 解析正整数；没填或压根不是数字时用 <paramref name="fallback"/>，
    /// 但<b>填了一个非正数时原样带出</b>，交给上层校验拦下。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="PositiveOr"/> 只差「填了 0 或负数」这一种情形，而那一种恰恰最要紧：
    /// 端口填 0 会被悄悄换成 502，人以为存的是自己填的那个数，直到连上另一台设备才发现。
    /// <para>
    /// 为什么「abc」仍然回落默认值：那串字符没有任何数字意图，是打错了；
    /// 而「0」是人确实填了一个数——前者替他兜底是便利，后者替他改掉是代他做决定。
    /// </para>
    /// <para>Web 端对非正端口是明确阻止保存的（WebDeviceService 的 Validate）。</para>
    /// </remarks>
    private static int PositiveOrKeepInvalid(string text, int fallback)
    {
        string t = (text ?? "").Trim();
        // 没填，或不是数字（打错字）：用默认值兜底
        if (t.Length == 0 || !int.TryParse(t, out int n)) return fallback;
        // 填了一个数：原样带出，正负由上层判
        return n;
    }
}
