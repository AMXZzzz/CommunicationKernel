#nullable disable

// -----------------------------------------------------------------------------
// 文件: DeviceFormModelTests.cs
// 层级: 测试 — WPF 端
// 作用: 钉住设备新增 / 编辑表单的规则（DeviceFormModel）。
//
// 为什么值得测:
//   这些规则此前在面板 code-behind 里、靠两个标志位维持，出过的问题都是「看起来一切正常」：
//   · 换协议时连接方式停在上一个协议的默认值——一台串口 PLC 被按 127.0.0.1:502 注册；
//   · 回填既有设备时字节序被协议默认值覆盖——「改成 ABCD 保存，重开又变回 CDAB」；
//   · 编辑既有设备时协议清单晚到一步，清单一到就选中第一个协议、字节序被套默认值，
//     点保存就把这台设备改成了另一个协议；
//   · 清单刷新时，没亲手选过的连接方式被重置成协议默认——存着「以太网」的设备变成了「串口」。
// -----------------------------------------------------------------------------

using System;
using System.Linq;

using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Models;
using CommunicationKernel.UI.Wpf.ViewModels;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class DeviceFormModelTests
{
    /// <summary>只走以太网、要站号、默认大端。</summary>
    private static ProtocolDescriptorDto ModbusTcp() =>
        new ProtocolDescriptorDto("modbus-tcp", "Modbus TCP", new[] { "Tcp" }, true, "1–247");

    /// <summary>串口在前、也能走以太网、要站号、默认字交换。</summary>
    private static ProtocolDescriptorDto MewCom() =>
        new ProtocolDescriptorDto("mewtocol-com", "松下 MEWTOCOL-COM", new[] { "Serial", "Tcp" }, true, "1–99")
        { DefaultByteOrder = "CDAB" };

    /// <summary>不要站号。</summary>
    private static ProtocolDescriptorDto S7() =>
        new ProtocolDescriptorDto("s7", "西门子 S7", new[] { "Tcp" }, false, "");

    /// <summary>一台存着的松下设备：走以太网、字节序被人改成了 ABCD。</summary>
    private static DeviceInfo SavedMew(string byteOrder = "ABCD") => new DeviceInfo {
        Id = "dev1", Name = "松下1", Protocol = "mewtocol-com", TransportKind = "Tcp",
        Ip = "192.168.1.5", Port = 9094, StationNo = 3, Station = "3", ByteOrder = byteOrder,
        ExtraSettingsJson = "{\"k\":1}",
    };

    // ============================================================================
    // 载入
    // ============================================================================

    [TestMethod]
    public void 新增_选第一个协议_连接方式与字节序取它的默认()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { MewCom(), ModbusTcp() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("Serial", f.Transport);
        Assert.AreEqual("CDAB", f.ByteOrder);
        Assert.IsTrue(f.IsNew);
    }

    [TestMethod]
    public void 编辑_照存着的来_不套协议默认字节序()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew(), false, new[] { ModbusTcp(), MewCom() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("Tcp", f.Transport, "存着的是以太网");
        Assert.AreEqual("ABCD", f.ByteOrder, "「改成 ABCD 保存，重开又变回 CDAB」");
    }

    // ============================================================================
    // 换协议 / 选连接方式
    // ============================================================================

    [TestMethod]
    public void 换协议_没亲手选过连接方式_跟新协议的默认走()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp(), MewCom() });
        Assert.AreEqual("Tcp", f.Transport);

        f.ChangeProtocol("mewtocol-com");

        Assert.AreEqual("Serial", f.Transport, "此前停在「以太网」，串口 PLC 被按 127.0.0.1:502 注册");
        Assert.AreEqual("CDAB", f.ByteOrder, "上一个协议的字序对新协议没有意义");
    }

    [TestMethod]
    public void 换协议_亲手选过且新协议也支持_留着_不支持就跟默认()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { MewCom(), ModbusTcp() });
        f.PickTransport("tcp");
        Assert.AreEqual("Tcp", f.Transport);

        f.ChangeProtocol("modbus-tcp");
        f.ChangeProtocol("mewtocol-com");
        Assert.AreEqual("Tcp", f.Transport, "人选的以太网，换来换去都该留着");

        f.PickTransport("Serial");
        f.ChangeProtocol("modbus-tcp");
        Assert.AreEqual("Tcp", f.Transport, "新协议不支持串口，只能跟它的默认");
    }

    [TestMethod]
    public void 编辑时换协议_字节序切到新协议的默认()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew("BADC"), false, new[] { ModbusTcp(), MewCom() });

        f.ChangeProtocol("modbus-tcp");

        Assert.AreEqual("ABCD", f.ByteOrder);
    }

    [TestMethod]
    public void 选不存在的介质或协议_忽略()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp() });

        f.PickTransport("Serial");
        f.ChangeProtocol("no-such");

        Assert.AreEqual("Tcp", f.Transport);
        Assert.AreEqual("modbus-tcp", f.Protocol.ProtocolId);
    }

    // ============================================================================
    // 协议清单晚到 / 刷新
    // ============================================================================

    [TestMethod]
    public void 编辑时清单晚到_选它存着的协议_字节序与连接方式不被改()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew(), false, Array.Empty<ProtocolDescriptorDto>());

        // 清单还没到：用占位项顶住，协议 ID 原样保留。
        // 此前这里是 null / 落到清单第一个，人在这一刻点保存就把设备协议改掉了——
        // 下面那条 Build 断言覆盖的是「清单到了之后」，这一条补的是「清单还没到」
        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId, "清单未到时也不能丢掉原协议");
        Assert.AreEqual("mewtocol-com", f.Build(new DeviceFormText { Name = "松下1" }).Protocol,
            "清单未到就保存，协议必须还是它自己");

        f.SetProtocols(new[] { ModbusTcp(), MewCom() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId, "此前清单一到就选中第一个（Modbus TCP）");
        Assert.AreEqual("ABCD", f.ByteOrder, "此前被套成了第一个协议的默认值");
        Assert.AreEqual("Tcp", f.Transport);
        Assert.AreEqual("mewtocol-com", f.Build(new DeviceFormText { Name = "松下1" }).Protocol,
            "此前点保存就把这台设备改成了另一个协议");
    }

    [TestMethod]
    public void 新增时清单晚到_选第一个并套它的默认()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, null);

        f.SetProtocols(new[] { MewCom(), ModbusTcp() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("Serial", f.Transport);
        Assert.AreEqual("CDAB", f.ByteOrder);
    }

    [TestMethod]
    public void 清单刷新_已选协议留着_连接方式与字节序不动()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew(), false, new[] { ModbusTcp(), MewCom() });

        // 同样的协议，新的一份清单（宿主恢复后重新拉到）
        f.SetProtocols(new[] { ModbusTcp(), MewCom() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("Tcp", f.Transport, "此前没亲手选过的连接方式被重置成协议默认（串口）");
        Assert.AreEqual("ABCD", f.ByteOrder);
    }

    [TestMethod]
    public void 存着的协议暂时不在清单_之后出现_切回它与它存着的连接方式()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew("BADC"), false, new[] { ModbusTcp() });
        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId,
            "清单里暂时没有它，用占位项保住原协议，而不是落到第一个（那会在保存时改掉设备）");

        f.SetProtocols(new[] { ModbusTcp(), MewCom() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("Tcp", f.Transport);
        Assert.AreEqual("BADC", f.ByteOrder);
    }

    [TestMethod]
    public void 新增时人选了协议_清单刷新后仍是它()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp(), MewCom() });
        f.ChangeProtocol("mewtocol-com");
        f.PickByteOrder("DCBA — 小端（全反序）");

        f.SetProtocols(new[] { ModbusTcp(), MewCom() });

        Assert.AreEqual("mewtocol-com", f.Protocol.ProtocolId);
        Assert.AreEqual("DCBA", f.ByteOrder, "刷新清单不是人换了协议，人选的字节序不能被重置");
    }

    // ============================================================================
    // 布局
    // ============================================================================

    [TestMethod]
    public void 布局_按协议与连接方式决定字段与提示()
    {
        DeviceFormModel f = new DeviceFormModel();

        f.Load(null, true, new[] { MewCom() });
        DeviceFormLayout serial = f.Layout;
        Assert.IsTrue(serial.IsSerial);
        Assert.IsTrue(serial.ShowTransportPicker, "支持两种介质才让人选");
        Assert.IsTrue(serial.NeedStation);
        Assert.AreEqual("1–99", serial.StationHint);
        Assert.AreEqual("串口连接：需填写串口号、波特率与站号", serial.TransportHint);

        f.Load(null, true, new[] { S7() });
        DeviceFormLayout s7 = f.Layout;
        Assert.IsFalse(s7.IsSerial);
        Assert.IsFalse(s7.ShowTransportPicker);
        Assert.IsFalse(s7.NeedStation);
        Assert.AreEqual("以太网连接：需填写 IP 与端口", s7.TransportHint);

        f.Load(null, true, null);
        Assert.IsTrue(f.Layout.NeedStation, "清单未就绪时多显示一个字段，好过让人不知道还要填");
        Assert.AreEqual(string.Empty, f.Layout.TransportHint);
    }

    // ============================================================================
    // 构建
    // ============================================================================

    [TestMethod]
    public void 构建_串口_缺省与规范化()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { MewCom() });

        DeviceInfo d = f.Build(new DeviceFormText {
            Name = " 松下2 ", SerialPort = " COM3 ", BaudRate = "abc", MinIoIntervalMs = "-5",
            StationNo = "0", Ip = "10.0.0.1", Port = "9094",
        });

        Assert.AreEqual("松下2", d.Name);
        Assert.AreEqual("Serial", d.TransportKind);
        Assert.AreEqual("COM3", d.SerialPort);
        Assert.AreEqual(DeviceFormModel.DefaultBaudRate, d.BaudRate);
        Assert.AreEqual(0, d.MinIoIntervalMs, "0 的含义是按介质取引擎默认，不替人填 15");
        Assert.AreEqual(string.Empty, d.Ip, "串口路由不带 IP");
        Assert.AreEqual(0, d.Port);
        Assert.AreEqual(1, d.StationNo);
        Assert.AreEqual("1", d.Station, "注册路由传的是 Station 字符串，此前只写 StationNo 导致站号丢失");
        Assert.AreEqual("CDAB", d.ByteOrder);
        Assert.AreEqual(string.Empty, d.Id, "新增时 Id 留给存储层分配");
    }

    [TestMethod]
    public void 旧串口停止位名称经过编辑保存仍是两位()
    {
        var form = new DeviceFormModel();
        var input = new DeviceInfo { TransportKind = "Serial", Protocol = MewCom().ProtocolId, Parity = "Even", DataBits = 7, StopBits = "Two" };
        form.Load(input, false, new[] { MewCom() });
        var saved = form.Build(DeviceFormModel.TextOf(input));
        Assert.AreEqual("Even", saved.Parity);
        Assert.AreEqual(7, saved.DataBits);
        Assert.AreEqual("2", saved.StopBits);
    }

    [TestMethod]
    public void 构建_以太网_端口缺省_不带帧间静默与串口参数()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp() });

        DeviceInfo d = f.Build(new DeviceFormText {
            Ip = " 192.168.0.10 ", Port = "", MinIoIntervalMs = "15", SerialPort = "COM1", BaudRate = "19200",
            StationNo = "5",
        });

        Assert.AreEqual("Tcp", d.TransportKind);
        Assert.AreEqual("192.168.0.10", d.Ip);
        Assert.AreEqual(DeviceFormModel.DefaultPort, d.Port);
        Assert.AreEqual(0, d.MinIoIntervalMs, "正数会被引擎原样采用，把 TCP 链路限死在每秒十来次");
        Assert.AreEqual(string.Empty, d.SerialPort);
        Assert.AreEqual(0, d.BaudRate);
        Assert.AreEqual(5, d.StationNo);
    }

    [TestMethod]
    public void 构建_不要站号的协议_站号写0()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { S7() });

        DeviceInfo d = f.Build(new DeviceFormText { StationNo = "7" });

        Assert.AreEqual(0, d.StationNo);
        Assert.AreEqual(string.Empty, d.Station);
    }

    [TestMethod]
    public void 构建_编辑时带原Id与扩展设置()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(SavedMew(), false, new[] { MewCom() });

        DeviceInfo d = f.Build(DeviceFormModel.TextOf(SavedMew()));

        Assert.AreEqual("dev1", d.Id);
        Assert.AreEqual("{\"k\":1}", d.ExtraSettingsJson);
        Assert.AreEqual(9094, d.Port);
        Assert.AreEqual(3, d.StationNo);
        Assert.AreEqual("192.168.1.5", d.Ip);
    }

    // ============================================================================
    // 文本与字节序
    // ============================================================================

    [TestMethod]
    public void 初始文本_没填过的给现场最常见的值()
    {
        DeviceFormText t = DeviceFormModel.TextOf(new DeviceInfo());

        Assert.AreEqual("502", t.Port);
        Assert.AreEqual("9600", t.BaudRate);
        Assert.AreEqual("0", t.MinIoIntervalMs);
        Assert.AreEqual("1", t.StationNo);
    }

    [TestMethod]
    public void 字节序_下拉文字与代码互换_认不出的落到ABCD()
    {
        Assert.AreEqual("CDAB", DeviceFormModel.ByteOrderCode("CDAB — 字交换"),
            "把带说明的整串写进配置，ValueCodec.ParseOrder 会静默回落大端");
        Assert.AreEqual("DCBA", DeviceFormModel.ByteOrderCode(" dcba "));
        Assert.AreEqual("ABCD", DeviceFormModel.ByteOrderCode("XYZW"));
        Assert.AreEqual("ABCD", DeviceFormModel.ByteOrderCode(null));

        foreach (ByteOrderOption o in DeviceFormModel.ByteOrders)
            Assert.AreEqual(o.Code, DeviceFormModel.ByteOrders[DeviceFormModel.ByteOrderIndex(DeviceFormModel.ByteOrderCode(o.Label))].Code);
        Assert.AreEqual(0, DeviceFormModel.ByteOrderIndex("??"));
    }

    // ========================================================================
    // 填错的端口不替人改
    // ========================================================================

    /// <summary>
    /// 端口填 0：原样带出，不替人换成 502。
    /// </summary>
    /// <remarks>
    /// 此前会被 PositiveOr 悄悄换掉，上层校验因此看不到原始输入，
    /// 人以为存的是自己填的那个数，直到连上另一台设备才发现。
    /// 「没填」用默认值是便利，「填了 0」用默认值是代他做决定。
    /// </remarks>
    [TestMethod]
    public void 构建_端口填零_原样带出交给上层校验()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp() });

        DeviceInfo d = f.Build(new DeviceFormText {
            Name = "PLC", Ip = "10.0.0.1", Port = "0", StationNo = "1",
        });

        Assert.AreEqual(0, d.Port, "填了 0 就是 0，不能悄悄换成默认端口");
    }

    /// <summary>端口没填：仍然用默认值兜底，这是便利，不是代做决定。</summary>
    [TestMethod]
    public void 构建_端口留空_仍用默认值()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp() });

        DeviceInfo d = f.Build(new DeviceFormText {
            Name = "PLC", Ip = "10.0.0.1", Port = "", StationNo = "1",
        });

        Assert.AreEqual(DeviceFormModel.DefaultPort, d.Port);
    }

    /// <summary>端口填的不是数字：当打错字处理，回落默认值。</summary>
    /// <remarks>
    /// 与「填 0」区别对待：那串字符没有任何数字意图，是手滑；
    /// 而 0 是人确实填了一个数。
    /// </remarks>
    [TestMethod]
    public void 构建_端口非数字_回落默认值()
    {
        DeviceFormModel f = new DeviceFormModel();
        f.Load(null, true, new[] { ModbusTcp() });

        DeviceInfo d = f.Build(new DeviceFormText {
            Name = "PLC", Ip = "10.0.0.1", Port = "abc", StationNo = "1",
        });

        Assert.AreEqual(DeviceFormModel.DefaultPort, d.Port);
    }
}
