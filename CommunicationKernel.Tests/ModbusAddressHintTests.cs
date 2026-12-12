// 插件地址解释与实际报文使用同一个解析器；上限外的编号不得回绕到另一点位。
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Plugins.Protocol.Modbus.Ascii;
using CommunicationKernel.Plugins.Protocol.Modbus.Core;
using CommunicationKernel.Plugins.Protocol.Modbus.Rtu;
using CommunicationKernel.Plugins.Protocol.Modbus.Tcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CommunicationKernel.Tests;

[TestClass]
public sealed class ModbusAddressHintTests
{
    [TestMethod]
    [DataRow("465536", ModbusDataArea.HoldingRegister, 65535)]
    [DataRow("400001", ModbusDataArea.HoldingRegister, 0)]
    [DataRow("00001", ModbusDataArea.Coil, 0)]
    [DataRow("005010", ModbusDataArea.Coil, 5009)]
    [DataRow("10500", ModbusDataArea.DiscreteInput, 499)]
    [DataRow("32475", ModbusDataArea.InputRegister, 2474)]
    [DataRow("3x2475", ModbusDataArea.InputRegister, 2474)]
    [DataRow("holding:65535", ModbusDataArea.HoldingRegister, 65535)]
    public void EachFactoryDescribesTheAddressUsedForIo(string address, ModbusDataArea area, int offset)
    {
        var point = ModbusAddress.Parse(address);
        Assert.IsTrue(point.Success);
        Assert.AreEqual(area, point.Value.Area);
        Assert.AreEqual(offset, point.Value.RegisterAddress);
        IProtocolDriverFactory[] factories = [new ModbusTcpProtocolDriverFactory(),
            new ModbusRtuProtocolDriverFactory(), new ModbusAsciiProtocolDriverFactory()];
        foreach (var factory in factories) {
            var hint = factory.DescribeAddress(address);
            StringAssert.Contains(hint.Text, area.DisplayName());
            StringAssert.Contains(hint.Text, $"区内偏移 {offset}。");
        }
    }

    [TestMethod]
    [DataRow("465537")]
    [DataRow("499999")]
    [DataRow("065537")]
    [DataRow("165537")]
    [DataRow("365537")]
    [DataRow("holding:65536")]
    [DataRow("20001")]
    [DataRow("40000")]
    public void OutOfRangeOrInvalidAddressIsRejectedByDriverAndEditor(string address)
    {
        var rejected = ModbusAddress.Parse(address);
        Assert.IsFalse(rejected.Success);
        var hint = ModbusAddress.Describe(address);
        Assert.IsTrue(hint.Warning);
        StringAssert.Contains(hint.Text, rejected.ErrorMessage);
    }

    [TestMethod]
    public void AmbiguityWarningSuggestsTheEquivalentHoldingRegister()
    {
        var hint = ModbusAddress.Describe("32475");
        Assert.IsTrue(hint.Warning);
        StringAssert.Contains(hint.Text, "432476");
        Assert.AreEqual(32475, ModbusAddress.Parse("432476").Value.RegisterAddress);
        foreach (string address in new[] {"005010", "432476", "40001", "00001", "holding:32475"}) {
            Assert.IsFalse(ModbusAddress.Describe(address).Warning);
        }
    }
}
