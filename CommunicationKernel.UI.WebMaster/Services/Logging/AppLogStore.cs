// -----------------------------------------------------------------------------
// 文件: Services/AppLogStore.cs
// 层级: UI 层 — Blazor Server
// 作用: 进程内环形日志缓冲，供通讯日志页订阅；禁止每打开一次页面就挂一个 ILoggerProvider。
// -----------------------------------------------------------------------------

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>一条面向操作员的日志。</summary>
/// <remarks>
/// 不可变（全部 <c>init</c>）：条目一旦入队就可能被任意数量的渲染线程读取，
/// 可变字段会在快照期间被改写，导致同一页里同一条日志前后不一致。
/// </remarks>
public sealed class AppLogEntry
{
    /// <summary>记录时刻，取本地时间——操作员对照的是现场墙上的钟。</summary>
    public DateTime Timestamp { get; init; }

    /// <summary>日志级别，决定显示的标签与配色。</summary>
    public LogLevel Level { get; init; }

    /// <summary>来源分类，例如 "Devices" / "Variables" / "Host"，用于页面筛选。</summary>
    public string Category { get; init; } = string.Empty;

    /// <summary>面向操作员的正文。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// 单调递增的序号，全进程唯一。
    /// </summary>
    /// <remarks>
    /// 给增量渲染用：托盘日志窗每 400ms 刷一次，只想追加「上次之后新来的那几条」。
    /// 不能靠条数判断——缓冲是环形的，满了之后每来一条就丢一条，
    /// 条数纹丝不动而内容已经换了，按条数追加会静默漏掉整段日志。
    /// </remarks>
    public long Seq { get; init; }

    /// <summary>
    /// 列表里显示的三字母级别标签。
    /// </summary>
    /// <remarks>
    /// 固定三字符宽度，等宽字体下各行天然对齐，扫读时级别列成一条直线。
    /// Critical 并入 ERR、Trace 并入 DBG：操作员的处置动作相同，多分一档没有意义。
    /// </remarks>
    public string LevelText => Level switch
    {
        LogLevel.Warning => "WRN",
        LogLevel.Error or LogLevel.Critical => "ERR",
        LogLevel.Debug or LogLevel.Trace => "DBG",
        _ => "INF",
    };

    /// <summary>该级别对应的 CSS 类名，与 base.css 中的 .log-line 修饰类对应。</summary>
    public string LevelClass => Level switch
    {
        LogLevel.Warning => "warn",
        LogLevel.Error or LogLevel.Critical => "error",
        LogLevel.Debug or LogLevel.Trace => "muted",
        _ => "info",
    };
}

/// <summary>线程安全环形缓冲。后台线程写入，Blazor 通过 <see cref="Changed"/> 刷新。</summary>
/// <remarks>
/// 单例。日志来自多个后台线程（轮询器、健康探测、gRPC 回调），
/// 而读取来自 Blazor 的渲染线程，因此必须线程安全。
/// </remarks>
public sealed class AppLogStore
{
    /// <summary>
    /// 缓冲上限。超出后丢弃最旧的条目。
    /// </summary>
    /// <remarks>
    /// 必须有上限：一台设备离线后轮询会持续产生失败日志，
    /// 无上限的缓冲会在无人值守的产线上稳步吃光内存。
    /// 2000 条约能覆盖数小时的正常运行，足够回溯一次班次内的异常。
    /// <para>
    /// 公开是为了让日志页把「已用 / 上限」如实画出来。写死一个 2000 在页面上，
    /// 改了这里而忘了改那边，界面会一直照着旧上限报进度，且不会有任何报错。
    /// </para>
    /// </remarks>
    public const int Capacity = 2000;

    // 快照、限长和清空共享一把锁；确认清空时后台仍可能写日志。
    private readonly object _gate = new();
    private readonly Queue<AppLogEntry> _entries = new();

    /// <summary>序号发号器。见 <see cref="AppLogEntry.Seq"/>。</summary>
    private long _seq;

    /// <summary>有新条目时在写入线程触发，订阅方必须 <c>InvokeAsync</c> 回 UI 线程。</summary>
    public event Action? Changed;

    /// <summary>
    /// 取当前全部条目的快照。
    /// </summary>
    /// <remarks>
    /// 返回数组副本而非队列本身：调用方是 Blazor 渲染，
    /// 渲染期间若底层集合被后台线程修改会抛异常。
    /// </remarks>
    public IReadOnlyList<AppLogEntry> Snapshot()
    {
        lock (_gate) return _entries.ToArray();
    }

    /// <summary>
    /// 追加一条日志，必要时丢弃最旧条目以维持容量上限。
    /// </summary>
    /// <param name="level">日志级别。</param>
    /// <param name="category">来源分类，null 归一为空字符串。</param>
    /// <param name="message">正文，null 归一为空字符串。</param>
    public void Append(LogLevel level, string category, string message)
    {
        lock (_gate)
        {
            if (_entries.Count == Capacity) _entries.Dequeue();
            _entries.Enqueue(new AppLogEntry
            {
                Seq = ++_seq,
                Timestamp = DateTime.Now,
                Level = level,
                Category = category ?? string.Empty,
                Message = message ?? string.Empty,
            });
        }
        Changed?.Invoke();
    }

    /// <summary>记录一条信息级日志。</summary>
    public void Info(string category, string message) => Append(LogLevel.Information, category, message);

    /// <summary>记录一条警告级日志。</summary>
    public void Warn(string category, string message) => Append(LogLevel.Warning, category, message);

    /// <summary>记录一条错误级日志。</summary>
    public void Error(string category, string message) => Append(LogLevel.Error, category, message);

    /// <summary>
    /// 清空缓冲。
    /// </summary>
    public void Clear()
    {
        lock (_gate) _entries.Clear();
        Changed?.Invoke();
    }
}
