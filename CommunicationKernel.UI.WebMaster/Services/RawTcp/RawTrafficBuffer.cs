// Web 自由协议显示模型。语义由操作员指定，传输层始终收发原始字节。
using System.Text;

namespace CommunicationKernel.UI.WebMaster.Services;

// CompleteThrough 是最后一条完整报文的流偏移；半帧到达时变量的刷新时间应当保持。
internal readonly record struct RawTrafficView(string? Latest, long Total, long CompleteThrough)
{
    public string Display => Latest ?? string.Empty;
}

internal sealed class RawTrafficBuffer
{
    // 窗口只用于识别跨读取的分隔符。已完成的报文单独保留，即使长时间只收到半帧也能继续显示。
    private readonly byte[] _window = new byte[64 * 1024];
    private int _next, _batchSize;
    private long _total, _completeThrough;
    private byte[] _start = [], _end = [];
    private byte[]? _latestFrame;

    public void Append(byte[] bytes)
    {
        if (bytes.Length == 0) return;
        _batchSize = bytes.Length;
        foreach (byte value in bytes)
        {
            _window[_next] = value;
            _next = (_next + 1) % _window.Length;
        }
        _total += bytes.Length;
    }

    public RawTrafficView View(bool hex, ReadOnlySpan<byte> start, ReadOnlySpan<byte> end)
    {
        if (start.IsEmpty && end.IsEmpty)
        {
            // 原始字节流没有报文边界，一次成功取到的字节就是一次更新。
            string? latest = _batchSize == 0 ? null : Format(Tail(_batchSize), hex);
            return new(latest, _total, _total);
        }

        if (!start.SequenceEqual(_start) || !end.SequenceEqual(_end))
        {
            _start = start.ToArray();
            _end = end.ToArray();
            _latestFrame = null;
            _completeThrough = 0;
        }

        byte[] pending = Tail(_total - _completeThrough);
        long origin = _total - pending.Length;
        // 只有结束符且缓冲已截断时，先略过第一个结束符之前无法确认起点的片段。
        bool headKnown = origin == _completeThrough;
        int cursor = 0, lastStart = -1, lastEnd = 0;
        while (cursor < pending.Length)
        {
            int frame = cursor;
            if (!start.IsEmpty)
            {
                int offset = pending.AsSpan(cursor).IndexOf(start);
                if (offset < 0) break;
                frame += offset;
                headKnown = true;
            }

            int body = frame + start.Length;
            // 仅设起始符时，下一起始符同时结束上一条，并留给下一轮作为帧头。
            int length = pending.AsSpan(body).IndexOf(end.IsEmpty ? start : end);
            if (length < 0) break;
            cursor = body + length + end.Length;
            if (headKnown)
            {
                lastStart = frame;
                lastEnd = cursor;
            }
            headKnown = true;
        }

        if (lastStart >= 0)
        {
            _latestFrame = pending[lastStart..lastEnd];
            _completeThrough = origin + lastEnd;
        }

        if (_latestFrame is null) return new(null, _total, 0);
        var bodyBytes = _latestFrame.AsSpan(start.Length, _latestFrame.Length - start.Length - end.Length);
        return new(hex ? Convert.ToHexString(_latestFrame) : Encoding.UTF8.GetString(bodyBytes), _total, _completeThrough);
    }

    private byte[] Tail(long requested)
    {
        int count = (int)Math.Min(requested, _window.Length);
        if (count == 0) return [];
        byte[] bytes = new byte[count];
        int oldest = (_next - count + _window.Length) % _window.Length;
        int first = Math.Min(count, _window.Length - oldest);
        _window.AsSpan(oldest, first).CopyTo(bytes);
        _window.AsSpan(0, count - first).CopyTo(bytes.AsSpan(first));
        return bytes;
    }

    private static string Format(ReadOnlySpan<byte> data, bool hex) =>
        hex ? Convert.ToHexString(data) : Encoding.UTF8.GetString(data);

    public static byte[] Encode(string input, bool hex) => hex
        ? Convert.FromHexString(string.Concat(input.Where(c => !char.IsWhiteSpace(c))))
        : Encoding.UTF8.GetBytes(input);

    /// <summary>空串表示无分隔符；HEX 表示字节，text: 后的文本按 UTF-8 原样编码。</summary>
    public static byte[] Delimiter(string value) => value.StartsWith("text:", StringComparison.OrdinalIgnoreCase)
        ? Encoding.UTF8.GetBytes(value[5..]) : Encode(value, true);

    public static byte[] BuildMessage(string payload, bool hex, byte[] start, byte[] end) =>
        [.. start, .. Encode(payload, hex), .. end];
}
