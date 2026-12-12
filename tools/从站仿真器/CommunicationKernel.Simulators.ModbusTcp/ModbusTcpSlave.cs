// -----------------------------------------------------------------------------
// 文件: ModbusTcpSlave.cs
// 层级: 仿真器（不属于产品代码）
// 作用: 极简 Modbus TCP 从站，供没有真 PLC 时联调。
//
// 来历:
//   原先只以内部类的形式存在于一个压测工具里，出了那个进程就用不上。
//   真机验证时每次都要在临时目录现写一个最小应答器，写完即弃——
//   同一份东西重复造了很多遍，于是提出来独立成工程。
//
// 刻意保持简陋:
//   只实现读保持寄存器(0x03)与写单个寄存器(0x06)，其余功能码回异常码 0x01。
//   目标是「稳定地当靶子」，不是做一个完整的 Modbus 从站实现。
//
//   但有两处刻意做对，因为做错了会把被测方的 bug 掩盖掉：
//     · 越界读回异常码 0x02（非法数据地址），与真实从站一致——
//       直接回一堆 0 的话，地址配错看起来像「读到了全 0」。
//     · 寄存器预置成 1..N 而不是全 0——读回全 0 时分不清
//       「读到了」还是「根本没读」。
// -----------------------------------------------------------------------------

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace CommunicationKernel.Simulators.ModbusTcp;

/// <summary>极简 Modbus TCP 从站。</summary>
public sealed class ModbusTcpSlave : IAsyncDisposable
{
    /// <summary>寄存器区大小（个）。够联调用，不追求真实设备容量。</summary>
    private const int RegisterCount = 1024;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ushort[] _registers = new ushort[RegisterCount];
    private readonly bool _verbose;
    private Task? _acceptLoop;

    /// <summary>已服务的请求总数，用于核对对方确实打到了从站。</summary>
    private long _served;

    /// <summary>已服务请求数。</summary>
    public long Served => Interlocked.Read(ref _served);

    /// <summary>实际监听端口（构造时传 0 则由系统分配）。</summary>
    public int Port { get; }

    /// <param name="bind">
    /// 监听地址。回环只允许本机连；<see cref="IPAddress.Any"/> 允许同网段的机器连。
    /// 默认回环——仿真器会无条件应答任何请求，绑全网卡等于在网段里放了一台谁都能读写的假 PLC。
    /// </param>
    /// <param name="port">监听端口；0 表示由系统分配空闲端口。</param>
    /// <param name="verbose">是否逐条打印连接与请求。压测时关掉，否则日志会刷屏。</param>
    public ModbusTcpSlave(IPAddress? bind = null, int port = 0, bool verbose = false)
    {
        _verbose = verbose;
        _listener = new TcpListener(bind ?? IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        // 预置可辨识的数据：读回来全是 0 的话，分不清「读到了」和「没读到」
        for (int i = 0; i < _registers.Length; i++)
            _registers[i] = (ushort)(i + 1);
    }

    /// <summary>开始接受连接。</summary>
    public void Start() => _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));

    /// <summary>接受循环：每条连接一个独立处理任务。</summary>
    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            // 不 await：一条连接的处理不应挡住后续接受
            _ = Task.Run(() => ServeAsync(client, ct), ct);
        }
    }

    /// <summary>处理一条连接上的所有请求，直到对端断开。</summary>
    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        EndPoint? peer = client.Client.RemoteEndPoint;
        Log("连接建立 " + peer);

        using (client)
        {
            // 禁用 Nagle：否则小帧会被攒着发，延迟看起来像协议问题
            client.NoDelay = true;

            try
            {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[512];

                while (!ct.IsCancellationRequested)
                {
                    // MBAP 头固定 7 字节：[事务ID(2)][协议ID(2)][长度(2)][单元ID(1)]
                    if (!await ReadExactAsync(stream, buffer, 0, 7, ct).ConfigureAwait(false))
                        return;   // 对端正常断开

                    int pduLen = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(4, 2)) - 1;
                    if (pduLen <= 0 || pduLen > buffer.Length - 7)
                    {
                        Log("畸形帧，断开 " + peer);
                        return;
                    }

                    if (!await ReadExactAsync(stream, buffer, 7, pduLen, ct).ConfigureAwait(false))
                        return;

                    byte[] response = BuildResponse(buffer, pduLen);
                    await stream.WriteAsync(response, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _served);

                    Log("FC=0x" + buffer[7].ToString("X2") + " → " + response.Length + " 字节");
                }
            }
            catch (Exception ex)
            {
                // 对端强行关闭是常态，不当作错误
                Log("连接结束 " + peer + "：" + ex.GetType().Name);
            }
            finally
            {
                Log("连接断开 " + peer);
            }
        }
    }

    /// <summary>按请求组响应帧。</summary>
    private byte[] BuildResponse(byte[] req, int pduLen)
    {
        ushort txId = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(0, 2));
        byte unitId = req[6];
        byte fc = req[7];

        byte[] pdu = fc switch
        {
            0x03 => BuildReadResponse(req),
            0x06 => req.AsSpan(7, pduLen).ToArray(),   // 写单个寄存器：原样回显
            _ => new byte[] { (byte)(fc | 0x80), 0x01 },   // 其余：非法功能码
        };

        // 组 MBAP：长度字段 = 单元ID(1) + PDU
        byte[] frame = new byte[7 + pdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(pdu.Length + 1));
        frame[6] = unitId;
        pdu.CopyTo(frame, 7);
        return frame;
    }

    /// <summary>组读保持寄存器响应。</summary>
    private byte[] BuildReadResponse(byte[] req)
    {
        int start = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(8, 2));
        int count = BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(10, 2));

        // 越界：回异常码 0x02（非法数据地址），与真实从站一致
        if (count <= 0 || count > 125 || start + count > RegisterCount)
            return new byte[] { 0x83, 0x02 };

        byte[] pdu = new byte[2 + count * 2];
        pdu[0] = 0x03;
        pdu[1] = (byte)(count * 2);
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(2 + i * 2, 2), _registers[start + i]);
        return pdu;
    }

    /// <summary>读满指定字节数；对端关闭时返回 false。</summary>
    private static async Task<bool> ReadExactAsync(
        NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + got, count - got), ct)
                                .ConfigureAwait(false);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }

    /// <summary>逐条输出，仅在 --verbose 下生效。</summary>
    private void Log(string message)
    {
        if (_verbose)
            Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message);
    }

    /// <summary>停止监听并等待接受循环收尾。</summary>
    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch { }
        }
        _cts.Dispose();
    }
}
