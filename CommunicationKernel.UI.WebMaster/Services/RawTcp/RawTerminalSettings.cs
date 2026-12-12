// 自由协议调试参数按路由保存，设备卡片仍独立负责连接参数。
namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>保存在变量定义中的收发参数，随变量 JSON 导入导出。</summary>
public sealed record RawVariableOptions(string ReceiveStart = "", string ReceiveEnd = "0D 0A",
    string SendStart = "", string SendEnd = "", bool Split = true, bool ReceiveHex = false,
    bool SendHex = false, string Payload = "")
{
    // 配置表单和收发窗口可同时打开。提交时只合并此表单真正改过的字段。
    internal RawVariableOptions ApplyEdits(RawVariableOptions before, RawVariableOptions after) => new(
        before.ReceiveStart == after.ReceiveStart ? ReceiveStart : after.ReceiveStart,
        before.ReceiveEnd == after.ReceiveEnd ? ReceiveEnd : after.ReceiveEnd,
        before.SendStart == after.SendStart ? SendStart : after.SendStart,
        before.SendEnd == after.SendEnd ? SendEnd : after.SendEnd,
        before.Split == after.Split ? Split : after.Split,
        before.ReceiveHex == after.ReceiveHex ? ReceiveHex : after.ReceiveHex,
        before.SendHex == after.SendHex ? SendHex : after.SendHex,
        before.Payload == after.Payload ? Payload : after.Payload);

    internal string? Problem()
    {
        if (Payload is null) return "自由协议发送内容应为文本";
        foreach (var (label, marker) in new[] { ("接收起始符", ReceiveStart), ("接收结束符", ReceiveEnd),
            ("发送起始符", SendStart), ("发送结束符", SendEnd) })
        {
            if (marker is null) return label + "应为文本";
            try { RawTrafficBuffer.Delimiter(marker); }
            catch (FormatException) { return label + "应为完整 HEX 字节或 text:文本"; }
        }
        return null;
    }
}

// 旧版独立终端按设备保存分隔符。新建变量时沿用该设备已有的设置。
internal sealed record RawTerminalSettings(string RouteId, string ReceiveStart = "", string ReceiveEnd = "0D 0A",
    string SendStart = "", string SendEnd = "", bool Split = true)
{
    public RawVariableOptions ForVariable() => new(ReceiveStart, ReceiveEnd, SendStart, SendEnd, Split);
}

internal sealed class RawTerminalSettingsStore
{
    private readonly Dictionary<string, RawTerminalSettings> _byRoute = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;

    public RawTerminalSettingsStore(AppLogStore log)
        : this(Path.Combine(WebPaths.Root, "web-raw-terminal.json"), log) { }

    internal RawTerminalSettingsStore(string path, AppLogStore log)
    {
        _path = path;
        var records = JsonFileStore.Load<RawTerminalSettings>(path, out string error);
        if (error is not null)
            log.Error("RawTerminal", error + ConfigQuarantine.MoveAside(path));
        foreach (var record in records)
            if (record is { RouteId.Length: > 0, ReceiveStart: not null, ReceiveEnd: not null, SendStart: not null, SendEnd: not null })
                _byRoute[record.RouteId] = record;
    }

    public RawTerminalSettings Get(string routeId)
    {
        lock (_byRoute)
            return _byRoute.GetValueOrDefault(routeId) ?? new RawTerminalSettings(routeId);
    }

    public string? Save(RawTerminalSettings settings)
    {
        lock (_byRoute)
        {
            _byRoute[settings.RouteId] = settings;
            JsonFileStore.Save(_path, _byRoute.Values, out string error);
            return error;
        }
    }
}
