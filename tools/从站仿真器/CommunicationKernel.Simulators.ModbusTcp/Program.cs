// -----------------------------------------------------------------------------
// 文件: Program.cs
// 层级: 仿真器（不属于产品代码）
// 作用: Modbus TCP 从站仿真器的入口。
// -----------------------------------------------------------------------------

using System.Net;

namespace CommunicationKernel.Simulators.ModbusTcp;

internal static class Program
{
    /// <summary>Modbus TCP 的标准端口。</summary>
    private const int DefaultPort = 502;

    private static async Task<int> Main(string[] args)
    {
        if (HasFlag(args, "--help", "-h"))
        {
            PrintUsage();
            return 0;
        }

        int port = IntArg(args, "--port", DefaultPort);
        bool anyIp = HasFlag(args, "--any");
        bool verbose = HasFlag(args, "--verbose", "-v");

        // 默认只绑回环：仿真器会无条件应答任何请求，
        // 绑到全网卡等于在网段里放了一台谁都能读写的假 PLC。
        // 要让别的机器连，必须显式加 --any。
        IPAddress bind = anyIp ? IPAddress.Any : IPAddress.Loopback;

        ModbusTcpSlave slave;
        try
        {
            slave = new ModbusTcpSlave(bind, port, verbose);
        }
        catch (Exception ex)
        {
            // 最常见的是 502 被占用，或非管理员绑 1024 以下端口被拒
            Console.Error.WriteLine("启动失败：" + ex.Message);
            Console.Error.WriteLine("端口被占用时可以换一个，例如 --port 5020");
            return 1;
        }

        slave.Start();

        Console.WriteLine("Modbus TCP 从站已启动");
        Console.WriteLine("  监听    " + bind + ":" + slave.Port);
        Console.WriteLine("  功能码  0x03 读保持寄存器、0x06 写单个寄存器，其余回异常码 0x01");
        Console.WriteLine("  寄存器  " + 1 + "..1024 预置为 1..1024（便于分辨「读到了」与「没读到」）");
        Console.WriteLine();
        Console.WriteLine("按 Ctrl+C 停止。");

        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // 接管 Ctrl+C：走正常收尾，把已服务请求数打出来
            e.Cancel = true;
            stopping.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.Infinite, stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常退出路径
        }

        Console.WriteLine();
        Console.WriteLine("正在停止……已服务 " + slave.Served + " 个请求");
        await slave.DisposeAsync().ConfigureAwait(false);
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Modbus TCP 从站仿真器");
        Console.WriteLine();
        Console.WriteLine("用法: CommunicationKernel.Simulators.ModbusTcp [选项]");
        Console.WriteLine();
        Console.WriteLine("  --port <n>    监听端口，默认 " + DefaultPort + "；传 0 由系统分配");
        Console.WriteLine("  --any         绑定全部网卡，允许其他机器连接（默认只绑回环）");
        Console.WriteLine("  --verbose, -v 逐条打印连接与请求");
        Console.WriteLine("  --help, -h    显示本说明");
    }

    /// <summary>命令行里是否出现了其中任一开关。</summary>
    private static bool HasFlag(string[] args, params string[] names)
    {
        foreach (string a in args)
            foreach (string n in names)
                if (string.Equals(a, n, StringComparison.OrdinalIgnoreCase))
                    return true;
        return false;
    }

    /// <summary>取 <paramref name="name"/> 后面那个整数；缺失或非法时用默认值。</summary>
    private static int IntArg(string[] args, string name, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
            // 填了却不是数：照实报错而不是悄悄用默认值顶上
            if (int.TryParse(args[i + 1], out int n) && n >= 0 && n <= 65535) return n;

            Console.Error.WriteLine(name + " 的取值无效：" + args[i + 1] + "，已改用 " + fallback);
            return fallback;
        }
        return fallback;
    }
}
