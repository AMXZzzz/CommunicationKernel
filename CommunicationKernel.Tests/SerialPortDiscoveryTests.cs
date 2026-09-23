// -----------------------------------------------------------------------------
// 文件: SerialPortDiscoveryTests.cs
// 层级: 测试
// 作用: 验证「串口清单由宿主枚举」这条链路的引擎侧行为。
//
// 背景：串口长在跑通讯的那台机器上。宿主在树莓派、上位机在办公室 PC 时，
// 上位机列出的 COM1/COM2 与 PLC 毫无关系，选中后注册必然失败，
// 而错误信息会指向"打不开 COM1"，完全误导。因此枚举发生在宿主侧，
// 具体实现在传输插件里，引擎只负责发现与汇总——它不持有任何串口知识。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Plugins.Protocol.Modbus.Tcp;
using Microsoft.Extensions.Logging;

namespace CommunicationKernel.Tests;

// 引擎只汇总各传输工厂报上来的串口，自己不持有任何串口知识
[TestClass]
public class SerialPortDiscoveryTests {

    // 实现了枚举接口的工厂，其端口必须出现在汇总清单里
    [TestMethod]
    public void Enumerate_ReturnsPorts_FromFactoryImplementingEnumerator() {
        // ============================================================================
        // Arrange
        // ============================================================================
        var assembly = BuildAssembly(
            new EnumeratingTransportFactory(TransportKind.Serial,
                new SerialPortInfo("/dev/ttyUSB0", "usb-FTDI_FT232R-if00-port0"),
                new SerialPortInfo("/dev/ttyAMA0", "")));

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = assembly.GetAvailableSerialPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.HasCount(2, ports);
        Assert.AreEqual("/dev/ttyUSB0", ports[0].PortName);
        Assert.AreEqual("usb-FTDI_FT232R-if00-port0", ports[0].Description);
    }

    // 纯以太网现场没装串口插件：空清单是正常状态，不是错误
    [TestMethod]
    public void Enumerate_ReturnsEmpty_WhenNoFactoryImplementsEnumerator() {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 纯以太网现场：没装串口插件。空清单是正常状态而非错误，
        // 界面据此提示"未发现串口"并保留手工输入。
        var assembly = BuildAssembly(new PlainTransportFactory(TransportKind.Tcp));

        // ============================================================================
        // Act / Assert
        // ============================================================================
        Assert.IsEmpty(assembly.GetAvailableSerialPorts());
    }

    // 单个插件枚举失败不能让整份清单变空
    [TestMethod]
    public void Enumerate_IsolatesThrowingFactory_AndKeepsOthers() {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 单个插件枚举失败（权限不足、平台不支持）不能让整份清单变空——
        // 否则一个坏插件会让所有串口都配不出来。
        var assembly = BuildAssembly(
            new ThrowingTransportFactory(),
            new EnumeratingTransportFactory(TransportKind.Serial,
                new SerialPortInfo("COM3", "")));

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = assembly.GetAvailableSerialPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.HasCount(1, ports);
        Assert.AreEqual("COM3", ports[0].PortName);
    }

    // 同一物理串口被多个工厂各报一次时必须去重
    [TestMethod]
    public void Enumerate_DeduplicatesSamePort_ReportedByMultipleFactories() {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 同一物理串口可能被多个工厂各报一次；下拉框里出现两个 COM3
        // 会让操作员以为有两个设备。
        var assembly = BuildAssembly(
            new EnumeratingTransportFactory(TransportKind.Serial,
                new SerialPortInfo("COM3", "")),
            new EnumeratingTransportFactory(TransportKind.Serial,
                new SerialPortInfo("com3", ""),
                new SerialPortInfo("COM5", "")));

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = assembly.GetAvailableSerialPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.HasCount(2, ports);
        CollectionAssert.AreEquivalent(
            new[] { "COM3", "COM5" }, ports.Select(p => p.PortName).ToArray());
    }

    // 空设备名不得进下拉框，否则会出现一个选不中也用不了的空项
    [TestMethod]
    public void Enumerate_SkipsBlankPortNames() {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 空设备名进了下拉框就是一个选不中也用不了的空项
        var assembly = BuildAssembly(
            new EnumeratingTransportFactory(TransportKind.Serial,
                new SerialPortInfo("", ""),
                new SerialPortInfo("   ", ""),
                new SerialPortInfo("COM7", "")));

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = assembly.GetAvailableSerialPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.HasCount(1, ports);
        Assert.AreEqual("COM7", ports[0].PortName);
    }

