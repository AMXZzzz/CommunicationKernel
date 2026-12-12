using System.Collections.Concurrent;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRouter;
using CommunicationKernel.Core.Transport.Abstractions;

namespace CommunicationKernel.Core.EngineRuntime;

/// <summary>同一个物理串口只开一次，最后一个站退出时才关闭。</summary>
internal sealed class SerialBusPool {
    private readonly ConcurrentDictionary<string, Bus> _ports = new(StringComparer.Ordinal);

    internal static string PortKey(string? name) {
        string port = name?.Trim() ?? string.Empty;
        if (OperatingSystem.IsWindows() || (port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(port.AsSpan(3), out _))) return port.ToUpperInvariant();
        return port;
    }

    internal async Task<OperationResult<Bus>> AcquireAsync(
        ITransportFactory factory, TransportEndpoint endpoint, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(endpoint.SerialPort))
            return OperationResult<Bus>.Fail("必须指定串口名", KernelErrorCode.InvalidArgument);
        string port = PortKey(endpoint.SerialPort);
        var settings = LineSettings.From(factory, endpoint);
        while (true) {
            var bus = _ports.GetOrAdd(port, static _ => new Bus());
            await bus.Lifecycle.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (bus.Retired) continue;
                if (bus.References == 0) {
                    var connected = await RouteAssembler.OpenAsync(factory, endpoint, ct).ConfigureAwait(false);
                    if (!connected.Success)
                        return OperationResult<Bus>.Fail(connected.ErrorMessage, connected.ErrorCode);
                    bus.Client = connected.Value;
                    bus.Settings = settings;
                } else if (bus.Settings != settings) {
                    return OperationResult<Bus>.Fail($"串口 {port} 已使用其他线路参数或传输插件", KernelErrorCode.RouteConflict);
                }
                bus.References++;
                return OperationResult<Bus>.Ok(bus);
            } finally {
                if (bus.References == 0) Retire(port, bus);
                bus.Lifecycle.Release();
            }
        }
    }

    internal async ValueTask ReleaseAsync(string port, Bus bus) {
        await bus.Lifecycle.WaitAsync().ConfigureAwait(false);
        try {
            if (--bus.References != 0) return;
            // 等这一口最后一笔在途事务收尾，随后才允许重新打开同一端口。
            await bus.Gate.Semaphore.WaitAsync().ConfigureAwait(false);
            try { await bus.Client.DisposeAsync().ConfigureAwait(false); }
            finally { bus.Gate.Semaphore.Release(); }
        } finally {
            if (bus.References == 0) Retire(PortKey(port), bus);
            bus.Lifecycle.Release();
        }
    }

    private void Retire(string port, Bus bus) {
        bus.Retired = true;
        _ports.TryRemove(new KeyValuePair<string, Bus>(port, bus));
    }

    internal sealed class Bus {
        internal readonly SemaphoreSlim Lifecycle = new(1, 1);
        internal readonly RouteIoGate Gate = new();
        internal ITransportClient Client = null!;
        internal LineSettings Settings;
        internal int References;
        internal bool Retired;
    }

    internal readonly record struct LineSettings(string Transport, int? BaudRate, string DataBits, string Parity, string StopBits) {
        internal static LineSettings From(ITransportFactory factory, TransportEndpoint endpoint) {
            string Value(string key, string fallback) =>
                endpoint.Properties.TryGetValue(key, out var value) ? value.ToUpperInvariant() : fallback;
            string stops = Value("StopBits", "1") switch {
                "ONE" => "1", "ONEPOINTFIVE" => "1.5", "TWO" => "2", var value => value
            };
            return new(factory.TransportId, endpoint.BaudRate, Value("DataBits", "8"), Value("Parity", "NONE"), stops);
        }
    }
}
