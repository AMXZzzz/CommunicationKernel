// -----------------------------------------------------------------------------
// 文件: Services/VariablePoller.cs
// 层级: UI 层 — Blazor Server
// 作用: 按 ScanRateMs 轮询已勾选的变量；Host 离线或路由离线时跳过，避免错误刷屏。
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>后台采集各设备的变量，页面关闭后仍按变量周期读取。</summary>
public sealed class VariablePoller : BackgroundService
{
    internal const int MaxConcurrentReads = 8;
    private readonly EngineSession _session;
    private readonly WebVariableStore _store;
    private readonly IWebVariableService _variables;
    private readonly ILogger<VariablePoller> _logger;
    private readonly SemaphoreSlim _readSlots = new(MaxConcurrentReads);
    private readonly ConcurrentDictionary<string, DateTime> _nextDue = new();

    // 仅由调度循环访问。上一轮仍在读的设备保留一个任务，其他设备继续下一拍。
    private readonly Dictionary<string, Task> _routes = new(StringComparer.OrdinalIgnoreCase);

    public VariablePoller(EngineSession session, WebVariableStore store, IWebVariableService variables,
        ILogger<VariablePoller> logger)
    {
        _session = session;
        _store = store;
        _variables = variables;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            do
            {
                try
                {
                    if (_session.Online) Schedule(_session.IsRouteOnline, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "变量轮询调度失败");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally
        {
            await Task.WhenAll(_routes.Values).ConfigureAwait(false);
        }
    }

    internal void Schedule(Func<string, bool> isOnline, CancellationToken ct)
    {
        var rows = _store.GetAll();
        var ids = rows.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in _nextDue.Keys)
            if (!ids.Contains(id)) _nextDue.TryRemove(id, out _);

        foreach (string route in _routes.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray())
            _routes.Remove(route);

        var now = DateTime.UtcNow;
        foreach (var device in rows.Where(Enabled).GroupBy(v => v.RouteId, StringComparer.OrdinalIgnoreCase))
        {
            if (!isOnline(device.Key))
            {
                foreach (var row in device)
                    if (row.DisplayValue != "OFFLINE" || !row.IsError)
                        _store.ApplyRead(row.Id, "OFFLINE", error: true);
                continue;
            }

            if (_routes.ContainsKey(device.Key)) continue;
            var due = device.Where(v => !_nextDue.TryGetValue(v.Id, out var next) || next <= now).ToArray();
            if (due.Length > 0)
                _routes[device.Key] = ReadRouteAsync(device.Key, due, isOnline, ct);
        }
    }

    private static bool Enabled(WebVariable v) => v.Polling && v.CanRead &&
        !string.IsNullOrWhiteSpace(v.RouteId) && !string.IsNullOrWhiteSpace(v.Address);

    private async Task ReadRouteAsync(string route, WebVariable[] rows, Func<string, bool> isOnline, CancellationToken ct)
    {
        try
        {
            foreach (var row in rows)
            {
                await _readSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!isOnline(route)) return;
                    if (!Enabled(row) || !string.Equals(route, row.RouteId, StringComparison.OrdinalIgnoreCase)) continue;
                    _nextDue[row.Id] = DateTime.UtcNow.AddMilliseconds(Math.Max(200, row.ScanRateMs));
                    await _variables.RefreshAsync(row, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "轮询 {Route} {Address} 失败", route, row.Address);
                }
                finally { _readSlots.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