    // 真实插件：报上来的每个设备名都得是能用的（本机没有串口时是空表，不是错误）
    [TestMethod]
    public void RealSerialPlugin_ListPorts_ReturnsUsableNames() {
        // ============================================================================
        // Arrange
        // ============================================================================
        // 本机没有串口是正常状态（CI 运行器上就没有），此时返回空表。
        //
        // 注意插件<b>允许</b>在平台调用失败时抛异常（权限不足、依赖缺失），
        // 由 SerialPortDiscovery 捕获、记日志并跳过——早先它自己吞掉异常返回空表，
        // 结果「插件坏了」与「没有串口」在界面上完全一样，桌面版的串口下拉
        // 因此长期是空的，谁也不知道为什么。
        var factory = new CommunicationKernel.Plugins.Transport.SerialPort.SerialPortTransportFactory();

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = factory.ListPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsNotNull(ports);
        foreach (SerialPortInfo port in ports)
            Assert.IsFalse(string.IsNullOrWhiteSpace(port.PortName));
    }

    // =========================================================================
    // 辅助
    // =========================================================================

    private static StaticRouteAssemblyService BuildAssembly(params ITransportFactory[] transports)
        => new(transports, new IProtocolDriverFactory[] { new ModbusTcpProtocolDriverFactory() });

    /// <summary>带日志的版本，用于钉住「枚举失败要留下记录」。</summary>
    private static StaticRouteAssemblyService BuildAssembly(
        ILogger<StaticRouteAssemblyService> logger, params ITransportFactory[] transports)
        => new(transports, new IProtocolDriverFactory[] { new ModbusTcpProtocolDriverFactory() },
               logger: logger);

    /// <summary>把警告与错误攒下来的日志器。</summary>
    private sealed class CapturingLogger : ILogger<StaticRouteAssemblyService> {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                                Exception? exception, Func<TState, Exception?, string> formatter) {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>实现了枚举接口的传输工厂替身。</summary>
    private sealed class EnumeratingTransportFactory : ITransportFactory, ISerialPortEnumerator {
        private readonly TransportKind _kind;
        private readonly SerialPortInfo[] _ports;

        public EnumeratingTransportFactory(TransportKind kind, params SerialPortInfo[] ports) {
            _kind  = kind;
            _ports = ports;
        }

        public string TransportId => "fake-enumerating";
        public TransportKind Kind => _kind;
        public int PluginApiVersion => 1;
        public ITransportClient CreateClient() => throw new NotSupportedException();
        public IReadOnlyList<SerialPortInfo> ListPorts() => _ports;
    }

    /// <summary>不实现枚举接口的传输工厂替身（如 TCP 插件）。</summary>
    private sealed class PlainTransportFactory : ITransportFactory {
        private readonly TransportKind _kind;
        public PlainTransportFactory(TransportKind kind) => _kind = kind;

        public string TransportId => "fake-plain";
        public TransportKind Kind => _kind;
        public int PluginApiVersion => 1;
        public ITransportClient CreateClient() => throw new NotSupportedException();
    }

    // 枚举失败必须留下记录：不记的话，它与「这台机器上没有串口」完全一样，
    // 而现场会照着「没有串口」那句话反复去插 USB 转串口
    [TestMethod]
    public void Enumerate_LogsWarning_WhenFactoryThrows() {
        // ============================================================================
        // Arrange
        // ============================================================================
        CapturingLogger logger = new();
        StaticRouteAssemblyService assembly = BuildAssembly(logger, new ThrowingTransportFactory());

        // ============================================================================
        // Act
        // ============================================================================
        IReadOnlyList<SerialPortInfo> ports = assembly.GetAvailableSerialPorts();

        // ============================================================================
        // Assert
        // ============================================================================
        Assert.IsEmpty(ports);

        string? hit = logger.Warnings.Find(w => w.Contains("fake-throwing"));
        Assert.IsNotNull(hit, "枚举失败要记一条，且写清是哪个传输插件");
        StringAssert.Contains(hit, "UnauthorizedAccessException", "异常类型要在正文里，日志页只显示正文");
        StringAssert.Contains(hit, "模拟权限不足");
    }

    /// <summary>枚举时抛异常的传输工厂替身。</summary>
    private sealed class ThrowingTransportFactory : ITransportFactory, ISerialPortEnumerator {
        public string TransportId => "fake-throwing";
        public TransportKind Kind => TransportKind.Serial;
        public int PluginApiVersion => 1;
        public ITransportClient CreateClient() => throw new NotSupportedException();
        public IReadOnlyList<SerialPortInfo> ListPorts() =>
            throw new UnauthorizedAccessException("模拟权限不足");
    }
}
