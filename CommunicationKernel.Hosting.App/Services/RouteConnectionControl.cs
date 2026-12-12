using System.Text.Json;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;

namespace CommunicationKernel.Hosting.App.Services;

/// <summary>同一宿主的所有客户端共用手动暂停状态。同一路由的注册和注销按顺序执行。</summary>
public sealed class RouteConnectionControl
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1);
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paused;
    private readonly string _path;

    public RouteConnectionControl(string path)
    {
        _path = Path.GetFullPath(path);
        var saved = File.Exists(_path) ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(_path)) : null;
        _paused = new HashSet<string>(saved ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public string[] PausedRoutes()
    {
        lock (_paused) return _paused.ToArray();
    }

    private void SetPaused(string id, bool paused)
    {
        lock (_paused)
        {
            if (_paused.Contains(id) == paused) return;
            var next = new HashSet<string>(_paused, _paused.Comparer);
            if (paused) next.Add(id); else next.Remove(id);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(next));
            File.Move(tmp, _path, true);
            if (paused) _paused.Add(id); else _paused.Remove(id);
        }
    }

    public Task<OperationResult<string>> RegisterAsync(string id, bool resume, Func<Task<OperationResult<string>>> register, CancellationToken ct) =>
        RunAsync(id.Trim(), async key =>
        {
            if (resume) SetPaused(key, false);
            lock (_paused)
                if (_paused.Contains(key))
                    return OperationResult<string>.Fail("设备已手动断开，请在设备页点击连接恢复", KernelErrorCode.RoutePaused);
            return await register().ConfigureAwait(false);
        }, ct, resume ? null : () => OperationResult<string>.Fail(
            "路由连接操作正在进行", KernelErrorCode.RouteRegistering));

    public Task<OperationResult> RemoveAsync(string id, bool pause, Func<Task<OperationResult>> remove, CancellationToken ct) =>
        RunAsync(id.Trim(), async key =>
        {
            if (pause && key.Length > 0) SetPaused(key, true);
            var result = await remove().ConfigureAwait(false);
            return pause && result.ErrorCode == KernelErrorCode.RouteNotFound ? OperationResult.Ok : result;
        }, ct);

    private async Task<T> RunAsync<T>(string id, Func<string, Task<T>> action, CancellationToken ct, Func<T>? whenBusy = null)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(id, out var found))
                _entries[id] = found = new Entry();
            else if (whenBusy != null)
                return whenBusy();
            entry = found;
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await action(id).ConfigureAwait(false); }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (_entries)
                if (--entry.Users == 0)
                {
                    _entries.Remove(id);
                    entry.Gate.Dispose();
                }
        }
    }
}
